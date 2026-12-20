using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using TsqlScout.Configuration;

namespace TsqlScout.Cli;

internal static class Capabilities
{
    internal static string Version => typeof(Capabilities).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Capabilities).Assembly.GetName().Version?.ToString() ?? "unknown";

    internal static readonly string[] Formats = ["compact", "detailed", "json", "text"];

    // Read registrations on demand: later discovery commands must never require a second list.
    internal static IReadOnlyDictionary<string, string> CommandHelp
    {
        get
        {
            var commands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [CommandNames.CheckConnection] = "check-connection",
                [CommandNames.GetDatabaseSchema] = "get-database-schema [--schema <schema>] [--table <schema.table>]",
                [CommandNames.GetTableSchema] = "get-table-schema <schema.table>",
                [CommandNames.RunQuery] = "run-query (--sql <sql> | --file <path>)",
                [CommandNames.ShowConnectionCache] = "show-connection-cache",
                [CommandNames.ClearConnectionCache] = "clear-connection-cache"
            };
            foreach (var command in Discovery.Commands)
                commands[command.Name] = command.Help;
            return commands;
        }
    }

    private static readonly (string Key, string Permission, string Scope)[] PermissionChecks =
    [
        ("database.viewDefinition", "VIEW DEFINITION", "DATABASE"),
        ("database.select", "SELECT", "DATABASE"),
        ("database.execute", "EXECUTE", "DATABASE"),
        ("database.viewDatabaseState", "VIEW DATABASE STATE", "DATABASE"),
        ("server.viewServerState", "VIEW SERVER STATE", "SERVER"),
        ("server.viewServerPerformanceState", "VIEW SERVER PERFORMANCE STATE", "SERVER")
    ];

    internal static string BuildHelp(string name)
    {
        if (!CommandHelp.TryGetValue(name, out var usage))
            throw new CommandLineException("Unknown help command.");
        var notes = name.ToLowerInvariant() switch
        {
            "capabilities" => "Offline by default: no credentials, cache or connection are read. Use --connected to inspect effective permissions using normal connection resolution. Unavailable permissions are unknown.",
            CommandNames.RunQuery => "Read-only SQL only. --max-rows defaults to 200 (maximum 1000); --timeout-seconds defaults to 30.",
            CommandNames.ShowConnectionCache => "Shows saved connection metadata without passwords. No connection options are accepted.",
            CommandNames.ClearConnectionCache => "Deletes the saved connection profile. No connection options are accepted.",
            _ => "Use connection options from tsql-scout --help. Discovery metadata is limited by SQL Server metadata visibility."
        };
        return $"TSQL Scout {Version}{Environment.NewLine}Usage: tsql-scout {usage}{Environment.NewLine}{notes}{Environment.NewLine}Output: --output <compact|detailed|json|text> (default compact). --help";
    }

    // Intercept local introspection before CliApplication can construct a cache store.
    // A supplied writer also provides a console-independent seam for malformed input tests.
    internal static async Task<int?> TryRunAsync(string[] args, TextWriter? writer = null)
    {
        writer ??= Console.Out;
        if (args.Length == 1 && args[0].Equals("--version", StringComparison.OrdinalIgnoreCase))
        {
            await writer.WriteLineAsync(Version);
            return 0;
        }
        if (args.Length == 0 || (args.Length == 1 && IsHelp(args[0])))
        {
            await writer.WriteLineAsync(CommandLineParser.BuildHelpText() + Environment.NewLine +
                "  --version  Show tool version without loading credentials." + Environment.NewLine +
                "  Use <command> --help for command-specific usage.");
            return 0;
        }
        if (args[0].Equals("help", StringComparison.OrdinalIgnoreCase) ||
            (args.Length == 2 && IsHelp(args[1])))
        {
            var name = args[0].Equals("help", StringComparison.OrdinalIgnoreCase)
                ? (args.Length == 2 ? args[1] : "") : args[0];
            if (!CommandHelp.ContainsKey(name))
            {
                await writer.WriteLineAsync("Unknown help command. Use tsql-scout --help.");
                return 1;
            }
            await writer.WriteLineAsync(BuildHelp(name));
            return 0;
        }
        if (!args[0].Equals("capabilities", StringComparison.OrdinalIgnoreCase))
            return null;

        ParsedCommand command;
        try
        {
            var parsed = CommandLineParser.Parse(args);
            if (parsed.ShowHelp)
            {
                await writer.WriteLineAsync(BuildHelp("capabilities"));
                return 0;
            }
            command = parsed.Command;
        }
        catch (CommandLineException)
        {
            // Parser diagnostics can include arbitrary option values. Never echo them here.
            await writer.WriteLineAsync("Invalid capabilities arguments. Use tsql-scout capabilities --help.");
            return 1;
        }
        var data = await CreateAsync(command);
        // This payload is machine-readable in every JSON format and has no connection identity.
        var envelope = Output.ResultEnvelope.CreateSuccess("capabilities", null, [], data);
        await writer.WriteLineAsync(command.OutputFormat == Output.OutputFormat.Text
            ? JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })
            : Output.ResultWriter.Serialize(command.OutputFormat, envelope));
        return 0;
    }

    private static bool IsHelp(string value) => value.Equals("--help", StringComparison.OrdinalIgnoreCase)
        || value.Equals("-h", StringComparison.OrdinalIgnoreCase);

    internal static async Task<CapabilitiesDocument> CreateAsync(ParsedCommand command,
        Func<ParsedCommand, Task<IReadOnlyDictionary<string, string>>>? probe = null)
    {
        var permissions = PermissionChecks.ToDictionary(p => p.Key, _ => "unknown");
        var status = "unknown";
        if (command.ConnectedCapabilities)
        {
            try
            {
                var measured = await (probe ?? ProbePermissionsAsync)(command);
                foreach (var key in permissions.Keys.ToArray())
                    if (measured.TryGetValue(key, out var value) && value is "granted" or "denied")
                        permissions[key] = value;
                status = "queried";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Connection strings, cache paths and SQL exceptions must not enter this payload.
                status = "unavailable";
            }
        }
        return new(Version, command.ConnectedCapabilities ? "connected" : "offline",
            CommandHelp.Keys.ToArray(), Formats,
            new(200, 1000, 30), status, permissions,
            "Effective permissions apply to the named database/server scope. Object grants and metadata visibility may differ; unknown is not denied. No database write commands are supported.");
    }

    private static async Task<IReadOnlyDictionary<string, string>> ProbePermissionsAsync(ParsedCommand command)
    {
        var options = command.ConnectionOptions;
        SqlServerConnectionDefaults.ApplyEnvironment(options,
            Environment.GetEnvironmentVariable(SqlServerConnectionDefaults.EnvironmentKey));
        var cached = string.IsNullOrWhiteSpace(options.ConnectionString)
            ? await new ConnectionCacheStore().LoadAsync() : null;
        if (!SqlServerConnectionDefaults.TryResolve(options, cached, out var resolved, out _))
            throw new InvalidOperationException("Connection unavailable.");
        await using var connection = new SqlConnection(resolved.ConnectionString);
        await connection.OpenAsync(command.CancellationToken);
        var results = new Dictionary<string, string>();
        foreach (var check in PermissionChecks)
        {
            await using var sql = new SqlCommand(
                check.Scope == "DATABASE"
                    ? "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', @permission)"
                    : "SELECT HAS_PERMS_BY_NAME(NULL, 'SERVER', @permission)", connection)
            { CommandTimeout = command.TimeoutSeconds ?? 30 };
            sql.Parameters.Add("@permission", System.Data.SqlDbType.NVarChar, 128).Value = check.Permission;
            try
            {
                var value = await sql.ExecuteScalarAsync(command.CancellationToken);
                results[check.Key] = value is int number ? number switch
                { 1 => "granted", 0 => "denied", _ => "unknown" } : "unknown";
            }
            catch (SqlException)
            {
                results[check.Key] = "unknown";
            }
        }
        return results;
    }
}

internal sealed record CapabilitiesDocument(string Version, string Mode, IReadOnlyList<string> Commands,
    IReadOnlyList<string> OutputFormats, CapabilityLimits Limits, string PermissionStatus,
    IReadOnlyDictionary<string, string> Permissions, string PermissionNotes);
internal sealed record CapabilityLimits(int DefaultMaxRows, int MaximumMaxRows, int DefaultTimeoutSeconds);

internal sealed partial class ParsedCommand
{
    internal bool ConnectedCapabilities { get; set; }
}

internal static partial class Discovery
{
    static partial void RegisterCapabilityCommands(List<DiscoveryCommand> commands) => commands.Add(new(
        "capabilities", "capabilities [--connected]",
        (_, _) => throw new CommandLineException("capabilities accepts no positional arguments."),
        command =>
        {
            if (command.UseConnectionCache)
                throw new CommandLineException("capabilities does not save connection profiles.");
        },
        async (command, _) => await Capabilities.CreateAsync(command),
        ["--connected"], ParseCapabilityOption, RequiresConnection: false));

    private static bool ParseCapabilityOption(ParsedCommand command, IReadOnlyList<string> args, ref int index)
    {
        if (!args[index].Equals("--connected", StringComparison.OrdinalIgnoreCase))
            return false;
        command.ConnectedCapabilities = true;
        index++;
        return true;
    }
}
