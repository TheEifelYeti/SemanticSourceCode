using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Models;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class SplitOwnerTests
{
    [Fact]
    public async Task SplitOverloadsReferenceTheirOwnStableDeclaration()
    {
        var path = Path.GetTempFileName();
        try
        {
            var body = string.Join("\n", Enumerable.Range(0, 20).Select(i => $"int n{i} = {i};"));
            await File.WriteAllTextAsync(path, $$"""
                class A {
                    void Save(string value)
                    {
                        {{body}}
                    }
                    void Save(int value)
                    {
                        {{body}}
                    }
                }
                """);
            var analyzer = new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance,
                new ChunkingOptions { MaxMethodChunkLines = 6, OverlapLines = 1 });
            var first = await analyzer.AnalyzeFileAsync(path);
            var second = await analyzer.AnalyzeFileAsync(path);
            Assert.Equal(first.Select(c => (c.Id, c.ParentChunkId)), second.Select(c => (c.Id, c.ParentChunkId)));
            var owners = first.Where(c => c.ChunkIndex == 0).ToList();
            Assert.Equal(2, owners.Count);
            Assert.NotEqual(owners[0].Id, owners[1].Id);
            foreach (var owner in owners)
            {
                Assert.Empty(owner.ParentChunkId);
                var children = first.Where(c => c.Signature == owner.Signature && c.ChunkIndex > 0).ToList();
                Assert.NotEmpty(children);
                Assert.All(children, c => Assert.Equal(owner.Id, c.ParentChunkId));
            }
        }
        finally { File.Delete(path); }
    }
}
