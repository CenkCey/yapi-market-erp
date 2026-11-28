using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Api;

/// <summary>Anchor type for <c>WebApplicationFactory</c> (the top-level Program is internal and shares its name with the company host).</summary>
public sealed class PlatformApiMarker;

/// <summary>Wire shape of the platform contract <c>PlatformUser</c>. No user id, no hash, no stamp.</summary>
public sealed record PlatformUserDto(string UserName, string DisplayName, string Role, bool MustChangePassword, bool MfaEnabled)
{
    public static PlatformUserDto From(PlatformAdmin u) => new(u.UserName, u.DisplayName, u.Role, u.MustChangePassword, u.MfaEnabled);
}

/// <summary>
/// The vendor support host (ADR-057 P3 S2): loopback HTTPS only, cookie session only (no JWT, no bearer), own Data Protection ring, own antiforgery, own
/// problem+json, own rate limiter. S2 serves exactly csrf, login, logout, me and changeOwnPassword under <c>/api/platform/v1/auth</c>; support endpoints are S3.
/// </summary>
public static class PlatformHost
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var configuration = builder.Configuration;

        var connectionString = configuration.GetConnectionString(PlatformConstants.ConnectionStringName);
        var auth = new PlatformAuthOptions();
        configuration.GetSection(PlatformAuthOptions.SectionName).Bind(auth);
        auth.Validate();

        builder.Services.AddSingleton(auth);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(PlatformPasswordHashing.CreateHasher());
        builder.Services.AddSingleton<PlatformDummyHash>();
        builder.Services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(connectionString ?? string.Empty));
        builder.Services.AddScoped<PlatformAuthStore>();
        builder.Services.AddScoped<PlatformSupportStore>();
        builder.Services.AddHostedService<PlatformStartupGuard>(); // first: nothing else may run before the loopback/environment checks
        builder.Services.AddHostedService<PlatformPrincipalGuard>();

        var dp = builder.Services.AddDataProtection().SetApplicationName(PlatformConstants.DataProtectionApplicationName);
        if (configuration[PlatformConstants.KeysPathKey] is { Length: > 0 } keys)
        {
            dp.PersistKeysToFileSystem(new DirectoryInfo(keys));
        }

        builder.Services.AddPlatformCsrf();
        builder.Services.AddAuthentication(PlatformConstants.CookieScheme)
            .AddCookie(PlatformConstants.CookieScheme, o =>
            {
                o.Cookie.Name = PlatformConstants.CookieName; // __Host-: Secure, Path=/, no Domain
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.Path = "/";
                o.Cookie.Domain = null;
                o.ExpireTimeSpan = auth.AbsoluteLifetime; // the ticket is a signed pointer (sub + sid); the server session enforces idle and absolute
                o.SlidingExpiration = false;
                o.Events.OnRedirectToLogin = ctx => PlatformProblems.Unauthenticated(ctx.HttpContext);
                o.Events.OnRedirectToAccessDenied = ctx => PlatformProblems.Forbidden(ctx.HttpContext);
                o.Events.OnValidatePrincipal = ValidateAsync;
            });
        builder.Services.AddOptions<CookieAuthenticationOptions>(PlatformConstants.CookieScheme).Configure<TimeProvider>((o, time) => o.TimeProvider = time);
        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        AddRateLimiting(builder.Services, configuration);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        });

        var app = builder.Build();
        app.UseExceptionHandler(errorApp => errorApp.Run(context =>
            PlatformProblems.WriteAsync(context, StatusCodes.Status500InternalServerError, PlatformErrorCodes.InternalError, "Unexpected error",
                "An unexpected error occurred. Quote the traceId when reporting it.")));
        app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.OnStarting(static state =>
                {
                    ((HttpContext)state).Response.Headers.CacheControl = "no-store";
                    return Task.CompletedTask;
                }, context);
            }

            return next();
        });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.Use(PlatformCsrf.MiddlewareAsync); // after authentication, before authorization
        app.Use(PlatformPasswordGate.MiddlewareAsync);
        app.Use(PlatformMfaGate.MiddlewareAsync);
        app.UseAuthorization();
        app.MapPlatformAuthEndpoints();
        app.MapPlatformSupportEndpoints();
        // Anything else under /api (the fallback policy answers 401 first): a known route with another method is 405 with Allow, otherwise 404.
        app.Map("/api/{**path}", (HttpContext context) =>
        {
            var path = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;
            var method = PlatformAuthEndpoints.Routes.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)).Method
                ?? PlatformSupportEndpoints.MethodFor(path);
            if (method is not null)
            {
                context.Response.Headers.Allow = method;
                return PlatformProblems.WriteAsync(context, StatusCodes.Status405MethodNotAllowed, PlatformErrorCodes.MethodNotAllowed, "Method not allowed", $"{context.Request.Method} is not supported on this route. Allowed: {method}.");
            }

            return PlatformProblems.WriteAsync(context, StatusCodes.Status404NotFound, PlatformErrorCodes.NotFound, "Not found", "No such route.");
        });
        return app;
    }

    private static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        if (!TryRead(ctx.Principal, out var userId, out var sessionId))
        {
            ctx.RejectPrincipal();
            return;
        }

        var store = ctx.HttpContext.RequestServices.GetRequiredService<PlatformAuthStore>();
        var session = await store.ValidateSessionAsync(sessionId, ctx.HttpContext.RequestAborted);
        if (session is null || session.User.UserId != userId)
        {
            ctx.RejectPrincipal();
            return;
        }

        ctx.HttpContext.Items[PlatformConstants.SessionItem] = session;
        ctx.ReplacePrincipal(ForRequest(session));
        ctx.ShouldRenew = false;
    }

    internal static ClaimsPrincipal ForSignIn(Guid userId, Guid sessionId) =>
        new(new ClaimsIdentity(
            [new Claim(PlatformConstants.SubjectClaim, userId.ToString("D")), new Claim(PlatformConstants.SessionClaim, sessionId.ToString("D"))],
            PlatformConstants.CookieScheme, PlatformConstants.SubjectClaim, PlatformConstants.RoleClaim));

    private static ClaimsPrincipal ForRequest(PlatformSessionInfo s) =>
        new(new ClaimsIdentity(
            [
                new Claim(PlatformConstants.SubjectClaim, s.User.UserId.ToString("D")),
                new Claim(PlatformConstants.SessionClaim, s.SessionId.ToString("D")),
                new Claim(PlatformConstants.RoleClaim, s.User.Role),
            ],
            PlatformConstants.CookieScheme, PlatformConstants.SubjectClaim, PlatformConstants.RoleClaim));

    internal static bool TryRead(ClaimsPrincipal? principal, out Guid userId, out Guid sessionId)
    {
        userId = sessionId = Guid.Empty;
        return principal is not null
            && Guid.TryParse(principal.FindFirst(PlatformConstants.SubjectClaim)?.Value, out userId)
            && Guid.TryParse(principal.FindFirst(PlatformConstants.SessionClaim)?.Value, out sessionId)
            && userId != Guid.Empty && sessionId != Guid.Empty;
    }

    private static void AddRateLimiting(IServiceCollection services, IConfiguration configuration)
    {
        var permit = int.TryParse(configuration["PlatformRateLimiting:PermitLimit"], out var p) && p > 0 ? p : 10;
        var csrfPermit = int.TryParse(configuration["PlatformRateLimiting:CsrfPermitLimit"], out var cp) && cp > 0 ? cp : 30;
        var window = TimeSpan.FromSeconds(int.TryParse(configuration["PlatformRateLimiting:WindowSeconds"], out var w) && w > 0 ? w : 60);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (context, _) =>
            {
                var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : (int)window.TotalSeconds;
                await PlatformProblems.RateLimited(context.HttpContext, seconds);
            };
            o.AddPolicy(PlatformConstants.RateLimitPolicy, http => Partition(http, permit, window));
            o.AddPolicy(PlatformConstants.CsrfRateLimitPolicy, http => Partition(http, csrfPermit, window));
        });
    }

    private static RateLimitPartition<string> Partition(HttpContext http, int permit, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            (http.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|" + (http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName ?? "unnamed"),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = window, QueueLimit = 0, AutoReplenishment = true });
}

/// <summary>The five operations of platform-openapi.yaml 0.1.0. Pipeline: rate limit, 401, 403 CSRF, 403 PASSWORD_CHANGE_REQUIRED, 415, 400.</summary>
public static class PlatformAuthEndpoints
{
    public const string GetCsrfToken = "getCsrfToken";
    public const string Login = "login";
    public const string Logout = "logout";
    public const string GetCurrentPlatformUser = "getCurrentPlatformUser";
    public const string ChangeOwnPassword = "changeOwnPassword";
    public const string VerifyMfa = "verifyMfa";
    public const string StartMfaEnrollment = "startMfaEnrollment";
    public const string ConfirmMfaEnrollment = "confirmMfaEnrollment";

    /// <summary>Known routes and their one method (for 405 + Allow).</summary>
    internal static readonly (string Path, string Method)[] Routes =
    [
        (PlatformConstants.Prefix + "/auth/csrf", "GET"), (PlatformConstants.Prefix + "/auth/login", "POST"), (PlatformConstants.Prefix + "/auth/logout", "POST"),
        (PlatformConstants.Prefix + "/auth/me", "GET"), (PlatformConstants.Prefix + "/auth/password", "POST"),
        (PlatformConstants.Prefix + "/auth/mfa/verify", "POST"), (PlatformConstants.Prefix + "/auth/mfa/enrollment", "POST"), (PlatformConstants.Prefix + "/auth/mfa/enrollment/confirm", "POST"),
    ];

    public static IEndpointRouteBuilder MapPlatformAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup(PlatformConstants.Prefix + "/auth");
        g.MapGet("/csrf", (HttpContext http) =>
        {
            PlatformCsrf.IssueTokens(http); // bound to the current identity (anonymous or the session user)
            return Results.NoContent();
        }).WithName(GetCsrfToken).AllowAnonymous().RequireRateLimiting(PlatformConstants.CsrfRateLimitPolicy);
        g.MapPost("/login", LoginAsync).WithName(Login).AllowAnonymous().RequireRateLimiting(PlatformConstants.RateLimitPolicy);
        g.MapPost("/logout", LogoutAsync).WithName(Logout);
        g.MapGet("/me", (HttpContext http) =>
            http.Items[PlatformConstants.SessionItem] is PlatformSessionInfo s ? Results.Ok(PlatformUserDto.From(s.User)) : new WriteResult(PlatformProblems.Unauthenticated)).WithName(GetCurrentPlatformUser);
        g.MapPost("/password", ChangePasswordAsync).WithName(ChangeOwnPassword);
        g.MapPost("/mfa/verify", VerifyMfaAsync).WithName(VerifyMfa).AllowAnonymous().RequireRateLimiting(PlatformConstants.RateLimitPolicy);
        g.MapPost("/mfa/enrollment", StartEnrollmentAsync).WithName(StartMfaEnrollment).RequireRateLimiting(PlatformConstants.RateLimitPolicy);
        g.MapPost("/mfa/enrollment/confirm", ConfirmEnrollmentAsync).WithName(ConfirmMfaEnrollment).RequireRateLimiting(PlatformConstants.RateLimitPolicy);
        return app;
    }

    private static void SetMfaCookie(HttpContext http, string value, TimeSpan? maxAge) =>
        http.Response.Cookies.Append(PlatformConstants.MfaCookieName, value, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = maxAge,
        });

    private static async Task SignInAsync(HttpContext http, PlatformAuthStore store, PlatformSessionInfo session)
    {
        // A still-valid session that accompanied the request is superseded (revoked); a failed login never touches it.
        if (http.Items[PlatformConstants.SessionItem] is PlatformSessionInfo previous && previous.SessionId != session.SessionId)
        {
            await store.RevokeSessionAsync(previous.SessionId, "Superseded", http.RequestAborted);
        }

        var principal = PlatformHost.ForSignIn(session.User.UserId, session.SessionId);
        await http.SignInAsync(PlatformConstants.CookieScheme, principal, new AuthenticationProperties { IsPersistent = false, AllowRefresh = false });
        http.User = principal; // tokens issued now are bound to the NEW identity
        PlatformCsrf.IssueTokens(http);
    }

    private sealed record MfaChallengeDto(bool MfaRequired, int ExpiresInSeconds);

    private static async Task<IResult> VerifyMfaAsync(HttpContext http, PlatformAuthStore store, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection)
    {
        if (!PlatformBody.IsJson(http.Request)) return new WriteResult(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var body = await PlatformBody.ReadAsync(http.Request, ["code", "recoveryCode"], errors, maxLength: 64, optional: true);
        if (body is not null && body.ContainsKey("code") == body.ContainsKey("recoveryCode"))
        {
            errors["code"] = ["Exactly one of code and recoveryCode is required."];
            body = null;
        }

        string? code = null, recovery = null;
        if (body is not null)
        {
            if (body.TryGetValue("code", out var c) && !PlatformTotp.IsWellFormedCode(c)) errors["code"] = ["code must be 6 digits."];
            else code = c;
            if (body.TryGetValue("recoveryCode", out var r) && (recovery = PlatformTotp.NormalizeRecoveryCode(r)) is null) errors["recoveryCode"] = ["recoveryCode must be 16 letters and digits (dashes allowed)."];
        }

        if (body is null || errors.Count > 0)
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, errors));
        }

        Guid challengeId = Guid.Empty;
        if (http.Request.Cookies[PlatformConstants.MfaCookieName] is { Length: > 0 and <= 512 } cookie)
        {
            try
            {
                Guid.TryParse(protection.CreateProtector(PlatformConstants.MfaCookiePurpose).Unprotect(cookie), out challengeId);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                challengeId = Guid.Empty; // tampered or foreign cookie
            }
        }

        var result = challengeId == Guid.Empty ? new MfaVerifyResult(MfaVerifyOutcome.ChallengeInvalid) : await store.VerifyMfaAsync(challengeId, code, recovery, http.RequestAborted);
        switch (result.Outcome)
        {
            case MfaVerifyOutcome.Success:
                SetMfaCookie(http, string.Empty, TimeSpan.Zero);
                await SignInAsync(http, store, result.Session!);
                return Results.Ok(PlatformUserDto.From(result.Session!.User));
            case MfaVerifyOutcome.ChallengeInvalid:
                SetMfaCookie(http, string.Empty, TimeSpan.Zero);
                return new WriteResult(PlatformProblems.MfaChallengeInvalid);
            default:
                return new WriteResult(c => PlatformProblems.InvalidMfaCode(c));
        }
    }

    private static async Task<IResult> StartEnrollmentAsync(HttpContext http, PlatformAuthStore store)
    {
        if (!PlatformBody.IsJson(http.Request)) return new WriteResult(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (await PlatformBody.ReadAsync(http.Request, ["currentPassword"], errors) is not { } body)
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, errors));
        }

        if (http.Items[PlatformConstants.SessionItem] is not PlatformSessionInfo session)
        {
            return new WriteResult(PlatformProblems.Unauthenticated);
        }

        var result = await store.StartEnrollmentAsync(session, body["currentPassword"], http.RequestAborted);
        return result.Outcome switch
        {
            MfaEnrollmentOutcome.Ok => Results.Ok(new { otpauthUri = result.Start!.OtpauthUri, manualKey = result.Start.ManualKey, algorithm = "SHA1", digits = PlatformTotp.Digits, period = PlatformTotp.PeriodSeconds }),
            MfaEnrollmentOutcome.AlreadyEnabled => new WriteResult(PlatformProblems.MfaAlreadyEnabled),
            _ => new WriteResult(c => PlatformProblems.BodyInvalid(c, new Dictionary<string, string[]> { ["currentPassword"] = ["The current password is incorrect."] })),
        };
    }

    private static async Task<IResult> ConfirmEnrollmentAsync(HttpContext http, PlatformAuthStore store)
    {
        if (!PlatformBody.IsJson(http.Request)) return new WriteResult(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (await PlatformBody.ReadAsync(http.Request, ["code"], errors, maxLength: 16) is not { } body)
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, errors));
        }

        if (!PlatformTotp.IsWellFormedCode(body["code"]))
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, new Dictionary<string, string[]> { ["code"] = ["code must be 6 digits."] }));
        }

        if (http.Items[PlatformConstants.SessionItem] is not PlatformSessionInfo session)
        {
            return new WriteResult(PlatformProblems.Unauthenticated);
        }

        var result = await store.ConfirmEnrollmentAsync(session, body["code"], http.RequestAborted);
        return result.Outcome switch
        {
            MfaEnrollmentOutcome.Ok => Results.Ok(new { recoveryCodes = result.RecoveryCodes }),
            MfaEnrollmentOutcome.InvalidCode => new WriteResult(c => PlatformProblems.InvalidMfaCode(c, StatusCodes.Status400BadRequest)),
            MfaEnrollmentOutcome.AlreadyEnabled => new WriteResult(PlatformProblems.MfaAlreadyEnabled),
            _ => new WriteResult(PlatformProblems.MfaEnrollmentNotStarted),
        };
    }

    private static async Task<IResult> LoginAsync(HttpContext http, PlatformAuthStore store)
    {
        if (!PlatformBody.IsJson(http.Request)) return new WriteResult(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (await PlatformBody.ReadAsync(http.Request, ["userName", "password"], errors) is not { } body)
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, errors));
        }

        var user = await store.VerifyCredentialsAsync(body["userName"], body["password"], http.RequestAborted);
        if (user is null)
        {
            return new WriteResult(PlatformProblems.InvalidCredentials);
        }

        if (user.MfaEnabled)
        {
            // Correct password, second factor pending: no session yet, only the protected challenge id in a short-lived cookie.
            var challenge = await store.CreateChallengeAsync(user, http.RequestAborted);
            var protector = http.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(PlatformConstants.MfaCookiePurpose);
            SetMfaCookie(http, protector.Protect(challenge.ToString("N")), TimeSpan.FromSeconds(PlatformAuthStore.ChallengeSeconds));
            return Results.Json(new MfaChallengeDto(true, PlatformAuthStore.ChallengeSeconds), statusCode: StatusCodes.Status202Accepted);
        }

        var session = await store.CreateSessionAsync(user, http.RequestAborted);
        await SignInAsync(http, store, session);
        return Results.Ok(PlatformUserDto.From(user));
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, PlatformAuthStore store)
    {
        if (http.Items[PlatformConstants.SessionItem] is not PlatformSessionInfo session)
        {
            return new WriteResult(PlatformProblems.Unauthenticated);
        }

        await store.RevokeSessionAsync(session.SessionId, "Logout", http.RequestAborted);
        await http.SignOutAsync(PlatformConstants.CookieScheme);
        http.User = new ClaimsPrincipal(new ClaimsIdentity()); // fresh anonymous antiforgery pair
        PlatformCsrf.IssueTokens(http);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangePasswordAsync(HttpContext http, PlatformAuthStore store)
    {
        if (!PlatformBody.IsJson(http.Request)) return new WriteResult(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (await PlatformBody.ReadAsync(http.Request, ["currentPassword", "newPassword"], errors) is not { } body)
        {
            return new WriteResult(c => PlatformProblems.BodyInvalid(c, errors));
        }

        if (http.Items[PlatformConstants.SessionItem] is not PlatformSessionInfo session)
        {
            return new WriteResult(PlatformProblems.Unauthenticated);
        }

        var result = await store.ChangeOwnPasswordAsync(session, body["currentPassword"], body["newPassword"], http.RequestAborted);
        return result.Outcome switch
        {
            PlatformPasswordChange.Changed => Results.NoContent(),
            PlatformPasswordChange.Rejected => new WriteResult(c => PlatformProblems.PasswordRejected(c, result.Reasons ?? [])),
            PlatformPasswordChange.Stale => new WriteResult(PlatformProblems.Stale),
            _ => new WriteResult(c => PlatformProblems.BodyInvalid(c, new Dictionary<string, string[]> { ["currentPassword"] = ["The current password is incorrect."] })),
        };
    }

    private sealed class WriteResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}
