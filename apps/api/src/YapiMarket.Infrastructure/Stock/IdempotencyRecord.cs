namespace YapiMarket.Infrastructure.Stock;

/// <summary>Persistence row of <see cref="IdempotencyStore"/> (ADR-040 D6). Not a domain entity.</summary>
public sealed class IdempotencyRecord
{
    public const int OperationMaxLength = 64;
    public const int KeyMaxLength = 128;
    public const int RequestHashLength = 64;
    public const int ContentTypeMaxLength = 128;
    public const int ETagMaxLength = 130;

    public long Id { get; set; }
    public Guid UserId { get; set; }
    public string Operation { get; set; } = null!;
    public string Key { get; set; } = null!;
    public string RequestHash { get; set; } = null!;
    public int ResponseStatusCode { get; set; }
    public string? ResponseContentType { get; set; }
    public string ResponseBody { get; set; } = null!;
    public string? ResponseETag { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
