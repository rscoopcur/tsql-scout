using TsqlScout.Services;

namespace TsqlScout.Cli;

internal static partial class Discovery
{
    static partial void RegisterSearchTypes(List<SearchTypeDescriptor> types)
    {
        foreach (var type in ObjectCatalog.SearchTypes)
            types.Add(new(type, async (command, connection) => await new ObjectCatalog().SearchAsync(
                connection, command.SearchTerm!, command.SearchType!, command.MaxRows,
                command.TimeoutSeconds, command.CancellationToken)));
    }

    static partial void RegisterObjectCommands(List<DiscoveryCommand> commands)
    {
        foreach (var verb in new[] { "describe", "definition" })
            commands.Add(new(verb, $"{verb} <schema.name>", AssignObjectName, ValidateObjectName,
                async (command, connection) => await new ObjectCatalog().InspectAsync(connection,
                    QualifiedObjectName.Parse(command.ObjectName!), command.Name == "definition",
                    command.MaxRows, command.TimeoutSeconds, command.CancellationToken)));
    }

    private static void AssignObjectName(ParsedCommand command, string value)
    {
        if (command.ObjectName is not null)
            throw new CommandLineException($"{command.Name} accepts exactly one schema-qualified name.");
        command.ObjectName = value;
    }

    private static void ValidateObjectName(ParsedCommand command)
    {
        try { QualifiedObjectName.Parse(command.ObjectName ?? ""); }
        catch (SqlServerToolException ex) { throw new CommandLineException(ex.Message); }
    }
}

internal sealed partial class ParsedCommand
{
    public string? ObjectName { get; set; }
}
