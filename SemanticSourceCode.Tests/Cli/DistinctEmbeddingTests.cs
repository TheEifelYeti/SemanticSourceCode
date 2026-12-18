using Moq;
using SemanticSourceCode.Cli;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Cli;

public class DistinctEmbeddingTests
{
    [Fact]
    public async Task ReusesOnlyExactMatchesAndRestoresOrder()
    {
        var provider = new Mock<IEmbeddingService>(MockBehavior.Strict);
        provider.Setup(p => p.GenerateEmbeddingsAsync(
            It.Is<IEnumerable<string>>(xs => xs.SequenceEqual(new[] { "A", "a" })),
            It.IsAny<CancellationToken>())).ReturnsAsync(new float[][] { [1f], [2f] });

        var result = await IndexCommand.EmbedDistinctAsync(provider.Object, ["A", "a", "A"]);
        Assert.Equal(new[] { 1f, 2f, 1f }, result.Select(v => v[0]));
        provider.VerifyAll();
    }

    [Fact]
    public async Task RejectsIncompleteProviderResponse()
    {
        var provider = new Mock<IEmbeddingService>();
        provider.Setup(p => p.GenerateEmbeddingsAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<float[]>());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexCommand.EmbedDistinctAsync(provider.Object, ["x", "x"]));
    }
}
