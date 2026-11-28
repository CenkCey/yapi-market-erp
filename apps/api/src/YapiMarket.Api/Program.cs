using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using YapiMarket.Api.Audit;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Api.OpenApi;
using YapiMarket.Api.Stock;
using YapiMarket.Api.Support;
using YapiMarket.Infrastructure;

// Dev-only maintenance command (the single argument --seed-demo); never runs for normal startup. Exits without serving HTTP.
// It never builds the host, so the startup checks (RCSI, service resolution) do not run for it.
if (args.Length == 1 && args[0] == YapiMarket.Api.DemoSeedCommand.Argument)
{
    var seedBuilder = WebApplication.CreateBuilder([]); // environment + configuration only; the host is never built or started
    return await YapiMarket.Api.DemoSeedCommand.RunAsync(
        seedBuilder.Environment.EnvironmentName, seedBuilder.Configuration, Console.Out);
}

// Development-only bootstrap of the first Manager (ADR-038 D11 amended). Interactive hidden password prompt; never builds or starts the web host,
// never migrates, and checks the environment BEFORE reading any configuration.
if (args.Length > 0 && args[0] == YapiMarket.Api.CreateManagerCommand.Argument)
{
    return await YapiMarket.Api.CreateManagerCommand.RunAsync(
        args,
        YapiMarket.Api.CreateManagerCommand.ResolveEnvironment(),
        () => WebApplication.CreateBuilder([]).Configuration,
        new YapiMarket.Api.SystemConsole(),
        TimeProvider.System);
}

var builder = WebApplication.CreateBuilder(args);

// Configuration keys (never committed; see apps/api/README.md). Secrets only via user-secrets or environment variables:
//   ConnectionStrings:YapiMarket, Auth:Jwt:Issuer, Auth:Jwt:Audience, Auth:Jwt:Keys:N:{Kid,Key,Active}
// Non-secret tuning: Auth:Sessions:*, Auth:Lockout:*, Auth:PasswordHashing:IterationCount, RateLimiting:Auth:*, Cors:MobileOrigins,
//   DataProtection:KeysPath (required outside Development), Kestrel:Endpoints (HTTPS only).
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApiAuth(builder.Configuration);
builder.Services.AddStockApi();
builder.Services.AddCatalogWriteApi();
builder.Services.AddCsrf();
builder.Services.AddAuthRateLimiting(builder.Configuration);
builder.Services.AddMobileCors(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddApiDataProtection(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddHostedService<HttpsOnlyGuard>(); // first: nothing else may run before the HTTPS-only check
builder.Services.AddHostedService<StartupChecks>();
if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(365)); // no preload / includeSubDomains (LAN deployment)
}

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never; // brand: null must be emitted
    o.SerializerOptions.Converters.Add(new MoneyAmountConverter());
});

builder.Services.AddCatalogOpenApi();

var app = builder.Build();

// Unexpected failures: 500 INTERNAL_ERROR problem+json; exception detail only in Development.
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var detail = "An unexpected error occurred. Quote the traceId when reporting it.";
    if (context.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment())
    {
        var ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        if (ex is not null)
        {
            detail = ex.ToString();
        }
    }

    await Problems.WriteAsync(context, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
        "Unexpected error", detail);
}));

// HTTPS only everywhere: no UseHttpsRedirection (it would leak tokens over HTTP and break "no 3xx"). HSTS outside Development.
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// A client that disconnects mid-request is not a server failure: swallow the resulting cancellation here (inside the exception
// handler, so it is neither logged as an unhandled error nor turned into a 500 problem). Nobody is listening for the response;
// 499 is only for server-side metrics and is not a contract status.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 499;
        }
    }
});

// Authenticated data: never cache (contract header CacheControlNoStore). Applied to every /api response, errors included.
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

// CORS before the rate limiter and authentication: a preflight is answered here and never reaches authentication (no 401 on OPTIONS).
app.UseCors(CorsSetup.PolicyName);

// Rate limiting runs before every other check (contract): 429 only on the five anonymous auth operations (endpoint metadata).
app.UseRateLimiter();

app.UseAuthentication();
app.Use(Csrf.MiddlewareAsync); // after authentication, before authorization
app.Use(PasswordChangeGate.MiddlewareAsync); // ADR-055: MustChangePassword gate, after CSRF so the check order stays 401, 403 CSRF, 403 gate, 403 permission
app.UseAuthorization();

app.MapCatalogEndpoints();
app.MapStockEndpoints();
app.MapAuditEndpoints();
app.MapUserEndpoints();
app.MapSupportEndpoints();
app.MapSalesEndpoints();
app.MapDashboardEndpoints();
app.MapReportEndpoints();
app.MapStockCountEndpoints();
app.MapReplenishmentEndpoints();
app.MapProcurementEndpoints();
app.MapPurchaseOrderEndpoints();
app.MapCatalogWriteEndpoints();
app.MapAuthEndpoints();

// Anything else under /api: the fallback authorization policy (authenticated user) runs first, so unauthenticated callers get 401.
// Authenticated callers get 405 for a known route hit with another method (G11), otherwise 404 NOT_FOUND.
app.Map("/api/{**path}", (HttpContext context) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (ApiRoutes.AllowedMethods(path) is { } allow)
    {
        context.Response.Headers.Allow = allow;
        return Problems.WriteAsync(context, StatusCodes.Status405MethodNotAllowed, ErrorCodes.MethodNotAllowed,
            "Method not allowed", $"{context.Request.Method} is not supported on this route. Allowed: {allow}.");
    }

    return Problems.WriteAsync(context, StatusCodes.Status404NotFound, ErrorCodes.NotFound,
        "Not found", "No such route.");
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous(); // runtime OpenAPI document, Development only (/openapi/v1.json)
}

await app.RunAsync();
return 0;

public partial class Program;
