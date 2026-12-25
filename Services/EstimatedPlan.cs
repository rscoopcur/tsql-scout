using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace TsqlScout.Services;

internal static class EstimatedPlan
{
    internal const int MaximumQueryCharacters = 100_000;
    internal const int MaximumPlanCharacters = 4_000_000;

    internal static void Validate(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > MaximumQueryCharacters)
            throw Invalid();
        // Keep existing restrictions, and require a single parsed SELECT batch. In particular,
        // SET SHOWPLAN_XML OFF or a second statement must never reach the isolated session.
        SqlReadOnlyValidator.Validate(sql);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var text = new StringReader(sql);
        if (parser.Parse(text, out var errors) is not TSqlScript script || errors.Count != 0 ||
            script.Batches.Count != 1 || script.Batches[0].Statements.Count != 1 ||
            script.Batches[0].Statements[0] is not SelectStatement { Into: null, On: null })
            throw Invalid();
        var visitor = new LocalReadOnlyVisitor();
        script.Accept(visitor);
        if (visitor.Rejected) throw Invalid();
    }

    private sealed class LocalReadOnlyVisitor : TSqlFragmentVisitor
    {
        internal bool Rejected { get; private set; }
        public override void ExplicitVisit(SchemaObjectName node)
        {
            if (node.ServerIdentifier is not null) Rejected = true;
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(OpenRowsetTableReference node) => Rejected = true;
        public override void ExplicitVisit(BulkOpenRowset node) => Rejected = true;
        public override void ExplicitVisit(OpenQueryTableReference node) => Rejected = true;
        public override void ExplicitVisit(AdHocTableReference node) => Rejected = true;
        public override void ExplicitVisit(SelectSetVariable node) => Rejected = true;
        public override void ExplicitVisit(NextValueForExpression node) => Rejected = true;
    }

    private static SqlServerToolException Invalid() =>
        new("Estimated plan requires one validated read-only SELECT statement.", "ReadOnlyValidationFailed");

    // No query text, XML, literals, object identifiers or parameter values leave this method.
    // No raw XML export is supported in this release.
    internal static PlanSummary Summarize(TextReader text)
    {
        using var xml = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumPlanCharacters
        });
        var operators = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "ShowPlanXML" ||
            xml.NamespaceURI != "http://schemas.microsoft.com/sqlserver/2004/07/showplan")
            throw new XmlException("Unexpected estimated plan document.");
        var statements = 0;
        var missingIndexes = 0;
        double? cost = null;
        double? estimatedRows = null;
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element ||
                xml.NamespaceURI != "http://schemas.microsoft.com/sqlserver/2004/07/showplan") continue;
            switch (xml.LocalName)
            {
                case "StmtSimple":
                    statements++;
                    cost = Add(cost, ReadNumber(xml, "StatementSubTreeCost"));
                    estimatedRows = Add(estimatedRows, ReadNumber(xml, "StatementEstRows"));
                    break;
                case "RelOp":
                    // Operator strings are engine labels, not identifiers. Permit only simple
                    // labels and avoid arbitrary text or raw attributes.
                    var name = xml.GetAttribute("PhysicalOp") ?? "Other";
                    if (name.Length > 80 || !name.All(ch => char.IsAsciiLetter(ch) || ch is ' ' or '-' or '(' or ')'))
                        name = "Other";
                    operators[name] = operators.GetValueOrDefault(name) + 1;
                    break;
                case "MissingIndex":
                    missingIndexes++;
                    break;
            }
        }
        if (statements == 0) throw new XmlException("No estimated SQL statement was returned.");
        return new(statements, cost, estimatedRows, missingIndexes, operators);
    }

    private static double? ReadNumber(XmlReader xml, string name) =>
        double.TryParse(xml.GetAttribute(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
            ? result : null;
    private static double? Add(double? a, double? b) => b.HasValue && double.IsFinite((a ?? 0) + b.Value)
        ? (a ?? 0) + b.Value : a;

    internal static async Task<PlanSummary> ExecuteAsync(SqlConnection isolatedConnection, string sql, int timeout,
        CancellationToken cancellationToken)
    {
        Validate(sql);
        // The caller must use Pooling=false and dispose this connection on ALL paths.
        // Enabling SHOWPLAN is a separate command. If it fails, never submit the query.
        await using (var enable = new SqlCommand("SET SHOWPLAN_XML ON;", isolatedConnection) { CommandTimeout = timeout })
            await enable.ExecuteNonQueryAsync(cancellationToken);
        await using var command = new SqlCommand(sql, isolatedConnection) { CommandTimeout = timeout };
        void Cancel() { try { command.Cancel(); } catch { /* session is always disposed */ } }
        using var interruption = cancellationToken.Register(Cancel);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, cancellationToken);
            try
            {
                if (!await reader.ReadAsync(cancellationToken) || reader.FieldCount != 1 || reader.IsDBNull(0) ||
                    !reader.GetDataTypeName(0).Equals("nvarchar", StringComparison.OrdinalIgnoreCase))
                    throw new SqlServerToolException("Engine did not return an estimated plan; no result data is exposed.", "PlanUnavailable");
                // SET SHOWPLAN_XML returns nvarchar(max), unlike the XML-typed query-plan DMV.
                // Stream the text and validate the ShowPlanXML root without retaining it.
                using var text = reader.GetTextReader(0);
                var result = Summarize(text);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch
            {
                // Stop before disposal drains an oversized/failed plan stream.
                Cancel();
                throw;
            }
        }
        catch
        {
            Cancel();
            throw;
        }
    }
}

internal sealed record PlanSummary(int StatementCount, double? EstimatedCost, double? EstimatedRows,
    int MissingIndexCount, IReadOnlyDictionary<string, int> PhysicalOperators);
