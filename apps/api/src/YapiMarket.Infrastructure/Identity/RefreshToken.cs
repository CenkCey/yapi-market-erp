namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// A mobile refresh token (ADR-038 D4/D5). Only the SHA-256 hash of the opaque token is persisted
/// (<see cref="TokenHash"/>, 32 bytes); the plaintext never reaches the database. A row is consumed at most once
/// (see <see cref="RefreshTokenPersistence.TryConsumeAsync"/>); presenting a consumed token revokes the session.
/// </summary>
public class RefreshToken
{
    public const int TokenHashLength = 32;

    public long Id { get; set; }
    public Guid SessionId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public long? ReplacedById { get; set; }
}
