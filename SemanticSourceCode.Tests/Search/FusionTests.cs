using Moq;
using SemanticSourceCode.Models;
using SemanticSourceCode.Search;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Search;

public class FusionTests
{
    [Theory]
    [InlineData(false, "a")]
    [InlineData(true, "b")]
    public void RankingKeepsThresholdScores(bool useRrf, string expected)
    {
        var ranker = new ResultRanker();
        var service = new HybridSearchService(Mock.Of<IVectorDatabase>(), Mock.Of<IKeywordIndex>(), ranker);
        var a = new CodeChunk { Id = "a", EndLine = 20 };
        var b = new CodeChunk { Id = "b", EndLine = 20 };
        var results = service.CombineResults([(b, .4f), (a, 1f)], [(b, 1f)],
            new HybridOptions { UseRrf = useRrf });
        var ranked = ranker.Rank(results, "query", new RankerOptions());
        Assert.Equal(expected, ranked.First().Chunk.Id);
        Assert.Equal(.58f, ranked.Single(r => r.Chunk.Id == "b").HybridScore, 5);
        if (useRrf)
            Assert.Equal(.7f * 61 / 62 + .3f, ranked.First().FinalScore, 5);
    }
}
