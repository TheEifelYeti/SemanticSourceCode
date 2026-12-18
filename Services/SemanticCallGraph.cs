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

    internal void Resolve()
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

        foreach (var (tree, members) in _files)
        {
            var model = models[tree];
            foreach (var (node, source) in members)
            {
                // Deferred lambda and local-function bodies have their own execution context.
                foreach (var site in node.DescendantNodes(n => n is not
                    (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or AttributeSyntax)))
                {
                    if (site is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                        or ConstructorInitializerSyntax)) continue;
                    if (model.GetSymbolInfo(site).Symbol is not IMethodSymbol method) continue;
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
