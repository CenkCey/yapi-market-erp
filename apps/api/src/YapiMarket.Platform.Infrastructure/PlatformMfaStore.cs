using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace YapiMarket.Platform.Infrastructure;

public enum MfaVerifyOutcome
{
    Success,

    /// <summary>The challenge is unknown, expired, spent, consumed, or belongs to a changed or deactivated account (401 MFA_CHALLENGE_INVALID).</summary>
    ChallengeInvalid,

    /// <summary>Wrong, replayed or locked-out code: one uniform answer (401 INVALID_MFA_CODE).</summary>
    InvalidCode,
}

public sealed record MfaVerifyResult(MfaVerifyOutcome Outcome, PlatformSessionInfo? Session = null);

public sealed record MfaEnrollmentStart(string OtpauthUri, string ManualKey);

public enum MfaEnrollmentOutcome
{
    Ok,
    AlreadyEnabled,
    NotStarted,
    WrongPassword,
    InvalidCode,
    Stale,
}

public sealed record MfaEnrollmentStartResult(MfaEnrollmentOutcome Outcome, MfaEnrollmentStart? Start = null);

public sealed record MfaConfirmResult(MfaEnrollmentOutcome Outcome, IReadOnlyList<string>? RecoveryCodes = null);

/// <summary>
/// TOTP second factor of the vendor host (ADR-057 P3 MFA, internal design notes). Secrets are protected by the platform key ring (purpose
/// <see cref="TotpPurpose"/>) and never leave this class in clear except once in the enrolment answer. Nothing here logs or returns a code, secret or hash.
/// </summary>
public sealed partial class PlatformAuthStore
{
    public const string TotpPurpose = "YapiMarket.Platform.Totp.v1";
    public const int ChallengeSeconds = 300;
    public const int MaxChallengeFailures = 5;
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);
    public const string Issuer = "YapiMarket Destek";

    private readonly IDataProtector _totp = protection.CreateProtector(TotpPurpose);

    /// <summary>Creates the 5-minute challenge of a correct password (bound to the security stamp the password was checked against).</summary>
    public async Task<Guid> CreateChallengeAsync(PlatformAdmin user, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var challenge = new PlatformMfaChallenge { Id = Guid.NewGuid(), PlatformUserId = user.UserId, UserSecurityStamp = user.SecurityStamp, CreatedAt = now, ExpiresAt = now.AddSeconds(ChallengeSeconds) };
        db.MfaChallenges.Add(challenge);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return challenge.Id;
    }

    private sealed record ChallengeRow(
        Guid UserId, string UserName, string DisplayName, string Role, bool IsActive, bool MustChangePassword, string UserStamp, string ChallengeStamp,
        byte[]? Secret, DateTimeOffset? MfaEnabledAt, Guid? RecoveryBatchId, DateTimeOffset ExpiresAt, DateTimeOffset? ConsumedAt, byte FailedAttempts);

    /// <summary>Exactly one of <paramref name="code"/> (6 digits) and <paramref name="recoveryCode"/> (normalized, 16 characters) is given by the caller.</summary>
    public async Task<MfaVerifyResult> VerifyMfaAsync(Guid challengeId, string? code, string? recoveryCode, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var row = await (from c in db.MfaChallenges.AsNoTracking()
                         join u in db.PlatformUsers.AsNoTracking() on c.PlatformUserId equals u.Id
                         where c.Id == challengeId
                         select new ChallengeRow(u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive, u.MustChangePassword, u.SecurityStamp, c.UserSecurityStamp,
                             u.TotpSecretProtected, u.MfaEnabledAt, u.RecoveryBatchId, c.ExpiresAt, c.ConsumedAt, c.FailedAttempts)).FirstOrDefaultAsync(ct);
        if (row is null || row.ConsumedAt is not null || row.ExpiresAt <= now || row.FailedAttempts >= MaxChallengeFailures || !row.IsActive
            || row.MfaEnabledAt is null || row.Secret is null || !string.Equals(row.UserStamp, row.ChallengeStamp, StringComparison.Ordinal))
        {
            return new MfaVerifyResult(MfaVerifyOutcome.ChallengeInvalid);
        }

        // The attempt is counted in the shared lockout BEFORE the code is looked at; a locked account answers like a wrong code.
        if (await ReserveAsync(row.UserId, now, ct) is not { } reservation)
        {
            return new MfaVerifyResult(MfaVerifyOutcome.InvalidCode);
        }

        long? step = null;
        byte[]? recoveryHash = null;
        var matched = false;
        if (code is not null)
        {
            var secret = Unprotect(row.Secret);
            step = secret is null ? null : PlatformTotp.Match(secret, code, now);
            matched = step is not null;
        }
        else if (recoveryCode is not null)
        {
            recoveryHash = PlatformTotp.HashRecoveryCode(recoveryCode);
            matched = row.RecoveryBatchId is not null;
        }

        if (!matched)
        {
            await CountChallengeFailureAsync(challengeId, now, ct);
            return new MfaVerifyResult(MfaVerifyOutcome.InvalidCode);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var consumed = await db.MfaChallenges.Where(c => c.Id == challengeId && c.ConsumedAt == null && c.ExpiresAt > now && c.UserSecurityStamp == row.UserStamp)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ConsumedAt, now), ct);
        if (consumed == 0 || !await db.PlatformUsers.AnyAsync(u => u.Id == row.UserId && u.IsActive && u.SecurityStamp == row.UserStamp, ct))
        {
            await tx.RollbackAsync(ct);
            return new MfaVerifyResult(MfaVerifyOutcome.ChallengeInvalid);
        }

        var accepted = step is { } s
            ? await db.PlatformUsers.Where(u => u.Id == row.UserId && (u.LastTotpTimeStep == null || u.LastTotpTimeStep < s)).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastTotpTimeStep, (long?)s), ct)
            : await db.RecoveryCodes.Where(r => r.PlatformUserId == row.UserId && r.BatchId == row.RecoveryBatchId && r.CodeHash == recoveryHash && r.UsedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.UsedAt, (DateTimeOffset?)now), ct);
        if (accepted == 0)
        {
            await tx.RollbackAsync(ct); // replayed time step or recovery code already used (also a parallel winner)
            await CountChallengeFailureAsync(challengeId, now, ct);
            return new MfaVerifyResult(MfaVerifyOutcome.InvalidCode);
        }

        await ResetCounterAsync(row.UserId, reservation, ct);
        var user = new PlatformAdmin(row.UserId, row.UserName, row.DisplayName, row.Role, row.MustChangePassword, row.UserStamp, true);
        var session = await CreateSessionAsync(user, ct);
        await tx.CommitAsync(ct);
        return new MfaVerifyResult(MfaVerifyOutcome.Success, session);
    }

    private Task<int> CountChallengeFailureAsync(Guid challengeId, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            UPDATE [platform].[PlatformMfaChallenges] SET
              [FailedAttempts] = [FailedAttempts] + 1,
              [ConsumedAt] = CASE WHEN [FailedAttempts] + 1 >= {MaxChallengeFailures} THEN {now} ELSE [ConsumedAt] END
            WHERE [Id] = {challengeId} AND [ConsumedAt] IS NULL AND [FailedAttempts] < {MaxChallengeFailures}
            """, ct);

    private Task<int?> ResetCounterAsync(Guid userId, Reservation r, CancellationToken ct) =>
        ScalarAsync(
            """
            UPDATE [platform].[PlatformUsers] SET
              [AccessFailedCount] = 0,
              [LockoutEnd] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN NULL ELSE [LockoutEnd] END
            OUTPUT inserted.[AccessFailedCount]
            WHERE [Id] = @id
            """,
            [
                new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.UniqueIdentifier) { Value = userId },
                new Microsoft.Data.SqlClient.SqlParameter("@started", System.Data.SqlDbType.Bit) { Value = r.StartedLock },
                new Microsoft.Data.SqlClient.SqlParameter("@lockEnd", System.Data.SqlDbType.DateTimeOffset) { Value = r.LockEnd },
            ],
            ct);

    private byte[]? Unprotect(byte[] protectedSecret)
    {
        try
        {
            return _totp.Unprotect(protectedSecret);
        }
        catch (CryptographicException)
        {
            return null; // lost or foreign key ring: fail closed, the reset CLI is the recovery
        }
    }

    // ---------- enrolment ----------

    /// <summary>Checks the password (counted toward lockout), stores a protected pending secret valid 10 minutes, returns the otpauth URI and the manual key (the only time they are shown).</summary>
    public async Task<MfaEnrollmentStartResult> StartEnrollmentAsync(PlatformSessionInfo session, string currentPassword, CancellationToken ct = default)
    {
        if (session.User.MfaEnabled)
        {
            return new MfaEnrollmentStartResult(MfaEnrollmentOutcome.AlreadyEnabled);
        }

        var verified = await VerifyCredentialsAsync(session.User.UserName, currentPassword, ct, sessionFlow: true);
        if (verified is null || verified.UserId != session.User.UserId)
        {
            return new MfaEnrollmentStartResult(MfaEnrollmentOutcome.WrongPassword);
        }

        var secret = PlatformTotp.NewSecret();
        var now = time.GetUtcNow();
        var protectedSecret = _totp.Protect(secret);
        var expires = now + PendingLifetime;
        var updated = await db.PlatformUsers.Where(u => u.Id == session.User.UserId && u.MfaEnabledAt == null && u.SecurityStamp == session.User.SecurityStamp)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PendingTotpSecretProtected, protectedSecret).SetProperty(x => x.PendingTotpExpiresAt, (DateTimeOffset?)expires), ct);
        if (updated == 0)
        {
            return new MfaEnrollmentStartResult(MfaEnrollmentOutcome.AlreadyEnabled);
        }

        var manualKey = PlatformTotp.Base32Encode(secret);
        var label = Uri.EscapeDataString(Issuer) + ":" + Uri.EscapeDataString(session.User.DisplayName);
        var uri = $"otpauth://totp/{label}?secret={manualKey}&issuer={Uri.EscapeDataString(Issuer)}&algorithm=SHA1&digits={PlatformTotp.Digits}&period={PlatformTotp.PeriodSeconds}";
        return new MfaEnrollmentStartResult(MfaEnrollmentOutcome.Ok, new MfaEnrollmentStart(uri, manualKey));
    }

    /// <summary>Checks the code against the pending secret, makes it live, writes 10 recovery codes (returned once, formatted), rotates the stamp, keeps this session and revokes the others.</summary>
    public async Task<MfaConfirmResult> ConfirmEnrollmentAsync(PlatformSessionInfo session, string code, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var row = await db.PlatformUsers.AsNoTracking().Where(u => u.Id == session.User.UserId)
            .Select(u => new { u.PendingTotpSecretProtected, u.PendingTotpExpiresAt, u.MfaEnabledAt, u.SecurityStamp }).FirstOrDefaultAsync(ct);
        if (row is null || row.MfaEnabledAt is not null || row.PendingTotpSecretProtected is null || row.PendingTotpExpiresAt is not { } expires || expires <= now
            || !string.Equals(row.SecurityStamp, session.User.SecurityStamp, StringComparison.Ordinal))
        {
            return new MfaConfirmResult(row?.MfaEnabledAt is not null ? MfaEnrollmentOutcome.AlreadyEnabled : MfaEnrollmentOutcome.NotStarted);
        }

        var secret = Unprotect(row.PendingTotpSecretProtected);
        // Wrong codes are counted in the shared lockout BEFORE the check; the attempt that starts the lock (the 5th) also discards the pending secret.
        if (await ReserveAsync(session.User.UserId, now, ct) is not { } reservation)
        {
            return new MfaConfirmResult(MfaEnrollmentOutcome.InvalidCode);
        }

        if (secret is null || PlatformTotp.Match(secret, code, now) is not { } step)
        {
            if (reservation.StartedLock)
            {
                await db.PlatformUsers.Where(u => u.Id == session.User.UserId && u.MfaEnabledAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.PendingTotpSecretProtected, (byte[]?)null).SetProperty(x => x.PendingTotpExpiresAt, (DateTimeOffset?)null), ct);
            }

            return new MfaConfirmResult(MfaEnrollmentOutcome.InvalidCode);
        }

        var batch = Guid.NewGuid();
        var plain = Enumerable.Range(0, PlatformTotp.RecoveryCodeCount).Select(_ => PlatformTotp.NewRecoveryCode()).ToList();
        var stamp = Guid.NewGuid().ToString("N");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var pending = row.PendingTotpSecretProtected;
        var updated = await db.PlatformUsers.Where(u => u.Id == session.User.UserId && u.MfaEnabledAt == null && u.PendingTotpExpiresAt > now && u.SecurityStamp == session.User.SecurityStamp
                && u.PendingTotpSecretProtected == pending)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpSecretProtected, pending).SetProperty(x => x.PendingTotpSecretProtected, (byte[]?)null)
                .SetProperty(x => x.PendingTotpExpiresAt, (DateTimeOffset?)null).SetProperty(x => x.MfaEnabledAt, (DateTimeOffset?)now).SetProperty(x => x.LastTotpTimeStep, (long?)step)
                .SetProperty(x => x.RecoveryBatchId, (Guid?)batch).SetProperty(x => x.SecurityStamp, stamp), ct);
        if (updated == 0)
        {
            return new MfaConfirmResult(MfaEnrollmentOutcome.NotStarted); // a parallel confirm won, or the pending secret expired or was replaced
        }

        await ResetCounterAsync(session.User.UserId, reservation, ct);
        foreach (var c in plain)
        {
            db.RecoveryCodes.Add(new PlatformRecoveryCode { PlatformUserId = session.User.UserId, BatchId = batch, CodeHash = PlatformTotp.HashRecoveryCode(c), CreatedAt = now });
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await db.Sessions.Where(s => s.Id == session.SessionId && s.PlatformUserId == session.User.UserId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.UserSecurityStamp, stamp), ct);
        await db.Sessions.Where(s => s.PlatformUserId == session.User.UserId && s.Id != session.SessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, (DateTimeOffset?)now).SetProperty(s => s.RevokedReason, "MfaEnrolled"), ct);
        await tx.CommitAsync(ct);
        return new MfaConfirmResult(MfaEnrollmentOutcome.Ok, plain.Select(PlatformTotp.FormatRecoveryCode).ToList());
    }
}
