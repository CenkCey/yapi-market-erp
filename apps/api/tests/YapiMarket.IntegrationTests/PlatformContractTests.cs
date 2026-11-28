using YapiMarket.IntegrationTests.Support;
using YapiMarket.Platform.Api;

namespace YapiMarket.IntegrationTests;

/// <summary>docs/contracts/platform-openapi.yaml 0.1.0 names exactly the operations, cookie and error codes of the platform host (the host has no runtime OpenAPI document).</summary>
public sealed class PlatformContractTests
{
    [Fact]
    public async Task The_platform_contract_lists_exactly_the_thirteen_operations_the_cookie_the_header_and_the_error_codes_of_the_host()
    {
        var path = Path.Combine(Path.GetDirectoryName(ContractConformanceTests.FindContractPath())!, "platform-openapi.yaml");
        var doc = await OpenApiSemantics.LoadAsync(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), "yaml");
        Assert.Equal("0.4.0", doc["info"]!["version"]!.GetValue<string>());

        var operations = doc["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject().Select(m => (Path: p.Key, Method: m.Key, Id: m.Value!["operationId"]!.GetValue<string>()))).ToList();
        var prefix = PlatformConstants.Prefix + "/auth";
        var support = PlatformConstants.Prefix + "/support-requests";
        Assert.Equal(
            new[]
            {
                (prefix + "/csrf", "get", PlatformAuthEndpoints.GetCsrfToken), (prefix + "/login", "post", PlatformAuthEndpoints.Login), (prefix + "/logout", "post", PlatformAuthEndpoints.Logout),
                (prefix + "/me", "get", PlatformAuthEndpoints.GetCurrentPlatformUser), (prefix + "/password", "post", PlatformAuthEndpoints.ChangeOwnPassword),
                (prefix + "/mfa/verify", "post", PlatformAuthEndpoints.VerifyMfa), (prefix + "/mfa/enrollment", "post", PlatformAuthEndpoints.StartMfaEnrollment),
                (prefix + "/mfa/enrollment/confirm", "post", PlatformAuthEndpoints.ConfirmMfaEnrollment),
                (support, "get", PlatformSupportEndpoints.List), (support + "/{supportRequestId}", "get", PlatformSupportEndpoints.Get),
                (support + "/{supportRequestId}/messages", "post", PlatformSupportEndpoints.AddMessage), (support + "/{supportRequestId}/status", "post", PlatformSupportEndpoints.ChangeStatus),
                (support + "/{supportRequestId}/priority", "post", PlatformSupportEndpoints.ChangePriority),
            }.Order(),
            operations.Order());

        Assert.Equal(PlatformConstants.CookieName, doc["components"]!["securitySchemes"]!["cookieAuth"]!["name"]!.GetValue<string>());
        Assert.Equal(PlatformConstants.XsrfHeaderName, doc["components"]!["parameters"]!["XsrfHeader"]!["name"]!.GetValue<string>());
        var codes = doc["components"]!["schemas"]!["ErrorCode"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(PlatformErrorCodes.All.Order(), codes.Order());
        Assert.All(new[] { "MFA_ENROLLMENT_REQUIRED", "MFA_CHALLENGE_INVALID", "INVALID_MFA_CODE", "MFA_ALREADY_ENABLED", "MFA_ENROLLMENT_NOT_STARTED" }, c => { Assert.Contains(c, codes); Assert.Contains(c, PlatformErrorCodes.All); });

        // response status codes per operation (the ones the host tests exercise)
        var expected = new Dictionary<string, string[]>
        {
            [PlatformAuthEndpoints.GetCsrfToken] = ["204", "429", "default"],
            [PlatformAuthEndpoints.Login] = ["200", "202", "400", "401", "403", "415", "429", "default"],
            [PlatformAuthEndpoints.Logout] = ["204", "401", "403", "default"],
            [PlatformAuthEndpoints.GetCurrentPlatformUser] = ["200", "401", "default"],
            [PlatformAuthEndpoints.ChangeOwnPassword] = ["204", "400", "401", "403", "409", "415", "default"],
            [PlatformAuthEndpoints.VerifyMfa] = ["200", "400", "401", "403", "415", "429", "default"],
            [PlatformAuthEndpoints.StartMfaEnrollment] = ["200", "400", "401", "403", "409", "415", "429", "default"],
            [PlatformAuthEndpoints.ConfirmMfaEnrollment] = ["200", "400", "401", "403", "409", "415", "429", "default"],
            [PlatformSupportEndpoints.List] = ["200", "400", "401", "403", "default"],
            [PlatformSupportEndpoints.Get] = ["200", "400", "401", "403", "404", "default"],
            [PlatformSupportEndpoints.AddMessage] = ["201", "400", "401", "403", "404", "409", "415", "default"],
            [PlatformSupportEndpoints.ChangeStatus] = ["200", "400", "401", "403", "404", "409", "415", "428", "default"],
            [PlatformSupportEndpoints.ChangePriority] = ["200", "400", "401", "403", "404", "409", "415", "428", "default"],
        };
        foreach (var (_, item) in doc["paths"]!.AsObject())
        {
            foreach (var (_, op) in item!.AsObject())
            {
                var id = op!["operationId"]!.GetValue<string>();
                Assert.Equal(expected[id].Order(), op["responses"]!.AsObject().Select(r => r.Key).Order());
            }
        }

        // the password-rejection reasons the host can emit: the Domain policy reasons plus SameAsCurrent
        var reasons = doc["components"]!["schemas"]!["PasswordRejectedProblem"]!["allOf"]![1]!["properties"]!["reasons"]!["items"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.Equal(Enum.GetNames<YapiMarket.Domain.Auth.PasswordRejection>().Append("SameAsCurrent").Order(), reasons.Order());

        // ADR-057 MFA (0.4.0)
        var mfaSchemas = doc["components"]!["schemas"]!;
        Assert.Contains("mfaEnabled", mfaSchemas["PlatformUser"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "expiresInSeconds", "mfaRequired" }, mfaSchemas["MfaChallenge"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).Order());
        Assert.Equal(new[] { "algorithm", "digits", "manualKey", "otpauthUri", "period" }, mfaSchemas["MfaEnrollment"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).Order());
        Assert.Equal(new[] { "recoveryCodes" }, mfaSchemas["RecoveryCodes"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(10, mfaSchemas["RecoveryCodes"]!["properties"]!["recoveryCodes"]!["minItems"]!.GetValue<int>());
        Assert.Equal(new[] { "code", "recoveryCode" }, mfaSchemas["VerifyMfaRequest"]!["properties"]!.AsObject().Select(p => p.Key).Order());
        Assert.Equal(PlatformConstants.MfaCookieName, "__Host-ym_pmfa");
        Assert.Contains("__Host-ym_pmfa", doc["paths"]!["/api/platform/v1/auth/login"]!["post"]!["responses"]!["202"]!["description"]!.GetValue<string>());

        // ETag / If-Match / 428 and the support schemas (S3)
        var schemas = doc["components"]!["schemas"]!.AsObject();
        var parameters = doc["components"]!["parameters"]!;
        var ifMatch = parameters["IfMatchHeader"]!;
        Assert.Equal("If-Match", ifMatch["name"]!.GetValue<string>());
        Assert.Equal("header", ifMatch["in"]!.GetValue<string>());
        Assert.True(ifMatch["required"]!.GetValue<bool>());
        Assert.NotNull(doc["components"]!["headers"]!["ETag"]);
        Assert.Equal("428", doc["components"]!["responses"]!.AsObject().Select(r => r.Key).Contains("PreconditionRequired") ? "428" : "missing");
        foreach (var (_, item) in doc["paths"]!.AsObject())
        {
            foreach (var (_, op) in item!.AsObject())
            {
                var id = op!["operationId"]!.GetValue<string>();
                var refs = op["parameters"]?.AsArray().Select(p => p!["$ref"]?.GetValue<string>()).ToList() ?? [];
                var guarded = id is PlatformSupportEndpoints.ChangeStatus or PlatformSupportEndpoints.ChangePriority;
                Assert.Equal(guarded, refs.Contains("#/components/parameters/IfMatchHeader"));
                Assert.Equal(guarded, op["responses"]!.AsObject().ContainsKey("428"));
                Assert.Equal(id is PlatformSupportEndpoints.Get or PlatformSupportEndpoints.ChangeStatus or PlatformSupportEndpoints.ChangePriority or PlatformSupportEndpoints.AddMessage,
                    op["responses"]!.AsObject().Any(r => r.Value!["headers"]?["ETag"] is not null || r.Value!["$ref"] is null && r.Value["headers"]?.AsObject().ContainsKey("ETag") == true));
            }
        }

        Assert.Equal(YapiMarket.Domain.Support.SupportVocabulary.Statuses.Order(), schemas["SupportStatus"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Order());
        Assert.Equal(YapiMarket.Domain.Support.SupportVocabulary.Priorities.Order(), schemas["SupportPriority"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Order());
        Assert.Equal(new[] { "CLOSED", "CREATED", "PRIORITY_CHANGED", "STATUS_CHANGED" }, schemas["SupportEventType"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Order()); // VIEWED is never returned
        Assert.Equal(new[] { "body" }, schemas["AddMessageRequest"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "status" }, schemas["ChangeStatusRequest"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "priority" }, schemas["ChangePriorityRequest"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "items", "nextCursor" }, schemas["SupportRequestPage"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        var summaryKeys = schemas["SupportRequestSummary"]!["properties"]!.AsObject().Select(p => p.Key).ToList();
        Assert.DoesNotContain(summaryKeys, k => k.Contains("UserId", StringComparison.OrdinalIgnoreCase) || k.Contains("userName", StringComparison.OrdinalIgnoreCase) || k.Contains("email", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("fromPriority", schemas["SupportEvent"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("toPriority", schemas["SupportEvent"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        foreach (var name in new[] { "SupportMessage", "SupportEvent" })
        {
            Assert.DoesNotContain(schemas[name]!["properties"]!.AsObject().Select(p => p.Key), k => k.Contains("UserId", StringComparison.OrdinalIgnoreCase) || k.Contains("PlatformUser", StringComparison.OrdinalIgnoreCase));
        }
    }
}
