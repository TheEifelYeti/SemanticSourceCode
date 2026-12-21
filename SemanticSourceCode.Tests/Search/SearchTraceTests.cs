using Moq;
using SemanticSourceCode.Models;
using SemanticSourceCode.Search;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Search;

public class SearchTraceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiagnosticViewDoesNotChangeOrderScoresOrRetrievalCount(bool rrf)
    {
        var db = new Mock<IVectorDatabase>();
        var index = new Mock<IKeywordIndex>();
        var a = new CodeChunk { Id = "a", EndLine = 20 };
        var b = new CodeChunk { Id = "b", EndLine = 20 };
        float[] vector = [1f];
        db.Setup(x => x.SearchSimilarWithScoresAsync(vector, 2))
            .ReturnsAsync(new List<(CodeChunk, float)> { (a, 1f), (b, .4f) });
        index.Setup(x => x.SearchKeywordMatchesAsync("test", 2))
            .ReturnsAsync(new List<(CodeChunk, float)> { (b, 1f) });
        var service = new HybridSearchService(db.Object, index.Object, new ResultRanker());
        var options = new HybridOptions { UseRrf = rrf };
        var plain = await service.SearchAsync(vector, "test", 1, hybridOptions: options);
        Assert.Null(options.Trace);
        var trace = options.Trace = new SearchTrace();
        var observed = await service.SearchAsync(vector, "test", 1, hybridOptions: options);
        Assert.Equal(plain.Select(x => (x.Chunk.Id, x.FinalScore)), observed.Select(x => (x.Chunk.Id, x.FinalScore)));
        Assert.Equal("a", trace["vector"][0].Id);
        Assert.Equal("b", Assert.Single(trace["keyword"]).Id);
        Assert.Equal(rrf ? "b" : "a", trace["fusion"][0].Id);
        Assert.Equal(2, trace["reranked"].Length);
        Assert.Single(observed);
        db.Verify(x => x.SearchSimilarWithScoresAsync(vector, 2), Times.Exactly(2));
        index.Verify(x => x.SearchKeywordMatchesAsync("test", 2), Times.Exactly(2));
    }
}
