using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal sealed class SqlSchemaService
{
    public Task<DatabaseSchemaResult> GetDatabaseSchemaAsync(
        ResolvedConnection connection,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken cancellationToken)
    {
        return ReadSchemaAsync(connection, schemaFilter, NormalizeTableFilter(tableFilter), null, cancellationToken);
    }

    public async Task<TableSchemaResult> GetTableSchemaAsync(
        ResolvedConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        var parsed = ParseTableName(tableName);
        var result = await ReadSchemaAsync(connection, parsed.Schema, parsed.FullName, parsed.Name, cancellationToken);
        return result.Tables.Single();
    }

    private static async Task<DatabaseSchemaResult> ReadSchemaAsync(
        ResolvedConnection connection,
        string? schemaFilter,
        string? tableFilter,
        string? singleTable,
        CancellationToken cancellationToken)
    {
        // SQL orders each key's columns, so the result sets need no extra ordinal fields.
        const string sql = """
            SET NOCOUNT ON;
            DECLARE @ids TABLE (object_id int PRIMARY KEY);
            INSERT @ids
            SELECT t.object_id
            FROM sys.tables t
            INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE (@Schema IS NULL OR s.name = @Schema)
              AND (@TableName IS NULL OR (s.name + '.' + t.name = @TableName) OR t.name = @TableName);

            SELECT t.object_id, s.name, t.name
            FROM @ids ids
            JOIN sys.tables t ON t.object_id = ids.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id;

            SELECT
                c.object_id,
                c.column_id,
                c.name,
                ty.name AS type_name,
                c.max_length,
                c.precision,
                c.scale,
                c.is_nullable,
                c.is_identity,
                c.is_computed,
                OBJECT_DEFINITION(c.default_object_id) AS default_value,
                CAST(CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END AS bit)
            FROM sys.columns c
            INNER JOIN sys.types ty ON c.user_type_id = ty.user_type_id
            LEFT JOIN (
                SELECT ic.object_id, ic.column_id
                FROM sys.indexes i
                INNER JOIN sys.index_columns ic
                    ON i.object_id = ic.object_id
                   AND i.index_id = ic.index_id
                WHERE i.is_primary_key = 1
            ) pk ON pk.object_id = c.object_id AND pk.column_id = c.column_id
            WHERE c.object_id IN (SELECT object_id FROM @ids)
            ORDER BY c.object_id, c.column_id;

            SELECT
                i.object_id,
                i.index_id,
                i.name,
                i.is_unique,
                i.is_primary_key,
                c.name
            FROM sys.indexes i
            INNER JOIN sys.index_columns ic
                ON i.object_id = ic.object_id
               AND i.index_id = ic.index_id
            INNER JOIN sys.columns c
                ON ic.object_id = c.object_id
               AND ic.column_id = c.column_id
            WHERE i.object_id IN (SELECT object_id FROM @ids)
              AND i.name IS NOT NULL
              AND ic.key_ordinal > 0
            ORDER BY i.object_id, i.index_id, ic.key_ordinal;

            SELECT
                fk.parent_object_id,
                fk.name,
                src_col.name AS source_column,
                ref_schema.name AS reference_schema,
                ref_table.name AS reference_table,
                ref_col.name
            FROM sys.foreign_keys fk
            INNER JOIN sys.foreign_key_columns fkc
                ON fk.object_id = fkc.constraint_object_id
            INNER JOIN sys.columns src_col
                ON fkc.parent_object_id = src_col.object_id
               AND fkc.parent_column_id = src_col.column_id
            INNER JOIN sys.tables ref_table
                ON fk.referenced_object_id = ref_table.object_id
            INNER JOIN sys.schemas ref_schema
                ON ref_table.schema_id = ref_schema.schema_id
            INNER JOIN sys.columns ref_col
                ON fkc.referenced_object_id = ref_col.object_id
               AND fkc.referenced_column_id = ref_col.column_id
            WHERE fk.parent_object_id IN (SELECT object_id FROM @ids)
            ORDER BY fk.parent_object_id, fk.name, fkc.constraint_column_id;
            """;

        await using var sqlConnection = new SqlConnection(connection.ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);
        // Strip line indentation only from this fixed catalog batch, never from user SQL.
        var batch = string.Join(' ', sql.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        await using var command = new SqlCommand(batch, sqlConnection);
        command.Parameters.AddWithValue("@Schema", (object?)schemaFilter ?? DBNull.Value);
        command.Parameters.AddWithValue("@TableName", (object?)tableFilter ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tables = await ReadRowsAsync(reader, r => new TableRow(r.GetInt32(0), r.GetString(1), r.GetString(2)), cancellationToken);
        if (singleTable is not null)
        {
            tables.RemoveAll(t => !string.Equals(t.TableName, singleTable, StringComparison.OrdinalIgnoreCase));
            if (tables.Count == 0)
                throw new SqlServerToolException($"Table '{tableFilter}' was not found.", "TableNotFound");
            if (tables.Count > 1)
                throw new SqlServerToolException($"Table '{tableFilter}' is ambiguous. Use '<schema.table>'.", "AmbiguousTableName");
        }

        await reader.NextResultAsync(cancellationToken);
        var columns = (await ReadColumnsAsync(reader, cancellationToken)).ToLookup(c => c.ObjectId, c => c.Column);
        await reader.NextResultAsync(cancellationToken);
        var indexes = (await ReadIndexesAsync(reader, cancellationToken)).ToLookup(i => i.ObjectId, i => i.Index);
        await reader.NextResultAsync(cancellationToken);
        var foreignKeys = (await ReadForeignKeysAsync(reader, cancellationToken)).ToLookup(f => f.SourceObjectId, f => f.ForeignKey);

        var resultTables = tables
            .Select(table => new TableSchemaResult(
                table.SchemaName,
                table.TableName,
                $"{table.SchemaName}.{table.TableName}",
                columns[table.ObjectId].ToList(),
                columns[table.ObjectId].Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList(),
                foreignKeys[table.ObjectId].ToList(),
                indexes[table.ObjectId].ToList()))
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DatabaseSchemaResult(
            connection.Database,
            resultTables.Select(t => t.Schema).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            resultTables);
    }

    private static async Task<List<TableColumnRow>> ReadColumnsAsync(
        SqlDataReader source,
        CancellationToken cancellationToken)
    {
        return await ReadRowsAsync(
            source,
            reader =>
            {
                var objectId = reader.GetInt32(0);
                var dataType = BuildSqlType(reader.GetString(3), reader.GetInt16(4), reader.GetByte(5), reader.GetByte(6));
                return new TableColumnRow(
                    objectId,
                    new ColumnSchemaResult(
                        reader.GetString(2),
                        dataType,
                        reader.GetBoolean(7),
                        reader.GetBoolean(8),
                        reader.GetBoolean(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        Convert.ToInt32(reader.GetValue(1)),
                        reader.GetBoolean(11)));
            },
            cancellationToken);
    }

    private static async Task<List<TableIndexRow>> ReadIndexesAsync(
        SqlDataReader source,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(
            source,
            reader => new RawIndexRow(
                reader.GetInt32(0),
                Convert.ToInt32(reader.GetValue(1)),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4),
                reader.GetString(5)),
            cancellationToken);

        return rows
            .GroupBy(row => new { row.ObjectId, row.IndexId, row.Name, row.IsUnique, row.IsPrimaryKey })
            .Select(group => new TableIndexRow(
                group.Key.ObjectId,
                new IndexSchemaResult(
                    group.Key.Name,
                    group.Select(x => x.ColumnName).ToList(),
                    group.Key.IsUnique,
                    group.Key.IsPrimaryKey)))
            .ToList();
    }

    private static async Task<List<TableForeignKeyRow>> ReadForeignKeysAsync(
        SqlDataReader source,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(
            source,
            reader => new RawForeignKeyRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)),
            cancellationToken);

        return rows
            .GroupBy(row => new { row.SourceObjectId, row.Name, row.ReferenceSchema, row.ReferenceTable })
            .Select(group => new TableForeignKeyRow(
                group.Key.SourceObjectId,
                new ForeignKeySchemaResult(
                    group.Key.Name,
                    group.Select(x => x.SourceColumn).ToList(),
                    new ForeignKeyReference(
                        group.Key.ReferenceSchema,
                        group.Key.ReferenceTable,
                        group.Select(x => x.ReferenceColumn).ToList()))))
            .ToList();
    }

    private static async Task<List<T>> ReadRowsAsync<T>(
        SqlDataReader reader,
        Func<SqlDataReader, T> projector,
        CancellationToken cancellationToken)
    {
        var items = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(projector(reader));
        }

        return items;
    }

    private static string? NormalizeTableFilter(string? tableFilter)
    {
        if (string.IsNullOrWhiteSpace(tableFilter))
        {
            return null;
        }

        return ParseTableName(tableFilter).FullName;
    }

    private static (string? Schema, string Name, string FullName) ParseTableName(string tableName)
    {
        var trimmed = tableName.Trim();
        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            1 => (null, parts[0], parts[0]),
            2 => (parts[0], parts[1], $"{parts[0]}.{parts[1]}"),
            _ => throw new SqlServerToolException($"Table name '{tableName}' is invalid. Use '<schema.table>' or '<table>'.", "InvalidTableName")
        };
    }

    private static string BuildSqlType(string typeName, short maxLength, byte precision, byte scale)
    {
        return typeName switch
        {
            "nvarchar" or "nchar" => $"{typeName}({(maxLength == -1 ? "max" : (maxLength / 2).ToString())})",
            "varchar" or "char" or "varbinary" or "binary" => $"{typeName}({(maxLength == -1 ? "max" : maxLength.ToString())})",
            "decimal" or "numeric" => $"{typeName}({precision},{scale})",
            _ => typeName
        };
    }
}

internal sealed record DatabaseSchemaResult(
    string Database,
    IReadOnlyList<string> Schemas,
    IReadOnlyList<TableSchemaResult> Tables);

internal sealed record TableSchemaResult(
    string Schema,
    string Name,
    string FullyQualifiedName,
    IReadOnlyList<ColumnSchemaResult> Columns,
    IReadOnlyList<string> PrimaryKey,
    IReadOnlyList<ForeignKeySchemaResult> ForeignKeys,
    IReadOnlyList<IndexSchemaResult> Indexes);

internal sealed record ColumnSchemaResult(
    string Name,
    string SqlType,
    bool Nullable,
    bool Identity,
    bool Computed,
    string? Default,
    int Ordinal,
    bool IsPrimaryKey);

internal sealed record ForeignKeySchemaResult(
    string Name,
    IReadOnlyList<string> Columns,
    ForeignKeyReference References);

internal sealed record ForeignKeyReference(
    string Schema,
    string Table,
    IReadOnlyList<string> Columns);

internal sealed record IndexSchemaResult(
    string Name,
    IReadOnlyList<string> Columns,
    bool Unique,
    bool PrimaryKey);

internal sealed record TableRow(int ObjectId, string SchemaName, string TableName);
internal sealed record TableColumnRow(int ObjectId, ColumnSchemaResult Column);
internal sealed record TableIndexRow(int ObjectId, IndexSchemaResult Index);
internal sealed record TableForeignKeyRow(int SourceObjectId, ForeignKeySchemaResult ForeignKey);
internal sealed record RawIndexRow(int ObjectId, int IndexId, string Name, bool IsUnique, bool IsPrimaryKey, string ColumnName);
internal sealed record RawForeignKeyRow(int SourceObjectId, string Name, string SourceColumn, string ReferenceSchema, string ReferenceTable, string ReferenceColumn);
