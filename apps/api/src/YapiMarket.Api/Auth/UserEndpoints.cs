using System.Globalization;
using YapiMarket.Api.Http;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Auth;

/// <summary>Contract 0.5.21 wire shape of a user (list item, read and the answer of the user writes); <c>etag</c> repeats the ETag header. Never a hash or stamp.</summary>
internal sealed record UserDetailDto(
    Guid UserId, string UserName, string DisplayName, IReadOnlyList<string> Roles, bool IsActive, bool MustChangePassword,
    DateTime CreatedAt, DateTime? DeactivatedAt, string Etag)
{
    public static UserDetailDto From(UserDetail u) => new(
        u.UserId, u.UserName, u.DisplayName, u.Roles, u.IsActive, u.MustChangePassword, u.CreatedAt.UtcDateTime, u.DeactivatedAt?.UtcDateTime, u.ETag.ToHeaderValue());
}

/// <summary>
/// The nine user operations of contract 0.5.21 (ADR-055 S2), all under <c>Users.Manage</c> (Manager only). Pipeline: 401, 403 CSRF (cookie),
/// 403 <c>PASSWORD_CHANGE_REQUIRED</c> (gate), 403 permission, 415 (operations with a body), 400 (path, If-Match format, body), then in the
/// transaction 404, 428, 409 <c>STALE_VERSION</c>, 409 <c>INVALID_STATE_TRANSITION</c>, 409 <c>SELF_LOCKOUT</c>, 409 <c>LAST_MANAGER</c>.
/// No Idempotency-Key (no stock effect, ADR-040 D6). Handlers contain no business rules.
/// </summary>
public static class UserEndpoints
{
    public const string ListUsers = "listUsers";
    public const string GetUser = "getUser";
    public const string CreateUser = "createUser";
    public const string UpdateUser = "updateUser";
    public const string ReplaceUserRoles = "replaceUserRoles";
    public const string DeactivateUser = "deactivateUser";
    public const string ReactivateUser = "reactivateUser";
    public const string ResetUserPassword = "resetUserPassword";
    public const string RevokeUserSessions = "revokeUserSessions";

    internal const string PathName = "userId";

    internal static readonly Dictionary<string, UserSort> Sorts = BuildSorts();

    private static Dictionary<string, UserSort> BuildSorts()
    {
        var result = new Dictionary<string, UserSort>(StringComparer.Ordinal);
        foreach (var (name, field) in new[] { ("userName", UserSortField.UserName), ("displayName", UserSortField.DisplayName), ("createdAt", UserSortField.CreatedAt) })
        {
            result[name] = new UserSort(field, false);
            result["-" + name] = new UserSort(field, true);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/users").RequireAuthorization(Permissions.UsersManage);
        g.MapGet("", ListAsync).WithName(ListUsers);
        g.MapPost("", CreateAsync).WithName(CreateUser);
        g.MapGet("/{userId}", GetAsync).WithName(GetUser);
        g.MapPut("/{userId}", UpdateAsync).WithName(UpdateUser);
        g.MapPut("/{userId}/roles", ReplaceRolesAsync).WithName(ReplaceUserRoles);
        g.MapPost("/{userId}/deactivate", DeactivateAsync).WithName(DeactivateUser);
        g.MapPost("/{userId}/reactivate", ReactivateAsync).WithName(ReactivateUser);
        g.MapPost("/{userId}/reset-password", ResetPasswordAsync).WithName(ResetUserPassword);
        g.MapPost("/{userId}/revoke-sessions", RevokeSessionsAsync).WithName(RevokeUserSessions);
        return app;
    }

    // ---------- reads ----------

    private static async Task<IResult> ListAsync(HttpContext http, IUserAdministration users, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, UserSort.Default);
        var isActive = r.OptionalBool("isActive");

        string? role = null;
        if (r.OptionalText("role") is { } rawRole)
        {
            if (AuthRoles.All.Contains(rawRole, StringComparer.Ordinal)) role = rawRole;
            else r.Error("role", "role must be Manager, Purchasing, Warehouse, Shelf or Sales (exact, case-sensitive).");
        }

        var q = r.OptionalText("q");
        if (q is not null && (q.Length is 0 or > 100))
        {
            r.Error("q", "q must be 1 to 100 characters.");
        }

        if (!r.IsValid) return Problem(c => Problems.ValidationFailed(c, r.Errors));

        var result = await users.ListAsync(new UserListQuery(page, pageSize, sort, isActive, role, q), ct);
        return Results.Json(new PagedResult<UserDetailDto>(result.Items.Select(UserDetailDto.From).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(userId, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        return await users.GetAsync(id, ct) is { } user ? Json(StatusCodes.Status200OK, user, null) : NotFound(id);
    }

    // ---------- writes ----------

    private static async Task<IResult> CreateAsync(HttpContext http, IUserAdministration users, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await AuthRequestBody.ReadCreateUserAsync(http.Request);
        if (!body.Ok) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        var b = body.Value!;
        var result = await users.CreateAsync(b.UserName, b.DisplayName, b.Roles, b.InitialPassword, Caller(http), ct);
        return Map(result, Guid.Empty, user => Json(StatusCodes.Status201Created, user, "/api/v1/users/" + user.UserId.ToString("D")));
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(userId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await AuthRequestBody.ReadDisplayNameAsync(http.Request);
        if (!body.Ok) foreach (var (key, messages) in body.Errors ?? new Dictionary<string, string[]>()) errors[key] = messages;
        if (errors.Count > 0 || !body.Ok) return Problem(c => Problems.BodyInvalid(c, errors));

        return Map(await users.UpdateDisplayNameAsync(id!.Value, ifMatch, body.Value!.DisplayName, Caller(http), ct), id.Value, user => Json(StatusCodes.Status200OK, user, null));
    }

    private static async Task<IResult> ReplaceRolesAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(userId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await AuthRequestBody.ReadRolesAsync(http.Request);
        if (!body.Ok) foreach (var (key, messages) in body.Errors ?? new Dictionary<string, string[]>()) errors[key] = messages;
        if (errors.Count > 0 || !body.Ok) return Problem(c => Problems.BodyInvalid(c, errors));

        return Map(await users.ReplaceRolesAsync(id!.Value, ifMatch, body.Value!.Roles, Caller(http), ct), id.Value, user => Json(StatusCodes.Status200OK, user, null));
    }

    private static Task<IResult> DeactivateAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct) =>
        StateChangeAsync(http, userId, (id, tag) => users.DeactivateAsync(id, tag, Caller(http), ct));

    private static Task<IResult> ReactivateAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct) =>
        StateChangeAsync(http, userId, (id, tag) => users.ReactivateAsync(id, tag, Caller(http), ct));

    /// <summary>No body: Content-Type is ignored (no 415). Requires If-Match.</summary>
    private static async Task<IResult> StateChangeAsync(HttpContext http, string userId, Func<Guid, EntityTag?, Task<UserWriteResult>> run)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(userId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await run(id!.Value, ifMatch), id.Value, user => Json(StatusCodes.Status200OK, user, null));
    }

    private static async Task<IResult> ResetPasswordAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(userId, errors);
        if (id is { } target && target == Caller(http)) errors["userId"] = ["Use changeOwnPassword to change your own password."];
        var body = await AuthRequestBody.ReadNewPasswordAsync(http.Request);
        if (!body.Ok) foreach (var (key, messages) in body.Errors ?? new Dictionary<string, string[]>()) errors[key] = messages;
        if (errors.Count > 0 || !body.Ok) return Problem(c => Problems.BodyInvalid(c, errors));

        return Map(await users.ResetPasswordAsync(id!.Value, body.Value!.NewPassword, Caller(http), ct), id.Value, user => Json(StatusCodes.Status200OK, user, null));
    }

    private static async Task<IResult> RevokeSessionsAsync(HttpContext http, string userId, IUserAdministration users, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(userId, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await users.RevokeSessionsAsync(id!.Value, Caller(http), ct), id.Value, _ => Results.NoContent());
    }

    // ---------- mapping ----------

    private static Guid Caller(HttpContext http) =>
        SessionPrincipal.Cached(http)?.User.UserId ?? throw new InvalidOperationException("An authorised user operation has no validated session.");

    private static Guid? PathId(string? raw, IDictionary<string, string[]> errors)
    {
        if (Guid.TryParseExact(raw, "D", out var id) && id != Guid.Empty) return id;
        errors[PathName] = ["userId must be a UUID."];
        return null;
    }

    private static IResult Map(UserWriteResult result, Guid id, Func<UserDetail, IResult> success)
    {
        if (result.Failure is not { } failure) return success(result.User!);
        return failure switch
        {
            UserFailure.NotFound => NotFound(id),
            UserFailure.PreconditionRequired => Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired)),
            UserFailure.Stale => Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion, "The user changed since it was read. Re-read it and decide again.")),
            UserFailure.InvalidState => Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition)),
            UserFailure.SelfLockout => Problem(c => Problems.ForCode(c, ErrorCodes.SelfLockout)),
            UserFailure.LastManager => Problem(c => Problems.ForCode(c, ErrorCodes.LastManager)),
            UserFailure.Duplicate => Problem(c => Problems.ForCode(c, ErrorCodes.DuplicateValue, "A user with this userName already exists.")),
            UserFailure.PasswordRejected => Problem(c => Problems.PasswordRejected(c, result.Reasons ?? [])),
            UserFailure.Invalid => Problem(c => Problems.BodyInvalid(c, null)),
            UserFailure.Busy => Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy)),
            _ => throw new InvalidOperationException("Unmapped user failure " + failure),
        };
    }

    private static IResult NotFound(Guid id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No user exists with id {id:D}.")));

    private static IResult Json(int status, UserDetail user, string? location) => new JsonResult(status, UserDetailDto.From(user), user.ETag, location);

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }

    private sealed class JsonResult(int status, object body, EntityTag tag, string? location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = tag.ToHeaderValue();
            if (location is not null) httpContext.Response.Headers.Location = location;
            return Results.Json(body, statusCode: status).ExecuteAsync(httpContext);
        }
    }
}

/// <summary>
/// ADR-055 decision 3: while <c>MustChangePassword</c> is set, every authenticated operation except <c>getCurrentUser</c>,
/// <c>changeOwnPassword</c>, <c>logout</c> and the anonymous token operations answers 403 <c>PASSWORD_CHANGE_REQUIRED</c> (cookie and bearer).
/// Runs after authentication and CSRF, before authorization. The token operations (login, issueToken, refreshToken, revokeToken, getCsrfToken)
/// are credential-bearing anonymous operations that return no ERP data, so they stay open: refresh must keep the session alive while the
/// user changes the password, and revoke is the "revoke own session" escape; every later call still hits this gate.
/// </summary>
public static class PasswordChangeGate
{
    private static readonly string[] AllowedPaths =
    [
        AuthConstants.AuthRoutePrefix + "/me",
        AuthConstants.AuthRoutePrefix + "/password",
        AuthConstants.AuthRoutePrefix + "/logout",
        AuthConstants.AuthRoutePrefix + "/csrf",
        AuthConstants.AuthRoutePrefix + "/login",
        AuthConstants.AuthRoutePrefix + "/token",
        AuthConstants.AuthRoutePrefix + "/token/refresh",
        AuthConstants.AuthRoutePrefix + "/token/revoke",
    ];

    public static Task MiddlewareAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/api")
            && SessionPrincipal.Cached(context) is { User.MustChangePassword: true }
            && context.User.Identity?.IsAuthenticated == true
            && !IsAllowed(context.Request.Path))
        {
            return Problems.ForCode(context, ErrorCodes.PasswordChangeRequired);
        }

        return next(context);
    }

    // Same normalisation as routing: case-insensitive, one optional trailing slash.
    private static bool IsAllowed(PathString path) =>
        AllowedPaths.Any(p => string.Equals(path.Value?.TrimEnd('/'), p, StringComparison.OrdinalIgnoreCase));
}
