using System.Data;
using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal sealed class ColumnSearch
{
    internal async Task<QueryResult> ExecuteAsync(
        ResolvedConnection connection,
        string name,
        int? maxRows,
        int? timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            throw new SqlServerToolException("Column name must contain 1 to 128 characters.", "InvalidArgument");
        if (maxRows is <= 0 or > 1000 || timeoutSeconds is <= 0)
            throw new SqlServerToolException("Use 1 to 1000 rows and a positive timeout.", "InvalidArgument");

        var rowLimit = maxRows ?? 200;
        await using var sqlConnection = new SqlConnection(connection.ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (@take)
                s.name AS SchemaName,
                o.name AS ObjectName,
                QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) AS QualifiedName,
                CASE o.type WHEN 'U' THEN N'table' ELSE N'view' END AS ObjectType,
                c.name AS ColumnName,
                QUOTENAME(ts.name) + N'.' + QUOTENAME(t.name) AS DataType,
                c.max_length AS MaxLength,
                c.precision AS [Precision],
                c.scale AS Scale,
                c.is_nullable AS IsNullable,
                c.column_id AS Ordinal
            FROM sys.columns AS c
            JOIN sys.objects AS o ON o.object_id = c.object_id
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            LEFT JOIN sys.types AS t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.schemas AS ts ON ts.schema_id = t.schema_id
            WHERE c.name = @name AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name, o.object_id, c.column_id;
            """, sqlConnection)
        {
            CommandTimeout = timeoutSeconds ?? 30
        };
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name;
        command.Parameters.Add("@take", SqlDbType.Int).Value = rowLimit + 1;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        return await SqlQueryService.ReadResultAsync(reader, rowLimit, cancellationToken);
    }
}
