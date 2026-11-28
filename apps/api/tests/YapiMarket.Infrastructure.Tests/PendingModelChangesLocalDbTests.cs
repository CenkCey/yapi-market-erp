using Microsoft.EntityFrameworkCore;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>The EF model equals the last migration snapshot (same check as <c>dotnet ef migrations has-pending-model-changes</c>), so real Domain properties never drift from the schema.</summary>
[Trait("Category", "LocalDb")]
public sealed class PendingModelChangesLocalDbTests
{
    [Fact]
    public async Task The_model_has_no_changes_that_a_migration_would_have_to_add()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: TestContext.Current.CancellationToken);
        await using var ctx = db.CreateContext();

        Assert.False(ctx.Database.HasPendingModelChanges());
    }
}
