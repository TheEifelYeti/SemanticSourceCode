using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

/// <summary>A partial type owns one REST evidence row per call, written to the file that holds the call.</summary>
public class RestPartialTests
{
    private const string Schema = """
        CREATE TABLE SymbolReferences(Target TEXT NOT NULL, Scope TEXT NOT NULL, File TEXT NOT NULL,
            Line INTEGER NOT NULL, Col INTEGER NOT NULL, Kind TEXT NOT NULL, ChunkId TEXT,
            PRIMARY KEY(Target,Scope,File,Line,Col,Kind)) WITHOUT ROWID;
        CREATE TABLE TypeEdges(Source TEXT NOT NULL, Target TEXT NOT NULL, Scope TEXT NOT NULL,
            Reason TEXT NOT NULL, File TEXT NOT NULL, Line INTEGER, Col INTEGER, SiteKind TEXT,
            PRIMARY KEY(Source,Scope,Target,Reason,File)) WITHOUT ROWID;
        CREATE TABLE ReflectionSites(Scope TEXT NOT NULL, File TEXT NOT NULL, Line INTEGER NOT NULL,
            Col INTEGER NOT NULL, Source TEXT NOT NULL, Target TEXT, Api TEXT NOT NULL,
            PRIMARY KEY(Scope,File,Line,Col)) WITHOUT ROWID;
        CREATE TABLE ArchitectureTypes(Scope TEXT NOT NULL, Id TEXT NOT NULL, File TEXT NOT NULL,
            Namespace TEXT NOT NULL, Kind TEXT NOT NULL, Methods INTEGER NOT NULL,
            PRIMARY KEY(Scope,Id,File)) WITHOUT ROWID;
        CREATE TABLE RestSites(Scope TEXT NOT NULL, File TEXT NOT NULL, Line INTEGER NOT NULL,
            Col INTEGER NOT NULL, Source TEXT NOT NULL, Target TEXT, Verb TEXT NOT NULL, ActionId TEXT,
            PRIMARY KEY(Scope,File,Line,Col)) WITHOUT ROWID;
        """;

    private static async Task<List<(string File, int Line, string Verb, string? Target)>> Rows(
        params (string Name, string Code)[] files)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var database = Path.Combine(Path.GetTempPath(), $"rest_{Guid.NewGuid():N}.db");
        try
        {
            foreach (var (name, code) in files) await File.WriteAllTextAsync(Path.Combine(root, name), code);
            var sites = new List<ReferenceSite>();
            await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).ScanAsync(root, "*.cs", sites);
            using var db = new SqliteConnection($"Data Source={database}");
            db.Open();
            using (var schema = db.CreateCommand())
            {
                schema.CommandText = Schema;
                schema.ExecuteNonQuery();
            }
            using (var tx = db.BeginTransaction())
            {
                SymbolReferences.Replace(db, tx, root, sites);
                tx.Commit();
            }
            using var read = db.CreateCommand();
            read.CommandText = "SELECT File,Line,Verb,Target FROM RestSites ORDER BY File,Line,Col";
            using var rows = read.ExecuteReader();
            var result = new List<(string, int, string, string?)>();
            while (rows.Read())
                result.Add((Path.GetFileName(rows.GetString(0)), rows.GetInt32(1), rows.GetString(2),
                    rows.IsDBNull(3) ? null : rows.GetString(3)));
            return result;
        }
        finally
        {
            Directory.Delete(root, true);
            if (File.Exists(database)) File.Delete(database);
        }
    }

    private const string Client = """
        namespace Demo;
        class Client { void Run(System.Net.Http.HttpClient c) { c.GetAsync("api/orders/1"); } }
        """;

    [Fact]
    public async Task TwoDeclarationsInOneFileIndexWithoutCollision()
    {
        var rows = await Rows(("Orders.cs", """
            namespace Demo;
            [Route("api/[controller]")] partial class OrdersController {
                [HttpGet("{id:int}")] public void Get(int id) {}
            }
            partial class OrdersController {
                [HttpPost("poke")] public void Poke(System.Net.Http.HttpClient c) { c.PostAsync("/api/orders/poke", null); }
            }
            """ + Client));
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows.Count(row => row.File == "Orders.cs" && row.Verb == "POST"));
        Assert.Equal(1, rows.Count(row => row.File == "Orders.cs" && row.Verb == "GET"));
        Assert.All(rows, row => Assert.Equal("T:Demo.OrdersController", row.Target));
    }

    [Fact]
    public async Task PartialClassKeepsEachCallInItsOwnFile()
    {
        var rows = await Rows(
            ("Part1.cs", """
                namespace Demo;
                [Route("api/[controller]")] partial class OrdersController {
                    [HttpPost("one")] public void One(System.Net.Http.HttpClient c) { c.PostAsync("/api/orders/one", null); }
                }
                """),
            ("Part2.cs", """
                namespace Demo;
                partial class OrdersController {
                    [HttpPost("two")] public void Two(System.Net.Http.HttpClient c) { c.PostAsync("/api/orders/two", null); }
                }
                """));
        Assert.Equal(new[] { "Part1.cs", "Part2.cs" }, rows.Select(row => row.File));
        Assert.All(rows, row => Assert.Equal("T:Demo.OrdersController", row.Target));
    }

    [Fact]
    public async Task ConstantPrefixInAnotherPartialPartResolves()
    {
        var rows = await Rows(
            ("Part1.cs", """
                namespace Demo;
                public static class Paths { public const string Prefix = "api"; }
                [Route(Paths.Prefix + "/[controller]")] partial class OrdersController {
                    [HttpGet("{id:int}")] public void Get(int id) {}
                }
                """),
            ("Part2.cs", """
                namespace Demo;
                partial class OrdersController {
                    [HttpPost("extra")] public void Extra(System.Net.Http.HttpClient c) { c.PostAsync("/api/orders/extra", null); }
                }
                """));
        Assert.Equal("T:Demo.OrdersController", Assert.Single(rows).Target);
    }

    [Fact]
    public async Task ReassignedLocalUrlIsNotGuessed()
    {
        var rows = await Rows(("Sample.cs", """
            namespace Demo;
            [Route("api/[controller]")] class OrdersController {
                [HttpGet("{id:int}")] public void Get(int id) {}
            }
            class Client { void Run(System.Net.Http.HttpClient c, string runtimeUrl) {
                var url = "api/orders/1";
                url = runtimeUrl;
                c.GetAsync(url);
            }}
            """));
        Assert.Null(Assert.Single(rows).Target);
    }

    [Fact]
    public async Task LocalUrlSurvivesAnUnrelatedAssignment()
    {
        var rows = await Rows(("Sample.cs", """
            namespace Demo;
            [Route("api/[controller]")] class OrdersController {
                [HttpGet("{id:int}")] public void Get(int id) {}
            }
            class Client { void Run(System.Net.Http.HttpClient c) {
                var url = "api/orders/1";
                var other = 1;
                other = 2;
                c.GetAsync(url);
            }}
            """));
        Assert.Equal("T:Demo.OrdersController", Assert.Single(rows).Target);
    }
}
