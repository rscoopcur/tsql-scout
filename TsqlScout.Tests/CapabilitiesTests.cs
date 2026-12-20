using TsqlScout.Cli;
using Xunit;

namespace TsqlScout.Tests;

public class CapabilitiesTests
{
    [Fact]
    public async Task OfflineCapabilitiesNeverInvokePermissionOrCredentialLoader()
    {
        var calls = 0;
        var result = await Capabilities.CreateAsync(new ParsedCommand("capabilities"),
            _ =>
            {
                calls++;
                throw new InvalidOperationException("Credentials must not be loaded.");
            });
        Assert.Equal(0, calls);
        Assert.Equal("offline", result.Mode);
        Assert.Equal("unknown", result.PermissionStatus);
        Assert.All(result.Permissions, p => Assert.Equal("unknown", p.Value));
    }

    [Fact]
    public void CapabilitiesAdvertiseOnlyRegisteredCommandsAndActualFormats()
    {
        var names = Capabilities.CommandHelp.Keys;
        Assert.Contains("run-query", names);
        Assert.Contains("capabilities", names);
        Assert.All(Discovery.Commands, c => Assert.Contains(c.Name, names));
        Assert.Equal(new[] { "compact", "detailed", "json", "text" }, Capabilities.Formats);
    }

    [Fact]
    public async Task ConnectedCapabilitiesUseExplicitOptInAndPreserveUnknownPermissions()
    {
        var parsed = CommandLineParser.Parse(["capabilities", "--connected"]).Command;
        Assert.True(parsed.ConnectedCapabilities);
        var calls = 0;
        var result = await Capabilities.CreateAsync(parsed, _ =>
        {
            calls++;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["database.select"] = "granted" });
        });
        Assert.Equal(1, calls);
        Assert.Equal("connected", result.Mode);
        Assert.Equal("granted", result.Permissions["database.select"]);
        Assert.Equal("unknown", result.Permissions["server.viewServerState"]);
    }

    [Fact]
    public async Task UnavailableConnectedPermissionsRemainUnknown()
    {
        var command = new ParsedCommand("capabilities") { ConnectedCapabilities = true };
        var result = await Capabilities.CreateAsync(command,
            _ => throw new InvalidOperationException("Password=do-not-print"));
        Assert.Equal("unavailable", result.PermissionStatus);
        Assert.All(result.Permissions, p => Assert.Equal("unknown", p.Value));
    }

    [Fact]
    public void CommandHelpIncludesOnlySelectedUsageAndVersionUsesAssemblyVersion()
    {
        Assert.Contains("run-query (--sql", Capabilities.BuildHelp("run-query"));
        Assert.DoesNotContain("get-table-schema <", Capabilities.BuildHelp("run-query"));
        Assert.All(Discovery.Commands, c => Assert.Contains(c.Help, Capabilities.BuildHelp(c.Name)));
        Assert.False(string.IsNullOrWhiteSpace(Capabilities.Version));
    }

    [Fact]
    public async Task CapabilityParseFailuresNeverEchoMalformedSecrets()
    {
        var output = new StringWriter();
        var exit = await Capabilities.TryRunAsync(
            ["capabilities", "--output", "Password=do-not-print"], output);
        Assert.Equal(1, exit);
        Assert.DoesNotContain("do-not-print", output.ToString());
        Assert.Contains("Invalid capabilities arguments", output.ToString());
    }

    [Fact]
    public async Task VersionAndCommandHelpAreHandledBeforeConnectionResolution()
    {
        var output = new StringWriter();
        Assert.Equal(0, await Capabilities.TryRunAsync(["--version"], output));
        Assert.Equal(Capabilities.Version + Environment.NewLine, output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, await Capabilities.TryRunAsync(["run-query", "--help"], output));
        Assert.Contains("Usage: tsql-scout run-query", output.ToString());
        Assert.Null(await Capabilities.TryRunAsync(["check-connection"], output));
    }
}
