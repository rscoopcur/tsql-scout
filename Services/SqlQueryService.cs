using System.Data.Common;
using System.Data;
using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal sealed class SqlQueryService
{
    public async Task<QueryResult> ExecuteReadOnlyQueryAsync(
        ResolvedConnection connection,
        string sql,
        int? maxRows,
        int? timeoutSeconds,
        CancellationToken cancellationToken)
    {
        SqlReadOnlyValidator.Validate(sql);

        var rowLimit = Math.Min(maxRows ?? 200, 1000);
        await using var sqlConnection = new SqlConnection(connection.ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, sqlConnection)
        {
            CommandTimeout = timeoutSeconds ?? 30
        };

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        var result = await ReadResultAsync(reader, rowLimit, cancellationToken);
        // Stop the remaining stream before disposal drains it.
        if (result.Truncated)
            command.Cancel();
        return result;
    }

    internal static async Task<QueryResult> ReadResultAsync(DbDataReader reader, int rowLimit, CancellationToken cancellationToken)
    {
        var schemaTable = reader.GetSchemaTable();

        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(i => new QueryColumn(
                reader.GetName(i),
                reader.GetDataTypeName(i),
                reader.GetFieldType(i).Name,
                schemaTable is not null &&
                schemaTable.Rows.Count > i &&
                schemaTable.Rows[i]["AllowDBNull"] is bool nullable &&
                nullable))
            .ToList();

        var rows = new List<object?[]>();
        while (rows.Count < rowLimit && await reader.ReadAsync(cancellationToken))
        {
            var row = new object?[columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                var value = reader.GetValue(i);
                row[i] = value is DBNull ? null : value;
            }

            rows.Add(row);
        }

        var truncated = rows.Count == rowLimit && await reader.ReadAsync(cancellationToken);
        return new QueryResult(rows.Count, truncated, columns, rows);
    }
}

internal sealed record QueryResult(
    int RowCount,
    bool Truncated,
    IReadOnlyList<QueryColumn> Columns,
    IReadOnlyList<object?[]> Rows)
{
    public object WithNamedRows()
    {
        var reserved = Columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = Columns.Select(c =>
        {
            if (used.Add(c.Name))
                return c.Name;

            var suffix = 2;
            string key;
            do { key = $"{c.Name}_{suffix++}"; }
            while (reserved.Contains(key) || !used.Add(key));
            return key;
        }).ToArray();

        return new
        {
            RowCount, Truncated, Columns,
            Rows = Rows.Select(row => keys.Zip(row).ToDictionary(pair => pair.First, pair => pair.Second))
        };
    }
}

internal sealed record QueryColumn(
    string Name,
    string SqlType,
    string DotNetType,
    bool Nullable);
