using Moq;
using SemanticSourceCode.Models;
using SemanticSourceCode.Search;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Search;

public class AgreementTests
{
    [Theory]
    [InlineData("search for orders", false, .559f)]
    [InlineData("search for orders", true, .559f)]
    [InlineData("find orders, please!", false, .559f)]
    [InlineData("find\torders\tnow", false, .559f)]
    [InlineData("GetOrders", false, .51f)]
    [InlineData("find orders", false, .51f)]
    [InlineData("find  orders", false, .51f)]
    [InlineData("", false, .51f)]
    public async Task OnlyCorroboratedLeaderGetsBonus(string query, bool rrf, float expected)
    {
        var db = new Mock<IVectorDatabase>();
        var index = new Mock<IKeywordIndex>();
        var first = new CodeChunk { Id = "a" };
        var other = new CodeChunk { Id = "b" };
        float[] vector = [1f];
        db.Setup(x => x.SearchSimilarWithScoresAsync(vector, 4))
            .ReturnsAsync(new List<(CodeChunk, float)> { (first, .6f), (other, .5f) });
        index.Setup(x => x.SearchKeywordMatchesAsync(query, 4))
            .ReturnsAsync(new List<(CodeChunk, float)> { (other, 1f), (first, .3f) });
        var service = new HybridSearchService(db.Object, index.Object, new ResultRanker());
        var hits = await service.SearchAsync(vector, query, 2, hybridOptions: new HybridOptions { UseRrf = rrf });
        var leader = hits.Single(r => r.Chunk == first);
        Assert.Equal(expected, leader.HybridScore, 5);
        Assert.Equal(.51f, leader.BaseHybridScore ?? leader.HybridScore, 5);
        Assert.Equal(.65f, hits.Single(r => r.Chunk == other).HybridScore, 5);
        if (rrf) Assert.Equal(.7f + .3f * 61 / 62, leader.FusionScore!.Value, 5);
    }

    [Theory]
    [InlineData(.6f, .3f, .7f, .3f)]
    [InlineData(.5f, 0f, .7f, .3f)]
    [InlineData(.5f, .3f, 0f, 1f)]
    [InlineData(.5f, .3f, 1f, 0f)]
    public void NoBonusForTiesOrMissingSignals(float runnerUp, float keyword, float sw, float kw)
    {
        var hit = new HybridResult { SemanticScore = .6f, KeywordScore = keyword, HybridScore = .51f };
        HybridSearchService.RewardAgreement(hit, runnerUp,
            new HybridOptions { SemanticWeight = sw, KeywordWeight = kw });
        Assert.Null(hit.BaseHybridScore);
        Assert.Equal(.51f, hit.HybridScore);
    }

    [Theory]
    [InlineData(0f, .5f)]
    [InlineData(.05f, .525f)]
    [InlineData(.1f, .55f)]
    [InlineData(.15f, .575f)]
    [InlineData(.2f, .6f)]
    public void FactorScalesRemainingGap(float factor, float expected)
    {
        var hit = new HybridResult { SemanticScore = .6f, KeywordScore = .3f, HybridScore = .5f };
        var options = new HybridOptions { AgreementFactor = factor };
        HybridSearchService.RewardAgreement(hit, .4f, options);
        Assert.Equal(expected, hit.HybridScore, 5);
        Assert.Equal(.5f, hit.BaseHybridScore ?? hit.HybridScore);
        Assert.Equal(factor == 0, hit.BaseHybridScore is null);
    }

    [Theory]
    [InlineData(-.01f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void RejectsInvalidFactors(float factor)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HybridOptions { AgreementFactor = factor });
    }
}
