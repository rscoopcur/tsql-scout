using System.Text.Json;
using TsqlScout.Cli;
using TsqlScout.Output;
using TsqlScout.Services;
using Xunit;

namespace TsqlScout.Tests;

public class DiagnosticsTests
{
    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    public void PermissionContractsAreVersionAndScopeSpecific(int major)
    {
        var old = new Dictionary<string, string>
        {
            ["server.viewServerState"] = "granted",
            ["server.viewServerPerformanceState"] = "denied",
            ["database.viewDatabaseState"] = "granted",
            ["database.viewDefinition"] = "granted",
            ["database.viewDatabasePerformanceState"] = "denied",
            ["database.viewSecurityDefinition"] = "denied",
            ["database.showplan"] = "granted"
        };
        var permission = PermissionSupport.For(major, 3, old);
        Assert.Equal(major < 16 ? "granted" : "denied", permission.InstanceDiagnostics);
        Assert.Equal(major < 16 ? "granted" : "denied", permission.PartitionStatistics);
        Assert.Equal("granted", permission.EstimatedPlan);
        old["server.viewServerState"] = "denied";
        old["server.viewServerPerformanceState"] = "granted";
        old["database.viewDatabasePerformanceState"] = "granted";
        old["database.viewSecurityDefinition"] = "unknown";
        permission = PermissionSupport.For(major, 3, old);
        Assert.Equal(major < 16 ? "denied" : "granted", permission.InstanceDiagnostics);
        Assert.Equal(major < 16 ? "granted" : "unknown", permission.PartitionStatistics);
    }

    [Fact]
    public void UnsupportedEngineIsNotTreatedAsNoBlockers()
    {
        Assert.False(PermissionSupport.For(8, 3, new Dictionary<string, string>()).BoxedSqlServer);
        Assert.Equal("unavailable", PermissionSupport.For(16, 5, new Dictionary<string, string>()).InstanceDiagnostics);
        Assert.Equal("unknown", PermissionSupport.For(16, 3, new Dictionary<string, string>()).InstanceDiagnostics);
    }

    [Theory]
    [InlineData("doctor")]
    [InlineData("permissions")]
    [InlineData("server-info")]
    [InlineData("blocking")]
    [InlineData("slow-queries")]
    [InlineData("indexes")]
    [InlineData("missing-indexes")]
    [InlineData("table-size")]
    public void DiagnosticsRegisteredWithBoundedDefaults(string name)
    {
        var parsed = CommandLineParser.Parse([name, "--expect-server", "ACTUAL", "--expect-database", "Fixture"]).Command;
        Assert.Contains(name, Capabilities.CommandHelp.Keys);
        Assert.Equal(200, parsed.MaxRows);
        Assert.Equal(30, parsed.TimeoutSeconds);
        Assert.Equal("ACTUAL", parsed.ExpectedServer);
        Assert.Equal("Fixture", parsed.ExpectedDatabase);
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--connection-cache"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--max-rows", "1001"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--server", "other"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--database", "other"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--connection-string", "Server=one", "--database", "two"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--server", "one", "--database", "two", "--user", "reader"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--connection-string", ""]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--database", "one", "--database", "two", "--server", "server"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--server", "one", "--database", "two", "--user", "reader", "--password", "synthetic", "--integrated-security", "true"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse([name, "--timeout-seconds", "301"]));
    }

    [Fact]
    public void TableScopeIsStrictlyTwoPartAndOptional()
    {
        Assert.Equal("[alpha.beta].[x]]y]", CommandLineParser.Parse(["indexes", "[alpha.beta].[x]]y]"]).Command.ObjectName);
        Assert.Null(CommandLineParser.Parse(["table-size"]).Command.ObjectName);
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(["missing-indexes", "other.dbo.Table"]));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(["blocking", "dbo.Table"]));
    }

    [Fact]
    public void TargetVerificationFailsClosedForDifferentDatabaseOrActualServer()
    {
        var target = new DiagnosticTarget("alias", "A", "environment", "ACTUAL", null, "16.0.1",
            "Developer Edition", 16, 3, "A", 5, 160, "sql-login", null, "Mandatory", false, null, 23);
        DiagnosticService.VerifyTarget(target, "actual", "A");
        Assert.Throws<SqlServerToolException>(() => DiagnosticService.VerifyTarget(target, "other", "A"));
        Assert.Throws<SqlServerToolException>(() => DiagnosticService.VerifyTarget(target, null, "B"));
        Assert.Throws<SqlServerToolException>(() => DiagnosticService.VerifyTarget(target with { ActualDatabase = "a" }, null, null));
        DiagnosticService.VerifyTarget(target with { RequestedDatabase = null }, "ACTUAL", "A");
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT Id FROM dbo.Products WHERE Name='safe-data'")]
    [InlineData("WITH x AS (SELECT 1 AS Id) SELECT Id FROM x")]
    public void EstimatedPlanAllowsOnlyExistingReadOnlyPolicyAndSingleSelect(string query)
    {
        EstimatedPlan.Validate(query);
        Assert.Equal(query, CommandLineParser.Parse(["estimated-plan", "--sql", query]).Command.Sql);
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1\nSET SHOWPLAN_XML OFF")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("SELECT 1\nWAITFOR DELAY '00:00:01'")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Table1")]
    [InlineData("WITH x AS (SELECT 1 AS Id) DELETE FROM dbo.Table1")]
    [InlineData("SELECT 'unclosed")]
    [InlineData("SELECT 1; EXEC dbo.P")]
    [InlineData("SELECT * FROM LinkedServer.OtherDb.dbo.Table1")]
    [InlineData("SELECT * FROM OPENQUERY(LinkedServer, 'SELECT 1')")]
    [InlineData("SELECT NEXT VALUE FOR dbo.Sequence1")]
    [InlineData("SELECT @var = Id FROM dbo.Table1")]
    public void EstimatedPlanRejectsSideEffectsAndMalformedStatements(string query)
    {
        Assert.Throws<SqlServerToolException>(() => EstimatedPlan.Validate(query));
        Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(["estimated-plan", "--sql", query]));
    }

    [Fact]
    public void PlanSummaryDoesNotExposeRawStatementObjectsOrLiterals()
    {
        const string marker = "PRIVATE_SYNTHETIC_MARKER";
        var xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
             <BatchSequence><Batch><Statements>
              <StmtSimple StatementText="SELECT PRIVATE_SYNTHETIC_MARKER" StatementSubTreeCost="0.88" StatementEstRows="12">
                <QueryPlan>
                  <MissingIndexes><MissingIndexGroup><MissingIndex Table="[PRIVATE_SYNTHETIC_MARKER]"/></MissingIndexGroup></MissingIndexes>
                  <RelOp PhysicalOp="Index Seek"><IndexScan><Object Table="[PRIVATE_SYNTHETIC_MARKER]"/><Predicate>PRIVATE_SYNTHETIC_MARKER</Predicate></IndexScan></RelOp>
                  <RelOp PhysicalOp="Nested Loops"/>
                </QueryPlan>
              </StmtSimple>
             </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var summary = EstimatedPlan.Summarize(new StringReader(xml));
        Assert.Equal(1, summary.StatementCount);
        Assert.Equal(0.88, summary.EstimatedCost!.Value);
        Assert.Equal(12, summary.EstimatedRows!.Value);
        Assert.Equal(1, summary.MissingIndexCount);
        Assert.Equal(1, summary.PhysicalOperators["Index Seek"]);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(summary));
        Assert.Throws<System.Xml.XmlException>(() => EstimatedPlan.Summarize(new StringReader("<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///tmp/x'>]><x>&e;</x>")));
    }

    [Fact]
    public void MetadataSqlDoesNotAcquireQueryTextOrPlanXmlAndOldIndexCatalogIsCompatible()
    {
        foreach (var sql in new[] { DiagnosticService.BlockingSql, DiagnosticService.SlowQueriesSql,
            DiagnosticService.TableSizeSql, DiagnosticService.MissingIndexSql, DiagnosticService.BuildIndexesSql(9,false),
            DiagnosticService.BuildIndexesSql(16,true) })
        {
            Assert.DoesNotContain("dm_exec_sql_text", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dm_exec_query_plan", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("TOP (@take)", sql, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("has_filter", DiagnosticService.BuildIndexesSql(9,false), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dm_db_index_usage_stats", DiagnosticService.BuildIndexesSql(16,false), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(229, "denied")]
    [InlineData(262, "denied")]
    [InlineData(-2, "timeout")]
    [InlineData(18456, "unavailable")]
    public void FailureClassificationAvoidsRawSqlError(int number,string expected) =>
        Assert.Equal(expected, DiagnosticService.SqlFailureStatus(number));
}
