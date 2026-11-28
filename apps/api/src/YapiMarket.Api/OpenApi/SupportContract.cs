using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Api.Support;
using YapiMarket.Domain.Support;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the support operations of contract 0.5.23 (ADR-057 P2) and their schemas, compared against docs/contracts/openapi.yaml
/// by the conformance test. Same technique as <see cref="UserContract"/>.
/// </summary>
internal static class SupportContract
{
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";
    internal const string AppVersionPattern = @"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$";
    internal const string RoutePattern = "^/[A-Za-z0-9._~:@!$&'()*+,;=%/-]{0,199}$";
    internal const string TraceIdPattern = "^[A-Za-z0-9._:-]{1,64}$";

    private static readonly HashSet<string> Operations =
    [
        SupportEndpoints.CreateSupportRequest, SupportEndpoints.ListSupportRequests, SupportEndpoints.GetSupportRequest,
        SupportEndpoints.AddSupportMessage, SupportEndpoints.CloseSupportRequest, SupportEndpoints.ListSupportActions,
    ];

    public static bool IsSupportOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static OpenApiSchema EnumOf(IEnumerable<string> values) =>
        new() { Type = JsonSchemaType.String, Enum = values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList() };

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        static OpenApiSchema Closed(OpenApiSchema schema)
        {
            schema.AdditionalPropertiesAllowed = false;
            return schema;
        }

        OpenApiSchema List(string item) => new() { Type = JsonSchemaType.Array, Items = R(item) };
        var bool_ = new OpenApiSchema { Type = JsonSchemaType.Boolean };

        s["SupportCategory"] = EnumOf(SupportVocabulary.Categories);
        s["SupportPriority"] = EnumOf(SupportVocabulary.Priorities);
        s["SupportStatus"] = EnumOf(SupportVocabulary.Statuses);
        s["SupportClientChannel"] = EnumOf(SupportVocabulary.Channels);
        s["SupportRealm"] = EnumOf([SupportVocabulary.RealmCompany, SupportVocabulary.RealmPlatform]);
        s["SupportEventType"] = EnumOf(SupportVocabulary.EventTypes);

        s["CreateSupportRequestRequest"] = Closed(Obj(["category", "title", "body", "clientChannel"],
            ("category", R("SupportCategory")), ("priority", R("SupportPriority")), ("title", Str(1, SupportRules.TitleMaxLength)),
            ("body", Str(1, SupportRules.BodyMaxLength)), ("clientChannel", R("SupportClientChannel")),
            ("appVersion", Str(1, SupportRules.AppVersionMaxLength, AppVersionPattern)), ("route", Str(1, SupportRules.RouteMaxLength, RoutePattern)),
            ("lastTraceId", Str(1, SupportRules.TraceIdMaxLength, TraceIdPattern))));
        s["AddSupportMessageRequest"] = Closed(Obj(["body"],
            ("body", Str(1, SupportRules.BodyMaxLength)), ("lastTraceId", Str(1, SupportRules.TraceIdMaxLength, TraceIdPattern))));

        s["SupportMessage"] = Obj(["messageId", "authorRealm", "authorDisplayName", "isOwn", "body", "createdAt"],
            ("messageId", Int("int64", "1", "9007199254740991")), ("authorRealm", R("SupportRealm")), ("authorDisplayName", Str(1, 200)),
            ("isOwn", bool_), ("body", Str(1, SupportRules.BodyMaxLength)), ("createdAt", Str(format: "date-time")));
        s["SupportEvent"] = Obj(["eventId", "eventType", "fromStatus", "toStatus", "actorRealm", "actorDisplayName", "traceId", "occurredAt"],
            ("eventId", Int("int64", "1", "9007199254740991")), ("eventType", R("SupportEventType")), ("fromStatus", Nullable(R("SupportStatus"))),
            ("toStatus", Nullable(R("SupportStatus"))), ("actorRealm", R("SupportRealm")), ("actorDisplayName", Str(1, 200)),
            ("traceId", Nullable(Str(1, SupportRules.TraceIdMaxLength))), ("occurredAt", Str(format: "date-time")));

        (string, IOpenApiSchema)[] summary =
        [
            ("supportRequestId", Str(format: "uuid")), ("number", Int("int32", "1", "2147483647")), ("category", R("SupportCategory")), ("priority", R("SupportPriority")),
            ("title", Str(1, SupportRules.TitleMaxLength)), ("status", R("SupportStatus")), ("requesterDisplayName", Str(1, 200)), ("isOwn", bool_),
            ("createdAt", Str(format: "date-time")), ("updatedAt", Str(format: "date-time")), ("etag", R("EntityTag")),
        ];
        s["SupportRequestSummary"] = Obj(summary.Select(p => p.Item1).ToArray(), summary);
        (string, IOpenApiSchema)[] detail =
        [
            .. summary, ("clientChannel", R("SupportClientChannel")), ("appVersion", Nullable(Str(1, SupportRules.AppVersionMaxLength))),
            ("route", Nullable(Str(1, SupportRules.RouteMaxLength))), ("lastTraceId", Nullable(Str(1, SupportRules.TraceIdMaxLength))),
            ("messages", List("SupportMessage")), ("events", List("SupportEvent")),
        ];
        s["SupportRequestDetail"] = Obj(detail.Select(p => p.Item1).ToArray(), detail);
        s["SupportRequestPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", List("SupportRequestSummary")), ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));
        s["SupportAction"] = Obj(
            ["eventId", "supportRequestId", "number", "title", "eventType", "fromStatus", "toStatus", "actorRealm", "actorDisplayName", "traceId", "occurredAt"],
            ("eventId", Int("int64", "1", "9007199254740991")), ("supportRequestId", Str(format: "uuid")), ("number", Int("int32", "1", "2147483647")),
            ("title", Str(1, SupportRules.TitleMaxLength)), ("eventType", R("SupportEventType")), ("fromStatus", Nullable(R("SupportStatus"))),
            ("toStatus", Nullable(R("SupportStatus"))), ("actorRealm", R("SupportRealm")), ("actorDisplayName", Str(1, 200)),
            ("traceId", Nullable(Str(1, SupportRules.TraceIdMaxLength))), ("occurredAt", Str(format: "date-time")));
        s["SupportActionPage"] = Obj(["items", "nextCursor"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = R("SupportAction") }), ("nextCursor", Nullable(Str(1, 512))));
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var list = id == SupportEndpoints.ListSupportRequests;
        var actions = id == SupportEndpoints.ListSupportActions;
        var create = id == SupportEndpoints.CreateSupportRequest;
        var message = id == SupportEndpoints.AddSupportMessage;
        var close = id == SupportEndpoints.CloseSupportRequest;
        var write = create || message || close;
        var bodySchema = create ? "CreateSupportRequestRequest" : message ? "AddSupportMessageRequest" : null;
        var transactional = write;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Support", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(actions ? Permissions.SupportViewAll : Permissions.SupportSubmit)!)),
        };

        var parameters = new List<IOpenApiParameter>();
        if (!list && !create && !actions)
        {
            parameters.Add(new OpenApiParameter { Name = SupportEndpoints.PathName, In = ParameterLocation.Path, Required = true, Schema = Str(format: "uuid") });
        }

        if (write) parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        if (close) parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        if (list || actions)
        {
            if (actions) parameters.Add(Query("cursor", Str(1, 512)));
            else parameters.Add(Query("page", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "2147483647", Default = JsonValue.Create(1) }));
            parameters.Add(Query("pageSize", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "100", Default = JsonValue.Create(25) }));
        }

        if (list)
        {
            parameters.Add(Query("status", R("SupportStatus")));
            parameters.Add(Query("scope", EnumOf(["own", "all"])));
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
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = R("ProblemDetails") } },
        };

        var okHeaders = new List<(string, OpenApiHeader)> { ("Cache-Control", AuthContract.NoStoreHeader()) };
        if (write || id == SupportEndpoints.GetSupportRequest)
        {
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = Str(pattern: EtagPattern) }));
            if (create) okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        responses[create || message ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new() { Schema = R(list ? "SupportRequestPage" : actions ? "SupportActionPage" : "SupportRequestDetail") },
            },
        };

        var retryAfter = ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") });
        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.", ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Lacking the required permission (FORBIDDEN), invalid antiforgery token (CSRF_TOKEN_INVALID), PASSWORD_CHANGE_REQUIRED, or a reply to a request of another user (FORBIDDEN). Never a redirect.");
        if (!list && !create && !actions)
        {
            responses["404"] = Problem("The request does not exist or belongs to another user (NOT_FOUND).");
        }

        if (message || close)
        {
            responses["409"] = Problem("STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }

        if (write && bodySchema is not null) responses["415"] = Problem("The request Content-Type is not application/json.");
        if (close) responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
        if (create || message) responses["429"] = Problem("More than 10 requests or 60 messages in the last hour (RATE_LIMITED); wait Retry-After seconds.", retryAfter);
        if (transactional) responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.", retryAfter);

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
