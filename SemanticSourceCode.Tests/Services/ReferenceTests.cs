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
    public async Task ReflectionPreservesCandidatesAndUnknownsWithoutGuessing()
    {
        var sites = await ScanAll("""
            using System;
            using System.Reflection;
            namespace Demo;
            class Target {}
            class Loader {
                void Run(string input, Assembly assembly) {
                    const string name = "Demo." + "Target";
                    Type.GetType(name);
                    assembly.GetType(name);
                    assembly.CreateInstance(name);
                    Activator.CreateInstance(typeof(Target));
                    Activator.CreateInstance<Target>();
                    typeof(Target).GetMethod("Run");
                    Type.GetType(input);
                    Type.GetType("Demo.Target, External");
                }
            }
            """);
        var uses = Assert.Single(sites, s => s.Target == "T:Demo.Loader" && s.Facts != null).Lookups!;
        Assert.Equal(8, uses.Count);
        Assert.All(uses.Take(6), u => Assert.Equal("T:Demo.Target", u.Target));
        Assert.All(uses.Skip(6), u => Assert.Null(u.Target));
    }

    [Fact]
    public async Task ReflectionIgnoresUnrelatedMethodsAndObjectGetType()
    {
        var sites = await ScanAll("""
            class Sample {
                void GetMethod(string name) {}
                void Run() { GetMethod("Demo.Target"); _ = this.GetType(); }
            }
            """);
        Assert.Empty(sites.SelectMany(s => s.Lookups ?? []));
    }

    [Fact]
    public async Task ArchitectureCountsExplicitMethodsOnceAcrossPartialDeclarations()
    {
        var sites = await ScanAll("""
            namespace Demo;
            partial class Box { partial void Hook(); public Box() {} public int Size { get; set; } }
            partial class Box { partial void Hook() {} void Go() {} void Go(int n) {} class Nested {} }
            """);
        var parts = sites.Where(s => s.Target == "T:Demo.Box" && s.Facts != null).ToArray();
        Assert.Equal(2, parts.Length);
        Assert.All(parts, p => Assert.Equal(new TypeFacts("Demo", "Class", 3), p.Facts));
        Assert.Contains(sites, s => s.Target == "T:Demo.Box.Nested" && s.Facts == new TypeFacts("Demo", "Class", 0));
    }

    [Fact]
    public async Task ArchitecturePreservesGlobalNamespaceAndDistinctTypeKinds()
    {
        var sites = await ScanAll("record R(int Id); interface I { void Run(); } struct Value {}");
        Assert.Contains(sites, s => s.Facts == new TypeFacts("", "Class", 0));
        Assert.Contains(sites, s => s.Facts == new TypeFacts("", "Interface", 1));
        Assert.Contains(sites, s => s.Facts == new TypeFacts("", "Struct", 0));
    }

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

    [Fact]
    public async Task PrimaryAndRegularConstructorsIdentifySourceParameters()
    {
        var sites = await ScanAll("""
            interface IStore {}
            class Worker(IStore store) {}
            class Other { public Other(IStore store) {} }
            """);
        var edges = sites.Select(s => s.Edge).Where(e => e?.Reason == "constructorParameter");
        Assert.Contains(new TypeEdge("T:Worker", "T:IStore", "constructorParameter"), edges);
        Assert.Contains(new TypeEdge("T:Other", "T:IStore", "constructorParameter"), edges);
    }

    [Fact]
    public async Task NestedTypesOwnTheirUsesAndSelfCallsAreExcluded()
    {
        var sites = await ScanAll("""
            class Box<T> {}
            class Outer { class Inner { void Run() { Run(); _ = new Box<int>(); } } }
            """);
        var edges = sites.Where(s => s.Kind != "declaration" && s.Edge != null).Select(s => s.Edge!);
        Assert.NotEmpty(edges);
        Assert.All(edges, edge =>
        {
            Assert.Equal("T:Outer.Inner", edge.Source);
            Assert.Equal("T:Box`1", edge.Target);
        });
    }

    [Fact]
    public async Task AttributeWithImplicitConstructorCountsAsTypeUse()
    {
        var sites = await ScanAll("""
            class TagAttribute : System.Attribute { }
            [Tag] class Plain { }
            """);
        // The attribute name binds to an unindexed implicit constructor; the type use still counts.
        var hit = Assert.Single(sites, s => s.Target == "T:TagAttribute" && s.Kind != "declaration");
        Assert.Equal("type", hit.Kind);
        Assert.Equal("type", hit.Edge?.Reason);
        Assert.Equal("T:Plain", hit.Edge?.Source);
    }
}
