using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

/// <summary>Response shape of the contract <c>CurrentUser</c> (camelCase on the wire).</summary>
public sealed record CurrentUserDto(Guid UserId, string UserName, string DisplayName, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, bool MustChangePassword)
{
    public static CurrentUserDto From(CurrentUser user) => new(user.UserId, user.UserName, user.DisplayName, user.Roles, user.Permissions, user.MustChangePassword);
}

/// <summary>Response shape of the contract <c>TokenResponse</c>. Instants are UTC <see cref="DateTime"/>s so they serialize with <c>Z</c> (ADR-032).</summary>
public sealed record TokenResponseDto(
    string TokenType,
    string AccessToken,
    DateTime AccessTokenExpiresAt,
    string RefreshToken,
    DateTime RefreshTokenExpiresAt,
    CurrentUserDto User)
{
    public static TokenResponseDto From(TokenIssue t) => new(
        "Bearer", t.AccessToken, t.AccessTokenExpiresAt.UtcDateTime, t.RefreshToken, t.RefreshTokenExpiresAt.UtcDateTime, CurrentUserDto.From(t.User));
}

/// <summary>
/// The seven <c>/api/v1/auth</c> operations of contract 0.4.0. Handlers contain no business rules: they validate transport concerns
/// (media type, body), call the Application use cases and map results to the contract's codes. Authentication, CSRF and rate limiting
/// run earlier in the pipeline (rate limit, 401, 403 CSRF, then the handler).
/// </summary>
public static class AuthEndpoints
{
    public const string GetCsrfToken = "getCsrfToken";
    public const string Login = "login";
    public const string Logout = "logout";
    public const string IssueToken = "issueToken";
    public const string RefreshToken = "refreshToken";
    public const string RevokeToken = "revokeToken";
    public const string GetCurrentUser = "getCurrentUser";
    public const string ChangeOwnPassword = "changeOwnPassword";

    /// <summary>Name of the rate-limiter policies (see <see cref="RateLimitingSetup"/>).</summary>
    public const string RateLimitPolicy = "auth";
    public const string CsrfRateLimitPolicy = "auth-csrf";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(AuthConstants.AuthRoutePrefix);

        group.MapGet("/csrf", GetCsrfAsync).WithName(GetCsrfToken).AllowAnonymous().RequireRateLimiting(CsrfRateLimitPolicy);
        group.MapPost("/login", LoginAsync).WithName(Login).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        group.MapPost("/logout", LogoutAsync).WithName(Logout);
        group.MapPost("/token", IssueTokenAsync).WithName(IssueToken).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        group.MapPost("/token/refresh", RefreshTokenAsync).WithName(RefreshToken).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        group.MapPost("/token/revoke", RevokeTokenAsync).WithName(RevokeToken).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        group.MapGet("/me", GetCurrentUserAsync).WithName(GetCurrentUser);
        group.MapPost("/password", ChangeOwnPasswordAsync).WithName(ChangeOwnPassword);
        return app;
    }

    private static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    // ---- getCsrfToken ----

    private static IResult GetCsrfAsync(HttpContext http)
    {
        // HttpContext.User is the session user when a valid session cookie accompanies the call, otherwise anonymous.
        Csrf.IssueTokens(http);
        return Results.NoContent();
    }

    // ---- login ----

    private static async Task<IResult> LoginAsync(HttpContext http, LoginWithCookie login)
    {
        var body = await AuthRequestBody.ReadLoginAsync(http.Request);
        if (!body.Ok)
        {
            return Rejected(body.Failure, body.Errors);
        }

        Guid? previous = SessionPrincipal.IsCookieAuthenticated(http.User) && SessionPrincipal.TryRead(http.User, out _, out var sid)
            ? sid
            : null;

        var result = await login.ExecuteAsync(
            new WebLoginCommand(body.Value!.UserName, body.Value.Password, previous, ClientIp(http)), http.RequestAborted);

        switch (result)
        {
            case WebLoginResult.Succeeded ok:
                var principal = SessionPrincipal.ForSignIn(ok.User.UserId, ok.SessionId);
                await http.SignInAsync(AuthConstants.CookieScheme, principal, new AuthenticationProperties
                {
                    IsPersistent = false, // browser-session cookie, no Expires (D14)
                    AllowRefresh = false,
                });
                http.User = principal; // antiforgery tokens issued now are bound to the NEW identity
                Csrf.IssueTokens(http);
                return Results.Ok(CurrentUserDto.From(ok.User));

            case WebLoginResult.AccountDisabled:
                return Credentials(ErrorCodes.AccountDisabled, "Account disabled", "The account is disabled. Contact an administrator.");

            default:
                return Credentials(ErrorCodes.InvalidCredentials, "Invalid credentials", "The user name or password is incorrect.");
        }
    }

    // ---- logout ----

    private static async Task<IResult> LogoutAsync(HttpContext http, Logout logout)
    {
        // Only a cookie session can log out here; a bearer-authenticated call is 401 (mobile uses revokeToken).
        if (!SessionPrincipal.IsCookieAuthenticated(http.User) || !SessionPrincipal.TryRead(http.User, out var userId, out var sessionId))
        {
            return new WriteResult(ctx => Problems.Unauthenticated(ctx, invalidToken: false));
        }

        await logout.ExecuteAsync(sessionId, userId, ClientIp(http), http.RequestAborted);
        await http.SignOutAsync(AuthConstants.CookieScheme);
        http.User = new ClaimsPrincipal(new ClaimsIdentity()); // fresh ANONYMOUS antiforgery pair
        Csrf.IssueTokens(http);
        return Results.NoContent();
    }

    // ---- issueToken ----

    private static async Task<IResult> IssueTokenAsync(HttpContext http, IssueTokens issue)
    {
        var body = await AuthRequestBody.ReadTokenAsync(http.Request);
        if (!body.Ok)
        {
            return Rejected(body.Failure, body.Errors);
        }

        var result = await issue.ExecuteAsync(
            new IssueTokensCommand(body.Value!.UserName, body.Value.Password, body.Value.DeviceLabel, ClientIp(http)), http.RequestAborted);

        return result switch
        {
            IssueTokensResult.Succeeded ok => Results.Ok(TokenResponseDto.From(ok.Tokens)),
            IssueTokensResult.AccountDisabled => Credentials(ErrorCodes.AccountDisabled, "Account disabled", "The account is disabled. Contact an administrator."),
            _ => Credentials(ErrorCodes.InvalidCredentials, "Invalid credentials", "The user name or password is incorrect."),
        };
    }

    // ---- refreshToken ----

    private static async Task<IResult> RefreshTokenAsync(HttpContext http, RefreshTokens refresh)
    {
        var body = await AuthRequestBody.ReadRefreshAsync(http.Request);
        if (!body.Ok)
        {
            return Rejected(body.Failure, body.Errors);
        }

        var result = await refresh.ExecuteAsync(new RefreshTokensCommand(body.Value!.RefreshToken, ClientIp(http)), http.RequestAborted);
        return result switch
        {
            RefreshTokensResult.Succeeded ok => Results.Ok(TokenResponseDto.From(ok.Tokens)),
            _ => Credentials(ErrorCodes.RefreshTokenInvalid, "Refresh token invalid", "The refresh token is not valid. Sign in again."),
        };
    }

    // ---- revokeToken ----

    private static async Task<IResult> RevokeTokenAsync(HttpContext http, RevokeToken revoke)
    {
        var body = await AuthRequestBody.ReadRefreshAsync(http.Request);
        if (!body.Ok)
        {
            return Rejected(body.Failure, body.Errors);
        }

        await revoke.ExecuteAsync(body.Value!.RefreshToken, ClientIp(http), http.RequestAborted);
        return Results.NoContent(); // identical for known, unknown, expired, consumed and revoked tokens
    }

    // ---- getCurrentUser ----

    private static IResult GetCurrentUserAsync(HttpContext http)
    {
        // The validator of the scheme already loaded user and roles for THIS request.
        var session = SessionPrincipal.Cached(http);
        return session is null
            ? new WriteResult(ctx => Problems.Unauthenticated(ctx, invalidToken: false))
            : Results.Ok(CurrentUserDto.From(YapiMarket.Application.Auth.GetCurrentUser.From(session)));
    }

    // ---- changeOwnPassword (ADR-055, contract 0.5.21) ----

    private static async Task<IResult> ChangeOwnPasswordAsync(HttpContext http, IUserAdministration users)
    {
        var body = await AuthRequestBody.ReadChangePasswordAsync(http.Request);
        if (!body.Ok)
        {
            return Rejected(body.Failure, body.Errors);
        }

        var session = SessionPrincipal.Cached(http);
        if (session is null)
        {
            return new WriteResult(ctx => Problems.Unauthenticated(ctx, invalidToken: false));
        }

        var result = await users.ChangeOwnPasswordAsync(
            session.User.UserId, session.SessionId, session.User.UserName, body.Value!.CurrentPassword, body.Value.NewPassword, http.RequestAborted);

        return result.Outcome switch
        {
            ChangeOwnPasswordOutcome.Changed => Results.NoContent(),
            ChangeOwnPasswordOutcome.PasswordRejected => new WriteResult(ctx => Problems.PasswordRejected(ctx, result.Reasons ?? [])),
            ChangeOwnPasswordOutcome.Stale => new WriteResult(ctx => Problems.ForCode(ctx, ErrorCodes.StaleVersion, "The credentials changed while the password was being changed. Nothing was changed.")),
            ChangeOwnPasswordOutcome.Busy => new WriteResult(ctx => Problems.ForCode(ctx, ErrorCodes.ServiceBusy)),
            _ => new WriteResult(ctx => Problems.BodyInvalid(ctx, new Dictionary<string, string[]> { ["currentPassword"] = ["The current password is incorrect."] })),
        };
    }

    // ---- helpers ----

    private static IResult Rejected(BodyFailure failure, IDictionary<string, string[]>? errors) =>
        failure == BodyFailure.UnsupportedMediaType
            ? new WriteResult(Problems.UnsupportedMediaType)
            : new WriteResult(ctx => Problems.BodyInvalid(ctx, errors));

    private static IResult Credentials(string code, string title, string detail) =>
        new WriteResult(ctx => Problems.CredentialsRejected(ctx, code, title, detail));

    private sealed class WriteResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}
