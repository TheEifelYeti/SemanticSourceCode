using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SemanticSourceCode.Models;

namespace SemanticSourceCode.Services;

/// <summary>One source compilation per scan. No project evaluation or build hooks.</summary>
internal sealed class SemanticCallGraph
{
    private static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location))
            .Distinct().Select(p => MetadataReference.CreateFromFile(p)).ToArray());

    private readonly Dictionary<SyntaxTree, List<(BaseMethodDeclarationSyntax Node, CodeChunk Chunk)>> _files = new();

    internal void AddTree(SyntaxTree tree) => _files.Add(tree, []);

    internal void Register(BaseMethodDeclarationSyntax node, CodeChunk chunk) =>
        _files[node.SyntaxTree].Add((node, chunk));

    private static bool Overrides(IMethodSymbol candidate, IMethodSymbol slot)
    {
        for (var method = candidate; method != null; method = method.OverriddenMethod)
            if (SymbolEqualityComparer.Default.Equals(method, slot)) return true;
        return false;
    }

    private readonly List<(SyntaxNode Node, CodeChunk Chunk)> _dataMembers = new();
    internal void RegisterDataMember(SyntaxNode node, CodeChunk chunk) => _dataMembers.Add((node, chunk));

    internal void Resolve(List<ReferenceSite>? references = null, string root = "")
    {
        if (_files.Count == 0) return;
        var compilation = CSharpCompilation.Create("SourceIndex", _files.Keys, References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var declarations = new Dictionary<ISymbol, CodeChunk>(SymbolEqualityComparer.Default);
        var models = _files.Keys.ToDictionary(t => t, t => compilation.GetSemanticModel(t));
        foreach (var (tree, members) in _files)
        {
            foreach (var (node, chunk) in members)
            {
                if (models[tree].GetDeclaredSymbol(node) is IMethodSymbol symbol)
                    declarations[symbol.OriginalDefinition] = chunk;
            }
        }

        if (references != null)
        {
            foreach (var (node, chunk) in _dataMembers)
                if (models[node.SyntaxTree].GetDeclaredSymbol(node) is ISymbol symbol)
                    declarations[symbol.OriginalDefinition] = chunk;
            SymbolReferences.Collect(models, declarations, references, root);
        }

        foreach (var (tree, members) in _files)
        {
            var model = models[tree];
            foreach (var typeNode in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(typeNode) is not INamedTypeSymbol type ||
                    type.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface)) continue;
                foreach (var contract in type.AllInterfaces)
                foreach (var method in contract.GetMembers().OfType<IMethodSymbol>())
                {
                    if (!declarations.TryGetValue(method.OriginalDefinition, out var target) ||
                        type.FindImplementationForInterfaceMember(method) is not IMethodSymbol impl) continue;

                    // A body on the interface side (default member, or an explicit implementation
                    // on a derived interface) also serves the slot. Only the slot's own
                    // declaration is never linked to itself.
                    if (SymbolEqualityComparer.Default.Equals(impl.OriginalDefinition, method.OriginalDefinition))
                        continue;

                    // An inherited virtual slot may be implemented by an override on this type.
                    if (impl.ContainingType.TypeKind != TypeKind.Interface &&
                        (impl.IsVirtual || impl.IsAbstract || impl.IsOverride))
                    {
                        for (var current = type; current != null; current = current.BaseType)
                        {
                            var match = current.GetMembers(impl.Name).OfType<IMethodSymbol>()
                                .FirstOrDefault(candidate => Overrides(candidate, impl));
                            if (match == null) continue;
                            impl = match;
                            break;
                        }
                    }
                    var definition = impl.OriginalDefinition;
                    if (!impl.IsAbstract && declarations.TryGetValue(definition.PartialImplementationPart ?? definition, out var source))
                        source.Contracts.Add(target.Id);
                }
            }
            foreach (var (node, source) in members)
            {
                // Deferred lambda and local-function bodies have their own execution context.
                foreach (var site in node.DescendantNodes(n => n is not
                    (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or AttributeSyntax)))
                {
                    if (site is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                        or ConstructorInitializerSyntax)) continue;
                    var info = model.GetSymbolInfo(site);
                    if (info.Symbol is not IMethodSymbol method)
                    {
                        // Without NuGet/MSBuild evaluation the compilation misses
                        // external references; Roslyn can then fail overload
                        // resolution even for a unique method and return
                        // Symbol == null while CandidateSymbols holds the single
                        // recovered candidate. Never guess: accept the candidates
                        // only when they all agree on one method definition.
                        var candidates = info.CandidateSymbols.OfType<IMethodSymbol>()
                            .Select(c => (IMethodSymbol)(c.ReducedFrom ?? c).OriginalDefinition)
                            .ToList();
                        if (candidates.Count == 0 ||
                            candidates.Any(c => !SymbolEqualityComparer.Default.Equals(c, candidates[0])))
                            continue;
                        method = candidates[0];
                    }
                    var target = (method.ReducedFrom ?? method).OriginalDefinition;
                    target = target.PartialImplementationPart ?? target;
                    if (!declarations.TryGetValue(target, out var chunk)) continue;
                    source.CallSites.Add((chunk.Id, site.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
                }
                source.CallsTo = source.CallSites.Select(c => c.Target).Distinct().ToList();
            }
        }
    }
}
