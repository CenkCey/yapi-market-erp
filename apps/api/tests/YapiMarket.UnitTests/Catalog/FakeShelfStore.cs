using System.Reflection;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>In-memory <see cref="ICatalogShelfStore"/>: shelves by id, one open assignment per variant, every call recorded in <see cref="Calls"/> (shared with the write-store fake to check lock order).</summary>
internal sealed class FakeShelfStore(List<string> calls) : ICatalogShelfStore
{
    private int _nextId = 100;

    public List<string> Calls { get; } = calls;
    public Dictionary<int, Shelf> Shelves { get; } = [];
    public int Version { get; set; } = 1;
    public HashSet<int> ShelvesWithActiveAssignments { get; } = [];
    public int? CurrentShelfId { get; set; }
    public bool CodeExists { get; set; }
    public CatalogSave NextSave { get; set; } = CatalogSave.Saved;
    public List<(int? ShelfId, DateTimeOffset At)> Replacements { get; } = [];
    public int Added { get; private set; }

    public static EntityTag Tag(int v) => EntityTag.TryParse($"\"v{v}\"", out var t) ? t : throw new InvalidOperationException();

    public Shelf AddShelf(string code, bool active = true)
    {
        var shelf = new Shelf(code, "name");
        if (!active) shelf.Deactivate();
        typeof(Shelf).GetProperty(nameof(Shelf.Id), BindingFlags.Public | BindingFlags.Instance)!.SetValue(shelf, _nextId++);
        Shelves[shelf.Id] = shelf;
        return shelf;
    }

    public Task<bool> ShelfExistsAsync(int shelfId, CancellationToken ct = default) => Task.FromResult(Shelves.ContainsKey(shelfId));

    public Task<bool> CodeTakenAsync(string code, int exceptShelfId, CancellationToken ct = default)
    {
        Calls.Add("CodeTaken");
        return Task.FromResult(CodeExists);
    }

    public Task<Versioned<Shelf>?> LockShelfAsync(int shelfId, CancellationToken ct = default)
    {
        Calls.Add("LockShelf");
        return Task.FromResult(Shelves.TryGetValue(shelfId, out var shelf) ? new Versioned<Shelf>(shelf, Tag(Version)) : null);
    }

    public Task<bool> HasActiveAssignmentsAsync(int shelfId, CancellationToken ct = default)
    {
        Calls.Add("HasActive");
        return Task.FromResult(ShelvesWithActiveAssignments.Contains(shelfId));
    }

    public Task<int?> GetCurrentShelfIdAsync(int variantId, CancellationToken ct = default) => Task.FromResult(CurrentShelfId);

    public Task ReplaceAssignmentAsync(int variantId, int? shelfId, DateTimeOffset now, CancellationToken ct = default)
    {
        Calls.Add("ReplaceAssignment");
        Replacements.Add((shelfId, now));
        return Task.CompletedTask;
    }

    public void Add(Shelf shelf)
    {
        Added++;
        typeof(Shelf).GetProperty(nameof(Shelf.Id), BindingFlags.Public | BindingFlags.Instance)!.SetValue(shelf, _nextId++);
        Shelves[shelf.Id] = shelf;
    }

    public Task<CatalogSave> SaveAsync(CancellationToken ct = default) => Task.FromResult(NextSave);

    public EntityTag TagOf(Shelf shelf) => Tag(Version + 1);

    public Task<PagedResult<ShelfView>> ListAsync(ShelfListQuery query, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<ShelfAssignmentView>?> ListAssignmentsAsync(int variantId, CancellationToken ct = default) => throw new NotSupportedException();
}
