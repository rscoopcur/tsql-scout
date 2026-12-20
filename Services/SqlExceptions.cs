namespace TsqlScout.Services;

internal sealed class SqlServerToolException(string message, string errorType) : Exception(message)
{
    public string ErrorType { get; } = errorType;
}
