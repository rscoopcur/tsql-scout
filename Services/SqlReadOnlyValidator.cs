using System.Text;
using System.Text.RegularExpressions;

namespace TsqlScout.Services;

internal static partial class SqlReadOnlyValidator
{
    private static readonly string[] BlockedKeywords =
    [
        "insert",
        "update",
        "delete",
        "merge",
        "truncate",
        "alter",
        "create",
        "drop",
        "exec",
        "execute",
        "sp_executesql",
        "dbcc",
        "grant",
        "revoke",
        "deny",
        "backup",
        "restore",
        "begin transaction",
        "commit",
        "rollback",
        "set identity_insert"
    ];

    public static void Validate(string sql)
    {
        var normalized = Normalize(sql);
        var trimmedStatement = normalized.TrimEnd(';', ' ');

        if (string.IsNullOrWhiteSpace(trimmedStatement))
        {
            throw new SqlServerToolException("SQL query is empty after normalization.", "ReadOnlyValidationFailed");
        }

        if (trimmedStatement.Contains(';'))
        {
            throw new SqlServerToolException("run-query accepts a single read-only statement only.", "ReadOnlyValidationFailed");
        }

        foreach (var blockedKeyword in BlockedKeywords)
        {
            if (KeywordRegex(blockedKeyword).IsMatch(trimmedStatement))
            {
                throw new SqlServerToolException($"Blocked SQL keyword detected: '{blockedKeyword}'.", "ReadOnlyValidationFailed");
            }
        }

        if (SelectIntoRegex().IsMatch(trimmedStatement))
        {
            throw new SqlServerToolException("SELECT INTO is not allowed because it writes data.", "ReadOnlyValidationFailed");
        }

        if (!trimmedStatement.StartsWith("select ", StringComparison.Ordinal) &&
            !trimmedStatement.StartsWith("with ", StringComparison.Ordinal))
        {
            throw new SqlServerToolException("Only SELECT statements and CTE-based SELECT statements are allowed.", "ReadOnlyValidationFailed");
        }

        if (trimmedStatement.StartsWith("with ", StringComparison.Ordinal) &&
            !ContainsSelectAfterCte(trimmedStatement))
        {
            throw new SqlServerToolException("CTE statements must terminate in a SELECT.", "ReadOnlyValidationFailed");
        }
    }

    private static string Normalize(string sql)
    {
        var withoutBlockComments = BlockCommentRegex().Replace(sql, " ");
        var withoutLineComments = LineCommentRegex().Replace(withoutBlockComments, " ");
        var builder = new StringBuilder(withoutLineComments.Length);
        var inString = false;

        for (var i = 0; i < withoutLineComments.Length; i++)
        {
            var ch = withoutLineComments[i];

            if (inString)
            {
                if (ch == '\'' && i + 1 < withoutLineComments.Length && withoutLineComments[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                if (ch == '\'')
                {
                    inString = false;
                    builder.Append(' ');
                }

                continue;
            }

            if (ch == '\'')
            {
                inString = true;
                builder.Append(' ');
                continue;
            }

            builder.Append(char.IsWhiteSpace(ch) ? ' ' : char.ToLowerInvariant(ch));
        }

        return WhitespaceRegex().Replace(builder.ToString(), " ").Trim();
    }

    private static bool ContainsSelectAfterCte(string statement)
    {
        var depth = 0;
        for (var i = 0; i < statement.Length; i++)
        {
            var ch = statement[i];
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0 && i + 7 <= statement.Length)
            {
                var span = statement.AsSpan(i);
                if (span.StartsWith(" select", StringComparison.Ordinal) ||
                    span.StartsWith("select ", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockCommentRegex();

    [GeneratedRegex(@"--.*?$", RegexOptions.Multiline)]
    private static partial Regex LineCommentRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\bselect\b.+\binto\b", RegexOptions.Singleline)]
    private static partial Regex SelectIntoRegex();

    private static Regex KeywordRegex(string keyword) =>
        new(@"\b" + Regex.Escape(keyword).Replace(@"\ ", @"\s+") + @"\b", RegexOptions.Compiled);
}
