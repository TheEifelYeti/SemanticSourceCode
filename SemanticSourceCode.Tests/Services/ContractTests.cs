using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Models;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class ContractTests
{
    private static async Task<List<CodeChunk>> Analyze(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cs");
        try
        {
            await File.WriteAllTextAsync(path, source);
            return await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).AnalyzeFileAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MapsOverloadsAndExplicitImplementationsWithoutGuessingByName()
    {
        var chunks = await Analyze("""
            interface I { void Save(int n); void Save(string s); }
            class A : I { public void Save(int n) {} void I.Save(string s) {} }
            class B { public void Save(int n) {} }
            class C { void Run(I store) => store.Save(1); }
            """);
        foreach (var method in chunks.Where(c => c.ClassName == "A"))
        {
            var contract = chunks.Single(c => c.Id == Assert.Single(method.Contracts));
            Assert.Equal("I", contract.ClassName);
            Assert.Equal(method.Signature.Contains("int"), contract.Signature.Contains("int"));
            Assert.Empty(method.CallsTo);
        }
        Assert.Equal(2, chunks.Count(c => c.Contracts.Count > 0));
        Assert.Empty(chunks.Single(c => c.ClassName == "B").Contracts);
        Assert.Equal(chunks.Single(c => c.ClassName == "I" && c.Signature.Contains("int")).Id,
            Assert.Single(chunks.Single(c => c.ClassName == "C").CallsTo));
    }

    [Fact]
    public async Task GenericBaseContractAndOverrideMapToSourceDefinitions()
    {
        var chunks = await Analyze("""
            interface I<T> { void Save(T value); }
            interface J : I<int> {}
            abstract class A : J { public abstract void Save(int value); }
            class B : A { public override void Save(int value) {} }
            struct S : I<string> { public void Save(string value) {} }
            """);
        // The generic interface carries its arity in the reported name, so its ID is unambiguous.
        var id = chunks.Single(c => c.ClassName == "I`1").Id;
        Assert.Empty(chunks.Single(c => c.ClassName == "A").Contracts);
        foreach (var name in new[] { "B", "S" })
            Assert.Equal(id, Assert.Single(chunks.Single(c => c.ClassName == name).Contracts));
    }

    [Fact]
    public async Task InheritedBodyCanServeMultipleContractsWithoutDuplicateEdges()
    {
        var chunks = await Analyze("""
            interface I { void Go(); }
            interface J { void Go(); }
            class Base { public void Go() {} }
            class A : Base, I, J {}
            class B : Base, I {}
            """);
        var body = chunks.Single(c => c.ClassName == "Base");
        Assert.True(body.Contracts.SetEquals(chunks.Where(c => c != body).Select(c => c.Id)));
        Assert.Equal(2, body.Contracts.Count);
    }

    [Fact]
    public async Task DefaultInterfaceBodyDoesNotProduceASelfLink()
    {
        var chunks = await Analyze("interface I { void Go() {} } class A : I {}");
        Assert.Empty(Assert.Single(chunks).Contracts);
    }

    [Fact]
    public async Task OverrideChainReportsTheSlotForEveryDeclaration()
    {
        var chunks = await Analyze("""
            interface I { void Save(); }
            class A : I { public virtual void Save() {} }
            class B : A { public override void Save() {} }
            class C : B { public override void Save() {} }
            """);
        var contract = chunks.Single(c => c.ClassName == "I").Id;
        // Each override provides the slot for its own type, so each is its own declaration.
        Assert.Equal(new[] { "A", "B", "C" }, chunks
            .Where(c => c.Contracts.SetEquals(new[] { contract }))
            .Select(c => c.ClassName).OrderBy(c => c));
    }

    [Fact]
    public async Task BodyDeclaredOnDerivedInterfaceServesTheSlot()
    {
        var chunks = await Analyze("""
            interface I { void Save(); }
            interface J : I { void I.Save() {} }
            class A : J { }
            """);
        var contract = chunks.Single(c => c.ClassName == "I").Id;
        var body = chunks.Single(c => c.ClassName == "J");
        Assert.Equal(contract, Assert.Single(body.Contracts));
        // A class that only inherits the body adds no declaration of its own.
        Assert.Equal(body.Id, Assert.Single(chunks, c => c.Contracts.Contains(contract)).Id);
    }

    [Fact]
    public async Task BodyDeclaredOnDerivedInterfaceIsFoundWithoutAConcreteConsumer()
    {
        var chunks = await Analyze("""
            interface I { void Save(); }
            interface J : I { void I.Save() {} }
            """);
        var contract = chunks.Single(c => c.ClassName == "I").Id;
        // No class implements J yet, so the mapping has to come from the interfaces themselves.
        Assert.Equal(contract, Assert.Single(chunks.Single(c => c.ClassName == "J").Contracts));
    }
}
