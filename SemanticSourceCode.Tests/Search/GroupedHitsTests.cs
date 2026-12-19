using SemanticSourceCode.Cli;
using SemanticSourceCode.Search;
using Xunit;

namespace SemanticSourceCode.Tests.Search;

public class GroupedHitsTests
{
    private static HybridResult Hit(string id, string parent = "", float score = .8f) =>
        new() { Chunk = new() { Id = id, ParentChunkId = parent, MemberName = "Run" }, HybridScore = score };

    [Fact]
    public void BestFragmentKeepsItsIdentityAndLeavesRoomForAnotherOverload()
    {
        var best = Hit("part2", "owner");
        var overload = Hit("other");
        var hits = SearchCommand.SelectHits([best, Hit("owner"), Hit("part3", "owner"), overload, Hit("last")],
            .5f, 2, new SearchOptions().GroupSplitMethods);
        Assert.Equal(new[] { best, overload }, hits);
    }

    [Fact]
    public void BelowThresholdOwnerDoesNotHideEligibleContinuation()
    {
        var part = Hit("part", "owner", .5f);
        Assert.Same(part, Assert.Single(SearchCommand.SelectHits([Hit("owner", score: .4f), part], .5f, 1, true)));
    }

    [Fact]
    public void DisabledGroupingPreservesSeparateFragments()
    {
        var hits = SearchCommand.SelectHits([Hit("owner"), Hit("part", "owner")], .5f, 2, false);
        Assert.Equal(2, hits.Count);
    }
}
