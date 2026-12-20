using TsqlScout.Cli;
using TsqlScout.Services;
using Xunit;

namespace TsqlScout.Tests;

public class ObjectCatalogTests
{
    [Fact]
    public void ObjectSearchAcceptsEverySupportedTypeAndBounds()
    {
        foreach (var type in new[] { "table", "view", "procedure", "function", "trigger", "type", "constraint", "synonym" })
        {
            var command = CommandLineParser.Parse(["search", "Name_%'", "--type", type.ToUpperInvariant(), "--max-rows", "1"]).Command;
            Assert.Equal(type, command.SearchType);
            Assert.Equal("Name_%'", command.SearchTerm);
            Assert.Equal(1, command.MaxRows);
        }
    }

    [Fact]
    public void DescribeAndDefinitionRequireOneQualifiedName()
    {
        foreach (var verb in new[] { "describe", "definition" })
        {
            var command = CommandLineParser.Parse([verb, "[odd.schema].[name]]part]", "--timeout-seconds", "3"]).Command;
            Assert.Equal("[odd.schema].[name]]part]", command.ObjectName);
            Assert.Equal(3, command.TimeoutSeconds);
            foreach (string[] args in new string[][]
            {
                [verb], [verb, "name"], [verb, "dbo.name", "dbo.other"],
                [verb, "dbo.name", "--type", "table"], [verb, "dbo.name", "--max-rows", "1001"]
            })
                Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(args));
        }
    }

    [Fact]
    public void QualifiedObjectNamesPreserveEscapedBracketsDotsAndUnicode()
    {
        var name = QualifiedObjectName.Parse(" [odd.schema] . [na]]me.\u00e9] ");
        Assert.Equal("odd.schema", name.Schema);
        Assert.Equal("na]me.\u00e9", name.Name);
        Assert.Equal("[odd.schema].[na]]me.\u00e9]", name.QualifiedName);
        Assert.Equal("[dbo].[plain]", QualifiedObjectName.Parse("dbo.plain").QualifiedName);
        Assert.Equal(new string('x', 128), QualifiedObjectName.Parse("dbo.[" + new string('x', 128) + "]").Name);
    }

    [Fact]
    public void QualifiedObjectNamesRejectMalformedOrCrossDatabaseNames()
    {
        foreach (var input in new[] { "", " ", "name", ".name", "dbo.", "dbo..name", "db.dbo.name", "[dbo].[name", "[dbo]tail.name", "dbo.na]me", "dbo.[a]b", "dbo.[]", "dbo.[a\0b]", "dbo." + new string('x', 129) })
            Assert.Throws<SqlServerToolException>(() => QualifiedObjectName.Parse(input));
    }

    [Fact]
    public void DefinitionStatusDoesNotTreatEveryNullAsEncryption()
    {
        Assert.Equal("non-module", ObjectCatalog.DefinitionStatus("U", null, false, null));
        Assert.Equal("encrypted", ObjectCatalog.DefinitionStatus("P", true, true, null));
        Assert.Equal("denied", ObjectCatalog.DefinitionStatus("P", null, false, null));
        Assert.Equal("unavailable", ObjectCatalog.DefinitionStatus("P", null, true, null));
        Assert.Equal("found", ObjectCatalog.DefinitionStatus("P", false, true, "SELECT 1"));
    }
}
