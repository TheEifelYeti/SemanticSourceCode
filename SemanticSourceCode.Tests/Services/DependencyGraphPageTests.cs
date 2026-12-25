using System.Text.Json;
using Microsoft.Data.Sqlite;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

/// <summary>Paging arithmetic and path limits against a real SQLite snapshot.</summary>
public class DependencyGraphPageTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graph_{Guid.NewGuid():N}.db");

    public DependencyGraphPageTests()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE ArchitectureTypes(Scope TEXT NOT NULL, Id TEXT NOT NULL, File TEXT NOT NULL,
                Namespace TEXT NOT NULL, Kind TEXT NOT NULL, Methods INTEGER NOT NULL,
                PRIMARY KEY(Scope,Id,File)) WITHOUT ROWID;
            CREATE TABLE TypeEdges(Source TEXT NOT NULL, Target TEXT NOT NULL, Scope TEXT NOT NULL,
                Reason TEXT NOT NULL, File TEXT NOT NULL, Line INTEGER, Col INTEGER, SiteKind TEXT,
                PRIMARY KEY(Source,Scope,Target,Reason,File)) WITHOUT ROWID;
            CREATE TABLE ReflectionSites(Scope TEXT NOT NULL, File TEXT NOT NULL, Line INTEGER NOT NULL,
                Col INTEGER NOT NULL, Source TEXT NOT NULL, Target TEXT, Api TEXT NOT NULL,
                PRIMARY KEY(Scope,File,Line,Col)) WITHOUT ROWID;
            INSERT INTO ArchitectureTypes VALUES('/root','T:Demo.A','A.cs','Demo','Class',1),
                ('/root','T:Demo.B','B.cs','Demo','Class',1),('/root','T:Demo.C','C.cs','Demo','Class',0);
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<39)
            INSERT INTO TypeEdges
            SELECT 'T:Demo.A','T:Demo.B','/root','member','f'||i||'.cs',1,1,'call' FROM n;
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection($"Data Source={_path}");
        db.Open();
        return db;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private JsonElement Page(int limit, int offset) =>
        JsonSerializer.SerializeToElement(DependencyGraph.ReadPage(_path, "/root", limit, offset),
            JsonSerializerOptions.Web);

    private static string[] Ids(JsonElement page) =>
        page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public void EdgesBeyondTypesStillPageToTheEnd()
    {
        var nodes = new HashSet<string>();
        var edges = new List<string>();
        int offset = 0;
        while (true)
        {
            var page = Page(5, offset);
            nodes.UnionWith(Ids(page));
            edges.AddRange(page.GetProperty("edges").EnumerateArray()
                .Select(e => e.GetProperty("file").GetString()!));
            if (page.GetProperty("nextOffset").ValueKind == JsonValueKind.Null) break;
            offset = page.GetProperty("nextOffset").GetInt32();
        }
        Assert.Equal(40, edges.Count);
        Assert.Equal(40, edges.Distinct().Count());
        Assert.Equal(new[] { "T:Demo.A", "T:Demo.B", "T:Demo.C" }, nodes.OrderBy(id => id));
    }

    [Fact]
    public void TypesBeyondEdgesStillPageToTheEnd()
    {
        for (int i = 0; i < 20; i++)
            Execute("INSERT INTO ArchitectureTypes VALUES('/root',$id,$id||'.cs','Demo','Class',0)", ("$id", $"T:Demo.N{i:00}"));
        var nodes = new HashSet<string>();
        int offset = 0, pages = 0;
        while (true)
        {
            var page = Page(5, offset);
            nodes.UnionWith(Ids(page));
            pages++;
            Assert.True(pages < 20, "pagination did not terminate");
            if (page.GetProperty("nextOffset").ValueKind == JsonValueKind.Null) break;
            offset = page.GetProperty("nextOffset").GetInt32();
        }
        Assert.Equal(23, nodes.Count);
    }

    [Fact]
    public void OffsetPastTheEndIsTerminalAndEmpty()
    {
        var page = Page(5, 100);
        Assert.Empty(Ids(page));
        Assert.Equal(0, page.GetProperty("edges").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public void PathReportsTheFullHopCountAndCapsTheSteps()
    {
        Execute("INSERT INTO ArchitectureTypes VALUES('/root','T:Demo.D','D.cs','Demo','Class',0)");
        Execute("INSERT INTO TypeEdges VALUES('T:Demo.B','T:Demo.C','/root','member','b.cs',1,1,'call'),"
            + "('T:Demo.C','T:Demo.D','/root','member','c.cs',1,1,'call')");
        var full = JsonSerializer.SerializeToElement(
            DependencyGraph.ReadPath(_path, "/root", "T:Demo.A", "T:Demo.D", 10, false), JsonSerializerOptions.Web);
        Assert.True(full.GetProperty("found").GetBoolean());
        Assert.Equal(3, full.GetProperty("hops").GetInt32());
        Assert.False(full.GetProperty("truncated").GetBoolean());
        Assert.Equal(3, full.GetProperty("edges").GetArrayLength());

        var capped = JsonSerializer.SerializeToElement(
            DependencyGraph.ReadPath(_path, "/root", "T:Demo.A", "T:Demo.D", 2, false), JsonSerializerOptions.Web);
        Assert.Equal(3, capped.GetProperty("hops").GetInt32());
        Assert.True(capped.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, capped.GetProperty("edges").GetArrayLength());

        var unknown = Assert.Throws<ArgumentException>(() =>
            DependencyGraph.ReadPath(_path, "/root", "T:Demo.A", "T:Missing", 10, false));
        Assert.Contains("Unknown", unknown.Message, StringComparison.Ordinal);
        var limit = Assert.Throws<ArgumentException>(() => DependencyGraph.ReadPage(_path, "/root", 0, 0));
        Assert.Contains("limit", limit.Message, StringComparison.Ordinal);
    }
}
