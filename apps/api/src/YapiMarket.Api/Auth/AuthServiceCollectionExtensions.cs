using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

public sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

/// <summary>
/// Grants when any <c>role</c> claim of the user maps to the permission through the shared Application map (ADR-026/027). Role claims
/// only ever come from the validated session (<see cref="SessionPrincipal.ForRequest"/>); a user with no roles is forbidden.
/// </summary>
public sealed class PermissionHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        foreach (var claim in context.User.Claims)
        {
            if (claim.Type == AuthConstants.RoleClaim && RolePermissionMap.Grants(claim.Value, requirement.Permission))
            {
                context.Succeed(requirement);
                break;
            }
        }

        return Task.CompletedTask;
    }
}

public static class AuthServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Application auth use cases, options, cookie (web) and JwtBearer (mobile) behind a policy scheme: if an
    /// Authorization header is present only the bearer is evaluated, otherwise the cookie. Both schemes validate the server-side
    /// session on every request (ADR-038 D1). Failures never redirect: they write 401/403 problem+json.
    /// Configuration is bound and validated eagerly (fail fast at startup): Auth:Jwt (Issuer, Audience, Keys[]), Auth:Sessions, Auth:Lockout.
    /// </summary>
    public static IServiceCollection AddApiAuth(this IServiceCollection services, IConfiguration configuration)
    {
        // ---- options (validated singletons) ----
        var jwtSettings = new JwtSettings();
        configuration.GetSection(JwtSettings.SectionName).Bind(jwtSettings);
        var keyRing = JwtKeyRing.Create(jwtSettings); // throws with a message naming Auth:Jwt:* (never a key value)

        var sessionOptions = new AuthSessionOptions();
        configuration.GetSection(AuthSessionOptions.SectionName).Bind(sessionOptions);
        sessionOptions.Validate();

        var lockoutOptions = new AuthLockoutOptions();
        configuration.GetSection(AuthLockoutOptions.SectionName).Bind(lockoutOptions);
        lockoutOptions.Validate();

        services.AddSingleton(jwtSettings);
        services.AddSingleton(keyRing);
        services.AddSingleton(sessionOptions);
        services.AddSingleton(lockoutOptions);
        services.AddSingleton(TimeProvider.System); // tests replace it with a controllable clock
        services.AddSingleton<ISecurityEventLog, LoggerSecurityEventLog>();
        services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();

        // ---- use cases (scoped: they depend on the scoped ports) ----
        services.AddScoped<LoginWithCookie>();
        services.AddScoped<IssueTokens>();
        services.AddScoped<RefreshTokens>();
        services.AddScoped<RevokeToken>();
        services.AddScoped<Logout>();
        services.AddScoped<SessionValidator>();
        services.AddScoped<GetCurrentUser>();

        // ---- schemes ----
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = AuthConstants.SmartScheme;
                o.DefaultAuthenticateScheme = AuthConstants.SmartScheme;
                o.DefaultChallengeScheme = AuthConstants.SmartScheme;
                o.DefaultForbidScheme = AuthConstants.SmartScheme;
            })
            .AddPolicyScheme(AuthConstants.SmartScheme, displayName: null, o =>
            {
                o.ForwardDefaultSelector = ctx =>
                    ctx.Request.Headers.ContainsKey("Authorization") ? AuthConstants.BearerScheme : AuthConstants.CookieScheme;
            })
            .AddCookie(AuthConstants.CookieScheme, o =>
            {
                // __Host- prefix: Secure, Path=/, no Domain. Browser-session cookie (IsPersistent=false at sign-in => no Expires).
                o.Cookie.Name = AuthConstants.CookieName;
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.Path = "/";
                o.Cookie.Domain = null;
                // The server-side session enforces 8 h idle sliding / 12 h absolute; the ticket itself is only a signed pointer
                // (sub + sid) that never slides, so its own lifetime is just the absolute cap.
                o.ExpireTimeSpan = sessionOptions.WebAbsoluteLifetime;
                o.SlidingExpiration = false;
                o.Events.OnRedirectToLogin = ctx => Problems.Unauthenticated(ctx.HttpContext, invalidToken: false);
                o.Events.OnRedirectToAccessDenied = ctx => Problems.Forbidden(ctx.HttpContext);
                o.Events.OnValidatePrincipal = ValidateCookiePrincipalAsync;
            })
            .AddJwtBearer(AuthConstants.BearerScheme, o =>
            {
                o.MapInboundClaims = false;
                o.Events = new JwtBearerEvents
                {
                    OnTokenValidated = ValidateAccessTokenAsync,
                    OnChallenge = async ctx =>
                    {
                        ctx.HandleResponse();
                        await Problems.Unauthenticated(ctx.HttpContext, invalidToken: ctx.AuthenticateFailure is not null);
                    },
                    OnForbidden = ctx => Problems.Forbidden(ctx.HttpContext),
                };
            });

        services.AddOptions<CookieAuthenticationOptions>(AuthConstants.CookieScheme)
            .Configure<TimeProvider>((o, time) => o.TimeProvider = time);

        services.AddOptions<JwtBearerOptions>(AuthConstants.BearerScheme)
            .Configure<TimeProvider>((o, time) =>
            {
                o.TimeProvider = time;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtSettings.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtSettings.Audience,
                    ValidateIssuerSigningKey = true,
                    // Keys are matched strictly by kid: a token without kid, with an unknown kid or signed by a retired key fails.
                    TryAllIssuerSigningKeys = false,
                    IssuerSigningKeyResolver = (_, _, kid, _) =>
                        string.IsNullOrEmpty(kid) ? [] : keyRing.Keys.Where(k => string.Equals(k.KeyId, kid, StringComparison.Ordinal)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidTypes = [AuthConstants.AccessTokenType],
                    RequireSignedTokens = true,
                    RequireExpirationTime = true,
                    ValidateLifetime = true,
                    ClockSkew = ClockSkew,
                    NameClaimType = AuthConstants.SubjectClaim,
                    RoleClaimType = AuthConstants.RoleClaim,
                    LifetimeValidator = (notBefore, expires, _, _) => IsWithinLifetime(time.GetUtcNow().UtcDateTime, notBefore, expires),
                };
            });

        // ---- authorization ----
        services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Permissions.CatalogRead, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.CatalogRead)))
            .AddPolicy(Permissions.StockRead, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.StockRead)))
            .AddPolicy(Permissions.OpeningBalancePost, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.OpeningBalancePost)))
            .AddPolicy(Permissions.CatalogManage, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.CatalogManage)))
            .AddPolicy(Permissions.SalesCreate, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.SalesCreate)))
            .AddPolicy(Permissions.SalesCancel, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.SalesCancel)))
            .AddPolicy(Permissions.StockAdjustApprove, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.StockAdjustApprove)))
            .AddPolicy(Permissions.ReplenishmentEdit, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ReplenishmentEdit)))
            .AddPolicy(Permissions.ReplenishmentFulfil, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ReplenishmentFulfil)))
            .AddPolicy(Permissions.ReplenishmentReceive, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ReplenishmentReceive)))
            .AddPolicy(Permissions.DiscrepancyResolve, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.DiscrepancyResolve)))
            .AddPolicy(Permissions.ReplenishmentCancelRemainder, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ReplenishmentCancelRemainder)))
            .AddPolicy(Permissions.SupplierManage, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.SupplierManage)))
            .AddPolicy(Permissions.ProcurementApprove, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ProcurementApprove)))
            .AddPolicy(Permissions.PoCloseShort, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.PoCloseShort)))
            .AddPolicy(Permissions.GoodsReceiptConfirm, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.GoodsReceiptConfirm)))
            .AddPolicy(Permissions.AuditView, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.AuditView)))
            .AddPolicy(Permissions.UsersManage, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.UsersManage)))
            .AddPolicy(Permissions.ReportsView, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.ReportsView)))
            .AddPolicy(Permissions.SupportSubmit, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.SupportSubmit)))
            .AddPolicy(Permissions.SupportViewAll, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.SupportViewAll)))
            // Any of the two count permissions (a requirement list is AND, so this is an assertion over the same role map).
            .AddPolicy(Permissions.StockCountAny, p => p
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => ctx.User.Claims.Any(c => c.Type == AuthConstants.RoleClaim
                    && (RolePermissionMap.Grants(c.Value, Permissions.StockCountShelf) || RolePermissionMap.Grants(c.Value, Permissions.StockCountWarehouse)))));

        return services;
    }

    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    /// <summary>Lifetime check against the injected clock (so tests and the session logic share one time source); exp is mandatory.</summary>
    internal static bool IsWithinLifetime(DateTime now, DateTime? notBefore, DateTime? expires)
    {
        if (expires is null || (notBefore is not null && notBefore > expires))
        {
            return false;
        }

        if (notBefore is not null && notBefore.Value - ClockSkew > now)
        {
            return false;
        }

        return expires.Value + ClockSkew >= now;
    }

    private static async Task ValidateCookiePrincipalAsync(CookieValidatePrincipalContext ctx)
    {
        // Rejecting never calls SignOut: auth endpoints that must not set cookies (token, refresh, revoke) can receive a stale cookie.
        if (!SessionPrincipal.TryRead(ctx.Principal, out var userId, out var sessionId))
        {
            ctx.RejectPrincipal();
            return;
        }

        var validator = ctx.HttpContext.RequestServices.GetRequiredService<SessionValidator>();
        var session = await validator.ValidateAsync(sessionId, ctx.HttpContext.RequestAborted);
        if (session is null || session.User.UserId != userId)
        {
            ctx.RejectPrincipal();
            return;
        }

        SessionPrincipal.Cache(ctx.HttpContext, session);
        ctx.ReplacePrincipal(SessionPrincipal.ForRequest(session, AuthConstants.CookieScheme));
        ctx.ShouldRenew = false;
    }

    private static async Task ValidateAccessTokenAsync(TokenValidatedContext ctx)
    {
        var principal = ctx.Principal;
        if (!SessionPrincipal.TryRead(principal, out var userId, out var sessionId)
            || string.IsNullOrEmpty(principal!.FindFirst(AuthConstants.JwtIdClaim)?.Value))
        {
            ctx.Fail("Token lacks a valid sub, sid or jti.");
            return;
        }

        var validator = ctx.HttpContext.RequestServices.GetRequiredService<SessionValidator>();
        var session = await validator.ValidateAsync(sessionId, ctx.HttpContext.RequestAborted);
        if (session is null || session.User.UserId != userId)
        {
            ctx.Fail("Session is not active.");
            return;
        }

        SessionPrincipal.Cache(ctx.HttpContext, session);
        ctx.Principal = SessionPrincipal.ForRequest(session, AuthConstants.BearerScheme);
    }
}
