using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class EmbeddingCacheTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void ChecksDimensions(int expected, bool valid)
    {
        byte[] bytes = [.. BitConverter.GetBytes(0.5f), .. BitConverter.GetBytes(-1f)];
        Assert.Equal(valid, EmbeddingCache.Valid(bytes, expected));
    }

    [Fact]
    public void RejectsMalformedOrNonFiniteVectors()
    {
        Assert.False(EmbeddingCache.Valid(null, 0));
        Assert.False(EmbeddingCache.Valid([], 0));
        Assert.False(EmbeddingCache.Valid([1, 2, 3], 0));
        Assert.False(EmbeddingCache.Valid(BitConverter.GetBytes(float.NaN), 1));
        Assert.False(EmbeddingCache.Valid(BitConverter.GetBytes(float.PositiveInfinity), 1));
    }
}
