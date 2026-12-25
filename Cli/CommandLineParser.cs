using TsqlScout.Output;

namespace TsqlScout.Cli;

internal static class CommandLineParser
{
    public static CommandParseResult Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return new CommandParseResult(new ParsedCommand(CommandNames.CheckConnection), true);
        }

        var index = 0;
        var first = args[index];
        var looksLikeVerb = !first.StartsWith("--", StringComparison.Ordinal);
        var commandName = looksLikeVerb ? first : CommandNames.CheckConnection;

        if (looksLikeVerb)
        {
            index++;
        }

        var command = new ParsedCommand(commandName);
        while (index < args.Count)
        {
            var token = args[index];

            if (string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase) || string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase))
            {
                return new CommandParseResult(command, true);
            }

            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                AssignPositional(command, token);
                index++;
                continue;
            }

            var discovery = Discovery.Find(command.Name);
            if (discovery is not null)
            {
                var option = token.ToLowerInvariant();
                if (!IsSharedOption(option) && !(discovery.Options?.Contains(option) ?? false))
                    throw new CommandLineException($"Unknown option '{token}' for command '{command.Name}'.");
                if (discovery.ParseOption is not null && discovery.ParseOption(command, args, ref index))
                    continue;
            }

            switch (token.ToLowerInvariant())
            {
                case "--connection-cache":
                    command.UseConnectionCache = true;
                    index++;
                    break;
                case "--connection-string":
                    command.ConnectionOptions.ConnectionString = ReadValue(args, ref index, token);
                    break;
                case "--server":
                    command.ConnectionOptions.Server = ReadValue(args, ref index, token);
                    break;
                case "--database":
                    command.ConnectionOptions.Database = ReadValue(args, ref index, token);
                    break;
                case "--user":
                    command.ConnectionOptions.User = ReadValue(args, ref index, token);
                    break;
                case "--password":
                    command.ConnectionOptions.Password = ReadValue(args, ref index, token);
                    break;
                case "--integrated-security":
                    command.ConnectionOptions.IntegratedSecurity = ReadBoolean(args, ref index, token);
                    break;
                case "--encrypt":
                    command.ConnectionOptions.Encrypt = ReadBoolean(args, ref index, token);
                    break;
                case "--trust-server-certificate":
                    command.ConnectionOptions.TrustServerCertificate = ReadBoolean(args, ref index, token);
                    break;
                case "--schema":
                    command.SchemaFilter = ReadValue(args, ref index, token);
                    break;
                case "--type" when command.Name.Equals("search", StringComparison.OrdinalIgnoreCase):
                    command.SearchType = ReadValue(args, ref index, token);
                    break;
                case "--table":
                    command.TableFilter = ReadValue(args, ref index, token);
                    break;
                case "--sql":
                    if (Discovery.IsDiagnostic(command.Name) && command.Sql is not null)
                        throw new CommandLineException("Duplicate SQL option.");
                    command.Sql = ReadValue(args, ref index, token);
                    break;
                case "--file":
                    if (Discovery.IsDiagnostic(command.Name) && command.SqlFilePath is not null)
                        throw new CommandLineException("Duplicate SQL file option.");
                    command.SqlFilePath = ReadValue(args, ref index, token);
                    break;
                case "--max-rows":
                    command.MaxRows = ReadPositiveInt(args, ref index, token);
                    break;
                case "--timeout-seconds":
                    command.TimeoutSeconds = ReadPositiveInt(args, ref index, token);
                    break;
                case "--output":
                    command.OutputFormat = ParseOutputFormat(ReadValue(args, ref index, token));
                    break;
                default:
                    throw new CommandLineException($"Unknown option '{token}'.");
            }
        }

        NormalizeAndValidate(command);
        return new CommandParseResult(command, false);
    }

    public static string BuildHelpText() =>
        $$"""
        TSQL Scout helps agents inspect SQL Server faster.
        Usage: tsql-scout <command> [options]

        Commands:
          check-connection
          get-database-schema [--schema <schema>] [--table <schema.table>]
          get-table-schema <schema.table>
          run-query (--sql <sql> | --file <path>)
          show-connection-cache
          clear-connection-cache
        {{string.Join(Environment.NewLine, Discovery.Commands.Select(c => "  " + c.Help))}}

        Connection options:
          --connection-string <value>
          --server <value>
          --database <value>
          --user <value>
          --password <value>
          --integrated-security <true|false>
          --encrypt <true|false>
          --trust-server-certificate <true|false>
          --connection-cache  Save after check-connection only. Includes SQL passwords.
                              Windows uses user protection. Unix stores plaintext.
          With no connection flags, TSCOUT_CONNECTION_STRING takes precedence over the cache.
          Individual flags ignore the environment and merge with saved fields.
          A complete --connection-string overrides all fields and skips the cache.

        Query limits:
          --max-rows <positive integer> (default 200, maximum 1000)
          --timeout-seconds <positive integer> (default 30)

        Shared options:
          --output <compact|detailed|json|text> (default: compact)
          --help

        Notes:
          - If no command is provided but connection options are supplied, the tool runs check-connection.
          - Use --output detailed for named JSON fields. The json alias gives the same output. Use a read-only SQL account.
          - run-query is read-only and rejects write or side-effect SQL.
        """;

    private static void NormalizeAndValidate(ParsedCommand command)
    {
        command.Name = command.Name.ToLowerInvariant();

        if (!IsKnownCommand(command.Name))
        {
            throw new CommandLineException($"Unknown command '{command.Name}'.");
        }

        if (Discovery.Find(command.Name) is { } discovery)
        {
            command.TimeoutSeconds ??= 30;
            command.MaxRows ??= 200;
            if (command.MaxRows > 1000)
                throw new CommandLineException("--max-rows must not exceed 1000.");
            discovery.Validate(command);
            return;
        }

        if (command.Name is CommandNames.ShowConnectionCache or CommandNames.ClearConnectionCache)
        {
            if (command.ConnectionOptions.HasAnyExplicitValue)
            {
                throw new CommandLineException($"{command.Name} does not accept connection options.");
            }

            return;
        }

        if (command.Name == CommandNames.GetTableSchema && string.IsNullOrWhiteSpace(command.TableName))
        {
            throw new CommandLineException("get-table-schema requires a table name. Use '<schema.table>' or '--table <schema.table>'.");
        }

        if (command.Name == CommandNames.RunQuery)
        {
            if (!string.IsNullOrWhiteSpace(command.Sql) && !string.IsNullOrWhiteSpace(command.SqlFilePath))
            {
                throw new CommandLineException("run-query accepts either --sql or --file, not both.");
            }

            if (string.IsNullOrWhiteSpace(command.Sql) && string.IsNullOrWhiteSpace(command.SqlFilePath))
            {
                throw new CommandLineException("run-query requires either --sql <query> or --file <path>.");
            }

            if (!string.IsNullOrWhiteSpace(command.SqlFilePath))
            {
                if (!File.Exists(command.SqlFilePath))
                {
                    throw new CommandLineException($"SQL file '{command.SqlFilePath}' was not found.");
                }

                command.Sql = File.ReadAllText(command.SqlFilePath);
            }

            if (string.IsNullOrWhiteSpace(command.Sql))
            {
                throw new CommandLineException("run-query resolved to an empty SQL statement.");
            }
        }

        command.TimeoutSeconds ??= 30;
        command.MaxRows ??= 200;
    }

    private static bool IsKnownCommand(string name) =>
        name is CommandNames.CheckConnection
            or CommandNames.GetDatabaseSchema
            or CommandNames.GetTableSchema
            or CommandNames.RunQuery
            or CommandNames.ShowConnectionCache
            or CommandNames.ClearConnectionCache || Discovery.Find(name) is not null;

    private static bool IsSharedOption(string option) => option is
        "--connection-string" or "--server" or "--database" or "--user" or "--password"
        or "--integrated-security" or "--encrypt" or "--trust-server-certificate"
        or "--connection-cache" or "--output" or "--max-rows" or "--timeout-seconds";

    private static void AssignPositional(ParsedCommand command, string value)
    {
        if (Discovery.Find(command.Name) is { } discovery)
        {
            discovery.AssignPositional(command, value);
            return;
        }
        if (command.Name == CommandNames.GetTableSchema)
        {
            command.TableName ??= value;
            command.TableFilter ??= value;
            return;
        }

        if (command.Name == CommandNames.RunQuery)
        {
            command.Sql ??= value;
            return;
        }

        if (command.Name == CommandNames.GetDatabaseSchema)
        {
            command.TableFilter ??= value;
            return;
        }

        throw new CommandLineException($"Unexpected positional argument '{value}' for command '{command.Name}'.");
    }

    private static string ReadValue(IReadOnlyList<string> args, ref int index, string option)
    {
        if (index + 1 >= args.Count)
        {
            throw new CommandLineException($"Missing value for '{option}'.");
        }

        index += 2;
        return args[index - 1];
    }

    private static bool ReadBoolean(IReadOnlyList<string> args, ref int index, string option)
    {
        var value = ReadValue(args, ref index, option);
        if (!bool.TryParse(value, out var result))
        {
            throw new CommandLineException($"'{option}' expects 'true' or 'false'.");
        }

        return result;
    }

    private static int ReadPositiveInt(IReadOnlyList<string> args, ref int index, string option)
    {
        var value = ReadValue(args, ref index, option);
        if (!int.TryParse(value, out var result) || result <= 0)
        {
            throw new CommandLineException($"'{option}' expects a positive integer.");
        }

        return result;
    }

    private static OutputFormat ParseOutputFormat(string value) =>
        value.ToLowerInvariant() switch
        {
            "detailed" or "json" => OutputFormat.Detailed,
            "compact" => OutputFormat.Compact,
            "text" => OutputFormat.Text,
            _ => throw new CommandLineException($"Unsupported output format '{value}'. Use 'compact', 'detailed', 'json' or 'text'.")
        };
}

internal sealed partial class ParsedCommand
{
    public ParsedCommand(string name)
    {
        Name = name;
    }

    public string Name { get; set; }
    public string? SearchTerm { get; set; }
    public string? SearchType { get; set; }
    public ConnectionOptions ConnectionOptions { get; } = new();
    public bool UseConnectionCache { get; set; }
    public string? SchemaFilter { get; set; }
    public string? TableFilter { get; set; }
    public string? TableName { get; set; }
    public string? Sql { get; set; }
    public string? SqlFilePath { get; set; }
    public int? MaxRows { get; set; }
    public int? TimeoutSeconds { get; set; }
    public OutputFormat OutputFormat { get; set; } = OutputFormat.Compact;
    public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
}

internal sealed record CommandParseResult(ParsedCommand Command, bool ShowHelp);

internal sealed class CommandLineException(string message) : Exception(message);
