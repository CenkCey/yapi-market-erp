using System.Text.RegularExpressions;

namespace YapiMarket.UnitTests.Architecture;

/// <summary>
/// ADR-056: the report code is read-only and independent of the write path. A source scan (like <see cref="WritePathArchitectureTests"/>) forbids the report files from
/// referencing the ledger, the threshold evaluators and the idempotency code, from opening a transaction or asking for a lock, and from writing.
/// </summary>
public class ReportReadOnlyArchitectureTests
{
    private static readonly string[] ReportFiles = ["Application/Stock/ReportModels.cs", "Infrastructure/Stock/ReportReadQueries.cs", "Api/Stock/ReportEndpoints.cs"];

    private static readonly Regex Forbidden = new(
        @"StockLedger|IStockLedger|Evaluator|ThresholdEvaluat|Idempotency|StoredResponse|BeginTransaction|TransactionScope|SaveChanges|ExecuteUpdate|ExecuteDelete|UPDLOCK|HOLDLOCK|TABLOCK|XLOCK|\b(?:INSERT|UPDATE|DELETE|MERGE)\s",
        RegexOptions.CultureInvariant);

    private static string SrcRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return Path.Combine(dir.FullName, "apps", "api", "src", "YapiMarket.");
            }
        }

        throw new FileNotFoundException("global.json not found above " + AppContext.BaseDirectory);
    }

    private static string Strip(string code) => Regex.Replace(code, @"(?m)^[ 	]*//.*$", string.Empty);

    private static string Read(string file)
    {
        var slash = file.IndexOf('/');
        return File.ReadAllText(SrcRoot() + file[..slash] + file[slash..].Replace('/', Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Report_code_does_not_reference_the_ledger_evaluators_idempotency_transactions_locks_or_writes()
    {
        foreach (var file in ReportFiles)
        {
            // strip only whole-line comments (they name what the code does NOT use); a "//" inside a string literal must survive
            var code = Strip(Read(file));
            Assert.DoesNotMatch(Forbidden, code);
        }
    }

    [Fact]
    public void Scan_is_not_vacuous_it_sees_the_files_and_rejects_samples()
    {
        Assert.Contains("SqlQueryRaw", Read("Infrastructure/Stock/ReportReadQueries.cs"));
        Assert.Contains("IReportReadQueries", Read("Api/Stock/ReportEndpoints.cs"));
        Assert.Matches(Forbidden, "await _ledger.PostAsync(StockLedger)");
        Assert.Matches(Forbidden, "new ThresholdEvaluator()");
        Assert.Matches(Forbidden, "IdempotencyRecords");
        Assert.Matches(Forbidden, "FROM Sales WITH (UPDLOCK)");
        Assert.Matches(Forbidden, "UPDATE dbo.Sales SET");
        // a forbidden word after "//" inside a string literal is still seen
        Assert.Contains("UPDATE", Strip("var s = \"//x UPDATE dbo.Sales SET\";"));
        Assert.DoesNotContain("UPDATE", Strip("    // does not UPDATE dbo.Sales"));
        Assert.DoesNotMatch(Forbidden, "SELECT SUM(l.[Quantity]) FROM [dbo].[SaleLines]");
    }
}
