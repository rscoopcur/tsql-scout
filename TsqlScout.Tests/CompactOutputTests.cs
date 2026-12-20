using System.Data;
using System.Text;
using System.Text.Json;
using TsqlScout.Cli;
using TsqlScout.Output;
using TsqlScout.Services;
using Xunit;

namespace TsqlScout.Tests;

public class CompactOutputTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task ReadsAtMostOneExtraRow(int count, bool truncated)
    {
        using var table = new DataTable();
        table.Columns.Add("value", typeof(int));
        for (var i = 0; i < count; i++)
            table.Rows.Add(i);

        using var reader = table.CreateDataReader();
        var result = await SqlQueryService.ReadResultAsync(reader, 2, default);
        Assert.Equal(Math.Min(count, 2), result.RowCount);
        Assert.Equal(truncated, result.Truncated);
        if (truncated)
            Assert.Equal(2, reader.GetInt32(0));
    }

    [Fact]
    public void CompactRowsPreserveValuesAndNamedRowsAvoidCollisions()
    {
        var format = CommandLineParser.Parse(["run-query", "--sql", "SELECT 1", "--output", "compact"]).Command.OutputFormat;
        Assert.Equal(OutputFormat.Compact, format);
        var names = new[] { "item", "ITEM", "item_2", "", "", "value" };
        var columns = names.Select(n => new QueryColumn(n, "sql_variant", "Object", true)).ToList();
        var longText = " \n漢字" + new string('x', 4096);
        object?[] values = [null, "", longText, 0, false, 123.4567890123456789m];
        var query = new QueryResult(1, false, columns, [values]);
        var envelope = ResultEnvelope.CreateSuccess("run-query", null, ["warning"], query);
        var json = ResultWriter.Serialize(OutputFormat.Json, envelope);
        var compact = ResultWriter.Serialize(format, envelope);
        Assert.DoesNotContain('\n', json);
        Assert.True(Encoding.UTF8.GetByteCount(compact) < Encoding.UTF8.GetByteCount(json));
        var named = JsonSerializer.Deserialize<JsonElement>(json).GetProperty("data").GetProperty("Rows")[0];
        var root = JsonSerializer.Deserialize<JsonElement>(compact);
        Assert.Equal("warning", root.GetProperty("warnings")[0].GetString());
        var data = root.GetProperty("data");
        var row = data.GetProperty("Rows")[0];
        Assert.Equal(JsonSerializer.Serialize(values), row.GetRawText());
        string[] keys = ["item", "ITEM_3", "item_2", "", "_2", "value"];
        for (int i = 0; i < keys.Length; i++)
        {
            Assert.Equal(names[i], data.GetProperty("Columns")[i].GetProperty("Name").GetString());
            Assert.Equal(row[i].GetRawText(), named.GetProperty(keys[i]).GetRawText());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SchemaHeaderReconstructsColumnMetadata(bool single)
    {
        var column = new ColumnSchemaResult("id", "int", false, true, false, null, 3, true);
        var table = new TableSchemaResult("dbo", "T", "dbo.T", [column], ["id"], [], []);
        object result = single ? table : new DatabaseSchemaResult("db", ["dbo"], [table]);
        var envelope = ResultEnvelope.CreateSuccess(single ? "get-table-schema" : "get-database-schema", null, [], result);
        var data = JsonSerializer.Deserialize<JsonElement>(ResultWriter.Serialize(OutputFormat.Compact, envelope)).GetProperty("data");
        var output = single ? data.GetProperty("Table") : data.GetProperty("Tables")[0];
        var fields = data.GetProperty("ColumnFields").EnumerateArray().Select(f => f.GetString()!).ToArray();
        var values = output.GetProperty("Columns")[0].EnumerateArray().ToArray();
        Assert.Equal(fields.Length, values.Length);
        var reconstructed = fields.Zip(values).ToDictionary(p => p.First, p => p.Second);
        Assert.Equal(column, JsonSerializer.Deserialize<ColumnSchemaResult>(JsonSerializer.Serialize(reconstructed)));
    }
}
