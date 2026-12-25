using TsqlScout.Services;

namespace TsqlScout.Cli;

// Later discovery commands register in their own partial files so help and parsing
// advertise only executable commands.
internal static partial class Discovery
{
    private static readonly IReadOnlyList<SearchTypeDescriptor> SearchTypes = BuildSearchTypes();
    internal static readonly IReadOnlyList<DiscoveryCommand> Commands = BuildCommands();

    internal static DiscoveryCommand? Find(string name) =>
        Commands.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<SearchTypeDescriptor> BuildSearchTypes()
    {
        var types = new List<SearchTypeDescriptor>
        {
            new("column", async (command, connection) => await new ColumnSearch().ExecuteAsync(
                connection, command.SearchTerm!, command.MaxRows, command.TimeoutSeconds, command.CancellationToken))
        };
        RegisterSearchTypes(types);
        return types;
    }

    private static IReadOnlyList<DiscoveryCommand> BuildCommands()
    {
        var commands = new List<DiscoveryCommand>
        {
            new("search", $"search <name> --type <{string.Join('|', SearchTypes.Select(t => t.Name))}>",
                AssignSearchTerm, ValidateSearch,
                (command, connection) => SearchTypes.Single(t => t.Name == command.SearchType).ExecuteAsync(command, connection),
                ["--type"])
        };
        RegisterCapabilityCommands(commands);
        RegisterObjectCommands(commands);
        RegisterGraphCommands(commands);
        RegisterDiagnosticCommands(commands);
        return commands;
    }

    private static void AssignSearchTerm(ParsedCommand command, string value)
    {
        if (command.SearchTerm is not null)
            throw new CommandLineException("search accepts exactly one name.");
        command.SearchTerm = value;
    }

    private static void ValidateSearch(ParsedCommand command)
    {
        command.SearchType = command.SearchType?.ToLowerInvariant();
        var type = SearchTypes.FirstOrDefault(t => t.Name == command.SearchType);
        if (type is null)
            throw new CommandLineException($"search requires --type <{string.Join('|', SearchTypes.Select(t => t.Name))}>.");
        if (string.IsNullOrWhiteSpace(command.SearchTerm) || command.SearchTerm.Length > 128)
            throw new CommandLineException("search requires a nonblank name of at most 128 characters.");
        type.Validate?.Invoke(command);
    }

    static partial void RegisterCapabilityCommands(List<DiscoveryCommand> commands);
    static partial void RegisterObjectCommands(List<DiscoveryCommand> commands);
    static partial void RegisterGraphCommands(List<DiscoveryCommand> commands);
    static partial void RegisterDiagnosticCommands(List<DiscoveryCommand> commands);
    static partial void RegisterSearchTypes(List<SearchTypeDescriptor> types);
}

internal sealed record DiscoveryCommand(
    string Name,
    string Help,
    Action<ParsedCommand, string> AssignPositional,
    Action<ParsedCommand> Validate,
    Func<ParsedCommand, ResolvedConnection, Task<object>> ExecuteAsync,
    IReadOnlyList<string>? Options = null,
    DiscoveryOptionParser? ParseOption = null,
    bool RequiresConnection = true);

internal delegate bool DiscoveryOptionParser(ParsedCommand command, IReadOnlyList<string> args, ref int index);

internal sealed record SearchTypeDescriptor(
    string Name,
    Func<ParsedCommand, ResolvedConnection, Task<object>> ExecuteAsync,
    Action<ParsedCommand>? Validate = null);
