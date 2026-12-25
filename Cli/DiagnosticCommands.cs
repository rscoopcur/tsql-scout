using TsqlScout.Services;

namespace TsqlScout.Cli;

internal static partial class Discovery
{
    internal static string[] DiagnosticNames =>
        ["doctor", "server-info", "permissions", "blocking", "slow-queries", "indexes", "missing-indexes", "table-size", "estimated-plan"];

    static partial void RegisterDiagnosticCommands(List<DiscoveryCommand> commands)
    {
        foreach (var name in DiagnosticNames)
        {
            var table = name is "indexes" or "table-size" or "missing-indexes";
            var plan = name == "estimated-plan";
            var options = new List<string> { "--expect-server", "--expect-database" };
            if (plan) options.AddRange(["--sql", "--file"]);
            commands.Add(new(name,
                name + (plan ? " (--sql <select> | --file <path>)" : table ? " [<schema.table>]" : "")
                     + " [--expect-server <actual-name>] [--expect-database <name>]",
                (command, value) =>
                {
                    if (!table || command.ObjectName is not null)
                        throw new CommandLineException("Unexpected diagnostic positional argument.");
                    command.ObjectName = value;
                },
                ValidateDiagnostic,
                async (command, connection) => await new DiagnosticService().ExecuteAsync(command, connection),
                options, ParseDiagnosticOption));
        }
    }

    internal static bool IsDiagnostic(string name) => DiagnosticNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool ParseDiagnosticOption(ParsedCommand command, IReadOnlyList<string> args, ref int index)
    {
        var option = args[index].ToLowerInvariant();
        if (option is not ("--expect-server" or "--expect-database")) return false;
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--") ||
            string.IsNullOrWhiteSpace(args[index + 1]))
            throw new CommandLineException("Missing expected target name.");
        if (option == "--expect-server")
        {
            if (command.ExpectedServer is not null) throw new CommandLineException("Duplicate expected server.");
            command.ExpectedServer = args[index + 1];
        }
        else
        {
            if (command.ExpectedDatabase is not null) throw new CommandLineException("Duplicate expected database.");
            command.ExpectedDatabase = args[index + 1];
        }
        index += 2;
        return true;
    }

    private static void ValidateDiagnostic(ParsedCommand command)
    {
        if (command.TimeoutSeconds > 300)
            throw new CommandLineException("Diagnostic timeout must not exceed 300 seconds.");
        if (command.UseConnectionCache)
            throw new CommandLineException("Diagnostics do not save or migrate connection profiles.");
        var options = command.ConnectionOptions;
        if (options.ConnectionString is not null && string.IsNullOrWhiteSpace(options.ConnectionString))
            throw new CommandLineException("Explicit connection string is empty.");
        if (options.Server is not null && string.IsNullOrWhiteSpace(options.Server) ||
            options.Database is not null && string.IsNullOrWhiteSpace(options.Database) ||
            options.User is not null && string.IsNullOrWhiteSpace(options.User) ||
            options.Password is not null && string.IsNullOrWhiteSpace(options.Password))
            throw new CommandLineException("Explicit connection fields cannot be empty.");
        if (options.User is not null && options.IntegratedSecurity == true)
            throw new CommandLineException("Conflicting authentication options.");
        // Do not silently reuse another target's credentials or endpoint in an operational diagnostic.
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            if (options.Server is not null || options.Database is not null || options.User is not null ||
                options.Password is not null || options.IntegratedSecurity.HasValue ||
                options.Encrypt.HasValue || options.TrustServerCertificate.HasValue)
                throw new CommandLineException("A complete connection string cannot be combined with individual fields.");
        }
        else if (options.HasAnyExplicitValue)
        {
            if (string.IsNullOrWhiteSpace(options.Server) || string.IsNullOrWhiteSpace(options.Database))
                throw new CommandLineException("Diagnostics require both --server and --database when using individual connection fields.");
            if ((options.User is null) != (options.Password is null))
                throw new CommandLineException("Diagnostics require both --user and --password for SQL authentication.");
        }
        if (command.ObjectName is not null)
        {
            try { QualifiedObjectName.Parse(command.ObjectName); }
            catch (SqlServerToolException) { throw new CommandLineException("Invalid two-part table name."); }
        }
        if (command.Name != "estimated-plan") return;
        if ((command.Sql is null) == (command.SqlFilePath is null))
            throw new CommandLineException("estimated-plan requires exactly one --sql or --file.");
        if (command.SqlFilePath is not null)
        {
            try
            {
                var file = new FileInfo(command.SqlFilePath);
                if (!file.Exists || file.Length > EstimatedPlan.MaximumQueryCharacters * 4L)
                    throw new IOException();
                command.Sql = File.ReadAllText(file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { throw new CommandLineException("Estimated plan file is unavailable or too large."); }
        }
        try { EstimatedPlan.Validate(command.Sql!); }
        catch (SqlServerToolException) { throw new CommandLineException("Estimated plan requires one validated read-only SELECT statement."); }
    }
}

internal sealed partial class ParsedCommand
{
    internal string? ExpectedServer { get; set; }
    internal string? ExpectedDatabase { get; set; }
    internal string? DiagnosticCachePath { get; set; }
    internal DateTimeOffset? DiagnosticCacheModifiedUtc { get; set; }
}
