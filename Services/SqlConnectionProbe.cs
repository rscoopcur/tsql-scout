using Microsoft.Data.SqlClient;

namespace TsqlScout.Services;

internal static class SqlConnectionProbe
{
    public static async Task CheckAsync(ResolvedConnection connection, CancellationToken cancellationToken)
    {
        await using var sqlConnection = new SqlConnection(connection.ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand("SELECT 1", sqlConnection);
        await command.ExecuteScalarAsync(cancellationToken);
    }
}
