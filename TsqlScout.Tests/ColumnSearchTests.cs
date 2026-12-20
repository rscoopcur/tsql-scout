using TsqlScout.Cli;
using Xunit;

namespace TsqlScout.Tests;

public class ColumnSearchTests
{
    [Fact]
    public void SearchColumnParsesDefaultsAndExplicitBounds()
    {
        var defaults = CommandLineParser.Parse(["search", "CustomerId", "--type", "column"]).Command;
        Assert.Equal("search", defaults.Name);
        Assert.Equal("CustomerId", defaults.SearchTerm);
        Assert.Equal("column", defaults.SearchType);
        Assert.Equal(200, defaults.MaxRows);
        Assert.Equal(30, defaults.TimeoutSeconds);

        var bounded = CommandLineParser.Parse(["search", "CustomerId", "--type", "COLUMN", "--max-rows", "1000", "--timeout-seconds", "4"]).Command;
        Assert.Equal("column", bounded.SearchType);
        Assert.Equal(1000, bounded.MaxRows);
        Assert.Equal(4, bounded.TimeoutSeconds);
        Assert.Equal(new string('x', 128), CommandLineParser.Parse(["search", new string('x', 128), "--type", "column"]).Command.SearchTerm);
    }

    [Fact]
    public void SearchColumnRejectsInvalidTypeLengthAndLimits()
    {
        string[][] invalid =
        [
            ["search", "CustomerId"],
            ["search", "CustomerId", "--type", "invalid"],
            ["search", "--type", "column"],
            ["search", " ", "--type", "column"],
            ["search", new string('x', 129), "--type", "column"],
            ["search", "CustomerId", "another", "--type", "column"],
            ["search", "CustomerId", "--type", "column", "--max-rows", "0"],
            ["search", "CustomerId", "--type", "column", "--max-rows", "1001"],
            ["search", "CustomerId", "--type", "column", "--timeout-seconds", "0"],
            ["search", "CustomerId", "--type", "column", "--sql", "SELECT 1"],
            ["check-connection", "--type", "column"]
        ];
        foreach (var args in invalid)
            Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(args));
    }
}
