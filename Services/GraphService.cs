using System.Data;
using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal sealed class GraphService
{
    // Every endpoint is joined to sys.objects before projecting its name. Dependency
    // text can disclose names of invisible objects, so never project those raw names.
    private const string Endpoints = """
        JOIN sys.objects src ON src.object_id = e.FromId AND src.is_ms_shipped = 0
        JOIN sys.schemas ss ON ss.schema_id = src.schema_id
        JOIN sys.objects dst ON dst.object_id = e.ToId AND dst.is_ms_shipped = 0
        JOIN sys.schemas ds ON ds.schema_id = dst.schema_id
        """;

    private const string Projection = """
        e.EdgeName, src.object_id, ss.name, src.name, src.type,
        dst.object_id, ds.name, dst.name, dst.type
        """;

    internal async Task<GraphResult> ExecuteAsync(ResolvedConnection connection, QualifiedObjectName name,
        bool dependencies, string direction, int depth, bool infer, int? maxRows, int? timeoutSeconds,
        CancellationToken cancellationToken)
    {
        Validate(direction, depth, maxRows ?? 200);
        if (timeoutSeconds is <= 0 || dependencies && infer)
            throw new SqlServerToolException("Use a positive timeout; inference is available only for relationships.", "InvalidArgument");
        await using var sql = new SqlConnection(connection.ConnectionString);
        await sql.OpenAsync(cancellationToken);
        var timeout = timeoutSeconds ?? 30;
        await using var lookup = new SqlCommand("""
            SELECT o.object_id, s.name, o.name, o.type FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name = @schema AND o.name = @name AND o.is_ms_shipped = 0;
            """, sql) { CommandTimeout = timeout };
        lookup.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = name.Schema;
        lookup.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name.Name;
        GraphNode root;
        await using (var reader = await lookup.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new("missing-or-invisible", name.QualifiedName, direction, depth, "partial-or-unknown", false, [], []);
            root = ReadNode(reader, 0);
        }
        try
        {
            return await TraverseAsync(root, direction, depth, maxRows ?? 200, async id =>
            {
                var links = await ReadLinksAsync(sql, id, direction, dependencies ? "dependency" : "foreign-key",
                    maxRows ?? 200, timeout, cancellationToken);
                if (infer)
                    links.AddRange(await ReadLinksAsync(sql, id, direction, "inferred", maxRows ?? 200, timeout, cancellationToken));
                return new GraphBatch(links);
            }, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is 229 or 208)
        {
            // Never turn denied/unsupported dependency catalogs into an empty success.
            return new(ex.Number == 229 ? "denied" : "unavailable", root.QualifiedName,
                direction, depth, "partial-or-unknown", false, [root], []);
        }
    }

    internal static async Task<GraphResult> TraverseAsync(GraphNode root, string direction, int depth,
        int limit, Func<int, Task<GraphBatch>> load, CancellationToken cancellationToken = default)
    {
        Validate(direction, depth, limit);
        var nodes = new Dictionary<int, GraphNode> { [root.Id] = root };
        var edges = new List<GraphEdge>();
        var seenEdges = new HashSet<(string, string, int, int)>();
        var visited = new HashSet<int> { root.Id };
        var queue = new Queue<(int Id, int Level)>();
        queue.Enqueue((root.Id, 0));
        var truncated = false;
        while (queue.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Level >= depth) continue;
            var batch = await load(item.Id);
            truncated |= batch.Truncated;
            foreach (var link in batch.Links)
            {
                var outgoing = link.From.Id == item.Id && direction is "outgoing" or "both";
                var incoming = link.To.Id == item.Id && direction is "incoming" or "both";
                if (!outgoing && !incoming) continue;
                if (!seenEdges.Add((link.Kind, link.Name, link.From.Id, link.To.Id))) continue;
                if (edges.Count >= limit)
                {
                    truncated = true;
                    queue.Clear();
                    break;
                }
                nodes.TryAdd(link.From.Id, link.From);
                nodes.TryAdd(link.To.Id, link.To);
                edges.Add(new(link.Kind, link.Name, link.From.QualifiedName, link.To.QualifiedName,
                    link.Columns.OrderBy(c => c.Ordinal).ToArray()));
                var next = outgoing ? link.To.Id : link.From.Id;
                if (visited.Add(next)) queue.Enqueue((next, item.Level + 1));
            }
        }
        return new("found", root.QualifiedName, direction, depth, "partial-or-unknown", truncated,
            nodes.Values.OrderBy(n => n.QualifiedName, StringComparer.Ordinal).ToArray(), edges);
    }

    private static void Validate(string direction, int depth, int limit)
    {
        if (direction is not ("incoming" or "outgoing" or "both") || depth is < 1 or > 10 || limit is < 1 or > 1000)
            throw new SqlServerToolException("Use incoming/outgoing/both, depth 1 to 10 and 1 to 1000 edges.", "InvalidArgument");
    }

    private static GraphNode ReadNode(SqlDataReader reader, int offset)
    {
        var schema = reader.GetString(offset + 1);
        var name = reader.GetString(offset + 2);
        return new(reader.GetInt32(offset), schema, name, new QualifiedObjectName(schema, name).QualifiedName,
            reader.GetString(offset + 3).Trim());
    }

    private static async Task<List<GraphLink>> ReadLinksAsync(SqlConnection sql, int id, string direction,
        string kind, int limit, int timeout, CancellationToken cancellationToken)
    {
        // Limit whole FK constraints before joining their columns, preserving composite keys.
        var source = kind switch
        {
            "foreign-key" => """
                SELECT fk.object_id AS EdgeId, fk.name AS EdgeName,
                    fk.parent_object_id AS FromId, fk.referenced_object_id AS ToId
                FROM sys.foreign_keys fk
                """,
            "dependency" => """
                SELECT DISTINCT d.referencing_id AS EdgeId, N'dependency' AS EdgeName,
                    d.referencing_id AS FromId, d.referenced_id AS ToId
                FROM sys.sql_expression_dependencies d
                WHERE d.referencing_class = 1 AND d.referenced_class = 1
                    AND d.referenced_server_name IS NULL AND d.referenced_database_name IS NULL
                    AND d.referenced_id IS NOT NULL
                """,
            _ => """
                SELECT c.column_id AS EdgeId, N'name-match' AS EdgeName,
                    c.object_id AS FromId, pk.object_id AS ToId,
                    c.name AS FromColumn, pc.name AS ToColumn
                FROM sys.indexes pk
                JOIN sys.index_columns ic ON ic.object_id = pk.object_id AND ic.index_id = pk.index_id AND ic.key_ordinal = 1
                JOIN sys.columns pc ON pc.object_id = ic.object_id AND pc.column_id = ic.column_id
                JOIN sys.objects target ON target.object_id = pk.object_id
                JOIN sys.columns c ON c.name = pc.name AND c.object_id <> pk.object_id
                    AND c.user_type_id = pc.user_type_id AND c.max_length = pc.max_length
                    AND c.precision = pc.precision AND c.scale = pc.scale
                    AND (c.collation_name = pc.collation_name
                        OR (c.collation_name IS NULL AND pc.collation_name IS NULL))
                JOIN sys.objects origin ON origin.object_id = c.object_id AND origin.schema_id = target.schema_id
                WHERE pk.is_primary_key = 1 AND origin.type = 'U' AND target.type = 'U'
                    AND pc.name = target.name + N'Id'
                    AND NOT EXISTS (SELECT 1 FROM sys.index_columns multi WHERE multi.object_id = pk.object_id
                        AND multi.index_id = pk.index_id AND multi.key_ordinal > 1)
                    AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns declared
                        WHERE declared.parent_object_id = c.object_id AND declared.parent_column_id = c.column_id
                            AND declared.referenced_object_id = pk.object_id)
                """
        };
        var columns = kind == "foreign-key"
            ? ", fkc.constraint_column_id, fc.name, tc.name"
            : kind == "inferred" ? ", 1, e.FromColumn, e.ToColumn" : ", 0, CAST(NULL AS nvarchar(128)), CAST(NULL AS nvarchar(128))";
        var join = kind == "foreign-key" ? """
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = e.EdgeId
            JOIN sys.columns fc ON fc.object_id = e.FromId AND fc.column_id = fkc.parent_column_id
            JOIN sys.columns tc ON tc.object_id = e.ToId AND tc.column_id = fkc.referenced_column_id
            """ : "";
        var query = $"""
            WITH candidates AS ({source}), bounded AS (
                SELECT TOP (@take) e.* FROM candidates e
                {Endpoints}
                WHERE (@out = 1 AND e.FromId = @id) OR (@in = 1 AND e.ToId = @id)
                ORDER BY ss.name, src.name, ds.name, dst.name, e.EdgeName, e.EdgeId
            )
            SELECT {Projection}{columns} FROM bounded e {Endpoints} {join}
            ORDER BY ss.name, src.name, ds.name, dst.name, e.EdgeName, e.EdgeId, 10;
            """;
        await using var command = new SqlCommand(query, sql) { CommandTimeout = timeout };
        command.Parameters.Add("@id", SqlDbType.Int).Value = id;
        command.Parameters.Add("@take", SqlDbType.Int).Value = limit + 1;
        command.Parameters.Add("@out", SqlDbType.Bit).Value = direction is "outgoing" or "both";
        command.Parameters.Add("@in", SqlDbType.Bit).Value = direction is "incoming" or "both";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var links = new Dictionary<(string, int, int), GraphLink>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            var from = ReadNode(reader, 1);
            var to = ReadNode(reader, 5);
            var key = (name, from.Id, to.Id);
            if (!links.TryGetValue(key, out var link))
            {
                link = new(kind, name, from, to, new List<GraphColumn>());
                links.Add(key, link);
            }
            if (!reader.IsDBNull(10) && !reader.IsDBNull(11))
                ((List<GraphColumn>)link.Columns).Add(new(reader.GetInt32(9), reader.GetString(10), reader.GetString(11)));
        }
        return links.Values.ToList();
    }
}

internal sealed record GraphNode(int Id, string SchemaName, string ObjectName, string QualifiedName, string ObjectType);
internal sealed record GraphColumn(int Ordinal, string FromColumn, string ToColumn);
internal sealed record GraphLink(string Kind, string Name, GraphNode From, GraphNode To, IReadOnlyList<GraphColumn> Columns);
internal sealed record GraphBatch(IReadOnlyList<GraphLink> Links, bool Truncated = false);
internal sealed record GraphEdge(string Kind, string Name, string From, string To, IReadOnlyList<GraphColumn> Columns);
internal sealed record GraphResult(string Status, string Root, string Direction, int Depth, string MetadataVisibility,
    bool Truncated, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges);
