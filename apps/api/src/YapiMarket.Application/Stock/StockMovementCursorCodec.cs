using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// Integrity protection for opaque cursors, injected so Application stays free of ASP.NET. The API step implements it with the
/// ASP.NET Core Data Protection key ring (authenticated encryption/signing, key rotation makes old cursors invalid: contract says 400 and
/// the list restarts). Unprotect must fail (return false), never throw, for any tampered, truncated or foreign input.
/// </summary>
public interface ICursorProtector
{
    byte[] Protect(byte[] payload);

    bool TryUnprotect(byte[] protectedPayload, out byte[] payload);
}

/// <summary>
/// Opaque keyset cursor of <c>getStockMovements</c> (ADR-031, contract 0.5.0). Payload: version byte (1), the last movement id of the page
/// (int64, big-endian), and a SHA-256 fingerprint of the filter values (so a cursor only works with the filters it was issued for).
/// The payload is protected by <see cref="ICursorProtector"/> and written as unpadded base64url, at most 512 characters.
/// Anything that fails to decode (empty, too long, bad characters, non-canonical base64url, tampered, other filter, bad payload) is simply
/// "not valid": the caller answers 400 VALIDATION_FAILED with error key <c>cursor</c>.
/// </summary>
public sealed class StockMovementCursorCodec
{
    public const int MaxCursorLength = 512;

    /// <summary>The <c>errors</c> key of an invalid cursor.</summary>
    public const string ErrorKey = "cursor";

    private const byte PayloadVersion = 1;
    private const int FingerprintLength = 32;
    private const int PayloadLength = 1 + sizeof(long) + FingerprintLength;

    private readonly ICursorProtector _protector;

    public StockMovementCursorCodec(ICursorProtector protector)
    {
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <summary>Cursor for the page that follows a page whose last (oldest) movement has <paramref name="lastMovementId"/>.</summary>
    public string Encode(long lastMovementId, StockMovementFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Encode(lastMovementId, MovementCanonical(filter));
    }

    /// <summary>Same codec for another keyset list (ADR-055 audit log): the cursor is bound to <paramref name="canonicalFilter"/>, which must start with a list-specific prefix.</summary>
    public string Encode(long lastMovementId, string canonicalFilter)
    {
        ArgumentNullException.ThrowIfNull(canonicalFilter);
        if (lastMovementId is < 1 or > StockLimits.MaxDocumentId)
        {
            throw new ArgumentOutOfRangeException(nameof(lastMovementId), lastMovementId, "Movement id out of range.");
        }

        var payload = new byte[PayloadLength];
        payload[0] = PayloadVersion;
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(1, sizeof(long)), lastMovementId);
        Fingerprint(canonicalFilter).CopyTo(payload.AsSpan(1 + sizeof(long)));

        var text = Base64Url.EncodeToString(_protector.Protect(payload));
        return text.Length <= MaxCursorLength
            ? text
            : throw new InvalidOperationException("The protected cursor exceeds 512 characters; use a more compact protector.");
    }

    /// <summary>Returns true and the id to continue after (use as <c>BeforeMovementId</c>) when the cursor is intact and was issued for this exact filter.</summary>
    public bool TryDecode(string? cursor, StockMovementFilter filter, out long lastMovementId)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return TryDecode(cursor, MovementCanonical(filter), out lastMovementId);
    }

    public bool TryDecode(string? cursor, string canonicalFilter, out long lastMovementId)
    {
        ArgumentNullException.ThrowIfNull(canonicalFilter);
        lastMovementId = 0;

        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaxCursorLength)
        {
            return false;
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Base64Url.DecodeFromChars(cursor);
        }
        catch (FormatException)
        {
            return false;
        }

        // Reject non-canonical encodings (for example altered trailing bits that decode to the same bytes).
        if (!string.Equals(Base64Url.EncodeToString(protectedBytes), cursor, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_protector.TryUnprotect(protectedBytes, out var payload) || payload is null || payload.Length != PayloadLength || payload[0] != PayloadVersion)
        {
            return false;
        }

        var id = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(1, sizeof(long)));
        if (id is < 1 or > StockLimits.MaxDocumentId)
        {
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(payload.AsSpan(1 + sizeof(long)), Fingerprint(canonicalFilter)))
        {
            return false;
        }

        lastMovementId = id;
        return true;
    }

    private static string MovementCanonical(StockMovementFilter filter) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"v1|variantId={(filter.VariantId is { } v ? v.ToString(CultureInfo.InvariantCulture) : "*")}" +
            $"|location={(filter.Location is { } l ? StockLocations.ToWire(l) : "*")}" +
            $"|movementType={(filter.MovementType is { } t ? MovementTypes.ToWire(t) : "*")}");

    private static byte[] Fingerprint(string canonical) => SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
}
