using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Models;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class SemanticCallGraphTests
{
    private static async Task<List<CodeChunk>> Scan(params string[] files)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            for (int i = 0; i < files.Length; i++)
                await File.WriteAllTextAsync(Path.Combine(dir.FullName, $"{i}.cs"), files[i]);
            return await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).AnalyzeDirectoryAsync(dir.FullName);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ResolvesReceiverAndMultilineOverloadAcrossFiles()
    {
        var chunks = await Scan("""
            namespace Demo;
            class A { public void Save(int n) {} }
            class B {
                public void Save(
                    int n) {}
                public void Save(
                    string text) {}
            }
            """, """
            namespace Demo;
            class C {
                void Run(B b) {
                    b.Save("x");
                    b.Save("y");
                }
            }
            """);
        var target = chunks.Single(c => c.ClassName == "B" && c.Signature.Contains("string"));
        var run = chunks.Single(c => c.MemberName == "Run");
        Assert.Equal(target.Id, Assert.Single(run.CallsTo));
        Assert.Contains((target.Id, 4), run.CallSites);
        Assert.Contains((target.Id, 5), run.CallSites);
    }

    [Fact]
    public async Task NeverGuessesAmbiguousOrDynamicTargets()
    {
        var chunks = await Scan("""
            class Example {
                void Save(string s) {}
                void Save(int[] x) {}
                void Run(dynamic obj) { Save(null); obj.Save("x"); Missing.Save("x"); }
            }
            """);
        Assert.Empty(chunks.Single(c => c.MemberName == "Run").CallsTo);
    }

    [Fact]
    public async Task ResolvesConstructorsExtensionsGenericsAndRecursion()
    {
        var chunks = await Scan("""
            static class Extensions { public static void Touch<T>(this T value) {} }
            class A {
                public A() { Init(); }
                void Init() {}
                void Run() { new A().Touch(); Run(); }
            }
            """);
        var ctor = chunks.Single(c => c.MemberType == "Constructor");
        var run = chunks.Single(c => c.MemberName == "Run");
        Assert.Contains(chunks.Single(c => c.MemberName == "Init").Id, ctor.CallsTo);
        Assert.Contains(ctor.Id, run.CallsTo);
        Assert.Contains(run.Id, run.CallsTo);
        Assert.Contains(chunks.Single(c => c.MemberName == "Touch").Id, run.CallsTo);
    }

    [Fact]
    public async Task SkipsDeferredBodiesAndExternalSymbols()
    {
        var chunks = await Scan("""
            class A {
                void Save() {}
                void Run() { System.Action a = () => Save(); void Later() => Save(); System.GC.Collect(); }
            }
            """);
        Assert.Empty(chunks.Single(c => c.MemberName == "Run").CallsTo);
    }
}
