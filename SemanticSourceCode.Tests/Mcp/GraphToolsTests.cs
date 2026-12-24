using System.Text.Json;
using SemanticSourceCode.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using SemanticSourceCode.Data;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Mcp;

public class GraphToolsTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");

    private async Task Seed()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Database:Path"] = _db }).Build();
        var factory = new SqliteConnectionFactory(config);
        await new DatabaseInitializer(factory).EnsureInitializedAsync();
        using var db = await factory.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH members(id) AS (VALUES ('a'),('b'),('c'),('d'),('e'))
            INSERT INTO CodeChunks(Id, FilePath, NamespaceName, ClassName, MemberName, MemberType,
                Content, Signature, Documentation, StartLine, EndLine, IndexedAt)
            SELECT id,id||'.cs','Demo',id,'Run','Method','','Run()','',1,20,'2026-01-01' FROM members;
            INSERT INTO CallEdges(SourceChunkId,TargetChunkId,CallType,LineNumber) VALUES
                ('b','a','roslyn-call',9),('b','a','roslyn-call',3),('c','a','roslyn-call',8),
                ('d','b','roslyn-call',2),('d','c','roslyn-call',5),('a','d','roslyn-call',1),
                ('a','a','roslyn-call',4),('e','a','other',7);
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task ContextReturnsDistinctDirectCallsIncludingRecursion()
    {
        await Seed();
        var json = SymbolContext.Build(_db, "a", 50, 8192);
        var context = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal("Run()", context.GetProperty("root").GetProperty("signature").GetString());
        var callers = context.GetProperty("callers");
        Assert.Equal(3, callers.GetArrayLength());
        Assert.Equal(3, callers[1].GetProperty("callLine").GetInt32());
        Assert.Equal(2, context.GetProperty("callees").GetArrayLength());
        Assert.DoesNotContain("content", json);
        Assert.Equal(json, SymbolContext.Build(_db, "a", 50, 8192));
    }

    [Fact]
    public async Task ContextLimitIsIndependentPerDirection()
    {
        await Seed();
        var result = JsonSerializer.Deserialize<JsonElement>(SymbolContext.Build(_db, "a", 2, 8192));
        Assert.True(result.GetProperty("callersTruncated").GetBoolean());
        Assert.False(result.GetProperty("calleesTruncated").GetBoolean());
        Assert.Equal(2, result.GetProperty("callers").GetArrayLength());
        Assert.Equal(2, result.GetProperty("callees").GetArrayLength());
    }

    [Fact]
    public async Task ContextRespectsEscapedByteBudgetAndKeepsRoot()
    {
        await Seed();
        using var db = new SqliteConnection($"Data Source={_db}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE CodeChunks SET Signature=$text WHERE Id='b'";
        cmd.Parameters.AddWithValue("$text", new string('ü', 600));
        cmd.ExecuteNonQuery();
        var json = SymbolContext.Build(_db, "a", 50, 1024);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(json), 1, 1024);
        var result = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.True(result.GetProperty("callersTruncated").GetBoolean());
        Assert.Equal("a", result.GetProperty("root").GetProperty("id").GetString());
        Assert.Throws<ArgumentException>(() => SymbolContext.Build(_db, "b", 50, 1024));
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(65537)]
    public void InvalidContextBudgetDoesNotCreateAnIndex(int bytes)
    {
        Assert.Throws<ArgumentException>(() => SymbolContext.Build(_db, "a", 50, bytes));
        Assert.False(File.Exists(_db));
    }

    [Fact]
    public async Task ContextRespectsEveryBudgetInRange()
    {
        await Seed();
        // Realistic neighbours: 64-hex id, real path, namespace, class and signature (~410 bytes each).
        using (var db = new SqliteConnection($"Data Source={_db}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE m(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM m WHERE n<59)
                INSERT INTO CodeChunks(Id, FilePath, NamespaceName, ClassName, MemberName, MemberType,
                    Content, Signature, Documentation, StartLine, EndLine, IndexedAt)
                SELECT lower(hex(randomblob(32))),'src/SemanticSourceCode/Services/EmbeddingCache.cs',
                       'SemanticSourceCode.Services','EmbeddingCache','TryGetAsync','Method','',
                       'Task<CachedVector?> TryGetAsync(string model, string contentHash, CancellationToken ct = default)',
                       '',40,96,'2026-01-01' FROM m;
                INSERT INTO CallEdges(SourceChunkId,TargetChunkId,CallType,LineNumber)
                SELECT Id,'a','roslyn-call',StartLine FROM CodeChunks
                WHERE MemberName='TryGetAsync';
                """;
            cmd.ExecuteNonQuery();
        }
        // Sweeping the range is what catches an off-by-one in the byte accounting; a single budget does not.
        var over = new List<string>();
        for (int budget = SymbolContext.MinBytes; budget <= 3000; budget++)
        {
            var json = SymbolContext.Build(_db, "a", 200, budget);
            int bytes = System.Text.Encoding.UTF8.GetByteCount(json);
            if (bytes > budget) over.Add($"{budget}->{bytes}");
        }
        Assert.True(over.Count == 0, string.Join(", ", over.Take(10)));
    }

    [Fact]
    public async Task DiamondAndCyclesYieldOneShortestPathPerCaller()
    {
        await Seed();
        var report = CallGraphQuery.Run(_db, "analyze_impact", "a");
        Assert.Equal(new[] { "b", "c", "d" }, report.Results.Select(r => r.Symbol.Id));
        Assert.Equal(new[] { "d", "b", "a" }, report.Results.Last().Path);
        Assert.Equal(2, report.Results.Last().Depth);
        Assert.Equal(3, report.Results.First().CallLine);
        Assert.False(report.Truncated);
    }

    [Fact]
    public async Task DepthAndResultCapsAreIndependent()
    {
        await Seed();
        var one = CallGraphQuery.Run(_db, "analyze_impact", "a", limit: 2, depth: 1);
        Assert.Equal(2, one.Results.Count);
        Assert.False(one.Truncated);
        Assert.True(CallGraphQuery.Run(_db, "analyze_impact", "a", limit: 2).Truncated);
    }

    [Fact]
    public async Task DirectQueriesIncludeRecursionAndGroupRepeatedCalls()
    {
        await Seed();
        Assert.Equal(3, CallGraphQuery.Run(_db, "find_callers", "a").Results.Count);
        var hit = Assert.Single(CallGraphQuery.Run(_db, "find_callees", "b").Results);
        Assert.Equal(new[] { "b", "a" }, hit.Path);
        Assert.Equal(3, hit.CallLine);
    }

    [Fact]
    public async Task SymbolFilterIsExactAndUnknownIdsFail()
    {
        await Seed();
        var only = Assert.Single(CallGraphQuery.Run(_db, "find_symbol", "Run", className: "d").Results);
        Assert.Equal("d", only.Symbol.Id);
        Assert.Empty(CallGraphQuery.Run(_db, "find_symbol", "run").Results);
        Assert.Throws<ArgumentException>(() => CallGraphQuery.Run(_db, "find_callers", "missing"));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(201, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 11)]
    public void InvalidBoundsAreRejectedBeforeOpeningDatabase(int limit, int depth)
    {
        Assert.Throws<ArgumentException>(() => CallGraphQuery.Run(_db, "analyze_impact", "a", limit, depth));
        Assert.False(File.Exists(_db));
    }

    public void Dispose()
    {
        using var db = new SqliteConnection($"Data Source={_db}");
        SqliteConnection.ClearPool(db);
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = _db, Mode = SqliteOpenMode.ReadOnly }.ToString());
        SqliteConnection.ClearPool(reader);
        File.Delete(_db);
    }
}
