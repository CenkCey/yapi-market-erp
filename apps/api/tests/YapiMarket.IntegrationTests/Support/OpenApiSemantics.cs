using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using Microsoft.OpenApi.YamlReader;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>
/// Semantic OpenAPI comparison per the ADR-034 clarification. Both documents (approved YAML, runtime JSON) are loaded through the same
/// Microsoft.OpenApi reader and re-serialized to one JSON shape, then flattened to "facts" (path -> value) with every $ref resolved.
/// Compared: paths and methods, operationIds, parameters (name, in, required, type, format, bounds, enum), response status codes,
/// media types and declared headers, schema properties / required / type / format / nullability / enum / pattern / length and numeric
/// bounds (recursively), and per-operation security. Ignored: descriptions, summaries, examples, tags, defaults and x-* extensions.
/// Nullability is normalised: oneOf [X, {type: null}], anyOf [...], type: [X, "null"] and nullable: true all mean "nullable X".
/// </summary>
public static class OpenApiSemantics
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    public static async Task<JsonNode> LoadAsync(string content, string format)
    {
        var settings = new OpenApiReaderSettings();
        settings.AddYamlReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var result = await OpenApiDocument.LoadAsync(stream, format, settings);
        if (result.Document is null || result.Diagnostic?.Errors.Count > 0)
        {
            throw new InvalidOperationException(
                "OpenAPI document could not be read: " + string.Join("; ", result.Diagnostic?.Errors.Select(e => e.Message) ?? []));
        }

        var json = await result.Document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1);
        var node = JsonNode.Parse(json)!;
        PreserveEmptyOperationSecurity(result.Document, node);
        return node;
    }

    /// <summary>
    /// The serializer drops an operation-level <c>security: []</c> (explicitly anonymous), which would make it indistinguishable from "missing =
    /// inherits the document requirement". Re-inserts it from the loaded model so effective security is compared (ADR-034 clarification).
    /// </summary>
    private static void PreserveEmptyOperationSecurity(OpenApiDocument document, JsonNode root)
    {
        foreach (var (path, item) in document.Paths)
        {
            if (item.Operations is null) continue;
            foreach (var (method, operation) in item.Operations)
            {
                if (operation.Security is { Count: 0 } && root["paths"]?[path]?[method.Method.ToLowerInvariant()] is JsonObject op && op["security"] is null)
                {
                    op["security"] = new JsonArray();
                }
            }
        }
    }

    /// <summary>Returns human-readable differences, each prefixed with its location. Empty means semantically equal.</summary>
    public static IReadOnlyList<string> Diff(JsonNode expected, JsonNode actual)
    {
        var e = Collect(expected);
        var a = Collect(actual);
        var diffs = new List<string>();
        foreach (var key in e.Keys.Union(a.Keys).Order(StringComparer.Ordinal))
        {
            var hasE = e.TryGetValue(key, out var ev);
            var hasA = a.TryGetValue(key, out var av);
            if (hasE && !hasA) diffs.Add($"{key}: contract has '{ev}', runtime has nothing");
            else if (!hasE && hasA) diffs.Add($"{key}: contract has nothing, runtime has '{av}'");
            else if (ev != av) diffs.Add($"{key}: contract '{ev}' != runtime '{av}'");
        }

        return diffs;
    }

    public static SortedDictionary<string, string> Collect(JsonNode root)
    {
        var facts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var ctx = new Ctx(root, facts);

        facts["security(document)"] = SecuritySignature(root["security"]);

        var schemes = root["components"]?["securitySchemes"] as JsonObject;
        if (schemes is not null)
        {
            foreach (var (name, node) in schemes)
            {
                var s = ctx.Resolve(node);
                foreach (var k in new[] { "type", "in", "name", "scheme" })
                {
                    if (s?[k] is { } v) facts[$"securityScheme[{name}].{k}"] = Text(v);
                }
            }
        }

        if (root["paths"] is JsonObject paths)
        {
            foreach (var (path, itemNode) in paths)
            {
                var item = ctx.Resolve(itemNode) as JsonObject;
                if (item is null) continue;
                foreach (var method in Methods)
                {
                    if (item[method] is JsonObject op)
                    {
                        CollectOperation(ctx, $"{method.ToUpperInvariant()} {path}", item, op, root);
                    }
                }
            }
        }

        return facts;
    }

    private static void CollectOperation(Ctx ctx, string prefix, JsonObject item, JsonObject op, JsonNode root)
    {
        ctx.Facts[prefix] = "present";
        ctx.Facts[$"{prefix} operationId"] = Text(op["operationId"]);
        ctx.Facts[$"{prefix} security"] = SecuritySignature(op["security"] ?? root["security"]);

        var parameters = new Dictionary<string, JsonNode>();
        foreach (var source in new[] { item["parameters"], op["parameters"] })
        {
            if (source is not JsonArray arr) continue;
            foreach (var p in arr)
            {
                var resolved = ctx.Resolve(p);
                if (resolved is null) continue;
                parameters[$"{Text(resolved["in"])}:{Text(resolved["name"])}"] = resolved;
            }
        }

        foreach (var (key, p) in parameters)
        {
            var pp = $"{prefix} param[{key}]";
            ctx.Facts[pp] = "present";
            ctx.Facts[$"{pp}.required"] = (key.StartsWith("path:") || p["required"]?.GetValue<bool>() == true).ToString().ToLowerInvariant();
            CollectSchema(ctx, $"{pp}.schema", p["schema"], []);
        }

        if (ctx.Resolve(op["requestBody"]) is JsonObject requestBody)
        {
            var bp = $"{prefix} requestBody";
            ctx.Facts[bp] = "present";
            ctx.Facts[$"{bp}.required"] = (requestBody["required"]?.GetValue<bool>() == true).ToString().ToLowerInvariant();
            if (requestBody["content"] is JsonObject bodyContent)
            {
                foreach (var (media, mnode) in bodyContent)
                {
                    ctx.Facts[$"{bp} content[{media}]"] = "present";
                    CollectSchema(ctx, $"{bp} content[{media}].schema", (mnode as JsonObject)?["schema"], []);
                }
            }
        }

        if (op["responses"] is JsonObject responses)
        {
            foreach (var (code, respNode) in responses)
            {
                var rp = $"{prefix} response[{code}]";
                ctx.Facts[rp] = "present";
                var resp = ctx.Resolve(respNode) as JsonObject;
                if (resp is null) continue;

                if (resp["headers"] is JsonObject headers)
                {
                    foreach (var (hname, hnode) in headers)
                    {
                        var hp = $"{rp} header[{hname.ToLowerInvariant()}]";
                        ctx.Facts[hp] = "present";
                        CollectSchema(ctx, hp + ".schema", (ctx.Resolve(hnode) as JsonObject)?["schema"], []);
                    }
                }

                if (resp["content"] is JsonObject content)
                {
                    foreach (var (media, mnode) in content)
                    {
                        var mp = $"{rp} content[{media}]";
                        ctx.Facts[mp] = "present";
                        CollectSchema(ctx, mp + ".schema", (mnode as JsonObject)?["schema"], []);
                    }
                }
            }
        }
    }

    private static string SecuritySignature(JsonNode? security)
    {
        if (security is not JsonArray arr) return "(none)";
        var reqs = arr.Select(r => string.Join("+", ((JsonObject)r!).Select(kv => kv.Key).Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal);
        return string.Join(" | ", reqs);
    }

    private static string Text(JsonNode? n)
    {
        if (n is null) return string.Empty;
        if (n is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return n.ToJsonString().Trim('"');
    }

    private static string Num(JsonNode n)
    {
        var raw = Text(n);
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d.ToString("G29", CultureInfo.InvariantCulture)
            : raw;
    }

    private static bool IsNullType(JsonNode? n) =>
        n is JsonObject o && o["type"] is { } t
        && (t is JsonValue ? Text(t) == "null" : t is JsonArray a && a.Count == 1 && Text(a[0]) == "null");

    private static void CollectSchema(Ctx ctx, string prefix, JsonNode? node, HashSet<string> stack)
    {
        if (node is null)
        {
            ctx.Facts[prefix] = "(no schema)";
            return;
        }

        if (node is JsonObject refObj && refObj["$ref"] is { } rf)
        {
            var name = Text(rf);
            if (!stack.Add(name))
            {
                ctx.Facts[prefix] = "(recursive " + name + ")";
                return;
            }

            CollectSchema(ctx, prefix, ctx.Resolve(node), stack);
            stack.Remove(name);
            return;
        }

        var schema = (JsonObject)node;
        var nullable = false;

        // oneOf / anyOf with a null member: nullable X. allOf (0.5.1 OpeningBalanceExistsProblem) is compared member by member, order-insensitive.
        foreach (var key in new[] { "oneOf", "anyOf", "allOf" })
        {
            if (schema[key] is JsonArray members)
            {
                var nonNull = members.Where(m => !IsNullType(ctx.Resolve(m))).ToList();
                if (nonNull.Count < members.Count) nullable = true;
                if (nonNull.Count == 1)
                {
                    CollectSchemaInner(ctx, prefix, nonNull[0]!, stack, nullable);
                    return;
                }

                var rendered = nonNull.Select(m =>
                {
                    var sub = new Ctx(ctx.Root, new SortedDictionary<string, string>(StringComparer.Ordinal));
                    CollectSchema(sub, "x", m, new HashSet<string>(stack));
                    return string.Join(";", sub.Facts.Select(kv => kv.Key + "=" + kv.Value));
                }).Order(StringComparer.Ordinal).ToList();
                for (var i = 0; i < rendered.Count; i++) ctx.Facts[$"{prefix}.{key}[{i}]"] = rendered[i];
                ctx.Facts[$"{prefix}.nullable"] = nullable.ToString().ToLowerInvariant();
                return;
            }
        }

        CollectSchemaInner(ctx, prefix, schema, stack, nullable);
    }

    private static void CollectSchemaInner(Ctx ctx, string prefix, JsonNode node, HashSet<string> stack, bool nullable)
    {
        if (node is JsonObject r && r["$ref"] is { } rf)
        {
            var name = Text(rf);
            if (!stack.Add(name))
            {
                ctx.Facts[prefix] = "(recursive " + name + ")";
                return;
            }

            var target = ctx.Resolve(node);
            // The referenced schema may itself carry nullability; keep the outer flag if set.
            var sub = new Ctx(ctx.Root, new SortedDictionary<string, string>(StringComparer.Ordinal));
            CollectSchema(sub, prefix, target, stack);
            foreach (var (k, v) in sub.Facts) ctx.Facts[k] = k == prefix + ".nullable" && nullable ? "true" : v;
            if (nullable) ctx.Facts[prefix + ".nullable"] = "true";
            stack.Remove(name);
            return;
        }

        var s = (JsonObject)node;

        // type: string | [X, "null"]
        string? type = null;
        if (s["type"] is JsonArray types)
        {
            var names = types.Select(Text).ToList();
            if (names.Remove("null")) nullable = true;
            type = string.Join("|", names.Order(StringComparer.Ordinal));
        }
        else if (s["type"] is { } t)
        {
            type = Text(t);
        }

        if (s["nullable"] is { } nb && Text(nb) == "true") nullable = true;

        ctx.Facts[$"{prefix}.nullable"] = nullable.ToString().ToLowerInvariant();
        if (type is not null) ctx.Facts[$"{prefix}.type"] = type;
        foreach (var k in new[] { "format", "pattern", "const" })
        {
            if (s[k] is { } v) ctx.Facts[$"{prefix}.{k}"] = Text(v);
        }

        foreach (var k in new[] { "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems" })
        {
            if (s[k] is { } v) ctx.Facts[$"{prefix}.{k}"] = Num(v);
        }

        if (s["enum"] is JsonArray en)
        {
            ctx.Facts[$"{prefix}.enum"] = string.Join("|", en.Select(Text).Order(StringComparer.Ordinal));
        }

        if (s["items"] is { } items) CollectSchema(ctx, prefix + "[]", items, stack);

        if (s["properties"] is JsonObject props)
        {
            ctx.Facts[$"{prefix}.properties"] = string.Join(",", props.Select(p => p.Key).Order(StringComparer.Ordinal));
            foreach (var (pname, pnode) in props) CollectSchema(ctx, $"{prefix}.{pname}", pnode, stack);
            var req = s["required"] is JsonArray ra ? ra.Select(Text).ToHashSet() : [];
            ctx.Facts[$"{prefix}.required"] = string.Join(",", req.Order(StringComparer.Ordinal));
        }
        else if (s["required"] is JsonArray ra2)
        {
            ctx.Facts[$"{prefix}.required"] = string.Join(",", ra2.Select(Text).Order(StringComparer.Ordinal));
        }

        if (s["additionalProperties"] is JsonObject ap) CollectSchema(ctx, prefix + "{*}", ap, stack);
        else if (s["additionalProperties"] is JsonValue apv && apv.TryGetValue<bool>(out var allowed)) ctx.Facts[$"{prefix}.additionalProperties"] = allowed.ToString().ToLowerInvariant();
        if (s["uniqueItems"] is { } ui) ctx.Facts[$"{prefix}.uniqueItems"] = Text(ui);
    }

    private sealed class Ctx(JsonNode root, SortedDictionary<string, string> facts)
    {
        public JsonNode Root { get; } = root;
        public SortedDictionary<string, string> Facts { get; } = facts;

        /// <summary>Resolves local "#/..." references repeatedly; returns the node itself when it is not a reference.</summary>
        public JsonNode? Resolve(JsonNode? node)
        {
            var guard = 0;
            while (node is JsonObject o && o["$ref"] is { } r && guard++ < 20)
            {
                var pointer = Text(r);
                if (!pointer.StartsWith("#/")) throw new InvalidOperationException("Only local references are supported: " + pointer);
                JsonNode? cur = Root;
                foreach (var part in pointer[2..].Split('/'))
                {
                    cur = cur?[part.Replace("~1", "/").Replace("~0", "~")];
                }

                node = cur;
            }

            return node;
        }
    }
}
