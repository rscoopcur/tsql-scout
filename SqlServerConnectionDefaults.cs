using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace TsqlScout;

internal static class SqlServerConnectionDefaults
{
    public const string EnvironmentKey = "TSCOUT_CONNECTION_STRING";

    public static bool ApplyEnvironment(ConnectionOptions options, string? value)
    {
        if (options.HasAnyExplicitValue || string.IsNullOrWhiteSpace(value))
            return false;

        options.ConnectionString = value;
        return true;
    }

    public static bool TryResolve(
        ConnectionOptions options,
        ConnectionOptions? cachedOptions,
        out ResolvedConnection resolvedConnection,
        out string error)
    {
        error = string.Empty;
        var merged = Merge(options, cachedOptions, out var source);

        if (!string.IsNullOrWhiteSpace(merged.ConnectionString))
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(merged.ConnectionString)
                {
                    ApplicationName = "TsqlScout"
                };

                resolvedConnection = new ResolvedConnection(
                    builder.ConnectionString,
                    source,
                    builder.DataSource,
                    string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "master" : builder.InitialCatalog,
                    builder.IntegratedSecurity,
                    builder.Encrypt,
                    builder.TrustServerCertificate,
                    string.IsNullOrWhiteSpace(builder.UserID) ? null : builder.UserID);

                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or NotSupportedException)
            {
                resolvedConnection = ResolvedConnection.Empty;
                error = "Invalid SQL Server connection string.";
                return false;
            }
        }

        var server = NormalizeServer(merged.Server);
        if (string.IsNullOrWhiteSpace(server))
        {
            resolvedConnection = ResolvedConnection.Empty;
            error = "No SQL connection configured. Provide --server or --connection-string, set TSCOUT_CONNECTION_STRING, or use a cached profile.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(merged.User) && string.IsNullOrWhiteSpace(merged.Password))
        {
            resolvedConnection = ResolvedConnection.Empty;
            error = "--password is required when --user is provided.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(merged.User) && merged.IntegratedSecurity == false)
        {
            resolvedConnection = ResolvedConnection.Empty;
            error = "Either provide --user/--password, or omit --integrated-security (defaults to true).";
            return false;
        }

        var builderFromParts = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = string.IsNullOrWhiteSpace(merged.Database) ? "master" : merged.Database,
            ApplicationName = "TsqlScout"
        };

        if (!string.IsNullOrWhiteSpace(merged.User))
        {
            builderFromParts.UserID = merged.User;
            builderFromParts.Password = merged.Password ?? string.Empty;
            builderFromParts.IntegratedSecurity = false;
        }
        else
        {
            builderFromParts.IntegratedSecurity = merged.IntegratedSecurity ?? true;
        }

        if (merged.TrustServerCertificate.HasValue)
        {
            builderFromParts.TrustServerCertificate = merged.TrustServerCertificate.Value;
        }

        if (merged.Encrypt.HasValue)
        {
            builderFromParts.Encrypt = merged.Encrypt.Value;
        }
        else if (merged.TrustServerCertificate == true)
        {
            builderFromParts.Encrypt = true;
        }

        resolvedConnection = new ResolvedConnection(
            builderFromParts.ConnectionString,
            source,
            builderFromParts.DataSource,
            builderFromParts.InitialCatalog,
            builderFromParts.IntegratedSecurity,
            builderFromParts.Encrypt,
            builderFromParts.TrustServerCertificate,
            string.IsNullOrWhiteSpace(builderFromParts.UserID) ? null : builderFromParts.UserID);

        return true;
    }

    public static ConnectionOptions Merge(ConnectionOptions cliOptions, ConnectionOptions? cachedOptions, out string source)
    {
        if (cliOptions.HasAnyExplicitValue)
        {
            source = cachedOptions is null ? "cli" : "cli+cache";
        }
        else
        {
            source = cachedOptions is null ? "none" : "cache";
        }

        var hasFieldLevelOverride =
            !string.IsNullOrWhiteSpace(cliOptions.Server) ||
            !string.IsNullOrWhiteSpace(cliOptions.Database) ||
            !string.IsNullOrWhiteSpace(cliOptions.User) ||
            !string.IsNullOrWhiteSpace(cliOptions.Password) ||
            cliOptions.IntegratedSecurity.HasValue ||
            cliOptions.Encrypt.HasValue ||
            cliOptions.TrustServerCertificate.HasValue;

        return new ConnectionOptions
        {
            ConnectionString = !string.IsNullOrWhiteSpace(cliOptions.ConnectionString)
                ? cliOptions.ConnectionString
                : hasFieldLevelOverride
                    ? null
                    : cachedOptions?.ConnectionString,
            Server = Prefer(cliOptions.Server, cachedOptions?.Server),
            Database = Prefer(cliOptions.Database, cachedOptions?.Database),
            User = Prefer(cliOptions.User, cachedOptions?.User),
            Password = Prefer(cliOptions.Password, cachedOptions?.Password),
            IntegratedSecurity = cliOptions.IntegratedSecurity ?? cachedOptions?.IntegratedSecurity,
            Encrypt = cliOptions.Encrypt ?? cachedOptions?.Encrypt,
            TrustServerCertificate = cliOptions.TrustServerCertificate ?? cachedOptions?.TrustServerCertificate
        };
    }

    public static ConnectionOptions CreatePersistedOptions(ConnectionOptions cliOptions, ConnectionOptions? cachedOptions, ResolvedConnection connection)
    {
        var mergedForCache = Merge(cliOptions, cachedOptions, out _);
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);

        return new ConnectionOptions
        {
            // Persist normalized connection fields so later CLI overrides can win.
            ConnectionString = null,
            Server = builder.DataSource,
            Database = string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "master" : builder.InitialCatalog,
            User = string.IsNullOrWhiteSpace(builder.UserID) ? null : builder.UserID,
            Password = builder.IntegratedSecurity ? null : builder.Password,
            IntegratedSecurity = builder.IntegratedSecurity,
            Encrypt = builder.Encrypt,
            TrustServerCertificate = builder.TrustServerCertificate
        };
    }

    private static string? Prefer(string? preferred, string? fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;

    private static string? NormalizeServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return server;
        }

        while (server.Contains("\\\\", StringComparison.Ordinal))
        {
            server = server.Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        return server;
    }
}

internal sealed class ConnectionOptions
{
    [JsonPropertyName("connectionString")]
    public string? ConnectionString { get; set; }

    [JsonPropertyName("server")]
    public string? Server { get; set; }

    [JsonPropertyName("database")]
    public string? Database { get; set; }

    [JsonPropertyName("user")]
    public string? User { get; set; }

    [JsonPropertyName("password")]
    public string? Password { get; set; }

    [JsonPropertyName("integratedSecurity")]
    public bool? IntegratedSecurity { get; set; }

    [JsonPropertyName("encrypt")]
    public bool? Encrypt { get; set; }

    [JsonPropertyName("trustServerCertificate")]
    public bool? TrustServerCertificate { get; set; }

    [JsonIgnore]
    public bool HasAnyExplicitValue =>
        !string.IsNullOrWhiteSpace(ConnectionString) ||
        !string.IsNullOrWhiteSpace(Server) ||
        !string.IsNullOrWhiteSpace(Database) ||
        !string.IsNullOrWhiteSpace(User) ||
        !string.IsNullOrWhiteSpace(Password) ||
        IntegratedSecurity.HasValue ||
        Encrypt.HasValue ||
        TrustServerCertificate.HasValue;
}

internal sealed record ResolvedConnection(
    string ConnectionString,
    string Source,
    string Server,
    string Database,
    bool IntegratedSecurity,
    bool Encrypt,
    bool TrustServerCertificate,
    string? User)
{
    public static ResolvedConnection Empty { get; } = new(
        string.Empty,
        "none",
        string.Empty,
        string.Empty,
        false,
        false,
        false,
        null);
}
