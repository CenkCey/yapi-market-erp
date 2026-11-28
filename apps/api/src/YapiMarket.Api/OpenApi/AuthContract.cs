using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the seven ERP-009 operations (contract 0.4.0): effective security, the antiforgery header parameter,
/// request bodies (closed objects), response codes, media types and the Set-Cookie / Cache-Control / Retry-After / WWW-Authenticate
/// headers. Minimal-API handlers return <c>IResult</c>, so everything the ADR-034 comparison checks is declared here explicitly.
/// </summary>
internal static class AuthContract
{
    private static readonly HashSet<string> Operations =
    [
        AuthEndpoints.GetCsrfToken, AuthEndpoints.Login, AuthEndpoints.Logout, AuthEndpoints.IssueToken,
        AuthEndpoints.RefreshToken, AuthEndpoints.RevokeToken, AuthEndpoints.GetCurrentUser, AuthEndpoints.ChangeOwnPassword,
    ];

    public static bool IsAuthOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    public static OpenApiHeader NoStoreHeader() => new()
    {
        Schema = new OpenApiSchema { Type = JsonSchemaType.String, Const = "no-store" },
    };

    private static OpenApiHeader StringHeader() => new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String } };

    private static OpenApiHeader RetryAfterHeader() => new()
    {
        Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1" },
    };

    public static void AddSchemas(OpenApiDocument document)
    {
        var schemas = document.Components!.Schemas!;

        static OpenApiSchema Str(int? min = null, int? max = null, string? pattern = null, string? format = null) => new()
        {
            Type = JsonSchemaType.String,
            MinLength = min,
            MaxLength = max,
            Pattern = pattern,
            Format = format,
        };

        static JsonNode Enum(string value) => JsonValue.Create(value)!;

        schemas["Role"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = AuthRoles.All.Select(Enum).ToList(),
        };
        schemas["Permission"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = AuthPermissions.DeclaredInContract.Order(StringComparer.Ordinal).Select(Enum).ToList(),
        };
        schemas["RefreshTokenValue"] = Str(43, 43, "^[A-Za-z0-9_-]{43}$");

        schemas["CurrentUser"] = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "userId", "userName", "displayName", "roles", "permissions", "mustChangePassword" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["userId"] = Str(format: "uuid"),
                ["userName"] = Str(pattern: "^[a-z0-9._-]{1,64}$"),
                ["displayName"] = Str(1, 100),
                ["roles"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    UniqueItems = true,
                    Items = new OpenApiSchemaReference("Role", document),
                },
                ["permissions"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    UniqueItems = true,
                    Items = new OpenApiSchemaReference("Permission", document),
                },
                ["mustChangePassword"] = new OpenApiSchema { Type = JsonSchemaType.Boolean },
            },
        };

        OpenApiSchema ClosedRequest(params (string Name, IOpenApiSchema Schema, bool Required)[] members) => new()
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Required = members.Where(m => m.Required).Select(m => m.Name).ToHashSet(),
            Properties = members.ToDictionary(m => m.Name, m => m.Schema),
        };

        const string UserNamePattern = "^[A-Za-z0-9._-]{1,64}$";
        schemas["LoginRequest"] = ClosedRequest(
            ("userName", Str(pattern: UserNamePattern), true),
            ("password", Str(1, 128), true));
        schemas["TokenRequest"] = ClosedRequest(
            ("userName", Str(pattern: UserNamePattern), true),
            ("password", Str(1, 128), true),
            ("deviceLabel", Str(1, 100), false));
        schemas["RefreshRequest"] = ClosedRequest(("refreshToken", new OpenApiSchemaReference("RefreshTokenValue", document), true));
        schemas["RevokeRequest"] = ClosedRequest(("refreshToken", new OpenApiSchemaReference("RefreshTokenValue", document), true));

        schemas["TokenResponse"] = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "tokenType", "accessToken", "accessTokenExpiresAt", "refreshToken", "refreshTokenExpiresAt", "user" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["tokenType"] = new OpenApiSchema { Type = JsonSchemaType.String, Const = "Bearer" },
                ["accessToken"] = Str(),
                ["accessTokenExpiresAt"] = Str(format: "date-time"),
                ["refreshToken"] = new OpenApiSchemaReference("RefreshTokenValue", document),
                ["refreshTokenExpiresAt"] = Str(format: "date-time"),
                ["user"] = new OpenApiSchemaReference("CurrentUser", document),
            },
        };
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        operation.Tags = new HashSet<OpenApiTagReference> { new("Auth", document) };
        operation.Extensions = new Dictionary<string, IOpenApiExtension>();
        operation.RequestBody = null;
        operation.Responses = new OpenApiResponses();

        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        // Effective security: [] = anonymous; the two alternatives mirror the document-level requirement.
        operation.Security = id switch
        {
            AuthEndpoints.Logout => [Scheme("cookieAuth")],
            AuthEndpoints.GetCurrentUser or AuthEndpoints.ChangeOwnPassword => [Scheme("cookieAuth"), Scheme("bearerAuth")],
            _ => [],
        };

        operation.Parameters = new List<IOpenApiParameter>();
        if (id is AuthEndpoints.Login or AuthEndpoints.Logout)
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = AuthConstants.XsrfHeaderName,
                In = ParameterLocation.Header,
                Required = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength },
            });
        }

        if (id == AuthEndpoints.ChangeOwnPassword)
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = AuthConstants.XsrfHeaderName,
                In = ParameterLocation.Header,
                Required = false,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength },
            });
        }

        string? bodySchema = id switch
        {
            AuthEndpoints.ChangeOwnPassword => "ChangeOwnPasswordRequest",
            AuthEndpoints.Login => "LoginRequest",
            AuthEndpoints.IssueToken => "TokenRequest",
            AuthEndpoints.RefreshToken => "RefreshRequest",
            AuthEndpoints.RevokeToken => "RevokeRequest",
            _ => null,
        };
        if (bodySchema is not null)
        {
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = new OpenApiSchemaReference(bodySchema, document) },
                },
            };
        }

        var responses = operation.Responses;
        OpenApiResponse Json(string description, string schema, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new() { Schema = new OpenApiSchemaReference(schema, document) },
            },
        };

        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                [Problems.ContentType] = new() { Schema = new OpenApiSchemaReference("ProblemDetails", document) },
            },
        };

        OpenApiResponse NoBody(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
        };

        var noStore = ("Cache-Control", NoStoreHeader());
        var setCookie = ("Set-Cookie", StringHeader());
        var wwwAuthenticate = ("WWW-Authenticate", StringHeader());

        var validation = Problem("Invalid request body (auth bodies: malformed JSON, unknown/missing/null members, over 4096 bytes).");
        var credentials = Problem("Sign-in refused: INVALID_CREDENTIALS or ACCOUNT_DISABLED. Always WWW-Authenticate: Bearer.", wwwAuthenticate);
        var csrf = Problem("Antiforgery header missing, empty, oversized or invalid.");
        var unsupported = Problem("Content-Type is not application/json.");
        var rateLimited = Problem("Too many requests; wait Retry-After seconds.", ("Retry-After", RetryAfterHeader()));
        var unauthenticated = Problem("No valid session cookie or bearer token. Never a redirect.", wwwAuthenticate);
        var other = Problem("Unknown route, wrong method or unexpected failure.");

        switch (id)
        {
            case AuthEndpoints.GetCsrfToken:
                responses["204"] = NoBody("Antiforgery cookies set.", setCookie, noStore);
                responses["429"] = rateLimited;
                break;
            case AuthEndpoints.Login:
                responses["200"] = Json("Authenticated.", "CurrentUser", setCookie, noStore);
                responses["400"] = validation;
                responses["401"] = credentials;
                responses["403"] = csrf;
                responses["415"] = unsupported;
                responses["429"] = rateLimited;
                break;
            case AuthEndpoints.Logout:
                responses["204"] = NoBody("Session revoked.", setCookie, noStore);
                responses["401"] = unauthenticated;
                responses["403"] = csrf;
                break;
            case AuthEndpoints.IssueToken:
                responses["200"] = Json("Tokens issued.", "TokenResponse", noStore);
                responses["400"] = validation;
                responses["401"] = credentials;
                responses["415"] = unsupported;
                responses["429"] = rateLimited;
                break;
            case AuthEndpoints.RefreshToken:
                responses["200"] = Json("Tokens rotated.", "TokenResponse", noStore);
                responses["400"] = validation;
                responses["401"] = Problem("Refresh token invalid (REFRESH_TOKEN_INVALID).", wwwAuthenticate);
                responses["415"] = unsupported;
                responses["429"] = rateLimited;
                break;
            case AuthEndpoints.RevokeToken:
                responses["204"] = NoBody("Accepted.", noStore);
                responses["400"] = validation;
                responses["415"] = unsupported;
                responses["429"] = rateLimited;
                break;
            case AuthEndpoints.GetCurrentUser:
                responses["200"] = Json("The current user.", "CurrentUser", noStore);
                responses["401"] = unauthenticated;
                break;
            case AuthEndpoints.ChangeOwnPassword:
                responses["204"] = NoBody("Password changed; the other sessions of the user are revoked, the current one stays valid.", noStore);
                responses["400"] = new OpenApiResponse
                {
                    Description = "Invalid body, wrong currentPassword (VALIDATION_FAILED on currentPassword) or PASSWORD_REJECTED with reasons.",
                    Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = new OpenApiSchemaReference("PasswordRejectedProblem", document) } },
                };
                responses["401"] = unauthenticated;
                responses["403"] = csrf;
                responses["409"] = Problem("STALE_VERSION: the credentials changed between the password check and the write.");
                responses["415"] = unsupported;
                responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY).", ("Retry-After", RetryAfterHeader()));
                break;
        }

        responses["default"] = other;
    }
}
