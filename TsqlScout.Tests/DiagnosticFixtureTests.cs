using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Xunit;

namespace TsqlScout.Tests;

// Deliberately skipped (not a false green) unless the dedicated disposable SQL harness opts in.
public sealed class DisposableSqlFactAttribute : FactAttribute
{
    public DisposableSqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TSCOUT_FIXTURE_ISOLATED") != "YES")
            Skip = "Run scripts/test-diagnostics-fixture.sh against a fresh disposable SQL container.";
    }
}

public sealed class DiagnosticFixtureTests
{
    [DisposableSqlFact]
    public async Task TwoDatabasesTwoIdentitiesAndEstimatedPlanNeverExecutes()
    {
        var configured = Environment.GetEnvironmentVariable("TSCOUT_FIXTURE_ADMIN") ?? throw new InvalidOperationException("Missing fixture connection.");
        var builder = new SqlConnectionStringBuilder(configured) { Pooling = false, ConnectTimeout = 5 };
        // Deliberately refuse non-loopback targets or any non-master initial database.
        Assert.Matches(@"^127\.0\.0\.1,[0-9]{1,5}$", builder.DataSource);
        Assert.Equal("master", builder.InitialCatalog);
        Assert.Equal("sa", builder.UserID, ignoreCase:true);
        var cli = Environment.GetEnvironmentVariable("TSCOUT_FIXTURE_CLI") ?? throw new InvalidOperationException("Missing fixture CLI path.");
        Assert.True(Path.IsPathFullyQualified(cli) && File.Exists(cli));
        var suffix = Guid.NewGuid().ToString("N");
        var dbA = "ScoutA_" + suffix;
        var dbB = "ScoutB_" + suffix;
        var diagName = "ScoutDiag_" + suffix;
        var readerName = "ScoutReader_" + suffix;
        var diagPassword = "Scout!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "a1";
        var readerPassword = "Scout!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "a1";
        var marker = "PRIVATESCOUT_" + suffix;
        var localData = Path.Combine(Path.GetTempPath(), "scout-fixture-" + suffix);
        Directory.CreateDirectory(Path.Combine(localData, "TsqlScout"));
        var staleCacheFile = Path.Combine(localData, "TsqlScout", "tsql-scout.connection.json");
        var stale = JsonSerializer.Serialize(new { server = "invalid-fixture", database = "Invalid", password = marker });
        await File.WriteAllTextAsync(staleCacheFile, stale);

        await using var admin = new SqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        var major = Convert.ToInt32(await Scalar(admin, "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int);"));
        Assert.True(major is 15 or 16, "Live fixture must be SQL Server 2019 or 2022.");
        try
        {
            await Execute(admin, $"CREATE DATABASE [{dbA}]");
            await Execute(admin, $"CREATE DATABASE [{dbB}]");
            await Execute(admin, $"CREATE LOGIN [{diagName}] WITH PASSWORD='{diagPassword}', CHECK_POLICY=OFF");
            await Execute(admin, $"CREATE LOGIN [{readerName}] WITH PASSWORD='{readerPassword}', CHECK_POLICY=OFF");
            await Execute(admin, $"GRANT {(major >= 16 ? "VIEW SERVER PERFORMANCE STATE" : "VIEW SERVER STATE")} TO [{diagName}]");
            // The provider's server permission alone is not sufficient for database partition statistics.
            await using (var targetA = new SqlConnection(ForDatabase(builder, dbA).ConnectionString))
            await using (var targetB = new SqlConnection(ForDatabase(builder, dbB).ConnectionString))
            {
                await targetA.OpenAsync();
                await targetB.OpenAsync();
                foreach (var target in new[] { targetA, targetB })
                {
                    await Execute(target, $"""
                        CREATE USER [{diagName}] FOR LOGIN [{diagName}];
                        CREATE USER [{readerName}] FOR LOGIN [{readerName}];
                        CREATE TABLE dbo.Fixture(Id int NOT NULL PRIMARY KEY, Category int NOT NULL,
                            Payload varchar(100) NOT NULL);
                        INSERT dbo.Fixture VALUES (1,1,'not-a-number'),(2,2,'{marker}'),(3,3,'extra');
                        CREATE INDEX IX_Fixture_Category ON dbo.Fixture(Category) INCLUDE(Payload);
                        GRANT SELECT ON dbo.Fixture TO [{diagName}];
                        GRANT SELECT ON dbo.Fixture TO [{readerName}];
                        """);
                }
                await Execute(targetA, $"GRANT SHOWPLAN TO [{diagName}];");
                await Execute(targetA, $"GRANT {(major >= 16 ? "VIEW DATABASE PERFORMANCE STATE" : "VIEW DATABASE STATE")} TO [{diagName}];");
                await Execute(targetA, $"GRANT {(major >= 16 ? "VIEW SECURITY DEFINITION" : "VIEW DEFINITION")} TO [{diagName}];");
                // No SHOWPLAN or partition-statistics permissions granted in B.
            }
            var diagA = Login(builder, dbA, diagName, diagPassword);
            var diagB = Login(builder, dbB, diagName, diagPassword);
            var readerA = Login(builder, dbA, readerName, readerPassword);

            async Task<JsonElement> Run(string? connection, params string[] args)
            {
                var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                start.ArgumentList.Add(cli);
                foreach (var arg in args) start.ArgumentList.Add(arg);
                if (connection is null) start.Environment.Remove("TSCOUT_CONNECTION_STRING");
                else start.Environment["TSCOUT_CONNECTION_STRING"] = connection;
                start.Environment["XDG_DATA_HOME"] = localData;
                using var process = Process.Start(start) ?? throw new InvalidOperationException("CLI failed to start.");
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                try { await process.WaitForExitAsync(limit.Token); }
                catch (OperationCanceledException) { process.Kill(entireProcessTree:true); throw; }
                var content = await stdout;
                var error = await stderr;
                Assert.False(content.Contains(marker) || error.Contains(marker), "Synthetic private marker escaped a diagnostic.");
                Assert.False(content.Contains(diagPassword) || error.Contains(diagPassword) ||
                    content.Contains(readerPassword) || error.Contains(readerPassword) ||
                    content.Contains(builder.Password) || error.Contains(builder.Password), "Fixture credential escaped a diagnostic.");
                using var document = JsonDocument.Parse(content);
                return document.RootElement.Clone();
            }
            static JsonElement Data(JsonElement envelope) => envelope.GetProperty("data");
            static string? Status(JsonElement envelope)
            {
                Assert.True(envelope.GetProperty("success").GetBoolean(), envelope.GetRawText());
                return Data(envelope).GetProperty("Status").GetString();
            }

            var doctorA = await Run(diagA, "doctor", "--expect-database", dbA);
            Assert.True(doctorA.GetProperty("success").GetBoolean(), doctorA.GetRawText());
            Assert.Equal("connected", Status(doctorA));
            Assert.Equal(dbA, Data(doctorA).GetProperty("Target").GetProperty("ActualDatabase").GetString());
            Assert.Equal(major, Data(doctorA).GetProperty("Target").GetProperty("MajorVersion").GetInt32());
            var doctorB = await Run(diagB, "doctor", "--expect-database", dbB);
            Assert.True(doctorB.GetProperty("success").GetBoolean(), doctorB.GetRawText());
            Assert.Equal(dbB, Data(doctorB).GetProperty("Target").GetProperty("ActualDatabase").GetString());
            Assert.Equal("denied", Data(doctorB).GetProperty("Capabilities").GetProperty("EstimatedPlan").GetString());
            Assert.Equal("denied", Data(doctorB).GetProperty("Capabilities").GetProperty("PartitionStatistics").GetString());
            Assert.False((await Run(diagA, "doctor", "--expect-database", dbB)).GetProperty("success").GetBoolean());

            var unavailable = ForDatabase(builder, "NoSuch_" + suffix).ConnectionString;
            Assert.False((await Run(unavailable, "doctor")).GetProperty("success").GetBoolean());
            var staleLogin = new SqlConnectionStringBuilder(diagA) { Password = marker }.ConnectionString;
            Assert.False((await Run(staleLogin, "doctor")).GetProperty("success").GetBoolean());
            Assert.Equal(stale, await File.ReadAllTextAsync(staleCacheFile));
            var actualServer = Data(doctorA).GetProperty("Target").GetProperty("ActualServer").GetString()!;
            Assert.Equal("connected", Status(await Run(diagA, "doctor", "--expect-server", actualServer)));
            Assert.False((await Run(diagA, "doctor", "--expect-server", "Wrong_" + suffix)).GetProperty("success").GetBoolean());
            var connectedCapabilities = await Run(diagA, "capabilities", "--connected");
            Assert.Equal("granted", Data(connectedCapabilities).GetProperty("Permissions")
                .GetProperty(major >= 16 ? "server.viewServerPerformanceState" : "server.viewServerState").GetString());

            // Exercise the legacy cached profile read path with only disposable credentials.
            // No environment override, no migration or profile rewrite, accurate cache age/path.
            File.Delete(staleCacheFile);
            var legacyDir = Path.Combine(localData, "SqlServerMcp");
            Directory.CreateDirectory(legacyDir);
            var legacyFile = Path.Combine(legacyDir, "sqlserver-mcp.connection.json");
            var cached = JsonSerializer.Serialize(new { server = builder.DataSource, database = dbA,
                user = diagName, password = diagPassword, integratedSecurity = false, encrypt = true, trustServerCertificate = true });
            await File.WriteAllTextAsync(legacyFile, cached);
            var cachedDoctor = await Run(null, "doctor", "--expect-database", dbA);
            Assert.Equal("connected", Status(cachedDoctor));
            var cacheInfo = Data(cachedDoctor).GetProperty("Data");
            Assert.True(cacheInfo.GetProperty("UsedCache").GetBoolean());
            Assert.Equal(legacyFile, cacheInfo.GetProperty("CachePath").GetString());
            Assert.True(cacheInfo.GetProperty("CacheAgeSeconds").GetDouble() >= 0);
            Assert.False(File.Exists(staleCacheFile));
            Assert.True(string.Equals(cached, await File.ReadAllTextAsync(legacyFile), StringComparison.Ordinal),
                "Diagnostic modified the isolated cache.");

            var indexes = await Run(diagA, "indexes", "dbo.Fixture", "--max-rows", "20");
            Assert.Equal("observed", Status(indexes));
            Assert.Contains("IX_Fixture_Category", indexes.GetRawText());
            Assert.Equal("observed", Status(await Run(diagA, "table-size", "dbo.Fixture")));
            Assert.Equal("denied", Status(await Run(readerA, "table-size", "dbo.Fixture")));
            Assert.Equal("advisory", Status(await Run(diagA, "missing-indexes", "dbo.Fixture")));
            Assert.Equal("limited-visibility", Status(await Run(readerA, "missing-indexes")));
            Assert.Equal("missing-or-invisible", Status(await Run(diagA, "indexes", "dbo.NoSuchTable")));

            await using (var workloadA = new SqlConnection(diagA))
            await using (var workloadB = new SqlConnection(diagB))
            {
                await workloadA.OpenAsync();
                await workloadB.OpenAsync();
                await Scalar(workloadA, $"SELECT COUNT(*) FROM dbo.Fixture WHERE Payload='{marker}'");
                await Scalar(workloadB, $"SELECT SUM(Id) FROM dbo.Fixture WHERE Payload='{marker}'");
            }
            var slow = await Run(diagA, "slow-queries", "--max-rows", "20");
            Assert.Equal("observed", Status(slow));
            Assert.True(Data(slow).GetProperty("Data").GetProperty("RowCount").GetInt32() > 0);
            Assert.Equal("limited-visibility", Status(await Run(readerA, "slow-queries")));

            // Known lock wait: the scoped diagnostic identity must see the target request;
            // the ordinary reader must NOT turn its own-session visibility into "no blockers".
            await using (var blocker = new SqlConnection(ForDatabase(builder, dbA).ConnectionString))
            await using (var blocked = new SqlConnection(readerA))
            {
                await blocker.OpenAsync();
                await blocked.OpenAsync();
                await Execute(blocker, "BEGIN TRAN; UPDATE dbo.Fixture SET Payload='hold' WHERE Id=1;");
                await using var waiting = new SqlCommand("SELECT Payload FROM dbo.Fixture WHERE Id=1", blocked) { CommandTimeout = 40 };
                var pending = waiting.ExecuteScalarAsync();
                try
                {
                    var observed = false;
                    for (var attempt = 0; attempt < 25; attempt++)
                    {
                        observed = Convert.ToInt32(await Scalar(admin,
                            $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id={blocked.ServerProcessId} AND blocking_session_id={blocker.ServerProcessId}")) > 0;
                        if (observed) break;
                        await Task.Delay(200);
                    }
                    Assert.True(observed, "Fixture lock wait was not established.");
                    Assert.Equal("limited-visibility", Status(await Run(readerA, "blocking")));
                    var actual = await Run(diagA, "blocking");
                    Assert.Equal("observed", Status(actual));
                    Assert.Contains(Data(actual).GetProperty("Data").GetProperty("Rows").EnumerateArray(),
                        row => row[0].GetInt32() == blocked.ServerProcessId && row[1].GetInt32() == blocker.ServerProcessId);
                }
                finally
                {
                    await Execute(blocker, "ROLLBACK;");
                    await pending;
                }
            }

            // Actual execution would fail converting the row value; successful estimated
            // output therefore establishes that no SELECT result was evaluated.
            var plan = await Run(diagA, "estimated-plan", "--sql",
                $"SELECT CONVERT(int,Payload) FROM dbo.Fixture WHERE Id=1 AND Payload<>'{marker}'");
            Assert.Equal("estimated", Status(plan));
            Assert.True(Data(plan).GetProperty("Data").GetProperty("StatementCount").GetInt32() > 0);
            Assert.Equal("denied", Status(await Run(readerA, "estimated-plan", "--sql", "SELECT Id FROM dbo.Fixture")));
            var cross = await Run(diagA, "estimated-plan", "--sql", $"SELECT Id FROM [{dbB}].dbo.Fixture");
            Assert.Equal("denied", Status(cross));
            Assert.True((await Run(diagA, "run-query", "--sql", "SELECT 1 AS Result")).GetProperty("success").GetBoolean());

            // A schema lock prevents plan compilation. The bounded timeout must not
            // trigger execution fallback or poison a later ordinary connection.
            await using (var schemaLock = new SqlConnection(ForDatabase(builder, dbA).ConnectionString))
            {
                await schemaLock.OpenAsync();
                await Execute(schemaLock, "BEGIN TRAN; ALTER TABLE dbo.Fixture ADD TemporaryColumn int NULL;");
                try
                {
                    var timed = await Run(diagA, "estimated-plan", "--sql", "SELECT Id FROM dbo.Fixture",
                        "--timeout-seconds", "2");
                    if (timed.GetProperty("success").GetBoolean())
                        Assert.Equal("timeout", Status(timed));
                    else Assert.Contains("timeout", timed.GetProperty("error").GetProperty("type").GetString()!, StringComparison.OrdinalIgnoreCase);
                }
                finally { await Execute(schemaLock, "ROLLBACK;"); }
            }
            var after = await Run(diagA, "run-query", "--sql", "SELECT 1 AS Result");
            Assert.True(after.GetProperty("success").GetBoolean());
            Assert.Equal(1, Data(after).GetProperty("Rows")[0][0].GetInt32());
            Assert.False(File.Exists(staleCacheFile), "Diagnostic unexpectedly created a cache.");
            Assert.False((await File.ReadAllTextAsync(legacyFile)).Contains(marker), "Workload marker entered the fixture cache.");
        }
        finally
        {
            // Every identifier is generated by this test. Only delete its own disposable
            // fixture databases/logins. Never touch any pre-existing database or login.
            foreach (var db in new[] { dbA, dbB })
                await Execute(admin, $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
            foreach (var login in new[] { diagName, readerName })
                await Execute(admin, $"IF SUSER_ID('{login}') IS NOT NULL DROP LOGIN [{login}];");
            Directory.Delete(localData, recursive:true);
        }
    }

    private static SqlConnectionStringBuilder ForDatabase(SqlConnectionStringBuilder builder, string database) =>
        new(builder.ConnectionString) { InitialCatalog = database, Pooling = false };
    private static string Login(SqlConnectionStringBuilder builder, string database, string name, string password) =>
        new SqlConnectionStringBuilder(ForDatabase(builder, database).ConnectionString)
        { UserID = name, Password = password }.ConnectionString;
    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var query = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        await query.ExecuteNonQueryAsync();
    }
    private static async Task<object?> Scalar(SqlConnection connection, string sql)
    {
        await using var query = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        return await query.ExecuteScalarAsync();
    }
}
