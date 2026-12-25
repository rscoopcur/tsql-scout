using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using TsqlScout.Cli;

namespace TsqlScout.Services;

internal sealed class DiagnosticService
{
    internal async Task<DiagnosticReport> ExecuteAsync(ParsedCommand command, ResolvedConnection resolved)
    {
        var limit = command.MaxRows ?? 200;
        var timeout = command.TimeoutSeconds ?? 30;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(command.CancellationToken);
        // One bounded operation, including connect and all permission/metadata probes.
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeout, 3600)));
        var cancellation = deadline.Token;
        var builder = new SqlConnectionStringBuilder(resolved.ConnectionString)
        {
            Pooling = false,
            ConnectTimeout = Math.Min(timeout, 120),
            ConnectRetryCount = 0,
            MultipleActiveResultSets = false,
            PersistSecurityInfo = false
        };
        if (string.IsNullOrWhiteSpace(builder.DataSource))
            throw new SqlServerToolException("No explicit SQL endpoint was resolved.", "TargetUnspecified");
        var doctor = command.Name is "doctor" or "permissions" or "server-info";
        if (!doctor && string.IsNullOrWhiteSpace(builder.InitialCatalog))
            throw new SqlServerToolException("Specify a database explicitly for this diagnostic.", "TargetUnspecified");

        // These diagnostic commands do not use a pooled or reused credential session, and
        // never save credentials or raw statements in the connection cache.
        await using var connection = new SqlConnection(builder.ConnectionString);
        var timer = Stopwatch.StartNew();
        try
        {
            await connection.OpenAsync(cancellation);
            var latency = timer.ElapsedMilliseconds;
            var target = await ReadTargetAsync(connection, builder, resolved.Source, latency, timeout, cancellation);
            VerifyTarget(target, command.ExpectedServer, command.ExpectedDatabase);
            var permissions = await ReadPermissionsAsync(connection, target, timeout, cancellation);
            var config = new DiagnosticConfiguration(command.DiagnosticCachePath,
                command.DiagnosticCacheModifiedUtc,
                command.DiagnosticCacheModifiedUtc is { } modified
                    ? Math.Max(0, (DateTimeOffset.UtcNow - modified).TotalSeconds) : null,
                resolved.Source is "cache" or "cli+cache", limit, timeout,
                "Diagnostics never save/migrate the connection cache. Timeout bounds the complete operation.");
            var support = PermissionSupport.For(target.MajorVersion, target.EngineEdition, permissions);
            DiagnosticReport Report(string status, string scope, string note, object? data = null) =>
                new(status, target, permissions, support, scope, DateTimeOffset.UtcNow, note, data);
            if (doctor)
            {
                return Report("connected", "verified-session",
                    "Actual server, instance and database come from the opened session; the configured endpoint can be a DNS alias or listener. Permission scope is not a guarantee of object visibility.",
                    config);
            }
            if (!support.BoxedSqlServer)
                return Report("unavailable", "selected-database", "This diagnostic currently supports boxed SQL Server only; no query was attempted.");

            if (command.Name is "blocking" or "slow-queries")
            {
                var scope = command.Name == "blocking" ? "selected-database requests; instance-level visibility"
                    : "cached completed statements compiled in selected database; instance-level visibility";
                if (target.MajorVersion < (command.Name == "slow-queries" ? 10 : 9))
                    return Report("unavailable", scope, "Engine version does not expose the required diagnostic metadata.");
                if (support.InstanceDiagnostics != "granted")
                    return Report(support.InstanceDiagnostics == "denied" ? "limited-visibility" : "unknown", scope,
                        "Effective instance permission is not proven. No DMV sample is treated as evidence of absence.");
                var result = await ReadRowsAsync(connection, command.Name == "blocking" ? BlockingSql : SlowQueriesSql,
                    limit, timeout, cancellation);
                return Report("observed", scope,
                    command.Name == "blocking"
                        ? "Point-in-time snapshot; zero rows means none observed in selected-database requests at this instant. Outside or sleeping blocker details are omitted."
                        : "Plan-cache snapshot, not current elapsed workload or a complete history. Elapsed and CPU are microseconds; reads are 8 KiB pages. Compilation database does not prove all referenced objects are local. No statement text or plan XML is fetched.",
                    result);
            }

            if (command.Name == "estimated-plan")
            {
                if (support.EstimatedPlan == "denied")
                    return Report("denied", "selected-session estimated plan",
                        "SHOWPLAN not granted for selected database; query was not submitted.");
                if (support.EstimatedPlan != "granted")
                    return Report("unknown", "selected-session estimated plan",
                        "SHOWPLAN permission could not be verified; query was not submitted.");
                try
                {
                    var result = await EstimatedPlan.ExecuteAsync(connection, command.Sql!, timeout, cancellation);
                    return Report("estimated", "selected-session estimated plan",
                        "Engine SHOWPLAN XML mode, no query executed. Estimates are not measured performance. Raw XML, SQL text, literals and referenced identifiers are withheld. Missing-index counts are advisory.",
                        result);
                }
                catch (SqlException ex)
                {
                    return Report(cancellation.IsCancellationRequested ? "timeout" : SqlFailureStatus(ex.Number), "selected-session estimated plan",
                        "Estimated plan unavailable or denied; no execution fallback. The isolated connection is closed.");
                }
                catch (SqlServerToolException ex) when (ex.ErrorType == "PlanUnavailable")
                {
                    return Report(cancellation.IsCancellationRequested ? "timeout" : "unavailable", "selected-session estimated plan",
                        "Engine did not return the expected estimated-plan result. No execution fallback.");
                }
                catch (System.Xml.XmlException)
                {
                    return Report(cancellation.IsCancellationRequested ? "timeout" : "unavailable", "selected-session estimated plan",
                        "Estimated plan exceeded the safe XML bound or could not be interpreted. No execution fallback.");
                }
            }

            QualifiedObjectName? table = command.ObjectName is null ? null : QualifiedObjectName.Parse(command.ObjectName);
            if (table is not null)
            {
                await using var lookup = new SqlCommand("""
                    SELECT COUNT(*) FROM sys.tables t
                    JOIN sys.schemas s ON s.schema_id=t.schema_id
                    WHERE s.name=@schema AND t.name=@table AND t.is_ms_shipped=0;
                    """, connection) { CommandTimeout = timeout };
                AddTable(lookup, table);
                if (Convert.ToInt32(await lookup.ExecuteScalarAsync(cancellation)) == 0)
                    return Report("missing-or-invisible", "selected-database",
                        "Table not found or metadata not visible under this identity.");
            }

            if (command.Name == "table-size")
            {
                if (support.PartitionStatistics != "granted")
                    return Report(support.PartitionStatistics, "selected-database",
                        "Required database-scoped partition-statistics permissions are not proven. No size values inferred from an empty sample.");
                var rows = await ReadRowsAsync(connection, TableSizeSql, limit, timeout, cancellation, table);
                return Report("observed", "selected-database",
                    "Approximate metadata row counts; reserved/used pages include indexes, LOB and overflow. Empty rows do not prove absence of invisible tables.", rows);
            }
            if (command.Name == "missing-indexes")
            {
                if (support.InstanceDiagnostics != "granted")
                    return Report(support.InstanceDiagnostics == "denied" ? "limited-visibility" : "unknown",
                        "selected-database missing-index DMVs", "Required instance permission not proven; no suggestion coverage inferred.");
                var rows = await ReadRowsAsync(connection, MissingIndexSql, limit, timeout, cancellation, table);
                return Report("advisory", "selected-database missing-index DMVs",
                    "Advisory only; compare actual plans, overlapping indexes, write costs, storage and representative tests. Suggestions are volatile, incomplete, and never automatically applied.", rows);
            }
            if (command.Name == "indexes")
            {
                var canUseUsage = support.InstanceDiagnostics == "granted";
                var rows = await ReadRowsAsync(connection, BuildIndexesSql(target.MajorVersion, canUseUsage),
                    limit, timeout, cancellation, table);
                return Report("observed", "selected-database catalog",
                    canUseUsage
                        ? "One row per visible index column; ordered keys/includes. Usage counters are volatile and repeat per index column. NULL usage means no visible row, not proof unused."
                        : "One row per visible index column; usage counters withheld because instance permission was not proven. Metadata may be partial.",
                    rows);
            }
            throw new InvalidOperationException("Unknown diagnostic command.");
        }
        catch (SqlException ex)
        {
            var failure = cancellation.IsCancellationRequested ? "timeout" : SqlFailureStatus(ex.Number);
            throw new SqlServerToolException("SQL diagnostic " + failure +
                " (SQL error number " + ex.Number + "); SQL text, server error details and credentials withheld.", "Diagnostic" + failure);
        }
        catch (OperationCanceledException)
        {
            throw new SqlServerToolException("Diagnostic timed out or was canceled. No retry or fallback attempted.", "DiagnosticTimeout");
        }
    }

    internal static string SqlFailureStatus(int number) => number switch
    {
        229 or 230 or 262 or 297 or 300 or 916 or 15247 or 15151 => "denied",
        -2 or 1222 => "timeout",
        _ => "unavailable"
    };

    private static async Task<DiagnosticTarget> ReadTargetAsync(SqlConnection sql, SqlConnectionStringBuilder builder,
        string source, long latency, int timeout, CancellationToken cancellation)
    {
        const string statement = """
            SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(128)),
                CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128)),
                CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
                CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                CAST(SERVERPROPERTY('EngineEdition') AS int),
                DB_NAME(), DB_ID(), compatibility_level
            FROM sys.databases WHERE database_id=DB_ID();
            """;
        await using var command = new SqlCommand(statement, sql) { CommandTimeout = timeout };
        DiagnosticTarget target;
        await using (var reader = await command.ExecuteReaderAsync(cancellation))
        {
            if (!await reader.ReadAsync(cancellation))
                throw new SqlServerToolException("Could not verify actual database identity.", "TargetUnverified");
            string? ReadString(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            var version = ReadString(2);
            var major = int.TryParse(version?.Split('.')[0], out var number) ? number : 0;
            target = new(builder.DataSource, string.IsNullOrWhiteSpace(builder.InitialCatalog) ? null : builder.InitialCatalog,
                source, ReadString(0), ReadString(1), version, ReadString(3), major,
                reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4)), ReadString(5),
                reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6)),
                reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7)),
                builder.IntegratedSecurity ? "integrated" : builder.Authentication.ToString() != "NotSpecified"
                    ? builder.Authentication.ToString() : "sql-login",
                null, builder.Encrypt.ToString(), builder.TrustServerCertificate, null, latency);
        }
        if (target.ActualServer is null || target.ActualDatabase is null || target.DatabaseId is null || target.MajorVersion == 0)
            throw new SqlServerToolException("Could not verify actual SQL target or version.", "TargetUnverified");
        // Current session transport fields may be unavailable under restricted identities.
        try
        {
            await using var transport = new SqlCommand("""
                SELECT auth_scheme, encrypt_option FROM sys.dm_exec_connections WHERE session_id=@@SPID;
                """, sql) { CommandTimeout = timeout };
            await using var read = await transport.ExecuteReaderAsync(cancellation);
            if (await read.ReadAsync(cancellation))
                target = target with
                {
                    ActualAuthentication = read.IsDBNull(0) ? null : read.GetString(0),
                    ActualEncryption = read.IsDBNull(1) ? null : read.GetString(1)
                };
        }
        catch (SqlException ex) when (ex.Number != -2) { /* unavailable is not plaintext or unauthenticated */ }
        return target;
    }

    internal static void VerifyTarget(DiagnosticTarget target, string? expectedServer, string? expectedDatabase)
    {
        if ((target.RequestedDatabase is not null &&
             !string.Equals(target.RequestedDatabase, target.ActualDatabase, StringComparison.Ordinal)) ||
            (expectedDatabase is not null && !string.Equals(expectedDatabase, target.ActualDatabase, StringComparison.Ordinal)) ||
            (expectedServer is not null && !string.Equals(expectedServer, target.ActualServer, StringComparison.OrdinalIgnoreCase)))
            throw new SqlServerToolException("Opened session target did not match the explicitly selected identity. No workload diagnostic query submitted.", "TargetMismatch");
    }

    private static readonly PermissionRequirement[] Checks =
    [
        new("database.viewDefinition", "VIEW DEFINITION", false, 9),
        new("database.select", "SELECT", false, 9),
        new("database.execute", "EXECUTE", false, 9),
        new("database.viewDatabaseState", "VIEW DATABASE STATE", false, 9),
        new("database.viewDatabasePerformanceState", "VIEW DATABASE PERFORMANCE STATE", false, 16),
        new("database.viewSecurityDefinition", "VIEW SECURITY DEFINITION", false, 16),
        new("database.showplan", "SHOWPLAN", false, 9),
        new("server.viewServerState", "VIEW SERVER STATE", true, 9),
        new("server.viewServerPerformanceState", "VIEW SERVER PERFORMANCE STATE", true, 16)
    ];

    private static async Task<IReadOnlyDictionary<string, string>> ReadPermissionsAsync(
        SqlConnection connection, DiagnosticTarget target, int timeout, CancellationToken cancellation)
    {
        var permissions = Checks.ToDictionary(c => c.Key, c => target.MajorVersion < c.MinimumMajor ? "unavailable" : "unknown");
        foreach (var check in Checks.Where(c => target.MajorVersion >= c.MinimumMajor))
        {
            await using var query = new SqlCommand(check.Server
                ? "SELECT HAS_PERMS_BY_NAME(NULL, NULL, @permission);"
                : "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', @permission);", connection)
            { CommandTimeout = timeout };
            query.Parameters.Add("@permission", SqlDbType.NVarChar, 128).Value = check.Name;
            try
            {
                var result = await query.ExecuteScalarAsync(cancellation);
                permissions[check.Key] = result is int value ? value switch
                { 1 => "granted", 0 => "denied", _ => "unknown" } : "unknown";
            }
            catch (SqlException ex) when (ex.Number != -2)
            { permissions[check.Key] = SqlFailureStatus(ex.Number) == "denied" ? "unknown" : "unavailable"; }
        }
        cancellation.ThrowIfCancellationRequested();
        return permissions;
    }

    private static async Task<QueryResult> ReadRowsAsync(SqlConnection connection, string statement,
        int limit, int timeout, CancellationToken cancellation, QualifiedObjectName? table = null)
    {
        await using var query = new SqlCommand(statement.TrimEnd().TrimEnd(';') + " OPTION (MAXDOP 1);", connection) { CommandTimeout = timeout };
        query.Parameters.Add("@take", SqlDbType.Int).Value = limit + 1;
        AddTable(query, table);
        await using var reader = await query.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellation);
        return await SqlQueryService.ReadResultAsync(reader, limit, cancellation);
    }

    private static void AddTable(SqlCommand command, QualifiedObjectName? table)
    {
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = (object?)table?.Schema ?? DBNull.Value;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = (object?)table?.Name ?? DBNull.Value;
    }

    internal const string BlockingSql = """
        SELECT TOP (@take) r.session_id AS SessionId, r.blocking_session_id AS BlockingSessionId,
            r.status AS Status, r.wait_type AS WaitType, r.wait_time AS WaitMs,
            r.total_elapsed_time AS ElapsedMs, r.cpu_time AS CpuMs, r.logical_reads AS LogicalReads,
            CASE WHEN b.database_id=DB_ID() THEN 'selected-database'
                 WHEN b.database_id IS NOT NULL THEN 'outside-selected-database'
                 ELSE 'sleeping-special-or-unknown' END AS BlockerScope
        FROM sys.dm_exec_requests r
        OUTER APPLY (SELECT TOP (1) br.database_id FROM sys.dm_exec_requests br
            WHERE br.session_id=r.blocking_session_id ORDER BY br.request_id) b
        WHERE r.database_id=DB_ID() AND r.session_id<>@@SPID AND r.blocking_session_id<>0
        ORDER BY r.wait_time DESC, r.session_id;
        """;

    internal const string SlowQueriesSql = """
        SELECT TOP (@take) CONVERT(varchar(18), q.query_hash, 1) AS QueryHash,
            CONVERT(varchar(18), q.query_plan_hash, 1) AS PlanHash,
            q.plan_generation_num AS PlanGeneration,
            q.creation_time AS CachedAtServerLocal, q.last_execution_time AS LastExecutionServerLocal,
            q.execution_count AS Executions, q.total_elapsed_time AS TotalElapsedUs,
            q.total_elapsed_time / NULLIF(q.execution_count,0) AS AverageElapsedUs,
            q.max_elapsed_time AS MaxElapsedUs, q.total_worker_time AS TotalCpuUs,
            q.total_worker_time / NULLIF(q.execution_count,0) AS AverageCpuUs,
            q.total_logical_reads AS TotalLogicalReads,
            q.total_logical_reads / NULLIF(q.execution_count,0) AS AverageLogicalReads
        FROM sys.dm_exec_query_stats q
        CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) a
        WHERE CASE WHEN a.attribute='dbid' THEN CONVERT(int, a.value) END=DB_ID()
        ORDER BY q.total_elapsed_time DESC, q.query_hash, q.creation_time, q.statement_start_offset;
        """;

    internal const string TableSizeSql = """
        SELECT TOP (@take) s.name AS SchemaName, t.name AS TableName,
            SUM(CASE WHEN p.index_id IN (0,1) THEN p.row_count ELSE 0 END) AS ApproximateRows,
            SUM(p.reserved_page_count) AS ReservedPages8KiB,
            SUM(p.used_page_count) AS UsedPages8KiB
        FROM sys.dm_db_partition_stats p
        JOIN sys.tables t ON t.object_id=p.object_id
        JOIN sys.schemas s ON s.schema_id=t.schema_id
        WHERE t.is_ms_shipped=0 AND (@schema IS NULL OR (s.name=@schema AND t.name=@table))
        GROUP BY s.name,t.name ORDER BY SUM(p.reserved_page_count) DESC,s.name,t.name;
        """;

    internal const string MissingIndexSql = """
        SELECT TOP (@take) s.name AS SchemaName,t.name AS TableName,
            d.equality_columns AS EqualityColumns,d.inequality_columns AS InequalityColumns,
            d.included_columns AS IncludedColumns, g.user_seeks AS UserSeeks,
            g.user_scans AS UserScans,g.avg_total_user_cost AS AvgEstimatedCost,
            g.avg_user_impact AS AvgEstimatedImpactPercent,
            g.last_user_seek AS LastSeekServerLocal
        FROM sys.dm_db_missing_index_details d
        JOIN sys.dm_db_missing_index_groups ig ON ig.index_handle=d.index_handle
        JOIN sys.dm_db_missing_index_group_stats g ON g.group_handle=ig.index_group_handle
        JOIN sys.tables t ON t.object_id=d.object_id
        JOIN sys.schemas s ON s.schema_id=t.schema_id
        WHERE d.database_id=DB_ID() AND t.is_ms_shipped=0
            AND (@schema IS NULL OR (s.name=@schema AND t.name=@table))
        ORDER BY (g.user_seeks+g.user_scans)*g.avg_total_user_cost*g.avg_user_impact DESC,
            s.name,t.name,d.index_handle;
        """;

    internal static string BuildIndexesSql(int major, bool usage)
    {
        var filtered = major >= 10 ? "i.has_filter" : "CAST(NULL AS bit)";
        var usageFields = usage ? "u.user_seeks,u.user_scans,u.user_lookups,u.user_updates" :
            "CAST(NULL AS bigint),CAST(NULL AS bigint),CAST(NULL AS bigint),CAST(NULL AS bigint)";
        // Name every field in bounded query result regardless of permission.
        var fields = usageFields.Split(',').Zip(new[] { "UserSeeks", "UserScans", "UserLookups", "UserUpdates" },
            (field, alias) => field + " AS " + alias);
        var usageJoin = usage ? """
            LEFT JOIN sys.dm_db_index_usage_stats u ON u.database_id=DB_ID()
                AND u.object_id=i.object_id AND u.index_id=i.index_id
            """ : "";
        return $"""
            SELECT TOP (@take) s.name AS SchemaName,t.name AS TableName,i.name AS IndexName,
                i.index_id AS IndexId,i.type_desc AS IndexType,i.is_unique AS IsUnique,
                i.is_primary_key AS IsPrimaryKey,i.is_disabled AS IsDisabled,{filtered} AS HasFilter,
                ic.index_column_id AS IndexColumnOrdinal,ic.key_ordinal AS KeyOrdinal,
                c.name AS ColumnName,ic.is_descending_key AS Descending,ic.is_included_column AS Included,
                {string.Join(",", fields)}
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.indexes i ON i.object_id=t.object_id
            LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            {usageJoin}
            WHERE t.is_ms_shipped=0 AND (@schema IS NULL OR (s.name=@schema AND t.name=@table))
            ORDER BY s.name,t.name,i.index_id,CASE WHEN ic.key_ordinal=0 THEN 1 ELSE 0 END,ic.key_ordinal,ic.index_column_id;
            """;
    }

    private sealed record PermissionRequirement(string Key, string Name, bool Server, int MinimumMajor);
}

internal sealed record DiagnosticTarget(string RequestedEndpoint, string? RequestedDatabase, string ConnectionSource,
    string? ActualServer, string? ActualInstance, string? ProductVersion, string? Edition,
    int MajorVersion, int EngineEdition, string? ActualDatabase, int? DatabaseId, int? CompatibilityLevel,
    string RequestedAuthentication, string? ActualAuthentication, string RequestedEncryption,
    bool TrustServerCertificate, string? ActualEncryption, long ConnectLatencyMs);

internal sealed record DiagnosticConfiguration(string? CachePath, DateTimeOffset? CacheModifiedUtc, double? CacheAgeSeconds,
    bool UsedCache, int MaxRows, int TimeoutSeconds, string Notes);

internal sealed record DiagnosticReport(string Status, DiagnosticTarget Target, IReadOnlyDictionary<string, string> Permissions,
    PermissionSupport Capabilities, string Scope, DateTimeOffset SampleUtc, string Notes, object? Data);

internal sealed record PermissionSupport(bool BoxedSqlServer, string InstanceDiagnostics, string PartitionStatistics,
    string EstimatedPlan)
{
    internal static PermissionSupport For(int version, int engineEdition, IReadOnlyDictionary<string, string> permissions)
    {
        string Get(string key) => permissions.TryGetValue(key, out var state) ? state : "unknown";
        string Both(string a, string b)
        {
            var states = new[] { Get(a), Get(b) };
            return states.Contains("denied") ? "denied" : states.All(s => s == "granted") ? "granted" :
                states.Contains("unavailable") ? "unavailable" : "unknown";
        }
        if (version < 9 || engineEdition is not (1 or 2 or 3 or 4))
            return new(false, "unavailable", "unavailable", "unavailable");
        return new(true,
            Get(version >= 16 ? "server.viewServerPerformanceState" : "server.viewServerState"),
            version >= 16
                ? Both("database.viewDatabasePerformanceState", "database.viewSecurityDefinition")
                : Both("database.viewDatabaseState", "database.viewDefinition"),
            Get("database.showplan"));
    }
}
