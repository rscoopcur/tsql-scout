using System.Text.Json.Serialization;

namespace TsqlScout.Output;

internal sealed record ResultEnvelope
{
    [JsonPropertyName("success")]
    public required bool Success { get; init; }

    [JsonPropertyName("command")]
    public required string Command { get; init; }

    [JsonPropertyName("connection")]
    public ConnectionSummary? Connection { get; init; }

    [JsonPropertyName("warnings")]
    public required IReadOnlyList<string> Warnings { get; init; }

    [JsonPropertyName("data")]
    public object? Data { get; init; }

    [JsonPropertyName("error")]
    public ErrorSummary? Error { get; init; }

    public static ResultEnvelope CreateSuccess(string command, ResolvedConnection? connection, IReadOnlyList<string> warnings, object data) =>
        new()
        {
            Success = true,
            Command = command,
            Connection = connection is null ? null : ConnectionSummary.From(connection),
            Warnings = warnings,
            Data = data
        };

    public static ResultEnvelope CreateFailure(string command, ResolvedConnection? connection, IReadOnlyList<string> warnings, string error, string? errorType) =>
        new()
        {
            Success = false,
            Command = command,
            Connection = connection is null ? null : ConnectionSummary.From(connection),
            Warnings = warnings,
            Error = new ErrorSummary(error, errorType ?? "Error")
        };
}

internal sealed record ConnectionSummary(
    [property: JsonPropertyName("server")] string Server,
    [property: JsonPropertyName("database")] string Database,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("user")] string? User,
    [property: JsonPropertyName("integratedSecurity")] bool IntegratedSecurity,
    [property: JsonPropertyName("encrypt")] bool Encrypt,
    [property: JsonPropertyName("trustServerCertificate")] bool TrustServerCertificate)
{
    public static ConnectionSummary From(ResolvedConnection connection) =>
        new(
            connection.Server,
            connection.Database,
            connection.Source,
            connection.User,
            connection.IntegratedSecurity,
            connection.Encrypt,
            connection.TrustServerCertificate);
}

internal sealed record ErrorSummary(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("type")] string Type);
