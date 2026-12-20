using TsqlScout;
using TsqlScout.Cli;
using Xunit;

namespace TsqlScout.Tests;

public class ConnectionResolutionTests
{
    [Fact]
    public void UsesScoutEnvironmentKey() =>
        Assert.Equal("TSCOUT_CONNECTION_STRING", SqlServerConnectionDefaults.EnvironmentKey);

    [Fact]
    public void EnvironmentSuppliesCompleteConnectionAndCacheFields()
    {
        var options = new ConnectionOptions();
        Assert.True(SqlServerConnectionDefaults.ApplyEnvironment(options,
            "Server=example;Database=Sample;User ID=reader;Password=test-only"));
        Assert.True(SqlServerConnectionDefaults.TryResolve(options, null, out var resolved, out _));
        var saved = SqlServerConnectionDefaults.CreatePersistedOptions(options, null, resolved);
        Assert.Equal("example", saved.Server);
        Assert.Equal("Sample", saved.Database);
        Assert.Equal("test-only", saved.Password);
        Assert.Null(saved.ConnectionString);
    }

    [Fact]
    public void ExplicitSettingsAndBlankEnvironmentKeepExistingResolution()
    {
        var options = new ConnectionOptions();
        Assert.False(SqlServerConnectionDefaults.ApplyEnvironment(options, "  "));
        options.Database = "Override";
        Assert.False(SqlServerConnectionDefaults.ApplyEnvironment(options, "Server=env"));
        Assert.Null(options.ConnectionString);
        options.ConnectionString = "Server=cli";
        Assert.False(SqlServerConnectionDefaults.ApplyEnvironment(options, "Server=env"));
        Assert.Equal("Server=cli", options.ConnectionString);
    }

    [Fact]
    public void InvalidEnvironmentDoesNotRevealInputOrUseSavedServer()
    {
        var options = new ConnectionOptions();
        Assert.True(SqlServerConnectionDefaults.ApplyEnvironment(options, "private-marker=value"));
        Assert.False(SqlServerConnectionDefaults.TryResolve(options, new ConnectionOptions { Server = "old" },
            out _, out var error));
        Assert.DoesNotContain("private-marker", error);
    }

    [Fact]
    public void Merge_IgnoresCachedConnectionString_WhenCliProvidesFieldOverrides()
    {
        var cli = new ConnectionOptions
        {
            Database = "OverrideDb"
        };

        var cached = new ConnectionOptions
        {
            ConnectionString = "Server=cacheHost;Database=CacheDb;User Id=cacheUser;Password=cachePass;Encrypt=False;",
            Server = "cacheHost",
            Database = "CacheDb",
            User = "cacheUser",
            Password = "cachePass",
            Encrypt = false,
            IntegratedSecurity = false
        };

        var merged = SqlServerConnectionDefaults.Merge(cli, cached, out var source);

        Assert.Equal("cli+cache", source);
        Assert.Null(merged.ConnectionString);
        Assert.Equal("cacheHost", merged.Server);
        Assert.Equal("OverrideDb", merged.Database);
        Assert.Equal("cacheUser", merged.User);
    }

    [Fact]
    public void TryResolve_UsesCliOverridesAgainstCachedFields()
    {
        var cli = new ConnectionOptions
        {
            Database = "OverrideDb"
        };

        var cached = new ConnectionOptions
        {
            ConnectionString = "Server=cacheHost;Database=CacheDb;User Id=cacheUser;Password=cachePass;Encrypt=False;",
            Server = "cacheHost",
            Database = "CacheDb",
            User = "cacheUser",
            Password = "cachePass",
            Encrypt = false,
            IntegratedSecurity = false
        };

        var success = SqlServerConnectionDefaults.TryResolve(cli, cached, out var resolved, out var error);

        Assert.True(success, error);
        Assert.Equal("cacheHost", resolved.Server);
        Assert.Equal("OverrideDb", resolved.Database);
        Assert.Equal("cacheUser", resolved.User);
        Assert.Equal("cli+cache", resolved.Source);
    }

    [Fact]
    public void CreatePersistedOptions_FromConnectionString_PreservesSqlAuthPassword()
    {
        var cli = new ConnectionOptions
        {
            ConnectionString = "Server=cacheHost;Database=CacheDb;User Id=cacheUser;Password=cachePass;Encrypt=False;"
        };

        var resolved = new ResolvedConnection(
            "Server=cacheHost;Database=CacheDb;User Id=cacheUser;Password=cachePass;Encrypt=False;Application Name=TsqlScout",
            "cli",
            "cacheHost",
            "CacheDb",
            false,
            false,
            false,
            "cacheUser");

        var persisted = SqlServerConnectionDefaults.CreatePersistedOptions(cli, null, resolved);

        Assert.Null(persisted.ConnectionString);
        Assert.Equal("cacheHost", persisted.Server);
        Assert.Equal("CacheDb", persisted.Database);
        Assert.Equal("cacheUser", persisted.User);
        Assert.Equal("cachePass", persisted.Password);
        Assert.False(persisted.IntegratedSecurity);
    }

    [Fact]
    public void Parse_AllowsCheckConnectionWithoutExplicitOptions_ForCacheBackedRuns()
    {
        var result = CommandLineParser.Parse(["check-connection"]);

        Assert.False(result.ShowHelp);
        Assert.Equal("check-connection", result.Command.Name);
        Assert.False(result.Command.ConnectionOptions.HasAnyExplicitValue);
    }
}
