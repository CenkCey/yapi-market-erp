using System.Security.Cryptography;
using System.Text;
using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

// In-memory fakes of the Application auth ports. They model the CONTRACT written in the port XML docs so that the use cases can be
// unit tested; they are not evidence that an Infrastructure implementation behaves that way (that is what the LocalDB/HTTP
// integration tests of P3b are for).

internal sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class FakeSecurityEventLog : ISecurityEventLog
{
    public List<SecurityEvent> Events { get; } = [];

    public void Write(SecurityEvent securityEvent) => Events.Add(securityEvent);

    public IEnumerable<SecurityEvent> Of(SecurityEventType type) => Events.Where(e => e.Type == type);
}

internal sealed class FakeAccessTokenIssuer(AuthSessionOptions options) : IAccessTokenIssuer
{
    public List<(Guid UserId, Guid SessionId, DateTimeOffset IssuedAt)> Calls { get; } = [];

    public IssuedAccessToken Issue(Guid userId, Guid sessionId, DateTimeOffset issuedAt)
    {
        Calls.Add((userId, sessionId, issuedAt));
        return new IssuedAccessToken($"jwt-{Calls.Count}-{sessionId:N}", issuedAt + options.AccessTokenLifetime);
    }
}

internal sealed class FakeUserDirectory
{
    public Dictionary<Guid, (AuthUserSnapshot User, string Password)> Users { get; } = [];

    public AuthUserSnapshot Add(string userName, string password, bool isActive = true, params string[] roles)
    {
        var user = new AuthUserSnapshot(Guid.NewGuid(), userName, "Display " + userName, isActive, roles);
        Users[user.UserId] = (user, password);
        return user;
    }

    public AuthUserSnapshot Update(Guid userId, bool? isActive = null, string[]? roles = null)
    {
        var (user, password) = Users[userId];
        user = user with { IsActive = isActive ?? user.IsActive, Roles = roles ?? user.Roles };
        Users[userId] = (user, password);
        return user;
    }
}

/// <summary>Models the D6-amended order: locked, unknown, wrong password, disabled (only with the correct password), success.</summary>
internal sealed class FakeUserAuthenticator(FakeUserDirectory directory) : IUserAuthenticator
{
    private readonly HashSet<Guid> _locked = [];

    public List<string> ReceivedUserNames { get; } = [];

    /// <summary>When set, replaces the verification result (to simulate a faulty port).</summary>
    public Func<CredentialVerification>? ForcedVerification { get; set; }

    /// <summary>When set, replaces the snapshot returned by <see cref="GetUserAsync"/> (to simulate a race).</summary>
    public Func<Guid, AuthUserSnapshot?>? GetUserOverride { get; set; }

    public void Lock(Guid userId) => _locked.Add(userId);

    public Task<CredentialVerification> VerifyCredentialsAsync(string userName, string password, CancellationToken cancellationToken = default)
    {
        ReceivedUserNames.Add(userName);
        if (ForcedVerification is { } forced)
        {
            return Task.FromResult(forced());
        }

        var entry = directory.Users.Values.FirstOrDefault(u => u.User.UserName == userName);
        CredentialVerification result;
        if (entry.User is null)
        {
            result = new CredentialVerification.InvalidCredentials();
        }
        else if (_locked.Contains(entry.User.UserId))
        {
            result = new CredentialVerification.InvalidCredentials(); // password not verified
        }
        else if (entry.Password != password)
        {
            result = new CredentialVerification.InvalidCredentials();
        }
        else if (!entry.User.IsActive)
        {
            result = new CredentialVerification.Disabled();
        }
        else
        {
            result = new CredentialVerification.Success(entry.User);
        }

        return Task.FromResult(result);
    }

    public Task<AuthUserSnapshot?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (GetUserOverride is { } over)
        {
            return Task.FromResult(over(userId));
        }

        return Task.FromResult(directory.Users.TryGetValue(userId, out var entry) ? entry.User : null);
    }
}

internal sealed class FakeAuthSessionStore(FakeUserDirectory directory) : IAuthSessionStore
{
    public sealed class SessionRow
    {
        public Guid Id { get; init; }
        public Guid UserId { get; init; }
        public AuthChannel Channel { get; init; }
        public string? DeviceLabel { get; init; }
        public string? CreatedIp { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset IdleExpiresAt { get; set; }
        public DateTimeOffset AbsoluteExpiresAt { get; init; }
        public DateTimeOffset? RevokedAt { get; set; }
        public SessionRevocationReason? RevokedReason { get; set; }
        public Guid? RevokedBy { get; set; }
    }

    public sealed class TokenRow
    {
        public long Id { get; init; }
        public Guid SessionId { get; init; }
        public string Hash { get; init; } = "";
        public DateTimeOffset ExpiresAt { get; init; }
        public DateTimeOffset? ConsumedAt { get; set; }
        public long? ReplacedById { get; set; }
    }

    private long _nextTokenId = 1;

    public Dictionary<Guid, SessionRow> Sessions { get; } = [];

    public List<TokenRow> Tokens { get; } = [];

    public List<(Guid SessionId, DateTimeOffset Now, DateTimeOffset? NewIdle)> Touches { get; } = [];

    public List<RotateRefreshTokenRequest> RotateRequests { get; } = [];

    /// <summary>When set, ValidateSessionAsync returns this instead of the modelled result (faulty store).</summary>
    public Func<Guid, ValidatedSession?>? ValidateOverride { get; set; }

    public bool IsRevoked(Guid sessionId) => Sessions[sessionId].RevokedAt is not null;

    public Task<Guid> CreateSessionAsync(NewAuthSession session, CancellationToken cancellationToken = default)
    {
        var row = new SessionRow
        {
            Id = Guid.NewGuid(),
            UserId = session.UserId,
            Channel = session.Channel,
            DeviceLabel = session.DeviceLabel,
            CreatedIp = session.CreatedIp,
            CreatedAt = session.CreatedAt,
            LastSeenAt = session.CreatedAt,
            IdleExpiresAt = session.IdleExpiresAt,
            AbsoluteExpiresAt = session.AbsoluteExpiresAt,
        };
        Sessions[row.Id] = row;
        return Task.FromResult(row.Id);
    }

    public Task<ValidatedSession?> ValidateSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (ValidateOverride is { } over)
        {
            return Task.FromResult(over(sessionId));
        }

        if (!Sessions.TryGetValue(sessionId, out var s)
            || s.RevokedAt is not null
            || !SessionLifetimeRules.IsWithinLifetime(now, s.IdleExpiresAt, s.AbsoluteExpiresAt)
            || !directory.Users.TryGetValue(s.UserId, out var entry)
            || !entry.User.IsActive)
        {
            return Task.FromResult<ValidatedSession?>(null);
        }

        return Task.FromResult<ValidatedSession?>(new ValidatedSession(s.Id, s.Channel, s.LastSeenAt, s.IdleExpiresAt, s.AbsoluteExpiresAt, entry.User));
    }

    public Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, DateTimeOffset? newIdleExpiresAt, CancellationToken cancellationToken = default)
    {
        Touches.Add((sessionId, now, newIdleExpiresAt));
        if (Sessions.TryGetValue(sessionId, out var s) && s.RevokedAt is null)
        {
            s.LastSeenAt = now;
            if (newIdleExpiresAt is { } idle && idle > s.IdleExpiresAt)
            {
                s.IdleExpiresAt = idle;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IssuedRefreshToken> IssueRefreshTokenAsync(Guid sessionId, DateTimeOffset issuedAt, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        Task.FromResult(AddToken(sessionId, expiresAt, out _));

    public Task<RefreshRotationResult> RotateRefreshTokenAsync(RotateRefreshTokenRequest request, CancellationToken cancellationToken = default)
    {
        RotateRequests.Add(request);
        var hash = Hash(request.RefreshToken);
        var row = Tokens.FirstOrDefault(t => t.Hash == hash);
        if (row is null)
        {
            return Task.FromResult<RefreshRotationResult>(new RefreshRotationResult.Invalid());
        }

        var session = Sessions[row.SessionId];
        if (row.ConsumedAt is not null)
        {
            if (session.RevokedAt is null)
            {
                Revoke(session, SessionRevocationReason.TokenReuse, null, request.Now);
                return Task.FromResult<RefreshRotationResult>(new RefreshRotationResult.Reused(session.Id, session.UserId));
            }

            return Task.FromResult<RefreshRotationResult>(new RefreshRotationResult.Invalid());
        }

        if (row.ExpiresAt <= request.Now
            || session.RevokedAt is not null
            || session.AbsoluteExpiresAt <= request.Now
            || !directory.Users.TryGetValue(session.UserId, out var entry)
            || !entry.User.IsActive)
        {
            return Task.FromResult<RefreshRotationResult>(new RefreshRotationResult.Invalid());
        }

        row.ConsumedAt = request.Now;
        var expiry = SessionLifetimeRules.IdleExpiry(request.Now, request.RefreshIdleLifetime, session.AbsoluteExpiresAt);
        var issued = AddToken(session.Id, expiry, out var replacement);
        row.ReplacedById = replacement.Id;
        session.LastSeenAt = request.Now;
        session.IdleExpiresAt = expiry;
        return Task.FromResult<RefreshRotationResult>(new RefreshRotationResult.Rotated(session.Id, session.UserId, issued));
    }

    public Task<RevokedSessionInfo?> RevokeSessionByRefreshTokenAsync(string refreshToken, SessionRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var hash = Hash(refreshToken);
        var row = Tokens.FirstOrDefault(t => t.Hash == hash);
        if (row is null)
        {
            return Task.FromResult<RevokedSessionInfo?>(null);
        }

        var session = Sessions[row.SessionId];
        if (session.RevokedAt is not null)
        {
            return Task.FromResult<RevokedSessionInfo?>(null);
        }

        Revoke(session, reason, null, now);
        return Task.FromResult<RevokedSessionInfo?>(new RevokedSessionInfo(session.Id, session.UserId));
    }

    public Task<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!Sessions.TryGetValue(sessionId, out var session) || session.RevokedAt is not null)
        {
            return Task.FromResult(false);
        }

        Revoke(session, reason, revokedByUserId, now);
        return Task.FromResult(true);
    }

    public Task<int> RevokeAllSessionsOfUserAsync(Guid userId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var session in Sessions.Values.Where(s => s.UserId == userId && s.RevokedAt is null))
        {
            Revoke(session, reason, revokedByUserId, now);
            count++;
        }

        return Task.FromResult(count);
    }

    private void Revoke(SessionRow session, SessionRevocationReason reason, Guid? by, DateTimeOffset now)
    {
        session.RevokedAt = now;
        session.RevokedReason = reason;
        session.RevokedBy = by;
        foreach (var token in Tokens.Where(t => t.SessionId == session.Id && t.ConsumedAt is null))
        {
            token.ConsumedAt = now;
        }
    }

    private IssuedRefreshToken AddToken(Guid sessionId, DateTimeOffset expiresAt, out TokenRow row)
    {
        var plaintext = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        row = new TokenRow { Id = _nextTokenId++, SessionId = sessionId, Hash = Hash(plaintext), ExpiresAt = expiresAt };
        Tokens.Add(row);
        return new IssuedRefreshToken(plaintext, expiresAt);
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>Wires the fakes, the options and all use cases. Start time is a fixed UTC instant.</summary>
internal sealed class AuthWorld
{
    public AuthWorld()
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 31, 8, 0, 0, TimeSpan.Zero));
        Options = new AuthSessionOptions();
        Directory = new FakeUserDirectory();
        Authenticator = new FakeUserAuthenticator(Directory);
        Store = new FakeAuthSessionStore(Directory);
        Events = new FakeSecurityEventLog();
        AccessTokens = new FakeAccessTokenIssuer(Options);
    }

    public FakeTimeProvider Time { get; }

    public AuthSessionOptions Options { get; }

    public FakeUserDirectory Directory { get; }

    public FakeUserAuthenticator Authenticator { get; }

    public FakeAuthSessionStore Store { get; }

    public FakeSecurityEventLog Events { get; }

    public FakeAccessTokenIssuer AccessTokens { get; }

    public DateTimeOffset Now => Time.GetUtcNow();

    public LoginWithCookie LoginWithCookie => new(Authenticator, Store, Events, Options, Time);

    public IssueTokens IssueTokens => new(Authenticator, Store, AccessTokens, Events, Options, Time);

    public RefreshTokens RefreshTokens => new(Store, Authenticator, AccessTokens, Events, Options, Time);

    public RevokeToken RevokeToken => new(Store, Events, Time);

    public Logout Logout => new(Store, Events, Time);

    public SessionValidator SessionValidator => new(Store, Options, Time);

    public GetCurrentUser GetCurrentUser => new(SessionValidator);

    public AuthUserSnapshot AddUser(string userName = "ayse.kaya", string password = "correct horse battery staple", bool isActive = true, params string[] roles) =>
        Directory.Add(userName, password, isActive, roles.Length == 0 ? [AuthRoles.Warehouse] : roles);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;
}
