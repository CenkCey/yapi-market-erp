using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using YapiMarket.Api.Auth;

namespace YapiMarket.Api.Http;

/// <summary>Stable machine-readable error codes (ADR-030, contract ErrorCode).</summary>
public static class ErrorCodes
{
    public const string VariantNotFound = "VARIANT_NOT_FOUND";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthenticated = "UNAUTHENTICATED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string AccountDisabled = "ACCOUNT_DISABLED";
    public const string RefreshTokenInvalid = "REFRESH_TOKEN_INVALID";
    public const string CsrfTokenInvalid = "CSRF_TOKEN_INVALID";
    public const string UnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";
    public const string RateLimited = "RATE_LIMITED";

    /// <summary>
    /// 503 + Retry-After when a stock write could not get its locks in time (ADR-042 D-2). Part of <see cref="All"/> since the 0.5.0 merge.
    /// </summary>
    public const string ServiceBusy = "SERVICE_BUSY";

    public const string StaleVersion = "STALE_VERSION";
    public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
    public const string PreconditionRequired = "PRECONDITION_REQUIRED";
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string OpeningBalanceExists = "OPENING_BALANCE_EXISTS";
    public const string DuplicateValue = "DUPLICATE_VALUE";
    public const string InUse = "IN_USE";
    public const string FractionNotAllowed = "FRACTION_NOT_ALLOWED";
    public const string VariantInactive = "VARIANT_INACTIVE";
    public const string InsufficientStock = "INSUFFICIENT_STOCK";

    /// <summary>403 (0.5.7, ADR-024/ADR-048 D3): the counter tried to approve or reject their own stock count.</summary>
    public const string FourEyesRequired = "FOUR_EYES_REQUIRED";

    /// <summary>409 (0.5.7, ADR-048 D3): the variant x location already has an open count line.</summary>
    public const string CountPending = "COUNT_PENDING";

    /// <summary>409 (0.5.9, ADR-049 amendment 1): the replenishment request is open but already past CREATED (being prepared), so it cannot be edited or cancelled.</summary>
    public const string RequestLocked = "REQUEST_LOCKED";

    /// <summary>409 (0.5.10, ADR-049 amendment 2): a shipment quantity is above the reserved quantity of the replenishment request.</summary>
    public const string QuantityExceedsReserved = "QUANTITY_EXCEEDS_RESERVED";

    /// <summary>409 (0.5.11, ADR-049 amendment 3): a received quantity is above the shipped quantity of the shipment.</summary>
    public const string QuantityExceedsShipped = "QUANTITY_EXCEEDS_SHIPPED";

    /// <summary>409 (0.5.13, ADR-050 P6): the chosen supplier is not mapped to the variant of the procurement request.</summary>
    public const string SupplierNotMapped = "SUPPLIER_NOT_MAPPED";

    /// <summary>409 (0.5.13, ADR-050): the chosen supplier is mapped but deactivated.</summary>
    public const string SupplierInactive = "SUPPLIER_INACTIVE";

    /// <summary>409 (0.5.15, ADR-050 S4): a goods receipt quantity (accepted + rejected) is above the open quantity of a purchase order line.</summary>
    public const string QuantityExceedsOrdered = "QUANTITY_EXCEEDS_ORDERED";

    /// <summary>409 (0.5.21, ADR-055): the change would leave no active Manager.</summary>
    public const string LastManager = "LAST_MANAGER";

    /// <summary>409 (0.5.21, ADR-055): the caller tried to deactivate themselves or remove their own Manager role.</summary>
    public const string SelfLockout = "SELF_LOCKOUT";

    /// <summary>400 (0.5.21, ADR-055): the new password violates the password policy; <c>reasons</c> names the rules.</summary>
    public const string PasswordRejected = "PASSWORD_REJECTED";

    /// <summary>403 (0.5.21, ADR-055): the account must change its password before anything else.</summary>
    public const string PasswordChangeRequired = "PASSWORD_CHANGE_REQUIRED";

    /// <summary>Every code in the contract's ErrorCode enum (ADR-030 initial set, ERP-005, ERP-009 and 0.5.0 additions; ACCOUNT_LOCKED is reserved and never sent).</summary>
    public static readonly IReadOnlyList<string> All =
    [
        VariantNotFound, VariantInactive, InsufficientStock, RequestLocked, "STALE_VERSION", "DUPLICATE_REQUEST",
        "IDEMPOTENCY_KEY_REUSED", ValidationFailed, Unauthenticated, Forbidden, NotFound, MethodNotAllowed, InternalError,
        InvalidCredentials, "ACCOUNT_LOCKED", AccountDisabled, RefreshTokenInvalid, CsrfTokenInvalid, UnsupportedMediaType, RateLimited,
        PreconditionRequired, InvalidStateTransition, OpeningBalanceExists, ServiceBusy, DuplicateValue, InUse, FractionNotAllowed,
        FourEyesRequired, CountPending, QuantityExceedsReserved, QuantityExceedsShipped, SupplierNotMapped, SupplierInactive, QuantityExceedsOrdered,
        LastManager, SelfLockout, PasswordRejected, PasswordChangeRequired,
    ];
}

/// <summary>RFC 9457 body mirroring the contract ProblemDetails schema.</summary>
public sealed class ProblemBody
{
    public required string Type { get; init; }
    public required string Title { get; init; }
    public required int Status { get; init; }
    public required string Detail { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instance { get; init; }

    public required string TraceId { get; init; }
    public required string Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string[]>? Errors { get; init; }

    /// <summary>Contract 0.5.1: only on 409 OPENING_BALANCE_EXISTS (<c>OpeningBalanceExistsProblem</c>); null everywhere else, so the key is absent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Stock.OpeningBalanceConflictDto>? Conflicts { get; init; }

    /// <summary>Contract 0.5.21: only on 400 PASSWORD_REJECTED (<c>PasswordRejectedProblem</c>); the violated policy rules, never the password.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Reasons { get; init; }
}

public static class Problems
{
    public const string ContentType = "application/problem+json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>urn:yapimarket:problem:kebab-case-code, mapped 1:1 to the code.</summary>
    public static string TypeFor(string code) => "urn:yapimarket:problem:" + code.ToLowerInvariant().Replace('_', '-');

    public static async Task WriteAsync(
        HttpContext context,
        int status,
        string code,
        string title,
        string detail,
        IDictionary<string, string[]>? errors = null,
        IReadOnlyList<Stock.OpeningBalanceConflictDto>? conflicts = null,
        IReadOnlyList<string>? reasons = null)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var body = new ProblemBody
        {
            Type = TypeFor(code),
            Title = title,
            Status = status,
            Detail = detail,
            Instance = context.Request.Path.HasValue ? context.Request.Path.Value : null,
            TraceId = Activity.Current?.Id ?? context.TraceIdentifier,
            Code = code,
            Errors = errors,
            Conflicts = conflicts,
            Reasons = reasons,
        };

        context.Response.StatusCode = status;
        context.Response.ContentType = ContentType;
        await JsonSerializer.SerializeAsync(context.Response.Body, body, Json, context.RequestAborted);
    }

    /// <summary>One row per stock-write error code: status, title and the default detail. <c>RetryAfterSeconds</c> adds an integer Retry-After header.</summary>
    internal sealed record CodedProblem(int Status, string Title, string Detail, int? RetryAfterSeconds = null);

    internal static readonly IReadOnlyDictionary<string, CodedProblem> Coded = new Dictionary<string, CodedProblem>(StringComparer.Ordinal)
    {
        [ErrorCodes.PreconditionRequired] = new(StatusCodes.Status428PreconditionRequired, "Precondition required",
            "The If-Match header is required for this operation."),
        [ErrorCodes.StaleVersion] = new(StatusCodes.Status409Conflict, "Stale version",
            "The document changed since it was read. Re-read it and decide again."),
        [ErrorCodes.IdempotencyKeyReused] = new(StatusCodes.Status409Conflict, "Idempotency key reused",
            "The Idempotency-Key was already used for a different request."),
        [ErrorCodes.InvalidStateTransition] = new(StatusCodes.Status409Conflict, "Invalid state transition",
            "The document is not in a state that allows this operation."),
        [ErrorCodes.OpeningBalanceExists] = new(StatusCodes.Status409Conflict, "Opening balance exists",
            "A variant and location of this document already has an opening balance. Nothing was posted."),
        [ErrorCodes.DuplicateValue] = new(StatusCodes.Status409Conflict, "Duplicate value",
            "A uniqueness rule is violated: the value already exists."),
        [ErrorCodes.FractionNotAllowed] = new(StatusCodes.Status409Conflict, "Fraction not allowed",
            "A line quantity has fractions but the unit of its variant does not allow them. Nothing was posted."),
        [ErrorCodes.VariantInactive] = new(StatusCodes.Status409Conflict, "Variant inactive",
            "A variant of the request is inactive and cannot be sold. Nothing was written."),
        [ErrorCodes.InsufficientStock] = new(StatusCodes.Status409Conflict, "Insufficient stock",
            "The shelf stock of a variant is lower than the requested quantity. Nothing was written."),
        [ErrorCodes.FourEyesRequired] = new(StatusCodes.Status403Forbidden, "Four eyes required",
            "A stock count must be decided by someone other than the counter."),
        [ErrorCodes.CountPending] = new(StatusCodes.Status409Conflict, "Count pending",
            "A variant and location of this count already has an open stock count. Nothing was written."),
        [ErrorCodes.RequestLocked] = new(StatusCodes.Status409Conflict, "Request locked",
            "The replenishment request is already being prepared and can no longer be changed."),
        [ErrorCodes.QuantityExceedsReserved] = new(StatusCodes.Status409Conflict, "Quantity exceeds reserved",
            "The shipment quantity is above the quantity reserved for the replenishment request. Nothing was written."),
        [ErrorCodes.QuantityExceedsShipped] = new(StatusCodes.Status409Conflict, "Quantity exceeds shipped",
            "The received quantity is above the quantity shipped. Nothing was written."),
        [ErrorCodes.QuantityExceedsOrdered] = new(StatusCodes.Status409Conflict, "Quantity exceeds ordered",
            "The accepted plus rejected quantity of a line is above the quantity still open on the purchase order line. Nothing was written."),
        [ErrorCodes.SupplierNotMapped] = new(StatusCodes.Status409Conflict, "Supplier not mapped",
            "The supplier is not mapped to the variant of this procurement request. Nothing was changed."),
        [ErrorCodes.SupplierInactive] = new(StatusCodes.Status409Conflict, "Supplier inactive",
            "The supplier is inactive. Nothing was changed."),
        [ErrorCodes.LastManager] = new(StatusCodes.Status409Conflict, "Last manager",
            "The change would leave no active Manager. Nothing was changed."),
        [ErrorCodes.SelfLockout] = new(StatusCodes.Status409Conflict, "Self lockout",
            "You cannot deactivate yourself or remove your own Manager role. Nothing was changed."),
        [ErrorCodes.PasswordChangeRequired] = new(StatusCodes.Status403Forbidden, "Password change required",
            "The password must be changed before this operation is allowed. Use changeOwnPassword."),
        [ErrorCodes.InUse] = new(StatusCodes.Status409Conflict, "In use",
            "The change would orphan or invalidate existing data."),
        [ErrorCodes.ServiceBusy] = new(StatusCodes.Status503ServiceUnavailable, "Service busy",
            "The server is busy with a conflicting operation. Nothing was changed; retry after the number of seconds given in the Retry-After header.",
            RetryAfterSeconds: 1),
    };

    /// <summary>Writes the table row of <paramref name="code"/> (428, 409 and 503 of the stock writes); <paramref name="detail"/> overrides the default text.</summary>
    public static Task ForCode(HttpContext context, string code, string? detail = null, IReadOnlyList<Stock.OpeningBalanceConflictDto>? conflicts = null)
    {
        var row = Coded[code];
        if (row.RetryAfterSeconds is { } seconds)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return WriteAsync(context, row.Status, code, row.Title, detail ?? row.Detail, conflicts: conflicts);
    }

    /// <summary>400 <c>PASSWORD_REJECTED</c> with the violated policy rules (<paramref name="reasons"/>); never repeats the password.</summary>
    public static Task PasswordRejected(HttpContext context, IReadOnlyList<string> reasons) =>
        WriteAsync(context, StatusCodes.Status400BadRequest, ErrorCodes.PasswordRejected, "Password rejected",
            "The password does not meet the password policy.", reasons: reasons);

    public static Task Unauthenticated(HttpContext context, bool invalidToken)
    {
        context.Response.Headers.WWWAuthenticate = invalidToken
            ? AuthConstants.BearerInvalidTokenChallenge
            : AuthConstants.BearerChallenge;
        return WriteAsync(context, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated,
            "Authentication required", "A valid session or access token is required.");
    }

    /// <summary>Generic on purpose (G10): the response does not reveal which permission or which role mapping applies.</summary>
    public static Task Forbidden(HttpContext context) =>
        WriteAsync(context, StatusCodes.Status403Forbidden, ErrorCodes.Forbidden,
            "Forbidden", "You do not have permission to perform this operation.");

    public static Task ValidationFailed(HttpContext context, IDictionary<string, string[]> errors) =>
        WriteAsync(context, StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
            "One or more validation errors occurred", "The request parameters are invalid.", errors);

    /// <summary>400 for an auth request body. <paramref name="errors"/> is null when no member can be named (malformed JSON, non-object, too large).</summary>
    public static Task BodyInvalid(HttpContext context, IDictionary<string, string[]>? errors) =>
        WriteAsync(context, StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
            "One or more validation errors occurred", "The request body is invalid.", errors is { Count: > 0 } ? errors : null);

    /// <summary>401 for a refused sign-in or refresh; always with <c>WWW-Authenticate: Bearer</c>.</summary>
    public static Task CredentialsRejected(HttpContext context, string code, string title, string detail)
    {
        context.Response.Headers.WWWAuthenticate = AuthConstants.BearerChallenge;
        return WriteAsync(context, StatusCodes.Status401Unauthorized, code, title, detail);
    }

    public static Task CsrfInvalid(HttpContext context) =>
        WriteAsync(context, StatusCodes.Status403Forbidden, ErrorCodes.CsrfTokenInvalid,
            "Antiforgery token invalid", "The antiforgery token is missing or invalid.");

    public static Task UnsupportedMediaType(HttpContext context) =>
        WriteAsync(context, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.UnsupportedMediaType,
            "Unsupported media type", "The request body must be application/json.");

    public static Task RateLimited(HttpContext context, int retryAfterSeconds)
    {
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return WriteAsync(context, StatusCodes.Status429TooManyRequests, ErrorCodes.RateLimited,
            "Too many requests", "Too many requests. Retry after the number of seconds given in the Retry-After header.");
    }
}
