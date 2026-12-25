# TSQL Scout

`tsql-scout` helps coding agents work faster with SQL Server. Check connectivity once, inspect only the table you need and get compact JSON by default to keep repeated column names out of the agent context. Developers can use the same commands with `--output text`.

## Install the Codex skill

Build with PowerShell 7 and the .NET 10 SDK using `./scripts/package-skill.ps1`. Copy the complete `dist/tsql-scout-skill/tsql-scout` folder to `$HOME/.codex/skills/tsql-scout` (the `.codex` folder under your home directory). It includes `SKILL.md`, agent metadata and both executables. Start a fresh Codex session and invoke `$tsql-scout`. For shell use, put the executable for your platform on PATH as `tsql-scout`. On Linux grant execute permission first.

## Quick start

Use a read-only SQL account. With the .NET 10 SDK, run these commands from the source directory. Replace the example host and database with your own. For a standalone build, replace `dotnet run --` with the executable path.

```powershell
$env:TSCOUT_CONNECTION_STRING = 'Server=sql.example.org;Database=Sample;Integrated Security=true;Encrypt=true'
dotnet run -- check-connection
dotnet run -- get-table-schema dbo.Products
dotnet run -- run-query --sql "SELECT TOP (5) ProductId FROM dbo.Products ORDER BY ProductId"
Remove-Item Env:TSCOUT_CONNECTION_STRING
```

In Bash with integrated authentication configured, use the same commands between these two steps.

```bash
export TSCOUT_CONNECTION_STRING='Server=sql.example.org;Database=Sample;Integrated Security=true;Encrypt=true'
# Run the CLI here.
unset TSCOUT_CONNECTION_STRING
```

## Requirements

- .NET 10 SDK or later
- Windows, Linux or macOS when running from the .NET SDK (standalone package currently Windows/Linux)
- SQL Server 2005 or later

## Build

```powershell
dotnet build TsqlScout.csproj
dotnet test TsqlScout.Tests/TsqlScout.Tests.csproj
```

## Standalone Publish

Publish a Windows self-contained single-file build:

```powershell
dotnet publish .\TsqlScout.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Publish a Linux self-contained single-file build:

```powershell
dotnet publish .\TsqlScout.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

## Skill Packaging

Run the following in PowerShell from a clean checkout. Use a fresh `-OutputRoot` for each release to avoid including older binaries.

```powershell
.\scripts\package-skill.ps1
```

This produces:

- `dist\publish\win-x64\tsql-scout.exe`
- `dist\publish\linux-x64\tsql-scout`
- `dist\tsql-scout-skill\tsql-scout\SKILL.md`
- `dist\tsql-scout-skill\tsql-scout\agents\openai.yaml`
- `dist\tsql-scout-skill\tsql-scout\assets\bin\win-x64\tsql-scout.exe`
- `dist\tsql-scout-skill\tsql-scout\assets\bin\linux-x64\tsql-scout`

For GitHub Releases, attach the two platform binaries separately or archive the skill folder with its relative paths intact. Include SHA-256 checksums. Keep generated `dist` files out of Git. On Linux, run `chmod +x` on the downloaded executable.

## Commands

```text
check-connection
get-database-schema [--schema <schema>] [--table <schema.table>]
get-table-schema <schema.table>
run-query (--sql <sql> | --file <path>)
show-connection-cache
clear-connection-cache
search <name> --type <column|table|view|procedure|function|trigger|type|constraint|synonym>
capabilities [--connected]
describe <schema.name>
definition <schema.name>
relationships <schema.name> [--direction <incoming|outgoing|both>] [--depth <1..10>] [--infer]
dependencies <schema.name> [--direction <incoming|outgoing|both>] [--depth <1..10>]
doctor | server-info | permissions
blocking
slow-queries
indexes [<schema.table>]
missing-indexes [<schema.table>]
table-size [<schema.table>]
estimated-plan (--sql <select> | --file <path>)
help <command>
<command> --help
--version
```

If you provide connection flags without a verb, the tool behaves like `check-connection`.

## Discovery in 2.1

Start with `tsql-scout --version`, `tsql-scout capabilities` or `tsql-scout help search`. Version, help and offline capabilities do not load a connection profile or contact SQL Server. `capabilities --connected` explicitly opts into connection resolution and reports effective database/server permissions as `granted`, `denied` or `unknown`. Object-level grants can differ; unknown never means denied.

Search an exact name across visible schemas. Names containing `%` or `_` are literal, not wildcard patterns. Column search includes columns on visible tables and views; object search uses an explicit object type.

```sh
tsql-scout search CustomerId --type column --max-rows 50
tsql-scout search Customers --type table
tsql-scout search RecentCustomers --type view
tsql-scout describe alpha.Customers
tsql-scout definition alpha.RecentCustomers
```

`describe` returns object identity and bounded column/parameter metadata. `definition` returns module text when visible. Inspect `data.Status` before using either result: `found`, `missing-or-invisible`, `ambiguous`, `non-module`, `encrypted`, `denied` and `unavailable` distinguish the outcomes. Null text alone does not prove encryption. Object commands require two-part names in the current database. Bracket names with spaces or embedded dots, and escape `]` as `]]`, for example `[sales.data].[order]]archive]`. Cross-database names are rejected.

Traverse declared foreign keys or local resolved SQL dependencies:

```sh
tsql-scout relationships alpha.Customer --direction both --depth 2
tsql-scout relationships alpha.Customer --direction incoming --infer --max-rows 100
tsql-scout dependencies alpha.RecentCustomers --direction outgoing --depth 3
```

Both commands default to `--direction both --depth 1`. Depth accepts 1 through 10; `--max-rows` bounds returned edges (default 200, maximum 1,000). The timeout applies to each catalog query. Outgoing edges lead from the referencing object to the referenced object; incoming edges follow the reverse direction. Breadth-first traversal emits cycle edges once. Composite foreign-key columns appear in constraint ordinal order, without cutting a key in half to satisfy the edge cap.

Graph data has `Status`, `Root`, `Direction`, `Depth`, `MetadataVisibility`, `Truncated`, `Nodes` and `Edges`. Nodes include IDs, schema/object names, bracket-qualified names and SQL type codes. Each edge has `Kind`, `Name`, `From`, `To` and ordered `Columns` (`Ordinal`, `FromColumn`, `ToColumn`); dependency edges have empty column arrays. Graph structures keep these named fields in both JSON formats. `Truncated` means the edge bound omitted visible results, not that additional levels were requested beyond `Depth`.

`Kind` distinguishes `foreign-key`, `dependency` and `inferred`. Inference is disabled unless `relationships --infer` is supplied. The heuristic suggests compatible same-name columns pointing to a single-column primary key named `<TableName>Id` in the same schema, for example `alpha.CustomerNote.CustomerId` to `alpha.Customer.CustomerId`. These are suggestions, not declared constraints or proof of data integrity. `dependencies --infer` is invalid.

Metadata follows SQL Server permissions. Graph endpoints must both be visible in `sys.objects`; unresolved and cross-database/server dependency names are omitted. `MetadataVisibility` is always `partial-or-unknown`: empty edges do not establish absence of relationships. Missing roots return `missing-or-invisible`; denied dependency catalog access returns `denied`, and unavailable catalogs return `unavailable`. The dependency command uses `sys.sql_expression_dependencies` (SQL Server 2008 or later); SQL Server 2005 returns `unavailable` for that command. Dynamic SQL and runtime references are outside this catalog's coverage. All discovery commands accept the shared output, row-limit and timeout options.

## Read-only performance diagnostics (2.3 preview)

The operational diagnostics from CUR-1024/1025 are an early implementation of part of the 2.3 roadmap, not completion of the 2.2 caching/batching work or 2.3 named profiles/credential migration. They do not connect to servers by themselves; use a connection explicitly selected for this work. Use a least-privilege account and inject its complete connection string, including database, through your secret manager.

~~~sh
tsql-scout doctor
tsql-scout blocking --expect-server APPLICATIONSQL --expect-database Sample
tsql-scout slow-queries --expect-database Sample --max-rows 20
tsql-scout indexes dbo.Products
tsql-scout missing-indexes dbo.Products
tsql-scout table-size --max-rows 25
tsql-scout estimated-plan --file read-only-parameter-free-query.sql --expect-database Sample
~~~

- Doctor (also server-info and permissions) verifies actual server name, instance, database, database ID, product version, edition, compatibility level and connection latency. It reports configured authentication/encryption and actual session transport fields when visible, cache source/path/age when loaded, and effective permissions. Unknown transport encryption is not proof of plaintext. The configured endpoint might be an alias or listener; use the actual server name with --expect-server. Database names must match exactly. Diagnostic calls after doctor require an explicitly selected database.
- These diagnostics use a fresh, non-pooled connection. A complete connection string or environment bypasses the cache; explicit field-based targets require both server and database and do not inherit stale credentials from cache. Without flags or environment a saved profile may be used. They never save or migrate the profile. No credentials, error details or raw workload SQL are emitted. Use --expect-server and --expect-database to fail closed before the diagnostic on a mismatched session.
- Default 200 rows, maximum 1,000; --timeout-seconds defaults to 30, maximum 300, and bounds the complete diagnostic including connect and permissions. Static report queries use MAXDOP 1. Nested Data uses column names and row arrays in compact mode; detailed/json/text provide named rows. Inspect envelope success, then data.Status, Scope, Capabilities and Data.Truncated; a success envelope can contain an unavailable or limited-visibility report.
- Blocking returns only requests waiting on other sessions in the selected database. Outside-database, sleeping or special blocker scope is labeled, without collecting other application SQL. Without the proven instance permission, limited-visibility or unknown is returned, never a false "no blockers." An observed empty result is only a point-in-time observation.
- Slow-queries ranks completed cached query-statistics rows by total elapsed time; includes hashes, plan generation, cache timestamps (server local), counts, CPU, reads and per-execution averages. The compilation database is selected; this does not assert every referenced table is local. No statement text or plan XML is fetched. Counters reset/evict at different times, so do not subtract across generations or treat missing cache rows as zero. Duration and CPU are microseconds; reads are 8 KiB pages.
- Indexes returns visible catalog metadata (one row per index column, ordered keys/includes; usage counters only if instance permission is proven). An index can span a row-limit boundary; inspect Truncated before using the result to compare covering keys. Table-size reports approximate partition row counts and reserved/used 8 KiB pages including indexes and LOBs. Missing-indexes returns advisory, volatile optimizer suggestions only; verify current index overlap, real execution plans, write costs, locking, space, recovery and representative tests. No DDL is generated or executed.
- For boxed SQL Server 2019 and earlier, request DMVs require VIEW SERVER STATE; 2022 and later require VIEW SERVER PERFORMANCE STATE. Table-size separately needs VIEW DATABASE STATE + VIEW DEFINITION, or VIEW DATABASE PERFORMANCE STATE + VIEW SECURITY DEFINITION (2022+). Estimated plans need SELECT/object permission and SHOWPLAN on every referenced database. Do not grant broad server or database permissions merely to eliminate limited visibility; review role scope. Unsupported engine editions and versions return unavailable; slow query hashes need SQL Server 2008+. Opt-in live fixture covers SQL Server 2019/2022; other versions are not live-certified by these tests.
- Estimated-plan validates one SELECT under the existing read-only policy and a SQL syntax parser, refuses multi-batch/side-effect/explicit linked-server or ad-hoc external sources, and enables SHOWPLAN_XML on a dedicated non-pooled session. If SHOWPLAN is denied or fails/times out, no execution fallback occurs and the session closes. SQL compilation can still acquire schema locks; prefer a disposable copy for expensive/unknown queries (views, synonyms, or functions can conceal external references). Returns only bounded summary counts, costs/row estimates and physical operator counts. No raw XML, SQL literals, referenced names or exported plan text; estimates are not actual runtime evidence.

### Test fixture

~~~sh
dotnet test TsqlScout.slnx -c Release
bash scripts/test-diagnostics-fixture.sh 2019-latest
bash scripts/test-diagnostics-fixture.sh 2022-latest
~~~

The normal suite explicitly skips the live fixture unless the fresh-container harness opts in. Use Docker (or CONTAINER_ENGINE=podman) only on a machine with sufficient spare memory and disk; the harness never connects to an existing SQL endpoint. It creates a new loopback-only SQL Server Developer container with a random credential, two synthetic databases and two identities, verifies diagnostic target/scope, privilege branches, a real blocking wait, known index, plan non-execution, cross-database SHOWPLAN denial, timeout cleanup and private-marker exclusion, then removes only its own fixture. A GitHub Actions matrix verifies the 2019 and 2022 engine versions on independent runners. No customer data or real credentials belong in these tests.

## Connection settings and precedence

`TSCOUT_CONNECTION_STRING` is the only connection environment variable the CLI reads directly. Supply a complete Microsoft.Data.SqlClient connection string in the process environment inherited by the agent. The CLI does not load `.env` files. For SQL authentication, inject the string from your secret manager with `User ID` and `Password` in place of `Integrated Security=true`. Avoid putting secrets in shell history, prompts, logs or source control. Child processes can inherit environment values.

1. `--connection-string` wins over every field, the environment and the cache.
2. Any individual connection field below ignores the environment and fills omitted fields from the saved profile. Even `--database` alone switches to this behavior. Check saved credentials before changing servers.
3. Without connection fields, a nonblank `TSCOUT_CONNECTION_STRING` bypasses the profile. Invalid values fail without retrying the cache. JSON reports `connection.source` as `environment`.
4. Otherwise the CLI uses the saved profile. With no arguments it prints help. Use `check-connection` to test an environment setting.

| Option | Behavior |
| --- | --- |
| `--connection-string` | Complete string using driver defaults. The CLI sets Application Name to TsqlScout. Include Database explicitly because the login default may differ from the displayed fallback of master. |
| `--server` | Host, named instance or host,port. Required for field-based connections unless saved. |
| `--database` | Database name. Defaults to master for field-based connections. |
| `--user`, `--password` | SQL login and password. A resolved user takes precedence over integrated security. |
| `--integrated-security` | true by default without a SQL login. false requires SQL credentials. |
| `--encrypt` | true or false. Defaults to the driver setting (encryption enabled). |
| `--trust-server-certificate` | Defaults to false. true skips certificate validation. |
| `--connection-cache` | Save a single local profile after a successful connection check. Does not select a connection source. |

## Saving and clearing a connection

```powershell
# With the environment variable set, save the verified connection.
dotnet run -- check-connection --connection-cache
Remove-Item Env:TSCOUT_CONNECTION_STRING
dotnet run -- show-connection-cache
dotnet run -- check-connection
dotnet run -- clear-connection-cache
```

Saving replaces the previous profile. The saved fields are `server`, `database`, `user`, `password` (null for integrated authentication), `integratedSecurity`, `encrypt` and `trustServerCertificate`. The raw `connectionString` field is null. Extra options such as timeouts and authentication modes are lost. Keep using the complete environment string if you need them.

- Windows uses current-user DPAPI at `%LOCALAPPDATA%\TsqlScout\tsql-scout.connection.json`.
- Linux stores **plaintext including SQL passwords** under the .NET local application data directory, usually `$XDG_DATA_HOME/TsqlScout/tsql-scout.connection.json` or `$HOME/.local/share/TsqlScout/tsql-scout.connection.json`. Avoid saving passwords on shared machines.
- `show-connection-cache` reports the path and connection metadata without the password. It does not connect. Loading a legacy `SqlServerMcp/sqlserver-mcp.connection.json` profile copies it to the new path if no current file exists. `clear-connection-cache` removes both files. Neither command changes the environment.

## Examples

Inspect one schema. For queries, `--max-rows` defaults to 200 and caps at 1,000. `--timeout-seconds` defaults to 30. Both accept positive integers.

```powershell
dotnet run -- get-database-schema --schema dbo
```

Get a single table schema:

```powershell
dotnet run -- get-table-schema dbo.Products
```

Run a read-only query from inline SQL:

```powershell
dotnet run -- run-query --sql "SELECT TOP 10 * FROM dbo.Products" --max-rows 100
```

Run a read-only query from a file:

```powershell
dotnet run -- run-query --file .\queries\products.sql
```

Use text output:

```powershell
dotnet run -- get-table-schema dbo.Products --output text
```

## Output format

**Upgrading to 2.0**

Compact JSON is now the default. If your script reads named row properties or full schema objects, add `--output detailed`. Existing `--output json` commands keep their previous behavior.

| Option | Result |
| --- | --- |
| Omitted or `--output compact` | JSON with positional row and schema arrays |
| `--output detailed` or `--output json` | JSON with named row fields and full schema objects |
| `--output text` | Human-readable text |

For `SELECT 1 AS id, NULL AS note`, compact `data.Rows` is `[[1,null]]`. Detailed `data.Rows` is `[{"id":1,"note":null}]`.

```sh
tsql-scout run-query --sql "SELECT 1 AS id, NULL AS note"
tsql-scout run-query --sql "SELECT 1 AS id, NULL AS note" --output detailed
```

Both JSON modes use the same single-line envelope. The following example is formatted for readability.

```json
{
  "success": true,
  "command": "get-table-schema",
  "connection": {
    "server": "sql.example.org",
    "database": "Sample",
    "source": "cli",
    "user": "reader",
    "integratedSecurity": false,
    "encrypt": true,
    "trustServerCertificate": true
  },
  "warnings": [],
  "data": {}
}
```

Schema output includes:
- fully qualified table names
- ordered columns
- SQL types
- nullability
- identity and computed flags
- primary key membership
- foreign keys
- indexes

Query output includes:
- ordered column metadata
- returned rows
- row count
- truncation flag when row limits apply

### Compact JSON

The default format avoids repeating field names for every row.

- Query `data.Rows` contains arrays such as `[[1,null]]`. Match each position to the same position in `data.Columns`, including repeated or unnamed columns. Detailed JSON and text keep object rows. Duplicate keys (ignoring case) get suffixes starting at `_2`, skipping existing names. Column metadata retains the original labels.
- Schema `data.ColumnFields` gives the field order for each column array in `data.Tables` or, for a single table, `data.Table`. Reconstruct `FullyQualifiedName` as `Schema + "." + Name`. Indexes, primary keys and foreign keys keep their original structure.
- Nulls, empty strings and long cells are preserved. The usual limit of 200 rows (maximum 1,000) still applies. Check `data.Truncated` for additional rows. Use an explicit ordered `TOP` or pagination in SQL to bound server work.
- A complete `--connection-string` bypasses the local profile lookup. Individual connection options still merge with the cache.

## Read-only query policy

`run-query` is intentionally conservative.

It allows:
- `SELECT`
- `WITH ... SELECT`

It rejects statements containing write or side-effect patterns such as:
- `INSERT`
- `UPDATE`
- `DELETE`
- `MERGE`
- `TRUNCATE`
- `ALTER`
- `CREATE`
- `DROP`
- `EXEC`
- `DBCC`
- transaction control statements
- multi-statement batches

This is a safety filter for developer and agent workflows, not a full SQL parser.

## Compatibility notes

- SQL Server 2005 commonly needs `--encrypt false`
- newer SQL Server versions often use `--trust-server-certificate true` in local/self-signed environments
- named instances like `HOST\\INSTANCE` are normalized to `HOST\INSTANCE`

## Project structure

```text
tsql-scout/
├── Cli/
├── Configuration/
├── Output/
├── Services/
├── Program.cs
├── SqlServerConnectionDefaults.cs
└── README.md
```
