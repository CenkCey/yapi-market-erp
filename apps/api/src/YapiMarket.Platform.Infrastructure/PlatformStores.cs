using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using YapiMarket.Domain.Auth;
using YapiMarket.Domain.Support;

namespace YapiMarket.Platform.Infrastructure;

public enum SupportOutcome
{
    Ok,
    NotFound,

    /// <summary>The Version the caller read is no longer current (409 STALE_VERSION).</summary>
    Stale,

    /// <summary>CLOSED, a transition the admin table does not allow, or a priority that would not change (409 INVALID_STATE_TRANSITION).</summary>
    InvalidState,
}

/// <summary>The signed-in agent as written into rows: platform user id (never sent to a client) and display-name snapshot.</summary>
public sealed record PlatformActor(Guid Id, string DisplayName);

/// <summary>Data access of the support requests for the vendor host. Transition rules come from Domain <c>SupportStateMachine</c>; every write is Version-guarded and runs in one transaction with its message or event row.</summary>
public sealed class PlatformSupportStore(PlatformDbContext db)
{
    internal Task<List<SupportRequestView>> ListAsync(string? status, int take, CancellationToken ct = default) =>
        db.RequestViews.AsNoTracking().Where(r => status == null || r.Status == status).OrderByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Id).Take(take).ToListAsync(ct);

    public Task<SupportRequestView?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RequestViews.AsNoTracking().Where(r => r.Id == id).FirstOrDefaultAsync(ct);

    public Task<List<SupportMessageView>> MessagesAsync(Guid id, CancellationToken ct = default) =>
        db.MessageViews.AsNoTracking().Where(m => m.RequestId == id).OrderBy(m => m.Id).ToListAsync(ct);

    public Task<List<SupportEventView>> EventsAsync(Guid id, CancellationToken ct = default) =>
        db.EventViews.AsNoTracking().Where(e => e.RequestId == id).OrderBy(e => e.Id).ToListAsync(ct);

    internal async Task AddMessageAsync(SupportMessageInsert message, CancellationToken ct = default)
    {
        db.MessageInserts.Add(message);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    internal async Task AddEventAsync(SupportEventInsert evt, CancellationToken ct = default)
    {
        db.EventInserts.Add(evt);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>Keyset page (UpdatedAt descending, then Id descending). <paramref name="after"/> is the last row of the previous page. Returns up to <paramref name="take"/> rows.</summary>
    public Task<List<SupportRequestView>> ListPageAsync(string? status, (DateTimeOffset UpdatedAt, Guid Id)? after, int take, CancellationToken ct = default)
    {
        var q = db.RequestViews.AsNoTracking().Where(r => status == null || r.Status == status);
        if (after is { } a)
        {
            q = q.Where(r => r.UpdatedAt < a.UpdatedAt || (r.UpdatedAt == a.UpdatedAt && r.Id.CompareTo(a.Id) < 0));
        }

        return q.OrderByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Id).Take(take).ToListAsync(ct);
    }

    /// <summary>
    /// Writes a VIEWED event unless this platform user already has one for the request within <see cref="ViewDedupe"/>. ONE statement: the
    /// UPDLOCK/HOLDLOCK range lock on the events of the request serialises two parallel reads, so at most one row is ever written per window.
    /// </summary>
    public async Task<bool> RecordViewAsync(Guid requestId, PlatformActor actor, string? traceId, DateTimeOffset now, CancellationToken ct = default)
    {
        try
        {
            // LOW priority: the company close/reply locks the request row first and then inserts its event; this statement locks the event range first.
            // If the two ever deadlock, this reader is the victim and the write of the customer wins; the view is then simply not recorded.
            return await db.Database.ExecuteSqlAsync(
            $"""
            SET DEADLOCK_PRIORITY LOW;
            INSERT INTO [support].[SupportEvents] ([RequestId], [EventType], [FromStatus], [ToStatus], [ActorRealm], [ActorPlatformUserId], [ActorDisplayName], [TraceId], [OccurredAt])
            SELECT {requestId}, 'VIEWED', NULL, NULL, 'PLATFORM', {actor.Id}, {actor.DisplayName}, {traceId}, {now}
            WHERE EXISTS (SELECT 1 FROM [platform].[SupportRequestsView] WHERE [Id] = {requestId} AND [Status] <> 'CLOSED') -- a CLOSED request is a finished record: reading it writes nothing
              AND NOT EXISTS (SELECT 1 FROM [platform].[SupportEventsView] WITH (UPDLOCK, HOLDLOCK)
                              WHERE [RequestId] = {requestId} AND [EventType] = 'VIEWED' AND [ActorPlatformUserId] = {actor.Id} AND [OccurredAt] > {now - ViewDedupe})
            """, ct) == 1;
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1205)
        {
            return false;
        }
    }

    public static readonly TimeSpan ViewDedupe = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Appends a PLATFORM message and bumps Version and UpdatedAt in one transaction; the status is untouched. The guarded UPDATE (<c>Status &lt;&gt; 'CLOSED'</c>)
    /// takes the row lock first, so a parallel customer close and this reply serialise: after the close committed the UPDATE matches nothing and the reply is refused.
    /// </summary>
    public async Task<SupportOutcome> PostMessageAsync(Guid requestId, PlatformActor actor, string body, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.RequestWrites.Where(r => r.Id == requestId && r.Status != "CLOSED")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Version, r => r.Version + 1).SetProperty(r => r.UpdatedAt, now), ct);
        if (updated == 0)
        {
            return await db.RequestViews.AnyAsync(r => r.Id == requestId, ct) ? SupportOutcome.InvalidState : SupportOutcome.NotFound;
        }

        db.MessageInserts.Add(new SupportMessageInsert { RequestId = requestId, AuthorPlatformUserId = actor.Id, AuthorDisplayName = actor.DisplayName, Body = body, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await tx.CommitAsync(ct);
        return SupportOutcome.Ok;
    }

    /// <summary>The admin status change: stale ETag, then transition table, then a Version-guarded UPDATE plus the STATUS_CHANGED event in one transaction.</summary>
    public Task<SupportOutcome> ChangeStatusAsync(Guid requestId, int expectedVersion, string target, PlatformActor actor, string? traceId, DateTimeOffset now, CancellationToken ct = default) =>
        GuardedAsync(requestId, expectedVersion, (current, priority) => SupportStateMachine.TryAdminTransition(current, target), actor, traceId, now, ct,
            (current, priority) => (target, priority, SupportVocabulary.EventStatusChanged, current, target, null, null));

    /// <summary>The admin priority change (ADR-057 decision 12): PRIORITY_CHANGED event, Version bump. Refused on CLOSED and when the priority would not change.</summary>
    public Task<SupportOutcome> ChangePriorityAsync(Guid requestId, int expectedVersion, string priority, PlatformActor actor, string? traceId, DateTimeOffset now, CancellationToken ct = default) =>
        GuardedAsync(requestId, expectedVersion, (current, old) => current != SupportVocabulary.Closed && old != priority, actor, traceId, now, ct,
            (current, old) => (current, priority, SupportVocabulary.EventPriorityChanged, null, null, old, priority));

    private async Task<SupportOutcome> GuardedAsync(
        Guid requestId, int expectedVersion, Func<string, string, bool> allowed, PlatformActor actor, string? traceId, DateTimeOffset now, CancellationToken ct,
        Func<string, string, (string Status, string Priority, string EventType, string? From, string? To, string? FromPriority, string? ToPriority)> change)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.RequestViews.AsNoTracking().Where(r => r.Id == requestId).Select(r => new { r.Status, r.Priority, r.Version }).FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return SupportOutcome.NotFound;
        }

        if (row.Version != expectedVersion)
        {
            return SupportOutcome.Stale;
        }

        if (!allowed(row.Status, row.Priority))
        {
            return SupportOutcome.InvalidState;
        }

        var (status, priority, eventType, from, to, fromPriority, toPriority) = change(row.Status, row.Priority);
        var updated = await db.RequestWrites.Where(r => r.Id == requestId && r.Version == expectedVersion)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, status).SetProperty(r => r.Priority, priority).SetProperty(r => r.Version, expectedVersion + 1).SetProperty(r => r.UpdatedAt, now), ct);
        if (updated == 0)
        {
            return SupportOutcome.Stale; // a customer close or reply won between the read and the write
        }

        db.EventInserts.Add(new SupportEventInsert { RequestId = requestId, EventType = eventType, FromStatus = from, ToStatus = to, FromPriority = fromPriority, ToPriority = toPriority, ActorPlatformUserId = actor.Id, ActorDisplayName = actor.DisplayName, TraceId = traceId, OccurredAt = now });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await tx.CommitAsync(ct);
        return SupportOutcome.Ok;
    }

    /// <summary>The column-limited UPDATE (Status, Version, UpdatedAt) guarded by the Version that was read. Returns affected rows (0 = stale).</summary>
    internal Task<int> UpdateStatusAsync(Guid id, int expectedVersion, string status, DateTimeOffset now, CancellationToken ct = default) =>
        db.RequestWrites.Where(r => r.Id == id && r.Version == expectedVersion).ExecuteUpdateAsync(
            u => u.SetProperty(r => r.Status, status).SetProperty(r => r.Version, expectedVersion + 1).SetProperty(r => r.UpdatedAt, now), ct);
}

/// <summary>Lookup and creation of vendor admin identities. No session logic yet (S2).</summary>
public sealed class PlatformUserStore(PlatformDbContext db)
{
    public Task<PlatformUser?> FindByNormalizedNameAsync(string normalizedUserName, CancellationToken ct = default) =>
        db.PlatformUsers.AsNoTracking().Where(u => u.NormalizedUserName == normalizedUserName).FirstOrDefaultAsync(ct);

    public async Task AddAsync(PlatformUser user, CancellationToken ct = default)
    {
        db.PlatformUsers.Add(user);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }
}

public static class PlatformPasswordHashing
{
    /// <summary>Same format and default cost as the company hasher (ADR-038 D16): Identity V3, PBKDF2-HMAC-SHA512, 210000 iterations.</summary>
    public const int DefaultIterationCount = 210_000;

    public static PasswordHasher<PlatformUser> CreateHasher(int iterationCount = DefaultIterationCount) =>
        new(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3, IterationCount = iterationCount }));
}

public enum PlatformUserChange
{
    Done,
    NotFound,

    /// <summary>Already disabled.</summary>
    NoChange,
}

public abstract record PlatformAdminResult
{
    public sealed record Created(Guid UserId) : PlatformAdminResult;

    public sealed record UserNameTaken : PlatformAdminResult;

    public sealed record InvalidUserName : PlatformAdminResult;

    public sealed record InvalidDisplayName : PlatformAdminResult;

    public sealed record PasswordRejected(IReadOnlyList<PasswordRejection> Reasons) : PlatformAdminResult;
}

/// <summary>Creates a SupportAgent with <c>MustChangePassword</c>. The password is hashed here and never stored, returned or logged.</summary>
public static partial class PlatformAdminProvisioner
{
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserNamePattern();

    public static bool IsPlausibleUserName(string? value) => value is not null && UserNamePattern().IsMatch(value);

    /// <summary>1..100 characters without control, format, line or paragraph separator characters and without unpaired surrogates.</summary>
    public static bool IsValidDisplayName(string? trimmed)
    {
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100)
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length;)
        {
            if (!Rune.TryGetRuneAt(trimmed, i, out var rune))
            {
                return false;
            }

            i += rune.Utf16SequenceLength;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Marks the user inactive, rotates the stamp and revokes every open session in one transaction (ADR-057 P3 [Ö] items). A second call is <see cref="PlatformUserChange.NoChange"/>.</summary>
    public static async Task<PlatformUserChange> DisableAsync(PlatformDbContext db, string userName, DateTimeOffset now, CancellationToken ct = default)
    {
        var normalized = userName.ToUpperInvariant();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await db.PlatformUsers.AsNoTracking().Where(u => u.NormalizedUserName == normalized).Select(u => new { u.Id, u.IsActive }).FirstOrDefaultAsync(ct);
        if (user is null)
        {
            return PlatformUserChange.NotFound;
        }

        if (!user.IsActive)
        {
            return PlatformUserChange.NoChange;
        }

        var stamp = Guid.NewGuid().ToString("N");
        await db.PlatformUsers.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false).SetProperty(x => x.SecurityStamp, stamp), ct);
        await RevokeAllAsync(db, user.Id, "Disabled", now, ct);
        await tx.CommitAsync(ct);
        return PlatformUserChange.Done;
    }

    /// <summary>New password (policy checked by the caller), new stamp, <c>MustChangePassword</c>, lockout cleared, every open session revoked, in one transaction.</summary>
    public static async Task<PlatformUserChange> ResetPasswordAsync(
        PlatformDbContext db, string userName, string password, DateTimeOffset now, int iterationCount = PlatformPasswordHashing.DefaultIterationCount, CancellationToken ct = default)
    {
        var normalized = userName.ToUpperInvariant();
        var id = await db.PlatformUsers.AsNoTracking().Where(u => u.NormalizedUserName == normalized).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        if (id is not { } userId)
        {
            return PlatformUserChange.NotFound;
        }

        var hash = PlatformPasswordHashing.CreateHasher(iterationCount).HashPassword(new PlatformUser(), password);
        var stamp = Guid.NewGuid().ToString("N");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.PlatformUsers.Where(u => u.Id == userId).ExecuteUpdateAsync(
            u => u.SetProperty(x => x.PasswordHash, hash).SetProperty(x => x.SecurityStamp, stamp).SetProperty(x => x.MustChangePassword, true)
                .SetProperty(x => x.AccessFailedCount, 0).SetProperty(x => x.LockoutEnd, (DateTimeOffset?)null), ct);
        await RevokeAllAsync(db, userId, "PasswordReset", now, ct);
        await tx.CommitAsync(ct);
        return PlatformUserChange.Done;
    }

    /// <summary>ADR-057 MFA reset (Development CLI): clears live and pending secrets, MfaEnabledAt, the used time step and the recovery batch, new stamp (kills open challenges), every session revoked. The password stays.</summary>
    public static async Task<PlatformUserChange> ResetMfaAsync(PlatformDbContext db, string userName, DateTimeOffset now, CancellationToken ct = default)
    {
        var normalized = userName.ToUpperInvariant();
        var id = await db.PlatformUsers.AsNoTracking().Where(u => u.NormalizedUserName == normalized).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        if (id is not { } userId)
        {
            return PlatformUserChange.NotFound;
        }

        var stamp = Guid.NewGuid().ToString("N");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.PlatformUsers.Where(u => u.Id == userId).ExecuteUpdateAsync(
            u => u.SetProperty(x => x.TotpSecretProtected, (byte[]?)null).SetProperty(x => x.PendingTotpSecretProtected, (byte[]?)null)
                .SetProperty(x => x.PendingTotpExpiresAt, (DateTimeOffset?)null).SetProperty(x => x.MfaEnabledAt, (DateTimeOffset?)null)
                .SetProperty(x => x.LastTotpTimeStep, (long?)null).SetProperty(x => x.RecoveryBatchId, (Guid?)null).SetProperty(x => x.SecurityStamp, stamp), ct);
        await RevokeAllAsync(db, userId, "MfaReset", now, ct);
        await tx.CommitAsync(ct);
        return PlatformUserChange.Done;
    }

    private static Task<int> RevokeAllAsync(PlatformDbContext db, Guid userId, string reason, DateTimeOffset now, CancellationToken ct) =>
        db.Sessions.Where(s => s.PlatformUserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now).SetProperty(s => s.RevokedReason, reason), ct);

    public static async Task<PlatformAdminResult> CreateAsync(
        PlatformDbContext db, string userName, string displayName, string password, DateTimeOffset now, int iterationCount = PlatformPasswordHashing.DefaultIterationCount, CancellationToken ct = default)
    {
        var name = userName.ToLowerInvariant();
        var display = displayName.Trim();
        if (!IsPlausibleUserName(name))
        {
            return new PlatformAdminResult.InvalidUserName();
        }

        if (!IsValidDisplayName(display))
        {
            return new PlatformAdminResult.InvalidDisplayName();
        }

        var reasons = ManagerPasswordPolicy.Evaluate(name, password);
        if (reasons.Count > 0)
        {
            return new PlatformAdminResult.PasswordRejected(reasons);
        }

        var store = new PlatformUserStore(db);
        var normalized = name.ToUpperInvariant();
        if (await store.FindByNormalizedNameAsync(normalized, ct) is not null)
        {
            return new PlatformAdminResult.UserNameTaken();
        }

        var user = new PlatformUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = normalized,
            DisplayName = display,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = "SupportAgent",
            IsActive = true,
            MustChangePassword = true,
            CreatedAt = now,
        };
        user.PasswordHash = PlatformPasswordHashing.CreateHasher(iterationCount).HashPassword(user, password);
        try
        {
            await store.AddAsync(user, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            return new PlatformAdminResult.UserNameTaken(); // backstop: UX_PlatformUsers_NormalizedUserName
        }

        return new PlatformAdminResult.Created(user.Id);
    }
}
