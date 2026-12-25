using TsqlScout.Configuration;
using TsqlScout.Output;
using TsqlScout.Services;

namespace TsqlScout.Cli;

internal static class CliApplication
{
    public static async Task<int> RunAsync(string[] args)
    {
        CommandParseResult parseResult;
        try
        {
            parseResult = CommandLineParser.Parse(args);
        }
        catch (CommandLineException ex)
        {
            return await WriteFailureAsync(args.Length > 0 && Discovery.IsDiagnostic(args[0])
                ? "Invalid diagnostic arguments. See command help." : ex.Message, "parse-command", null);
        }

        if (parseResult.ShowHelp)
        {
            Console.WriteLine(CommandLineParser.BuildHelpText());
            return 0;
        }

        if (Discovery.Find(parseResult.Command.Name) is { RequiresConnection: false } localCommand)
        {
            try
            {
                var data = await localCommand.ExecuteAsync(parseResult.Command, null!);
                return await ResultWriter.WriteAsync(parseResult.Command.OutputFormat,
                    ResultEnvelope.CreateSuccess(parseResult.Command.Name, null, Array.Empty<string>(), data));
            }
            catch (Exception ex)
            {
                return await WriteFailureAsync(ex.Message, parseResult.Command.Name, null,
                    errorType: ex.GetType().Name, format: parseResult.Command.OutputFormat);
            }
        }

        var diagnostic = Discovery.IsDiagnostic(parseResult.Command.Name);
        var cacheStore = new ConnectionCacheStore();
        if (parseResult.Command.Name == CommandNames.ShowConnectionCache)
        {
            try
            {
                return await ResultWriter.WriteAsync(
                    parseResult.Command.OutputFormat,
                    ResultEnvelope.CreateSuccess(
                        parseResult.Command.Name,
                        null,
                        Array.Empty<string>(),
                        await HandleShowCacheAsync(cacheStore)));
            }
            catch (SqlServerToolException ex)
            {
                return await WriteFailureAsync(ex.Message, parseResult.Command.Name, null, errorType: ex.ErrorType, format: parseResult.Command.OutputFormat);
            }
        }

        if (parseResult.Command.Name == CommandNames.ClearConnectionCache)
        {
            return await ResultWriter.WriteAsync(
                parseResult.Command.OutputFormat,
                ResultEnvelope.CreateSuccess(
                        parseResult.Command.Name,
                        null,
                        Array.Empty<string>(),
                    await HandleClearCacheAsync(cacheStore)));
        }

        var fromEnvironment = SqlServerConnectionDefaults.ApplyEnvironment(
            parseResult.Command.ConnectionOptions,
            Environment.GetEnvironmentVariable(SqlServerConnectionDefaults.EnvironmentKey));
        ConnectionOptions? cachedOptions = null;
        try
        {
            // A complete connection string already supplies every connection setting.
            if (string.IsNullOrWhiteSpace(parseResult.Command.ConnectionOptions.ConnectionString) &&
                (!diagnostic || !parseResult.Command.ConnectionOptions.HasAnyExplicitValue))
                cachedOptions = await cacheStore.LoadAsync(migrateLegacy: !diagnostic);
            if (diagnostic)
            {
                parseResult.Command.DiagnosticCachePath = cachedOptions is null ? cacheStore.CachePath : cacheStore.GetEffectiveCachePath();
                if (cachedOptions is not null)
                    parseResult.Command.DiagnosticCacheModifiedUtc = cacheStore.GetModifiedUtc();
            }
        }
        catch (Exception ex)
        {
            return await WriteFailureAsync(diagnostic ? "Cached profile unavailable." : $"Failed to load the cached connection profile: {ex.Message}", parseResult.Command.Name, null, format: parseResult.Command.OutputFormat);
        }

        if (!SqlServerConnectionDefaults.TryResolve(parseResult.Command.ConnectionOptions, cachedOptions, out var connection, out var resolveError))
        {
            if (fromEnvironment)
                resolveError = $"Invalid {SqlServerConnectionDefaults.EnvironmentKey} value.";
            return await WriteFailureAsync(resolveError, parseResult.Command.Name, null, format: parseResult.Command.OutputFormat);
        }

        if (fromEnvironment)
        {
            connection = connection with { Source = "environment" };
        }

        var schemaService = new SqlSchemaService();
        var queryService = new SqlQueryService();
        var warnings = new List<string>();

        if (parseResult.Command.ConnectionOptions.HasAnyExplicitValue && cachedOptions is not null && connection.Source == "cli+cache")
        {
            warnings.Add("CLI connection values overrode the cached connection profile where provided.");
        }

        try
        {
            object data = parseResult.Command.Name switch
            {
                CommandNames.CheckConnection => await HandleCheckConnectionAsync(cacheStore, parseResult.Command, connection, cachedOptions),
                CommandNames.GetDatabaseSchema => await schemaService.GetDatabaseSchemaAsync(connection, parseResult.Command.SchemaFilter, parseResult.Command.TableFilter, parseResult.Command.CancellationToken),
                CommandNames.GetTableSchema => await schemaService.GetTableSchemaAsync(connection, parseResult.Command.TableName!, parseResult.Command.CancellationToken),
                CommandNames.RunQuery => await queryService.ExecuteReadOnlyQueryAsync(connection, parseResult.Command.Sql!, parseResult.Command.MaxRows, parseResult.Command.TimeoutSeconds, parseResult.Command.CancellationToken),
                _ when Discovery.Find(parseResult.Command.Name) is { } discovery => await discovery.ExecuteAsync(parseResult.Command, connection),
                _ => throw new InvalidOperationException($"Unsupported command '{parseResult.Command.Name}'.")
            };

            var outputConnection = data is DiagnosticReport report
                ? connection with { User = null, Database = report.Target.ActualDatabase ?? connection.Database }
                : connection;
            return await ResultWriter.WriteAsync(
                parseResult.Command.OutputFormat,
                ResultEnvelope.CreateSuccess(parseResult.Command.Name, outputConnection, warnings, data));
        }
        catch (SqlServerToolException ex)
        {
            return await WriteFailureAsync(ex.Message, parseResult.Command.Name, diagnostic ? connection with { User = null } : connection, warnings, ex.ErrorType, parseResult.Command.OutputFormat);
        }
        catch (Exception ex)
        {
            return await WriteFailureAsync(diagnostic ? "Diagnostic unavailable; details withheld to protect SQL and credentials." : ex.Message, parseResult.Command.Name, diagnostic ? connection with { User = null } : connection, warnings, ex.GetType().Name, parseResult.Command.OutputFormat);
        }
    }

    private static async Task<object> HandleCheckConnectionAsync(ConnectionCacheStore cacheStore, ParsedCommand command, ResolvedConnection connection, ConnectionOptions? cachedOptions)
    {
        await SqlConnectionProbe.CheckAsync(connection, command.CancellationToken);

        if (command.UseConnectionCache)
        {
            await cacheStore.SaveAsync(command.ConnectionOptions, cachedOptions, connection);
        }

        return new
        {
            status = "connected",
            cacheUpdated = command.UseConnectionCache
        };
    }

    private static async Task<object> HandleShowCacheAsync(ConnectionCacheStore cacheStore)
    {
        var cached = await cacheStore.LoadAsync();
        if (cached is null)
        {
            throw new SqlServerToolException("No cached connection profile exists.", "CacheNotFound");
        }

        if (!SqlServerConnectionDefaults.TryResolve(new ConnectionOptions(), cached, out var resolved, out var error))
        {
            throw new SqlServerToolException(error, "CacheInvalid");
        }

        return new
        {
            exists = true,
            path = cacheStore.CachePath,
            server = resolved.Server,
            database = resolved.Database,
            user = resolved.User,
            integratedSecurity = resolved.IntegratedSecurity,
            encrypt = resolved.Encrypt,
            trustServerCertificate = resolved.TrustServerCertificate
        };
    }

    private static async Task<object> HandleClearCacheAsync(ConnectionCacheStore cacheStore)
    {
        var deleted = await cacheStore.ClearAsync();
        return new
        {
            exists = false,
            deleted,
            path = cacheStore.CachePath
        };
    }

    private static Task<int> WriteFailureAsync(
        string error,
        string command,
        ResolvedConnection? connection,
        IReadOnlyList<string>? warnings = null,
        string? errorType = null,
        OutputFormat format = OutputFormat.Compact)
    {
        var envelope = ResultEnvelope.CreateFailure(command, connection, warnings ?? Array.Empty<string>(), error, errorType);
        return ResultWriter.WriteAsync(format, envelope);
    }
}

internal static class CommandNames
{
    public const string CheckConnection = "check-connection";
    public const string GetDatabaseSchema = "get-database-schema";
    public const string GetTableSchema = "get-table-schema";
    public const string RunQuery = "run-query";
    public const string ShowConnectionCache = "show-connection-cache";
    public const string ClearConnectionCache = "clear-connection-cache";
}
