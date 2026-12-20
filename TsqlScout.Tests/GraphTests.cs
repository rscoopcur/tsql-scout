using TsqlScout.Cli;
using TsqlScout.Services;
using Xunit;

namespace TsqlScout.Tests;

public class GraphTests
{
    private static GraphNode Node(int id) => new(id, "dbo", "T" + id, $"[dbo].[T{id}]", "U");
    private static GraphLink Link(int from, int to, string name, params GraphColumn[] columns) =>
        new("foreign-key", name, Node(from), Node(to), columns);

    [Fact]
    public void GraphArgumentsAreBoundedAndCommandSpecific()
    {
        var parsed = CommandLineParser.Parse(["relationships", "[dbo].[a.b]", "--direction", "INCOMING", "--depth", "10", "--infer"]).Command;
        Assert.Equal("incoming", parsed.GraphDirection);
        Assert.Equal(10, parsed.GraphDepth);
        Assert.True(parsed.InferRelationships);
        var defaults = CommandLineParser.Parse(["dependencies", "dbo.x"]).Command;
        Assert.Equal("both", defaults.GraphDirection);
        Assert.Equal(1, defaults.GraphDepth);
        foreach (string[] args in new string[][]
        {
            ["relationships"], ["relationships", "x"], ["relationships", "dbo.x", "dbo.y"],
            ["relationships", "dbo.x", "--depth", "0"], ["relationships", "dbo.x", "--depth", "11"],
            ["relationships", "dbo.x", "--depth", "bad"], ["relationships", "dbo.x", "--direction", "sideways"],
            ["relationships", "dbo.x", "--infer", "false"], ["dependencies", "dbo.x", "--infer"],
            ["dependencies", "dbo.x", "--depth"], ["dependencies", "dbo.x", "--type", "table"]
        }) Assert.Throws<CommandLineException>(() => CommandLineParser.Parse(args));
    }

    [Fact]
    public async Task TraversalHonorsDirectionAndDepthAndEmitsCycleEdgesOnce()
    {
        GraphLink[] links = [Link(1, 2, "a"), Link(2, 3, "b"), Link(3, 1, "c")];
        Task<GraphBatch> Load(int id) => Task.FromResult(new GraphBatch(links.Where(l => l.From.Id == id || l.To.Id == id).ToArray()));
        var one = await GraphService.TraverseAsync(Node(1), "outgoing", 1, 200, Load);
        Assert.Single(one.Edges);
        Assert.Equal("a", one.Edges[0].Name);
        var incoming = await GraphService.TraverseAsync(Node(1), "incoming", 1, 200, Load);
        Assert.Equal("c", Assert.Single(incoming.Edges).Name);
        var cycle = await GraphService.TraverseAsync(Node(1), "both", 10, 200, Load);
        Assert.Equal(3, cycle.Edges.Count);
        Assert.Equal(3, cycle.Nodes.Count);
        Assert.False(cycle.Truncated);
        Assert.Equal("partial-or-unknown", cycle.MetadataVisibility);
    }

    [Fact]
    public async Task CompositeColumnsRetainOrdinalAndCapsReportTruncation()
    {
        GraphLink[] links = [Link(1, 2, "composite", new(2, "B", "Y"), new(1, "A", "X")), Link(1, 3, "other")];
        var graph = await GraphService.TraverseAsync(Node(1), "both", 1, 1,
            _ => Task.FromResult(new GraphBatch(links)));
        Assert.True(graph.Truncated);
        Assert.Equal(new[] { 1, 2 }, Assert.Single(graph.Edges).Columns.Select(c => c.Ordinal));
        Assert.Equal(2, graph.Nodes.Count);
    }

    [Fact]
    public async Task EmptyVisibleGraphDoesNotClaimCompleteMetadata()
    {
        var graph = await GraphService.TraverseAsync(Node(1), "both", 1, 200,
            _ => Task.FromResult(new GraphBatch([])));
        Assert.Empty(graph.Edges);
        Assert.Single(graph.Nodes);
        Assert.Equal("partial-or-unknown", graph.MetadataVisibility);
    }

    [Fact]
    public async Task TraversalStopsLoadingAsSoonAsAnExtraUniqueEdgeProvesTruncation()
    {
        var loads = 0;
        var graph = await GraphService.TraverseAsync(Node(1), "both", 10, 1, _ =>
        {
            loads++;
            return Task.FromResult(new GraphBatch([Link(1, 2, "first"), Link(1, 3, "extra")]));
        });
        Assert.True(graph.Truncated);
        Assert.Equal(1, loads);
        Assert.Equal("first", Assert.Single(graph.Edges).Name);
    }

    [Fact]
    public async Task InferredEdgesRemainExplicitAndDistinctFromDeclaredEdges()
    {
        var graph = await GraphService.TraverseAsync(Node(1), "both", 1, 200,
            _ => Task.FromResult(new GraphBatch([Link(1, 2, "FK"), new("inferred", "name-match", Node(1), Node(2), [new(1, "CustomerId", "CustomerId")])])));
        Assert.Equal(new[] { "foreign-key", "inferred" }, graph.Edges.Select(e => e.Kind));
    }
}
