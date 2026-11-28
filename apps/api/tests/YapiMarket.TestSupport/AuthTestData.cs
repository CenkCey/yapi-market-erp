using Microsoft.EntityFrameworkCore;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.TestSupport;

/// <summary>
/// Seed helpers for identity/session tests. They create rows directly through EF and never involve passwords or
/// real credentials (PasswordHash stays null; such users cannot log in).
/// </summary>
public static class AuthTestData
{
    public static readonly DateTimeOffset Now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    public static async Task<AppUser> AddUserAsync(
        YapiMarketDbContext db, string userName = "test.user", bool isActive = true, CancellationToken ct = default,
        string? passwordHash = null)
    {
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            DisplayName = "Test Kullanıcı",
            IsActive = isActive,
            CreatedAt = Now,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            LockoutEnabled = true,
            PasswordHash = passwordHash,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public static async Task<AuthSession> AddSessionAsync(
        YapiMarketDbContext db, Guid userId, AuthChannel channel = AuthChannel.Mobile, CancellationToken ct = default)
    {
        var stamp = db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).First()!;
        var session = new AuthSession
        {
            UserSecurityStamp = stamp, // F11: a session is valid only while it carries the user's current stamp
            Id = Guid.NewGuid(),
            UserId = userId,
            Channel = channel,
            CreatedAt = Now,
            LastSeenAt = Now,
            IdleExpiresAt = Now.AddDays(7),
            AbsoluteExpiresAt = Now.AddDays(30),
        };
        db.AuthSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session;
    }

    /// <summary>Stores a refresh token for the session (hash only) and returns the plaintext the client would hold.</summary>
    public static async Task<(RefreshToken Row, string Plaintext)> AddRefreshTokenAsync(
        YapiMarketDbContext db, Guid sessionId, DateTimeOffset? expiresAt = null, CancellationToken ct = default)
    {
        var plaintext = RefreshTokenHasher.NewToken();
        var row = new RefreshToken
        {
            SessionId = sessionId,
            TokenHash = RefreshTokenHasher.Hash(plaintext),
            IssuedAt = Now,
            ExpiresAt = expiresAt ?? Now.AddDays(7),
        };
        db.RefreshTokens.Add(row);
        await db.SaveChangesAsync(ct);
        return (row, plaintext);
    }

    /// <summary>Assigns one of the seeded roles (see <see cref="AppRoles"/>) to the user.</summary>
    public static async Task AddUserRoleAsync(YapiMarketDbContext db, Guid userId, Guid roleId, CancellationToken ct = default)
    {
        db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
        await db.SaveChangesAsync(ct);
    }
}
