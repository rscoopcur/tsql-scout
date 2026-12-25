using System.Security.Cryptography;
using System.Text.Json;

namespace TsqlScout.Configuration;

internal sealed class ConnectionCacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _legacyCachePath;

    public string CachePath { get; }

    public ConnectionCacheStore()
    {
        var baseDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TsqlScout");

        CachePath = Path.Combine(baseDirectory, "tsql-scout.connection.json");
        _legacyCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SqlServerMcp",
            "sqlserver-mcp.connection.json");
    }

    public async Task<ConnectionOptions?> LoadAsync(bool migrateLegacy = true)
    {
        var effectivePath = GetEffectiveCachePath();
        if (effectivePath is null)
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(effectivePath);
        var payload = Unprotect(bytes);
        var options = JsonSerializer.Deserialize<ConnectionOptions>(payload, JsonOptions);

        if (migrateLegacy && effectivePath == _legacyCachePath && options is not null)
        {
            var normalizedPayload = Protect(JsonSerializer.SerializeToUtf8Bytes(options, JsonOptions));

            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await File.WriteAllBytesAsync(CachePath, normalizedPayload);
            TryRestrictPermissions(CachePath);
        }

        return options;
    }

    public async Task SaveAsync(ConnectionOptions cliOptions, ConnectionOptions? cachedOptions, ResolvedConnection connection)
    {
        var mergedForCache = SqlServerConnectionDefaults.CreatePersistedOptions(cliOptions, cachedOptions, connection);
        var json = JsonSerializer.SerializeToUtf8Bytes(mergedForCache, JsonOptions);
        var payload = Protect(json);
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        await File.WriteAllBytesAsync(CachePath, payload);
        TryRestrictPermissions(CachePath);
    }

    public Task<bool> ClearAsync()
    {
        var deleted = false;

        if (File.Exists(CachePath))
        {
            File.Delete(CachePath);
            deleted = true;
        }

        if (File.Exists(_legacyCachePath))
        {
            File.Delete(_legacyCachePath);
            deleted = true;
        }

        return Task.FromResult(deleted);
    }

    internal DateTimeOffset? GetModifiedUtc()
    {
        var path = GetEffectiveCachePath();
        return path is null ? null : new DateTimeOffset(File.GetLastWriteTimeUtc(path));
    }

    internal string? GetEffectiveCachePath()
    {
        if (File.Exists(CachePath))
        {
            return CachePath;
        }

        if (File.Exists(_legacyCachePath))
        {
            return _legacyCachePath;
        }

        return null;
    }

    private static byte[] Protect(byte[] payload)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(payload, null, DataProtectionScope.CurrentUser);
        }

        return payload;
    }

    private static byte[] Unprotect(byte[] payload)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(payload, null, DataProtectionScope.CurrentUser);
        }

        return payload;
    }

    private static void TryRestrictPermissions(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best effort only.
        }
    }
}
