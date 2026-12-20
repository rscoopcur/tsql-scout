using TsqlScout.Services;

namespace TsqlScout.Cli;

internal static partial class Discovery
{
    static partial void RegisterGraphCommands(List<DiscoveryCommand> commands)
    {
        foreach (var verb in new[] { "relationships", "dependencies" })
            commands.Add(new(verb,
                $"{verb} <schema.name> [--direction <incoming|outgoing|both>] [--depth <1..10>]" +
                    (verb == "relationships" ? " [--infer]" : ""),
                AssignObjectName, ValidateGraph,
                async (command, connection) => await new GraphService().ExecuteAsync(connection,
                    QualifiedObjectName.Parse(command.ObjectName!), command.Name == "dependencies",
                    command.GraphDirection, command.GraphDepth, command.InferRelationships,
                    command.MaxRows, command.TimeoutSeconds, command.CancellationToken),
                verb == "relationships" ? ["--direction", "--depth", "--infer"] : ["--direction", "--depth"],
                ParseGraphOption));
    }

    private static void ValidateGraph(ParsedCommand command)
    {
        ValidateObjectName(command);
        command.GraphDirection = command.GraphDirection.ToLowerInvariant();
        if (command.GraphDirection is not ("incoming" or "outgoing" or "both"))
            throw new CommandLineException("--direction must be incoming, outgoing or both.");
        if (command.GraphDepth is < 1 or > 10)
            throw new CommandLineException("--depth must be between 1 and 10.");
    }

    private static bool ParseGraphOption(ParsedCommand command, IReadOnlyList<string> args, ref int index)
    {
        var option = args[index].ToLowerInvariant();
        if (option == "--infer")
        {
            command.InferRelationships = true;
            index++;
            return true;
        }
        if (option is not ("--direction" or "--depth")) return false;
        if (++index >= args.Count) throw new CommandLineException($"Missing value for {option}.");
        var value = args[index++];
        if (option == "--direction") command.GraphDirection = value;
        else
        {
            if (!int.TryParse(value, out var depth)) throw new CommandLineException("--depth must be between 1 and 10.");
            command.GraphDepth = depth;
        }
        return true;
    }
}

internal sealed partial class ParsedCommand
{
    internal string GraphDirection { get; set; } = "both";
    internal int GraphDepth { get; set; } = 1;
    internal bool InferRelationships { get; set; }
}
