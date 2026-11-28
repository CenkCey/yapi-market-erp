using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>
/// Validates a REAL response body against a component schema of the approved docs/contracts/openapi.yaml (review gap of the ADR-049 S1 review: the conformance test
/// compares documents, not bodies). Supports what the contract uses: $ref, oneOf (nullable), allOf, type, required, properties, items, enum, pattern, length and
/// numeric bounds. Unknown members are allowed (the response schemas are open objects) unless the schema says <c>additionalProperties: false</c>.
/// </summary>
public static class SchemaCheck
{
    private static JsonNode? _contract;

    public static async Task<JsonNode> ContractAsync() =>
        _contract ??= await OpenApiSemantics.LoadAsync(await File.ReadAllTextAsync(ContractConformanceTests.FindContractPath()), "yaml");

    /// <summary>Returns the violations of <paramref name="body"/> against <c>components.schemas.{schemaName}</c>; empty = valid.</summary>
    public static async Task<IReadOnlyList<string>> ValidateAsync(string schemaName, string body)
    {
        var contract = await ContractAsync();
        var errors = new List<string>();
        var schema = contract["components"]!["schemas"]![schemaName] ?? throw new InvalidOperationException("Unknown schema " + schemaName);
        Check(contract, schema, JsonNode.Parse(body), "$", errors);
        return errors;
    }

    private static JsonNode Resolve(JsonNode contract, JsonNode schema)
    {
        while (schema is JsonObject o && o["$ref"] is JsonNode r)
        {
            schema = contract;
            foreach (var part in r.GetValue<string>().TrimStart('#', '/').Split('/'))
            {
                schema = schema[part]!;
            }
        }

        return schema;
    }

    private static void Check(JsonNode contract, JsonNode rawSchema, JsonNode? value, string path, List<string> errors)
    {
        var schema = Resolve(contract, rawSchema);
        if (schema is not JsonObject s)
        {
            return;
        }

        if (s["oneOf"] is JsonArray one)
        {
            var passes = one.Count(option =>
            {
                var attempt = new List<string>();
                Check(contract, option!, value, path, attempt);
                return attempt.Count == 0;
            });
            if (passes != 1)
            {
                errors.Add($"{path}: matches {passes} of {one.Count} oneOf options");
            }

            return;
        }

        if (s["allOf"] is JsonArray all)
        {
            foreach (var part in all)
            {
                Check(contract, part!, value, path, errors);
            }
        }

        var types = s["type"] switch
        {
            JsonValue v => [v.GetValue<string>()],
            JsonArray a => a.Select(x => x!.GetValue<string>()).ToArray(),
            _ => Array.Empty<string>(),
        };
        if (types.Length > 0 && !types.Any(t => IsType(t, value)))
        {
            errors.Add($"{path}: expected {string.Join("|", types)} but was {Describe(value)}");
            return;
        }

        if (value is null)
        {
            return;
        }

        if (s["enum"] is JsonArray values && !values.Any(e => e?.ToJsonString() == value.ToJsonString()))
        {
            errors.Add($"{path}: {value.ToJsonString()} is not in the enum");
        }

        if (value is JsonValue scalar)
        {
            if (scalar.TryGetValue<string>(out var text))
            {
                if (s["pattern"] is JsonNode p && !Regex.IsMatch(text, p.GetValue<string>()))
                {
                    errors.Add($"{path}: '{text}' does not match {p.GetValue<string>()}");
                }

                if (s["minLength"] is JsonNode min && text.Length < min.GetValue<int>()) errors.Add($"{path}: shorter than {min}");
                if (s["maxLength"] is JsonNode max && text.Length > max.GetValue<int>()) errors.Add($"{path}: longer than {max}");
            }
            else if (scalar.TryGetValue<decimal>(out var number))
            {
                if (s["minimum"] is JsonNode lo && number < Convert.ToDecimal(lo.ToJsonString().Trim('"'), System.Globalization.CultureInfo.InvariantCulture)) errors.Add($"{path}: below {lo}");
                if (s["maximum"] is JsonNode hi && number > Convert.ToDecimal(hi.ToJsonString().Trim('"'), System.Globalization.CultureInfo.InvariantCulture)) errors.Add($"{path}: above {hi}");
            }
        }

        if (value is JsonObject obj)
        {
            if (s["required"] is JsonArray required)
            {
                foreach (var key in required.Select(r => r!.GetValue<string>()).Where(k => !obj.ContainsKey(k)))
                {
                    errors.Add($"{path}: required member '{key}' is missing");
                }
            }

            if (s["properties"] is JsonObject props)
            {
                foreach (var (name, child) in obj)
                {
                    if (props[name] is JsonNode propertySchema)
                    {
                        Check(contract, propertySchema, child, $"{path}.{name}", errors);
                    }
                    else if (s["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var allowed) && !allowed)
                    {
                        errors.Add($"{path}: unknown member '{name}'");
                    }
                }
            }
        }

        if (value is JsonArray array && s["items"] is JsonNode items)
        {
            for (var i = 0; i < array.Count; i++)
            {
                Check(contract, items, array[i], $"{path}[{i}]", errors);
            }
        }
    }

    private static bool IsType(string type, JsonNode? value) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.TryGetValue<string>(out _),
        "boolean" => value is JsonValue v && v.TryGetValue<bool>(out _),
        "integer" => value is JsonValue v && v.TryGetValue<long>(out _),
        "number" => value is JsonValue v && v.TryGetValue<decimal>(out _),
        _ => true,
    };

    private static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        _ => value.ToJsonString(),
    };
}
