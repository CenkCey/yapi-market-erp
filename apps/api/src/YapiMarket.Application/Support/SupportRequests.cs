namespace YapiMarket.Application.Support;

/// <summary>The authenticated company user of a support call. <see cref="CanViewAll"/> is <c>Support.ViewAll</c> (Manager).</summary>
public sealed record SupportCaller(Guid UserId, string DisplayName, IReadOnlyList<string> Roles, bool CanViewAll);

/// <summary>A validated new request (Domain.Support.SupportRules). <see cref="Body"/> is the first message.</summary>
public sealed record NewSupportRequest(
    string Category, string Priority, string Title, string Body, string ClientChannel, string? AppVersion, string? Route, string? LastTraceId);

/// <summary>Company-side view of a request. Never carries the requester id, platform user ids or internal notes (there are none in the schema).</summary>
public sealed record SupportRequestSummary(
    Guid Id, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, bool IsOwn,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, EntityTag ETag);

public sealed record SupportMessageItem(long Id, string AuthorRealm, string AuthorDisplayName, bool IsOwn, string Body, DateTimeOffset CreatedAt);

public sealed record SupportEventItem(
    long Id, string EventType, string? FromStatus, string? ToStatus, string ActorRealm, string ActorDisplayName, string? TraceId, DateTimeOffset OccurredAt);

public sealed record SupportRequestDetail(
    SupportRequestSummary Summary, string ClientChannel, string? AppVersion, string? Route, string? LastTraceId,
    IReadOnlyList<SupportMessageItem> Messages, IReadOnlyList<SupportEventItem> Events);

/// <summary>An event of any request with the request number and title (the Manager's support actions list).</summary>
public sealed record SupportActionItem(SupportEventItem Event, Guid SupportRequestId, int Number, string Title);

public sealed record SupportListQuery(int Page, int PageSize, string? Status, bool All);

public sealed record SupportPage(IReadOnlyList<SupportRequestSummary> Items, int TotalCount, int Page, int PageSize);

public sealed record SupportActionPage(IReadOnlyList<SupportActionItem> Items, bool HasMore);

public enum SupportFailure
{
    /// <summary>The request does not exist or the caller may not see it (never distinguished).</summary>
    NotFound,

    /// <summary>The caller may see the request (Support.ViewAll) but only the requester may reply.</summary>
    Forbidden,

    PreconditionRequired,
    Stale,
    InvalidState,
    RateLimited,
    Busy,
}

/// <summary>Outcome of a support write: the resulting request, or a failure (with <see cref="RetryAfterSeconds"/> for <see cref="SupportFailure.RateLimited"/>).</summary>
public sealed record SupportWriteResult(SupportRequestDetail? Detail, SupportFailure? Failure, int RetryAfterSeconds = 0)
{
    public bool Succeeded => Failure is null;

    public static SupportWriteResult Ok(SupportRequestDetail detail) => new(detail, null);

    public static SupportWriteResult Fail(SupportFailure failure, int retryAfterSeconds = 0) => new(null, failure, retryAfterSeconds);
}

/// <summary>
/// Port: company-side support requests (ADR-057 P2). Every write is ONE transaction that also appends the event row; the state machine and the
/// per-user rate limits (10 requests, 60 messages per rolling hour) run inside it. A request of another user is <see cref="SupportFailure.NotFound"/>
/// unless the caller holds <c>Support.ViewAll</c>. Check order inside a write: 404, 403, 428, 409 STALE_VERSION, 409 INVALID_STATE_TRANSITION, 429.
/// </summary>
public interface ISupportRequests
{
    Task<SupportPage> ListAsync(SupportCaller caller, SupportListQuery query, CancellationToken cancellationToken = default);

    Task<SupportRequestDetail?> GetAsync(SupportCaller caller, Guid supportRequestId, CancellationToken cancellationToken = default);

    Task<SupportWriteResult> CreateAsync(SupportCaller caller, NewSupportRequest request, CancellationToken cancellationToken = default);

    /// <summary>Appends a customer message (requester only). May move the request back to IN_PROGRESS or OPEN; always changes the ETag.</summary>
    Task<SupportWriteResult> AddMessageAsync(SupportCaller caller, Guid supportRequestId, string body, string? lastTraceId, CancellationToken cancellationToken = default);

    /// <summary>Closes (terminal) from any non-closed state; requester or <c>Support.ViewAll</c>.</summary>
    Task<SupportWriteResult> CloseAsync(SupportCaller caller, Guid supportRequestId, EntityTag? ifMatch, CancellationToken cancellationToken = default);

    /// <summary>Events of all requests, newest first (Id descending); <paramref name="beforeId"/> returns strictly smaller ids.</summary>
    Task<SupportActionPage> ListActionsAsync(int pageSize, long? beforeId, CancellationToken cancellationToken = default);
}
