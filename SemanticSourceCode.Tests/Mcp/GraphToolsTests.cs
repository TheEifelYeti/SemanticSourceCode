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
