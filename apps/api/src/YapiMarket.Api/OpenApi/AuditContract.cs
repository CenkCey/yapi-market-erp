using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Audit;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Audit;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>Runtime OpenAPI shape of <c>listAuditEvents</c> (contract 0.5.20, ADR-055), compared against docs/contracts/openapi.yaml by the conformance test.</summary>
internal static class AuditContract
{
    public static bool IsAuditOperation(string? operationId) => operationId == AuditEndpoints.ListAuditEvents;

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        s["AuditEventType"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = Enum.GetNames<AuditEventType>().Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
        };
        s["AuditChange"] = Obj(["field", "old", "new"],
            ("field", Str(1, AuditChange.MaxFieldLength)), ("old", Nullable(Str())), ("new", Nullable(Str())));
        s["AuditEvent"] = Obj(["id", "occurredAt", "eventType", "entityType", "entityId", "changes", "traceId", "actor"],
            ("id", Int("int64", "1", "9007199254740991")), ("occurredAt", Str(format: "date-time")), ("eventType", Ref(document, "AuditEventType")),
            ("entityType", Str(1, AuditEventFilter.MaxEntityTypeLength)), ("entityId", Str(1, AuditEventFilter.MaxEntityIdLength)),
            ("changes", new OpenApiSchema { Type = JsonSchemaType.Array, Items = Ref(document, "AuditChange") }),
            ("traceId", Nullable(Str(1, 64))), ("actor", Nullable(Ref(document, "UserSummary"))));
        s["AuditEventPage"] = Obj(["items", "nextCursor"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = Ref(document, "AuditEvent") }),
            ("nextCursor", Nullable(Str(1, 512))));
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = Ref(document, "ProblemDetails") } },
        };

        OpenApiParameter Query(string name, IOpenApiSchema schema) => new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

        operation.Tags = new HashSet<OpenApiTagReference> { new("Audit", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(Permissions.AuditView)!)),
        };
        operation.Parameters = new List<IOpenApiParameter>
        {
            Query("cursor", Str(1, 512)),
            Query("pageSize", Int("int32", "1", "100")),
            Query("eventType", new OpenApiSchema { Type = JsonSchemaType.Array, Items = Ref(document, "AuditEventType") }),
            Query("entityType", Str(1, AuditEventFilter.MaxEntityTypeLength)),
            Query("entityId", Str(1, AuditEventFilter.MaxEntityIdLength)),
            Query("actorUserId", Str(format: "uuid")),
            Query("from", Str(format: "date-time")),
            Query("to", Str(format: "date-time")),
        };
        operation.RequestBody = null;
        operation.Responses = new OpenApiResponses
        {
            ["200"] = new OpenApiResponse
            {
                Description = "One page of audit events (possibly empty), newest first.",
                Headers = new Dictionary<string, IOpenApiHeader> { ["Cache-Control"] = AuthContract.NoStoreHeader() },
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = Ref(document, "AuditEventPage") } },
            },
            ["400"] = Problem("Invalid query parameter or cursor (VALIDATION_FAILED)."),
            ["401"] = Problem("No valid session cookie or bearer token. Never a redirect.", ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } })),
            ["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN). Never a redirect."),
            ["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR)."),
        };
    }
}
