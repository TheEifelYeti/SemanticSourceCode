using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

public class DependencyGraphTests
{
    private static DependencyEdge Link(string a, string? b, string confidence = "resolved") =>
        new(a, b, "member", confidence, "App.cs", 1, 2, "call");

    [Fact]
    public void ShortestChoosesFewestHopsThroughCycles()
    {
        DependencyEdge[] links = [Link("A","B"), Link("A","C"), Link("B","A"),
            Link("B","D"), Link("D","E"), Link("C","E")];
        var path = DependencyGraph.Shortest(links, "A", "E", false);
        Assert.Equal(new[] { links[1], links[5] }, path);
        Assert.Null(DependencyGraph.Shortest(links, "E", "A", false));
    }

    [Fact]
    public void CandidatesRequireOptInAndUnknownTargetsCannotBridgeNodes()
    {
        DependencyEdge[] links = [Link("A","B","candidate"), Link("B","C"),
            Link("A",null,"unresolved"), Link("A","C","unresolved")];
        Assert.Null(DependencyGraph.Shortest(links, "A", "C", false));
        Assert.Equal(2, DependencyGraph.Shortest(links, "A", "C", true)!.Count);
    }

    [Fact]
    public void SameNodeUsesZeroHops() =>
        Assert.Empty(DependencyGraph.Shortest([], "A", "A", false)!);

    [Fact]
    public void FirstOrderedEvidenceWinsForParallelEdges()
    {
        DependencyEdge[] links = [Link("A","B"), Link("A","B","candidate")];
        Assert.Same(links[0], Assert.Single(DependencyGraph.Shortest(links, "A", "B", true)!));
    }
}
