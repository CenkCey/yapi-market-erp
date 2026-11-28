using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Auth;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the user operations and <c>changeOwnPassword</c> of contract 0.5.21 (ADR-055 S2) and their schemas, compared
/// against docs/contracts/openapi.yaml by the conformance test. Same technique as <see cref="SupplierContract"/>.
/// </summary>
internal static class UserContract
{
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";

    private static readonly HashSet<string> Operations =
    [
        UserEndpoints.ListUsers, UserEndpoints.GetUser, UserEndpoints.CreateUser, UserEndpoints.UpdateUser, UserEndpoints.ReplaceUserRoles,
        UserEndpoints.DeactivateUser, UserEndpoints.ReactivateUser, UserEndpoints.ResetUserPassword, UserEndpoints.RevokeUserSessions,
    ];

    public static bool IsUserOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        static OpenApiSchema Closed(OpenApiSchema schema)
        {
            schema.AdditionalPropertiesAllowed = false;
            return schema;
        }

        static OpenApiSchema Enum(params string[] values) =>
            new() { Type = JsonSchemaType.String, Enum = values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList() };

        OpenApiSchema RoleSet(int? min) => new()
        {
            Type = JsonSchemaType.Array,
            UniqueItems = true,
            MinItems = min,
            MaxItems = min is null ? null : 5,
            Items = R("Role"),
        };

        var bool_ = new OpenApiSchema { Type = JsonSchemaType.Boolean };
        const string UserNamePattern = "^[A-Za-z0-9._-]{1,64}$";

        s["UserDetail"] = Obj(
            ["userId", "userName", "displayName", "roles", "isActive", "mustChangePassword", "createdAt", "deactivatedAt", "etag"],
            ("userId", Str(format: "uuid")), ("userName", Str(pattern: "^[a-z0-9._-]{1,64}$")), ("displayName", Str(1, 100)),
            ("roles", RoleSet(null)), ("isActive", bool_), ("mustChangePassword", bool_), ("createdAt", Str(format: "date-time")),
            ("deactivatedAt", Nullable(Str(format: "date-time"))), ("etag", R("EntityTag")));
        s["UserSort"] = Enum("userName", "-userName", "displayName", "-displayName", "createdAt", "-createdAt");
        s["UserPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("UserDetail") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));
        s["CreateUserRequest"] = Closed(Obj(["userName", "displayName", "roles", "initialPassword"],
            ("userName", Str(pattern: UserNamePattern)), ("displayName", Str(1, 100)), ("roles", RoleSet(1)), ("initialPassword", Str())));
        s["UpdateUserRequest"] = Closed(Obj(["displayName"], ("displayName", Str(1, 100))));
        s["ReplaceUserRolesRequest"] = Closed(Obj(["roles"], ("roles", RoleSet(1))));
        s["ResetUserPasswordRequest"] = Closed(Obj(["newPassword"], ("newPassword", Str())));
        s["ChangeOwnPasswordRequest"] = Closed(Obj(["currentPassword", "newPassword"], ("currentPassword", Str(1, 128)), ("newPassword", Str())));
        s["PasswordRejectionReason"] = Enum("TooShort", "TooLong", "TooCommon", "ContainsUserName", "SameAsCurrent");
        s["PasswordRejectedProblem"] = new OpenApiSchema
        {
            AllOf =
            [
                R("ProblemDetails"),
                Obj([], ("reasons", new OpenApiSchema { Type = JsonSchemaType.Array, UniqueItems = true, Items = R("PasswordRejectionReason") })),
            ],
        };
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var list = id == UserEndpoints.ListUsers;
        var read = id is UserEndpoints.ListUsers or UserEndpoints.GetUser;
        var create = id == UserEndpoints.CreateUser;
        var ifMatch = id is UserEndpoints.UpdateUser or UserEndpoints.ReplaceUserRoles or UserEndpoints.DeactivateUser or UserEndpoints.ReactivateUser;
        var noContent = id == UserEndpoints.RevokeUserSessions;
        var bodySchema = id switch
        {
            UserEndpoints.CreateUser => "CreateUserRequest",
            UserEndpoints.UpdateUser => "UpdateUserRequest",
            UserEndpoints.ReplaceUserRoles => "ReplaceUserRolesRequest",
            UserEndpoints.ResetUserPassword => "ResetUserPasswordRequest",
            _ => null,
        };
        var passwordProblem = id is UserEndpoints.CreateUser or UserEndpoints.ResetUserPassword;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Users", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(Permissions.UsersManage))),
        };

        var parameters = new List<IOpenApiParameter>();
        if (!list && !create)
        {
            parameters.Add(new OpenApiParameter { Name = "userId", In = ParameterLocation.Path, Required = true, Schema = Str(format: "uuid") });
        }

        if (!read) parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        if (ifMatch) parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        if (list)
        {
            parameters.Add(Query("page", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "2147483647", Default = JsonValue.Create(1) }));
            parameters.Add(Query("pageSize", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "100", Default = JsonValue.Create(25) }));
            parameters.Add(Query("sort", R("UserSort")));
            parameters.Add(Query("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }));
            parameters.Add(Query("role", R("Role")));
            parameters.Add(Query("q", Str(1, 100)));
        }

        operation.Parameters = parameters;
        operation.RequestBody = bodySchema is null
            ? null
            : new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(bodySchema) } },
            };

        var responses = operation.Responses = new OpenApiResponses();
        OpenApiResponse Problem(string description, string schema = "ProblemDetails", params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = R(schema) } },
        };

        var okHeaders = new List<(string, OpenApiHeader)> { ("Cache-Control", AuthContract.NoStoreHeader()) };
        if (!list && !noContent)
        {
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = Str(pattern: EtagPattern) }));
            if (create) okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        responses[create ? "201" : noContent ? "204" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = noContent
                ? null
                : new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(list ? "UserPage" : "UserDetail") } },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED), or PASSWORD_REJECTED with reasons.", passwordProblem ? "PasswordRejectedProblem" : "ProblemDetails");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.", "ProblemDetails",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Lacking Users.Manage (FORBIDDEN), invalid antiforgery token (CSRF_TOKEN_INVALID) or PASSWORD_CHANGE_REQUIRED. Never a redirect.");
        if (!list && !create)
        {
            responses["404"] = Problem("The addressed user does not exist (NOT_FOUND).");
        }

        if (!read)
        {
            if (create || ifMatch)
            {
                responses["409"] = Problem("DUPLICATE_VALUE, STALE_VERSION, INVALID_STATE_TRANSITION, SELF_LOCKOUT or LAST_MANAGER (first failing check).");
            }

            if (bodySchema is not null) responses["415"] = Problem("The request Content-Type is not application/json.");
            if (ifMatch) responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.", "ProblemDetails",
                ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
