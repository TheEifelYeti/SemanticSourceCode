using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

/// <summary>
/// Unit tests for the <see cref="OllamaEmbeddingService"/> class.
/// Tests embedding generation with mocked HTTP responses.
/// </summary>
public class OllamaEmbeddingServiceTests
{
    private static IConfiguration CreateTestConfiguration(string baseUrl = "http://localhost:11434", string model = "nomic-embed-text")
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ollama:BaseUrl"] = baseUrl,
                ["Ollama:EmbeddingModel"] = model
            })
            .Build();
    }

    private sealed class TagsHandler(bool offline = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/embeddings")
                throw new HttpRequestException("Service unavailable");
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/tags", request.RequestUri?.AbsolutePath);
            if (offline) throw new HttpRequestException("Service unavailable");
            return Task.FromResult(new HttpResponseMessage
            {
                Content = System.Net.Http.Json.JsonContent.Create(
                    new { models = new[] { new { name = "nomic-embed-text" } } })
            });
        }
    }

    private static OllamaEmbeddingService CreateServiceWithVerificationMock(IConfiguration config) =>
        new(config, NullLogger<OllamaEmbeddingService>.Instance, new HttpClient(new TagsHandler()));

    /// <summary>
    /// Tests that empty text returns an empty embedding array without calling Ollama.
    /// </summary>
    [Fact]
    public async Task GenerateEmbeddingAsync_EmptyText_ReturnsEmptyArray()
    {
        // Arrange
        var config = CreateTestConfiguration();
        var service = CreateServiceWithVerificationMock(config);

        // Act
        var result = await service.GenerateEmbeddingAsync("");

        // Assert
        Assert.Empty(result);
    }

    /// <summary>
    /// Tests that whitespace-only text returns an empty embedding array.
    /// </summary>
    [Fact]
    public async Task GenerateEmbeddingAsync_WhitespaceOnly_ReturnsEmptyArray()
    {
        // Arrange
        var config = CreateTestConfiguration();
        var service = CreateServiceWithVerificationMock(config);

        // Act
        var result = await service.GenerateEmbeddingAsync("   \t\n  ");

        // Assert
        Assert.Empty(result);
    }

    /// <summary>
    /// Tests that null text returns an empty embedding array.
    /// </summary>
    [Fact]
    public async Task GenerateEmbeddingAsync_NullText_ReturnsEmptyArray()
    {
        // Arrange
        var config = CreateTestConfiguration();
        var service = CreateServiceWithVerificationMock(config);

        // Act
        var result = await service.GenerateEmbeddingAsync(null!);

        // Assert
        Assert.Empty(result);
    }

    /// <summary>
    /// Tests that non-empty text throws when Ollama is not available.
    /// The service now propagates errors instead of silently returning empty arrays.
    /// </summary>
    [Fact]
    public async Task GenerateEmbeddingAsync_OllamaNotAvailable_ThrowsException()
    {
        var service = CreateServiceWithVerificationMock(CreateTestConfiguration());
        await Assert.ThrowsAsync<HttpRequestException>(() => service.GenerateEmbeddingAsync("test"));
    }

    /// <summary>
    /// Tests that GetEmbeddingDimensionsAsync returns the expected dimension count.
    /// </summary>
    [Fact]
    public async Task GetEmbeddingDimensionsAsync_ReturnsExpectedValue()
    {
        // Arrange
        var config = CreateTestConfiguration();
        var service = CreateServiceWithVerificationMock(config);

        // Act
        var dimensions = await service.GetEmbeddingDimensionsAsync();

        // Assert - nomic-embed-text produces 768-dimensional embeddings
        Assert.Equal(768, dimensions);
    }

    [Fact]
    public void Constructor_Offline_ReportsDefaultEndpoint()
    {
        using var client = new HttpClient(new TagsHandler(offline: true));
        var error = Assert.Throws<InvalidOperationException>(() =>
            new OllamaEmbeddingService(new ConfigurationBuilder().Build(), null, client));
        Assert.Contains("Ollama", error.Message);
        Assert.Contains("http://localhost:11434", error.Message);
    }
}
