using TsqlScout.Services;
using System.Text.Json;

namespace TsqlScout.Output;

internal static class ResultWriter
{
    private static readonly JsonSerializerOptions TextOptions = new() { WriteIndented = true };

    public static Task<int> WriteAsync(OutputFormat format, ResultEnvelope envelope)
    {
        switch (format)
        {
            case OutputFormat.Detailed:
            case OutputFormat.Compact:
                Console.WriteLine(Serialize(format, envelope));
                break;
            case OutputFormat.Text:
                WriteText(WithNamedRows(envelope));
                break;
            default:
                throw new InvalidOperationException($"Unsupported output format '{format}'.");
        }

        return Task.FromResult(envelope.Success ? 0 : 1);
    }

    private static ResultEnvelope WithNamedRows(ResultEnvelope envelope) =>
        envelope.Data switch
        {
            QueryResult query => envelope with { Data = query.WithNamedRows() },
            DiagnosticReport { Data: QueryResult diagnosticRows } diagnostic =>
                envelope with { Data = diagnostic with { Data = diagnosticRows.WithNamedRows() } },
            _ => envelope
        };

    internal static string Serialize(OutputFormat format, ResultEnvelope envelope) =>
        JsonSerializer.Serialize(format == OutputFormat.Compact
            ? envelope with { Data = CompactData(envelope.Data) }
            : WithNamedRows(envelope));

    private static object? CompactData(object? data) => data switch
    {
        DatabaseSchemaResult db => new { db.Database, db.Schemas, ColumnFields, Tables = db.Tables.Select(CompactTable) },
        TableSchemaResult table => new { ColumnFields, Table = CompactTable(table) },
        _ => data
    };

    private static readonly string[] ColumnFields =
        ["Name", "SqlType", "Nullable", "Identity", "Computed", "Default", "Ordinal", "IsPrimaryKey"];

    private static object CompactTable(TableSchemaResult table) => new
    {
        table.Schema, table.Name,
        Columns = table.Columns.Select(c => new object?[]
            { c.Name, c.SqlType, c.Nullable, c.Identity, c.Computed, c.Default, c.Ordinal, c.IsPrimaryKey }),
        table.PrimaryKey, table.ForeignKeys, table.Indexes
    };

    private static void WriteText(ResultEnvelope envelope)
    {
        Console.WriteLine($"{envelope.Command}: {(envelope.Success ? "success" : "failure")}");

        if (envelope.Connection is not null)
        {
            Console.WriteLine($"server={envelope.Connection.Server} database={envelope.Connection.Database} source={envelope.Connection.Source}");
        }

        foreach (var warning in envelope.Warnings)
        {
            Console.WriteLine($"warning: {warning}");
        }

        if (envelope.Success)
        {
            if (envelope.Data is not null)
            {
                Console.WriteLine(JsonSerializer.Serialize(envelope.Data, TextOptions));
            }
        }
        else if (envelope.Error is not null)
        {
            Console.WriteLine($"error: {envelope.Error.Message}");
            Console.WriteLine($"type: {envelope.Error.Type}");
        }
    }
}

internal enum OutputFormat
{
    Compact,
    Detailed,
    Text
}
