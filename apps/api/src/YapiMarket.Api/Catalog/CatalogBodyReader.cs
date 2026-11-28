using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Api.Catalog;

/// <summary>JSON kinds of the closed catalog bodies. <see cref="NullableInt"/> must be present (null is a value).</summary>
internal enum BodyKind
{
    Text,
    Int,
    NullableInt,

    /// <summary>A JSON string or null (must be present).</summary>
    NullableText,

    /// <summary>Like <see cref="NullableInt"/> but the member may be absent (read as null).</summary>
    NullableIntOptional,
    Bool,

    /// <summary>Array of <c>{optionId (int or null), value, isActive}</c>; required.</summary>
    OptionList,

    /// <summary>Like <see cref="OptionList"/> but the member may be absent (value stays null).</summary>
    OptionListOptional,

    /// <summary>Array of <c>{attributeDefinitionId (int), optionId (int or null), value (string or null)}</c> with at most 100 items; required.</summary>
    ValueList,

    /// <summary>Like <see cref="ValueList"/> but the member may be absent (value stays null).</summary>
    ValueListOptional,

    /// <summary>Array of <c>{supplierId (int), isDefault (bool)}</c>; required (ADR-050 S1).</summary>
    SupplierList,
}

/// <summary>
/// Result of reading a closed catalog body: <see cref="Readable"/> false = malformed JSON, not an object, duplicate member or over 65536 bytes (400
/// without <c>errors</c>). Otherwise <see cref="Errors"/> holds the SHAPE problems (unknown, missing or wrongly typed members); values are validated by the handlers.
/// </summary>
internal sealed record CatalogBody(bool Readable, IReadOnlyDictionary<string, object?> Values, Dictionary<string, string[]> Errors)
{
    public string Text(string name) => (string)Values[name]!;

    public int Int(string name) => (int)Values[name]!;

    public int? NullableInt(string name) => (int?)Values[name];

    public string? NullableText(string name) => (string?)Values[name];

    public int? OptionalNullableInt(string name) => Values.TryGetValue(name, out var v) ? (int?)v : null;

    public bool Bool(string name) => (bool)Values[name]!;

    public IReadOnlyList<AttributeValueInput>? AttributeValues(string name) => Values.TryGetValue(name, out var v) ? (IReadOnlyList<AttributeValueInput>?)v : null;

    public IReadOnlyList<VariantSupplierInput> Suppliers(string name) => (IReadOnlyList<VariantSupplierInput>)Values[name]!;

    public IReadOnlyList<AttributeOptionInput>? Options(string name) => Values.TryGetValue(name, out var v) ? (IReadOnlyList<AttributeOptionInput>?)v : null;
}

internal static class CatalogBodyReader
{
    public const int MaxBodyBytes = 65_536;

    /// <summary>Every member in <paramref name="members"/> is required (full replacement); anything else is "Unknown member.".</summary>
    public static async Task<CatalogBody> ReadAsync(HttpRequest request, params (string Name, BodyKind Kind)[] members)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request, MaxBodyBytes);
        if (bytes is null) return new CatalogBody(false, values, errors);

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new CatalogBody(false, values, errors);

            foreach (var member in doc.RootElement.EnumerateObject())
            {
                var spec = members.FirstOrDefault(m => m.Name == member.Name);
                if (spec.Name is null)
                {
                    errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                    continue;
                }

                var value = member.Value;
                switch (spec.Kind)
                {
                    case BodyKind.Text when value.ValueKind == JsonValueKind.String:
                        values[spec.Name] = value.GetString();
                        break;
                    case BodyKind.Int when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i):
                        values[spec.Name] = i;
                        break;
                    case BodyKind.NullableInt or BodyKind.NullableIntOptional when value.ValueKind == JsonValueKind.Null:
                        values[spec.Name] = null;
                        break;
                    case BodyKind.NullableInt or BodyKind.NullableIntOptional when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n):
                        values[spec.Name] = n;
                        break;
                    case BodyKind.NullableText when value.ValueKind is JsonValueKind.Null or JsonValueKind.String:
                        values[spec.Name] = value.GetString();
                        break;
                    case BodyKind.Bool when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        values[spec.Name] = value.GetBoolean();
                        break;
                    case BodyKind.OptionList or BodyKind.OptionListOptional when value.ValueKind == JsonValueKind.Array:
                        values[spec.Name] = ReadOptions(spec.Name, value, errors);
                        break;
                    case BodyKind.ValueList or BodyKind.ValueListOptional when value.ValueKind == JsonValueKind.Array:
                        values[spec.Name] = ReadValues(spec.Name, value, errors);
                        break;
                    case BodyKind.SupplierList when value.ValueKind == JsonValueKind.Array:
                        values[spec.Name] = ReadSuppliers(spec.Name, value, errors);
                        break;
                    default:
                        errors[spec.Name] = [spec.Kind switch
                        {
                            BodyKind.Text => $"{spec.Name} must be a string.",
                            BodyKind.NullableText => $"{spec.Name} must be a string or null.",
                            BodyKind.Bool => $"{spec.Name} must be a boolean.",
                            BodyKind.OptionList or BodyKind.OptionListOptional or BodyKind.ValueList or BodyKind.ValueListOptional or BodyKind.SupplierList => $"{spec.Name} must be an array.",
                            _ => $"{spec.Name} must be an integer.",
                        }];
                        break;
                }
            }

            foreach (var (name, kind) in members)
            {
                if (kind is not (BodyKind.OptionListOptional or BodyKind.ValueListOptional or BodyKind.NullableIntOptional) && !values.ContainsKey(name) && !errors.ContainsKey(name)) errors[name] = [$"{name} is required."];
            }

            return new CatalogBody(true, values, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return new CatalogBody(false, values, errors);
        }
    }

    private static List<VariantSupplierInput> ReadSuppliers(string member, JsonElement array, Dictionary<string, string[]> errors)
    {
        var items = new List<VariantSupplierInput>();
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            var prefix = $"{member}[{index++}]";
            if (element.ValueKind != JsonValueKind.Object)
            {
                errors[prefix] = ["Each supplier must be an object."];
                continue;
            }

            var supplierId = 0;
            var isDefault = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                seen.Add(property.Name);
                switch (property.Name)
                {
                    case "supplierId" when property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var id):
                        supplierId = id;
                        break;
                    case "isDefault" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        isDefault = property.Value.GetBoolean();
                        break;
                    case "supplierId" or "isDefault":
                        errors[$"{prefix}.{property.Name}"] = [$"{property.Name} has the wrong type."];
                        break;
                    default:
                        errors[$"{prefix}.{AuthRequestBody.SafeName(property.Name)}"] = ["Unknown member."];
                        break;
                }
            }

            foreach (var required in new[] { "supplierId", "isDefault" })
            {
                if (!seen.Contains(required)) errors[$"{prefix}.{required}"] = [$"{required} is required."];
            }

            items.Add(new VariantSupplierInput(supplierId, isDefault));
        }

        return items;
    }

    private static List<AttributeValueInput> ReadValues(string member, JsonElement array, Dictionary<string, string[]> errors)
    {
        var items = new List<AttributeValueInput>();
        if (array.GetArrayLength() > CatalogLimits.MaxVariantAttributeValues)
        {
            errors[member] = [$"{member} must contain at most {CatalogLimits.MaxVariantAttributeValues} items."];
            return items;
        }

        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            var prefix = $"{member}[{index++}]";
            if (element.ValueKind != JsonValueKind.Object)
            {
                errors[prefix] = ["Each value must be an object."];
                continue;
            }

            var definitionId = 0;
            int? optionId = null;
            string? value = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                seen.Add(property.Name);
                switch (property.Name)
                {
                    case "attributeDefinitionId" when property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var id):
                        definitionId = id;
                        break;
                    case "optionId" when property.Value.ValueKind == JsonValueKind.Null:
                    case "value" when property.Value.ValueKind == JsonValueKind.Null:
                        break;
                    case "optionId" when property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var option):
                        optionId = option;
                        break;
                    case "value" when property.Value.ValueKind == JsonValueKind.String:
                        value = property.Value.GetString();
                        break;
                    case "attributeDefinitionId" or "optionId" or "value":
                        errors[$"{prefix}.{property.Name}"] = [$"{property.Name} has the wrong type."];
                        break;
                    default:
                        errors[$"{prefix}.{AuthRequestBody.SafeName(property.Name)}"] = ["Unknown member."];
                        break;
                }
            }

            foreach (var required in new[] { "attributeDefinitionId", "optionId", "value" })
            {
                if (!seen.Contains(required)) errors[$"{prefix}.{required}"] = [$"{required} is required."];
            }

            items.Add(new AttributeValueInput(definitionId, optionId, value));
        }

        return items;
    }

    private static List<AttributeOptionInput> ReadOptions(string member, JsonElement array, Dictionary<string, string[]> errors)
    {
        var items = new List<AttributeOptionInput>();
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            var prefix = $"{member}[{index++}]";
            if (element.ValueKind != JsonValueKind.Object)
            {
                errors[prefix] = ["Each option must be an object."];
                continue;
            }

            int? optionId = null;
            string? value = null;
            bool? isActive = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                seen.Add(property.Name);
                switch (property.Name)
                {
                    case "optionId" when property.Value.ValueKind == JsonValueKind.Null:
                        break;
                    case "optionId" when property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var id):
                        optionId = id;
                        break;
                    case "value" when property.Value.ValueKind == JsonValueKind.String:
                        value = property.Value.GetString();
                        break;
                    case "isActive" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        isActive = property.Value.GetBoolean();
                        break;
                    case "optionId" or "value" or "isActive":
                        errors[$"{prefix}.{property.Name}"] = [$"{property.Name} has the wrong type."];
                        break;
                    default:
                        errors[$"{prefix}.{AuthRequestBody.SafeName(property.Name)}"] = ["Unknown member."];
                        break;
                }
            }

            foreach (var required in new[] { "optionId", "value", "isActive" })
            {
                if (!seen.Contains(required)) errors[$"{prefix}.{required}"] = [$"{required} is required."];
            }

            items.Add(new AttributeOptionInput(optionId, value ?? string.Empty, isActive ?? false));
        }

        return items;
    }
}
