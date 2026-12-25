using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

public class ReferenceTests
{
    private static async Task<ReferenceSite[]> ScanAll(string code)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "Sample.cs"), code);
            var sites = new List<ReferenceSite>();
            await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).ScanAsync(root.FullName, "*.cs", sites);
            return sites.ToArray();
        }
        finally { root.Delete(true); }
    }

    private static async Task<ReferenceSite[]> Scan(string code) =>
        (await ScanAll(code)).Where(site => site.Kind != "declaration").ToArray();

    [Fact]
    public async Task PartialMethodPartsKeepTheirOwnDeclarationRow()
    {
        var sites = await ScanAll("""
            partial class C { partial void M(); partial void M() { } void Run() => M(); }
            """);
        var declarations = sites.Where(s => s.Kind == "declaration" && s.Target == "M:C.M").ToList();
        // Both parts keep a row with their own chunk, so either chunk ID resolves.
        Assert.Equal(2, declarations.Count);
        Assert.All(declarations, d => Assert.NotNull(d.ChunkId));
        Assert.Equal(2, declarations.Select(d => d.ChunkId).Distinct().Count());
        // Nothing collides on the table's primary key any more.
        var keys = sites.Select(s => $"{s.Target}|{s.File}|{s.Line}|{s.Column}|{s.Kind}").ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public async Task BindsOnlyTheSelectedOverload()
    {
        var sites = await Scan("""
            class A {
                void Go(int n) {}
                void Go(string s) {}
                void Run() { Go(1); }
            }
            class B { void Go(int n) {} }
            """);
        var hit = Assert.Single(sites);
        Assert.Equal("M:A.Go(System.Int32)", hit.Target);
        Assert.Equal(4, hit.Line);
    }

    [Fact]
    public async Task IgnoresShadowingAndText()
    {
        var sites = await Scan("""
            class Box {
                int x, y;
                int Size { get; set; }
                void Run(int Size) { y = Size + this.Size; /* Size */ }
                string Label() => "Size";
            }
            """);
        Assert.Equal(new[] { "F:Box.y", "P:Box.Size" }, sites.Select(s => s.Target));
    }

    [Fact]
    public async Task ResolvesConstructedGenericToItsDeclaration()
    {
        var sites = await Scan("class Box<T> { public Box() {} } class Use { Box<int> Make() => new Box<int>(); }");
        Assert.Equal(2, sites.Count(s => s.Target == "T:Box`1"));
        Assert.Single(sites, s => s.Kind == "constructor");
    }
}
