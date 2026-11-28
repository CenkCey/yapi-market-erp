using System.Text.RegularExpressions;

namespace YapiMarket.Domain.Catalog;

/// <summary>Kind of an attribute value (contract <c>AttributeType</c>: TEXT, NUMBER, BOOLEAN, OPTION).</summary>
public enum AttributeType
{
    Text = 1,
    Number = 2,
    Boolean = 3,
    Option = 4,
}

public static class AttributeTypes
{
    public static string ToWire(AttributeType type) => type switch
    {
        AttributeType.Text => "TEXT",
        AttributeType.Number => "NUMBER",
        AttributeType.Boolean => "BOOLEAN",
        AttributeType.Option => "OPTION",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static bool TryParse(string? wire, out AttributeType type)
    {
        type = wire switch
        {
            "TEXT" => AttributeType.Text,
            "NUMBER" => AttributeType.Number,
            "BOOLEAN" => AttributeType.Boolean,
            "OPTION" => AttributeType.Option,
            _ => 0,
        };
        return type != 0;
    }
}

/// <summary>One item of an option list as sent by the client: <see cref="OptionId"/> null = new option.</summary>
public sealed record AttributeOptionInput(int? OptionId, string Value, bool IsActive);

/// <summary>A selectable value of an OPTION attribute. Used options are deactivated, never deleted (ADR-047).</summary>
public class AttributeOption
{
    private AttributeOption() { } // EF Core

    internal AttributeOption(string value, bool isActive, int sortOrder)
    {
        Set(value, isActive, sortOrder);
    }

    public int Id { get; private set; }
    public int AttributeDefinitionId { get; private set; }
    public string Value { get; private set; } = null!;
    public bool IsActive { get; private set; }

    /// <summary>Display order (the array order of the last replace).</summary>
    public int SortOrder { get; private set; }

    internal void Set(string value, bool isActive, int sortOrder)
    {
        Value = Guard.RequiredText(value, CatalogLimits.AttributeOptionValueMaxLength, nameof(value));
        IsActive = isActive;
        SortOrder = sortOrder;
    }
}

/// <summary>Attribute definition of a category. <see cref="Key"/> is immutable; the ETag (rowversion, shadow) also covers the options.</summary>
public partial class AttributeDefinition
{
    private readonly List<AttributeOption> _options = [];

    private AttributeDefinition() { } // EF Core

    public AttributeDefinition(int categoryId, string key, string name, AttributeType type, bool isRequired)
    {
        CategoryId = Guard.PositiveId(categoryId, nameof(categoryId));
        Key = IsValidKey(key) ? key : throw new ArgumentException("Key must match ^[a-z][a-z0-9_]{0,49}$.", nameof(key));
        Name = Guard.RequiredText(name, CatalogLimits.AttributeNameMaxLength, nameof(name));
        Type = Defined(type);
        IsRequired = isRequired;
    }

    public int Id { get; private set; }
    public int CategoryId { get; private set; }
    public string Key { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public AttributeType Type { get; private set; }
    public bool IsRequired { get; private set; }

    /// <summary>In display order. Empty unless <see cref="Type"/> is <see cref="AttributeType.Option"/>.</summary>
    public IReadOnlyList<AttributeOption> Options => _options;

    public static bool IsValidKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    // \z, not $: in .NET `$` also matches before a trailing "\n".
    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,49}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    private static AttributeType Defined(AttributeType type) =>
        Enum.IsDefined(type) ? type : throw new ArgumentOutOfRangeException(nameof(type));

    /// <summary>Full replacement of name, type and required flag. Leaving type OPTION drops the options (the caller checked that no values exist).</summary>
    public void Update(string name, AttributeType type, bool isRequired)
    {
        Name = Guard.RequiredText(name, CatalogLimits.AttributeNameMaxLength, nameof(name));
        Type = Defined(type);
        IsRequired = isRequired;
        if (type != AttributeType.Option) _options.Clear();
    }

    /// <summary>Ids of existing options that the list <paramref name="items"/> would remove (the caller refuses when one is in use).</summary>
    public IReadOnlyList<int> OptionIdsRemovedBy(IReadOnlyList<AttributeOptionInput> items)
    {
        var kept = items.Where(i => i.OptionId is not null).Select(i => i.OptionId!.Value).ToHashSet();
        return _options.Where(o => !kept.Contains(o.Id)).Select(o => o.Id).ToList();
    }

    /// <summary>
    /// Replaces the complete option list (OPTION type only): existing ids are kept and updated, null ids are new, absent options are removed.
    /// Order of <paramref name="items"/> becomes the display order.
    /// </summary>
    public void ReplaceOptions(IReadOnlyList<AttributeOptionInput> items)
    {
        if (Type != AttributeType.Option) throw new InvalidOperationException("Only OPTION attributes have options.");
        if (items.Count > CatalogLimits.MaxAttributeOptions) throw new ArgumentException("Too many options.", nameof(items));

        var kept = items.Where(i => i.OptionId is not null).Select(i => i.OptionId!.Value).ToHashSet();
        if (!kept.All(id => _options.Any(o => o.Id == id))) throw new ArgumentException("Unknown option id.", nameof(items));
        _options.RemoveAll(o => !kept.Contains(o.Id));

        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.OptionId is { } id) _options.Single(o => o.Id == id).Set(item.Value, item.IsActive, index);
            else _options.Add(new AttributeOption(item.Value, item.IsActive, index));
        }

        _options.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
    }
}
