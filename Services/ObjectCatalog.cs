using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal sealed class ObjectCatalog
{
    internal static readonly string[] SearchTypes =
        ["table", "view", "procedure", "function", "trigger", "type", "constraint", "synonym"];

    // Catalog views enforce SQL Server metadata visibility for the current caller.
    // User types occupy a separate namespace and may share a name with an object.
    private const string CatalogSql = """
        WITH catalog AS (
            SELECT o.object_id AS Id, s.name AS SchemaName, o.name AS ObjectName,
                QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) AS QualifiedName,
                CASE WHEN o.type = 'U' THEN N'table' WHEN o.type = 'V' THEN N'view'
                    WHEN o.type IN ('P','PC','X') THEN N'procedure'
                    WHEN o.type IN ('FN','IF','TF','FS','FT') THEN N'function'
                    WHEN o.type IN ('TR','TA') THEN N'trigger'
                    WHEN o.type = 'SN' THEN N'synonym' ELSE N'constraint' END AS ObjectType,
                o.type AS TypeCode, o.create_date AS Created, o.modify_date AS Modified
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0
                AND o.type IN ('U','V','P','PC','X','FN','IF','TF','FS','FT','TR','TA','SN','C','D','F','PK','UQ','EC')
                AND (o.type <> 'D' OR o.parent_object_id <> 0)
            UNION ALL
            SELECT t.user_type_id, s.name, t.name, QUOTENAME(s.name) + N'.' + QUOTENAME(t.name),
                N'type', 'TY', NULL, NULL
            FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_user_defined = 1
        )
        """;

    internal async Task<QueryResult> SearchAsync(ResolvedConnection connection, string name, string type,
        int? maxRows, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ValidateLimits(maxRows, timeoutSeconds);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || !SearchTypes.Contains(type))
            throw new SqlServerToolException("Use an exact name of 1 to 128 characters and a supported object type.", "InvalidArgument");
        await using var sql = new SqlConnection(connection.ConnectionString);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(CatalogSql + """
            SELECT TOP (@take) SchemaName, ObjectName, QualifiedName, ObjectType
            FROM catalog WHERE ObjectName = @name AND ObjectType = @type
            ORDER BY SchemaName, ObjectName, ObjectType, Id;
            """, sql) { CommandTimeout = timeoutSeconds ?? 30 };
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 16).Value = type;
        command.Parameters.Add("@take", SqlDbType.Int).Value = (maxRows ?? 200) + 1;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await SqlQueryService.ReadResultAsync(reader, maxRows ?? 200, cancellationToken);
    }

    internal async Task<ObjectInspection> InspectAsync(ResolvedConnection connection, QualifiedObjectName name,
        bool definition, int? maxRows, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ValidateLimits(maxRows, timeoutSeconds);
        await using var sql = new SqlConnection(connection.ConnectionString);
        await sql.OpenAsync(cancellationToken);
        await using var lookup = new SqlCommand(CatalogSql + """
            SELECT TOP (2) Id, SchemaName, ObjectName, QualifiedName, ObjectType, TypeCode, Created, Modified
            FROM catalog WHERE SchemaName = @schema AND ObjectName = @name
            ORDER BY ObjectType, Id;
            """, sql) { CommandTimeout = timeoutSeconds ?? 30 };
        lookup.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = name.Schema;
        lookup.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name.Name;
        ObjectMetadata? metadata;
        await using (var reader = await lookup.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new("missing-or-invisible", null);
            metadata = new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5).Trim(),
                reader.IsDBNull(6) ? null : reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetDateTime(7));
            if (await reader.ReadAsync(cancellationToken))
                return new("ambiguous", null);
        }

        if (definition)
        {
            if (!IsModule(metadata.TypeCode)) return new("non-module", metadata);
            await using var command = new SqlCommand("""
                SELECT OBJECTPROPERTY(@id, 'IsEncrypted'),
                    HAS_PERMS_BY_NAME(@qualified, 'OBJECT', 'VIEW DEFINITION'),
                    OBJECT_DEFINITION(@id);
                """, sql) { CommandTimeout = timeoutSeconds ?? 30 };
            command.Parameters.Add("@id", SqlDbType.Int).Value = metadata.Id;
            command.Parameters.Add("@qualified", SqlDbType.NVarChar, 517).Value = metadata.QualifiedName;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            bool? encrypted = reader.IsDBNull(0) ? null : Convert.ToInt32(reader.GetValue(0)) == 1;
            var permitted = !reader.IsDBNull(1) && Convert.ToInt32(reader.GetValue(1)) == 1;
            var text = reader.IsDBNull(2) ? null : reader.GetString(2);
            var status = DefinitionStatus(metadata.TypeCode, encrypted, permitted, text);
            return new(status, metadata, status == "found" ? text : null);
        }

        var columns = await ReadDetailsAsync(sql, metadata, false, maxRows ?? 200, timeoutSeconds ?? 30, cancellationToken);
        var parameters = await ReadDetailsAsync(sql, metadata, true, maxRows ?? 200, timeoutSeconds ?? 30, cancellationToken);
        return new("found", metadata, Columns: columns, Parameters: parameters);
    }

    private static async Task<QueryResult> ReadDetailsAsync(SqlConnection sql, ObjectMetadata metadata,
        bool parameters, int limit, int timeout, CancellationToken cancellationToken)
    {
        var query = parameters ? """
            SELECT TOP (@take) p.parameter_id AS Ordinal, p.name AS Name,
                QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) AS DataType,
                p.max_length AS MaxLength, p.precision AS [Precision], p.scale AS Scale,
                p.is_output AS IsOutput, p.is_readonly AS IsReadOnly
            FROM sys.parameters p
            LEFT JOIN sys.types t ON t.user_type_id = p.user_type_id
            LEFT JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE p.object_id = @id ORDER BY p.parameter_id;
            """ : """
            SELECT TOP (@take) c.column_id AS Ordinal, c.name AS Name,
                QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) AS DataType,
                c.max_length AS MaxLength, c.precision AS [Precision], c.scale AS Scale,
                c.is_nullable AS IsNullable, c.is_identity AS IsIdentity, c.is_computed AS IsComputed
            FROM sys.columns c
            LEFT JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE c.object_id = @id ORDER BY c.column_id;
            """;
        // Type identifiers are not object identifiers. Resolve table types explicitly;
        // scalar types intentionally have no column or parameter rows.
        await using var command = new SqlCommand(query, sql) { CommandTimeout = timeout };
        var objectId = metadata.Id;
        if (metadata.TypeCode == "TY")
        {
            await using var typeLookup = new SqlCommand(
                "SELECT type_table_object_id FROM sys.table_types WHERE user_type_id = @type;", sql) { CommandTimeout = timeout };
            typeLookup.Parameters.Add("@type", SqlDbType.Int).Value = metadata.Id;
            objectId = (await typeLookup.ExecuteScalarAsync(cancellationToken)) is int id ? id : -1;
        }
        command.Parameters.Add("@id", SqlDbType.Int).Value = objectId;
        command.Parameters.Add("@take", SqlDbType.Int).Value = limit + 1;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await SqlQueryService.ReadResultAsync(reader, limit, cancellationToken);
    }

    private static bool IsModule(string typeCode) => typeCode is "P" or "PC" or "X" or "V" or "FN" or "IF" or "TF" or "FS" or "FT" or "TR" or "TA";

    internal static string DefinitionStatus(string typeCode, bool? encrypted, bool permitted, string? definition) =>
        !IsModule(typeCode) ? "non-module" : encrypted == true ? "encrypted" :
        !permitted ? "denied" : definition is null ? "unavailable" : "found";

    private static void ValidateLimits(int? maxRows, int? timeoutSeconds)
    {
        if (maxRows is <= 0 or > 1000 || timeoutSeconds is <= 0)
            throw new SqlServerToolException("Use 1 to 1000 rows and a positive timeout.", "InvalidArgument");
    }
}

internal sealed record ObjectMetadata(int Id, string SchemaName, string ObjectName, string QualifiedName,
    string ObjectType, string TypeCode, DateTime? Created, DateTime? Modified);

internal sealed record ObjectInspection(string Status, ObjectMetadata? Object, string? Definition = null,
    QueryResult? Columns = null, QueryResult? Parameters = null);

internal sealed record QualifiedObjectName(string Schema, string Name)
{
    internal string QualifiedName => $"[{Schema.Replace("]", "]]")}].[{Name.Replace("]", "]]")}]";

    internal static QualifiedObjectName Parse(string input)
    {
        var offset = 0;
        var schema = ReadPart();
        SkipSpace();
        if (offset >= input.Length || input[offset++] != '.') throw Invalid();
        var name = ReadPart();
        SkipSpace();
        if (offset != input.Length) throw Invalid();
        return new(schema, name);

        void SkipSpace() { while (offset < input.Length && char.IsWhiteSpace(input[offset])) offset++; }
        string ReadPart()
        {
            SkipSpace();
            var part = new StringBuilder();
            if (offset < input.Length && input[offset] == '[')
            {
                offset++;
                var closed = false;
                while (offset < input.Length)
                {
                    var ch = input[offset++];
                    if (ch != ']') { part.Append(ch); continue; }
                    if (offset < input.Length && input[offset] == ']') { part.Append(']'); offset++; }
                    else { closed = true; break; }
                }
                if (!closed) throw Invalid();
            }
            else
            {
                while (offset < input.Length && input[offset] != '.' && !char.IsWhiteSpace(input[offset]))
                {
                    var ch = input[offset++];
                    if (!(char.IsLetterOrDigit(ch) || ch is '_' or '@' or '#' or '$')) throw Invalid();
                    part.Append(ch);
                }
            }
            var value = part.ToString();
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw Invalid();
            return value;
        }
        static SqlServerToolException Invalid() => new(
            "Use a two-part schema.name in the current database; bracket identifiers containing special characters (escape ] as ]]).", "InvalidObjectName");
    }
}
