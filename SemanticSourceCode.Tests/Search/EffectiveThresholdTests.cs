using SemanticSourceCode.Cli;
using SemanticSourceCode.Search;
using Xunit;

namespace SemanticSourceCode.Tests.Search;

public class EffectiveThresholdTests
{
    private const string Query = "find the index";

    [Fact]
    public void AgreementBonusDoesNotRaiseItsOwnAdaptiveCutoff()
    {
        var boosted = new HybridResult { HybridScore = .70f, BaseHybridScore = .60f };
        var plain = new HybridResult { HybridScore = .65f };
        var estimator = new AdaptiveThreshold();
        var options = new AdaptiveThresholdOptions();

        var expected = estimator.Compute([.65f, .60f], options, Query);
        var adjustedWouldGive = estimator.Compute([.70f, .65f], options, Query);

        // Guard the premise: using adjusted scores would observably move the cutoff.
        Assert.Equal(.60f, expected, 5);
        Assert.Equal(.635f, adjustedWouldGive, 5);

        Assert.Equal(expected,
            SearchCommand.EffectiveThreshold([boosted, plain], estimator, options, 0f, Query), 5);
    }

    [Fact]
    public void ConfiguredMinimumWinsOverLowerAdaptiveEstimate()
    {
        var hit = new HybridResult { HybridScore = .31f };
        var effective = SearchCommand.EffectiveThreshold([hit], new AdaptiveThreshold(),
            new AdaptiveThresholdOptions(), .55f, Query);
        Assert.Equal(.55f, effective, 5);
    }
}
