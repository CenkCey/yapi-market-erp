using System.Reflection;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3: the compiler-enforced separation of the vendor host from the company business code, both directions.</summary>
public class PlatformArchitectureTests
{
    private static readonly string[] CompanyAssemblies = ["YapiMarket.Application", "YapiMarket.Infrastructure", "YapiMarket.Api", "YapiMarket.TestSupport"];

    internal static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new FileNotFoundException("global.json not found above " + AppContext.BaseDirectory);
    }

    private static string Csproj(string project) => Path.Combine(Root(), "apps", "api", "src", project, project + ".csproj");

    private static string[] ProjectReferences(string project) =>
        XDocument.Load(Csproj(project)).Descendants("ProjectReference").Select(e => Path.GetFileNameWithoutExtension((string)e.Attribute("Include")!)).Order().ToArray();

    [Fact]
    public void Platform_Api_references_only_Domain_and_Platform_Infrastructure()
    {
        Assert.Equal(["YapiMarket.Domain", "YapiMarket.Platform.Infrastructure"], ProjectReferences("YapiMarket.Platform.Api"));
    }

    [Fact]
    public void Platform_Infrastructure_references_only_Domain()
    {
        Assert.Equal(["YapiMarket.Domain"], ProjectReferences("YapiMarket.Platform.Infrastructure"));
    }

    [Theory]
    [InlineData(typeof(CreatePlatformAdminCommand))]
    [InlineData(typeof(PlatformDbContext))]
    public void Platform_assemblies_do_not_reference_a_company_assembly(Type anchor)
    {
        var names = anchor.Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.Contains("YapiMarket.Domain", names);
        Assert.Empty(names.Intersect(CompanyAssemblies));
    }

    [Fact]
    public void Platform_Api_has_no_bearer_authentication_package_and_no_migrations_exist_in_Platform_Infrastructure()
    {
        Assert.DoesNotContain("JwtBearer", File.ReadAllText(Csproj("YapiMarket.Platform.Api")));
        Assert.False(Directory.Exists(Path.Combine(Root(), "apps", "api", "src", "YapiMarket.Platform.Infrastructure", "Migrations")));
        Assert.DoesNotContain(typeof(PlatformDbContext).Assembly.GetTypes(), t => typeof(Microsoft.EntityFrameworkCore.Migrations.Migration).IsAssignableFrom(t));
    }

    [Theory]
    [InlineData("YapiMarket.Application")]
    [InlineData("YapiMarket.Infrastructure")]
    [InlineData("YapiMarket.Api")]
    [InlineData("YapiMarket.Domain")]
    public void Company_projects_do_not_reference_the_platform_projects(string project)
    {
        Assert.DoesNotContain("Platform", File.ReadAllText(Csproj(project)));
    }

    [Fact]
    public void Domain_references_no_project()
    {
        Assert.Empty(ProjectReferences("YapiMarket.Domain"));
    }

    [Fact]
    public void The_platform_model_maps_only_platform_and_support_objects_and_never_a_company_user_id_column()
    {
        using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer("Server=unused;Database=unused").Options);
        var forbidden = new[] { "RequesterUserId", "AuthorUserId", "ActorUserId" };
        foreach (var entity in db.Model.GetEntityTypes())
        {
            Assert.Contains(entity.GetSchema() ?? entity.GetViewSchema(), new[] { "platform", "support" });
            Assert.DoesNotContain(entity.GetProperties().Select(p => p.Name), forbidden.Contains);
        }

        var writes = db.Model.FindEntityType(typeof(SupportRequestWrite))!.GetProperties().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["Id", "Priority", "Status", "UpdatedAt", "Version"], writes); // exactly the key and the four granted UPDATE columns
    }
}
