---
name: tsql-scout
description: Use TSQL Scout to inspect Microsoft SQL Server schemas, discover columns and objects, describe objects, read module definitions, traverse foreign keys and dependencies, check capabilities, diagnose SQL performance and run bounded read-only T-SQL queries.
---

# TSQL Scout

Use `tsql-scout` to help agents work faster. Fetch only the tables and rows needed for the question. Use a read-only SQL Server account. The query filter is an extra safeguard and cannot enforce database permissions.

## Run TSQL Scout

Run `tsql-scout --version` and `tsql-scout capabilities` to confirm the executable and supported commands. Version, help and offline capabilities require no credentials or connection. Use `tsql-scout <command> --help` or `tsql-scout help <command>` for exact syntax. If it is missing from PATH, resolve the bundled executable relative to this file or use the installed Windows executable at `$HOME/.dotnet/tools/tsql-scout.exe`.

- Windows x64 uses `assets/bin/win-x64/tsql-scout.exe`.
- Linux x64 uses `assets/bin/linux-x64/tsql-scout`.

## Verify the target

Prefer the inherited `TSCOUT_CONNECTION_STRING`. Never display its value, put secrets in command arguments or include credentials in responses. With no connection flags, a nonblank value takes precedence over the saved profile. A full `--connection-string` takes priority over everything. Individual connection fields bypass the environment and merge with saved fields.

```sh
tsql-scout check-connection
```

Confirm the server and database before reading data. Stop if the target is unexpected. `show-connection-cache` only shows saved metadata. It does not verify connectivity.

## Read only what you need

```sh
tsql-scout get-table-schema dbo.Products
tsql-scout get-database-schema --schema dbo
tsql-scout run-query --sql "SELECT TOP (10) ProductId FROM dbo.Products ORDER BY ProductId" --max-rows 10 --timeout-seconds 30
```

Replace the example identifiers with verified schema names. Prefer one table over a whole schema. Use an ordered `TOP` to bound server work. The default result limit is 200 rows and the maximum is 1,000. Check `success` and `error` before interpreting `data`. TSQL Scout 2.1 defaults to compact JSON. Use `--output detailed` (alias `--output json`) for named rows and full schema objects. In compact JSON match `Rows` to `Columns` by position and check `Truncated`. For schema arrays use `ColumnFields`.

## Discover names and inspect objects

```sh
tsql-scout search CustomerId --type column --max-rows 50
tsql-scout search Customers --type table
tsql-scout describe alpha.Customers
tsql-scout definition alpha.RecentCustomers
tsql-scout capabilities --connected
```

Search uses exact literal names, including `%` and `_`, across visible schemas. Supported search types are `column`, `table`, `view`, `procedure`, `function`, `trigger`, `type`, `constraint` and `synonym`. Column search includes table and view columns. Describe returns object identity, columns and parameters; definition returns module text when available. These commands require a two-part `schema.name` in the current database. For unusual identifiers use `[schema.with.dot].[name]]with.bracket]`; do not supply cross-database names.

Check `data.Status` before interpreting an inspection: `found`, `missing-or-invisible`, `ambiguous`, `non-module`, `encrypted`, `denied` or `unavailable`. Do not infer encryption merely from null text. `capabilities --connected` opts into normal connection resolution and reports effective permission checks as granted, denied or unknown. Object grants can differ from scope-level checks, and unknown does not mean denied.

## Traverse relationships and dependencies

```sh
tsql-scout relationships alpha.Customer --direction both --depth 2
tsql-scout dependencies alpha.RecentCustomers --direction outgoing --depth 3
tsql-scout relationships alpha.Customer --direction incoming --infer --max-rows 100
```

Both graph commands default to both directions and depth 1. Depth is bounded to 1 through 10, and `--max-rows` limits returned edges (default 200, maximum 1,000). `--timeout-seconds` applies per catalog query. Outgoing means referencing to referenced; incoming follows the reverse. Cycle edges appear once, and composite foreign-key columns preserve constraint order.

Graph data uses named `Status`, `Root`, `Direction`, `Depth`, `MetadataVisibility`, `Truncated`, `Nodes` and `Edges` in both JSON modes. Edges contain `Kind`, `Name`, `From`, `To` and ordered `Columns` with `Ordinal`, `FromColumn` and `ToColumn`. Kinds are `foreign-key`, `dependency` and `inferred`. Dependency columns are empty. Check `Truncated` for omitted edges; depth is a separate traversal bound.

Only `relationships --infer` enables inferred joins. These are same-schema, compatible same-name columns pointing to a single-column primary key named `<TableName>Id`, for example `alpha.CustomerNote.CustomerId` to `alpha.Customer.CustomerId`. Treat them as suggestions and verify the join against domain meaning; never present them as declared constraints. Dependencies do not accept `--infer`.

Only visible endpoints are returned. `MetadataVisibility` remains `partial-or-unknown`; empty results cannot prove relationships absent. A hidden or missing root has status `missing-or-invisible`. Dependency catalog denial has status `denied`, and an unavailable catalog has status `unavailable`. Dependencies cover resolved local catalog references, omit hidden, unresolved and cross-database/server endpoints, and cannot establish dynamic SQL dependencies. They require SQL Server 2008 or later; SQL Server 2005 reports `unavailable` for this command. Do not guess omitted names or treat partial metadata as a complete graph.

TSQL Scout supports read-only queries. Do not attempt writes, migrations, stored procedure execution or hook management. Explain the limitation if asked.

## Diagnose performance (2.3 preview or later)

~~~sh
tsql-scout doctor
tsql-scout blocking --expect-database Sample
tsql-scout slow-queries --expect-database Sample --max-rows 20
tsql-scout indexes dbo.Products
tsql-scout missing-indexes dbo.Products
tsql-scout table-size dbo.Products
tsql-scout estimated-plan --file read-only-query.sql --expect-database Sample
~~~

Confirm exact actual server/instance/database in doctor; use --expect-server (actual server name) and --expect-database for subsequent diagnostics. Diagnostics do not inherit credentials from cache when individual connection fields are supplied; use a full environment connection with explicit database. They never save profiles. Check Status, Scope, Capabilities and nested Data.Truncated before interpreting results. limited-visibility/denied/unknown/unavailable are not proof that a problem is absent. A blocking snapshot with no observed wait is not continuous health. Slow query hash/plan-generation counters are cumulative and volatile, not raw statements or full history; compare per-execution metrics under matching plan generations. Missing-index suggestions are advisory only; never apply them automatically. Estimated-plan returns only summary metadata, not an actual executed plan or raw SQL/XML. If permissions or timeout prevent estimation, do not fall back to execution. Scope permissions to the real need; never grant broad permissions just to get more output. For SQL 2019 and earlier use VIEW SERVER STATE where authorized; SQL 2022+ uses VIEW SERVER PERFORMANCE STATE; partition stats and SHOWPLAN have separate database-scoped permissions. See README for verification and version limits.

## Save a profile only on request

`tsql-scout check-connection --connection-cache` saves the verified server, database, login, SQL password and security flags. Windows protects the file with current-user DPAPI. Linux stores plaintext. Prefer the environment for credentials. `tsql-scout clear-connection-cache` removes the current and legacy cached files. Only clear them on explicit request.
