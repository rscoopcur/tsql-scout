using TsqlScout.Services;
using Xunit;

namespace TsqlScout.Tests;

public class SqlReadOnlyValidatorTests
{
    [Fact]
    public void Validate_AllowsSimpleSelectWithTrailingSemicolon()
    {
        SqlReadOnlyValidator.Validate("SELECT TOP 1 * FROM dbo.Users;");
    }

    [Fact]
    public void Validate_AllowsCteSelect()
    {
        SqlReadOnlyValidator.Validate("""
            WITH cte AS (
                SELECT 1 AS Id
            )
            SELECT * FROM cte;
            """);
    }

    [Fact]
    public void Validate_DoesNotBlockKeywordInsideStringLiteral()
    {
        SqlReadOnlyValidator.Validate("SELECT 'update' AS sample_text");
    }

    [Fact]
    public void Validate_BlocksUpdate()
    {
        var ex = Assert.Throws<SqlServerToolException>(() => SqlReadOnlyValidator.Validate("UPDATE dbo.Users SET Name = 'x'"));
        Assert.Equal("ReadOnlyValidationFailed", ex.ErrorType);
    }

    [Fact]
    public void Validate_BlocksSelectInto()
    {
        var ex = Assert.Throws<SqlServerToolException>(() => SqlReadOnlyValidator.Validate("SELECT * INTO dbo.CopyUsers FROM dbo.Users"));
        Assert.Equal("ReadOnlyValidationFailed", ex.ErrorType);
    }

    [Fact]
    public void Validate_BlocksMultipleStatements()
    {
        var ex = Assert.Throws<SqlServerToolException>(() => SqlReadOnlyValidator.Validate("SELECT 1; SELECT 2"));
        Assert.Equal("ReadOnlyValidationFailed", ex.ErrorType);
    }
}
