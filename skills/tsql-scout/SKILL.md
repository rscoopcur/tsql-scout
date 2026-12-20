---
name: tsql-scout
description: Use TSQL Scout to help agents inspect Microsoft SQL Server schemas, check connections and run bounded read-only T-SQL queries. Use for table columns, keys, indexes and relationships.
---

# TSQL Scout

Use `tsql-scout` to help agents work faster. Fetch only the tables and rows needed for the question. Use a read-only SQL Server account. The query filter is an extra safeguard and cannot enforce database permissions.

## Run TSQL Scout

Run `tsql-scout --help` to confirm the executable is available. If it is missing from PATH, resolve the bundled executable relative to this file or use the installed Windows executable at `$HOME/.dotnet/tools/tsql-scout.exe`.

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

Replace the example identifiers with verified schema names. Prefer one table over a whole schema. Use an ordered `TOP` to bound server work. The default result limit is 200 rows and the maximum is 1,000. Check `success` and `error` before interpreting `data`. TSQL Scout 2.0 defaults to compact JSON. Use `--output detailed` (alias `--output json`) for named rows and full schema objects. In compact JSON match `Rows` to `Columns` by position and check `Truncated`. For schema arrays use `ColumnFields`.

TSQL Scout supports read-only queries. Do not attempt writes, migrations, stored procedure execution or hook management. Explain the limitation if asked.

## Save a profile only on request

`tsql-scout check-connection --connection-cache` saves the verified server, database, login, SQL password and security flags. Windows protects the file with current-user DPAPI. Linux stores plaintext. Prefer the environment for credentials. `tsql-scout clear-connection-cache` removes the current and legacy cached files. Only clear them on explicit request.
