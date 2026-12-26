using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SemanticSourceCode.Services;

internal sealed class RestSettings(string root)
{
    private const int MaxDepth = 12, MaxText = 8192, MaxConfigBytes = 1_048_576;
    private readonly Dictionary<string, Dictionary<string, string>> cache = new();

    internal static string Verb(Optional<object?> value) =>
        value is { HasValue: true, Value: string text } && text.ToUpperInvariant() is
            "GET" or "PUT" or "POST" or "PATCH" or "DELETE" ? text.ToUpperInvariant() : "?";

    internal string? Value(ExpressionSyntax expr, SemanticModel model, int depth = 0, SyntaxNode? site = null)
    {
        if (depth > MaxDepth) return null;
        if (model.GetConstantValue(expr) is { HasValue: true, Value: string literal }) return literal;
        string? Read(ExpressionSyntax e) => Value(e, model, depth + 1, site);
        switch (expr)
        {
            case InterpolatedStringExpressionSyntax interpolation:
                var result = new System.Text.StringBuilder();
                foreach (var part in interpolation.Contents)
                {
                    if (part is InterpolatedStringTextSyntax text) result.Append(text.TextToken.ValueText);
                    else if (part is InterpolationSyntax hole)
                        result.Append(Read(hole.Expression) ?? RestRoutes.Parameter);
                    if (result.Length > MaxText) return null;
                }
                return result.ToString();
            case ParenthesizedExpressionSyntax p: return Read(p.Expression);
            // A local is only a constant until it is assigned again; a later write makes the
            // address unknown, and guessing the initializer would invent a dependency.
            case IdentifierNameSyntax name when model.GetSymbolInfo(name).Symbol is ILocalSymbol local &&
                local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax declaration &&
                declaration.Initializer != null:
                return site != null && Reassigned(local, site, model) ? null : Read(declaration.Initializer.Value);
            case ObjectCreationExpressionSyntax creation when creation.Type.ToString() is "Uri" or "System.Uri":
                if (creation.ArgumentList?.Arguments.Count == 1) return Read(creation.ArgumentList.Arguments[0].Expression);
                break;
            case BinaryExpressionSyntax add when add.IsKind(SyntaxKind.AddExpression):
                if (Read(add.Left) is { } left && Read(add.Right) is { } right && left.Length + right.Length <= MaxText)
                    return left + right;
                break;
            case ElementAccessExpressionSyntax index when index.ArgumentList.Arguments.Count == 1:
                if (model.GetConstantValue(index.ArgumentList.Arguments[0].Expression) is not { HasValue: true, Value: string key }) break;
                var receiver = index.Expression.ToString().Split('.').Last();
                if (receiver == "AppSettings") return Lookup(expr, "web.config", key);
                if (receiver.TrimStart('_').ToLowerInvariant() is "configuration" or "config" ||
                    model.GetTypeInfo(index.Expression).Type?.Name == "IConfiguration")
                    return Lookup(expr, "appsettings.json", key);
                break;
        }
        return null;
    }

    internal string? WithBase(IdentifierNameSyntax variable, InvocationExpressionSyntax call, SemanticModel model, string url)
    {
        var symbol = model.GetSymbolInfo(variable).Symbol;
        if (symbol == null) return url;
        ExpressionSyntax? basis = null;
        if (symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax decl &&
            decl.SyntaxTree == call.SyntaxTree && decl.Initializer?.Value is ObjectCreationExpressionSyntax init)
            basis = init.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(a => a.Left.ToString() == "BaseAddress")?.Right;
        if (call.FirstAncestorOrSelf<BlockSyntax>() is { } block)
            foreach (var statement in block.Statements.TakeWhile(s => s.Span.End <= call.SpanStart))
                if (statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment } &&
                    assignment.Left is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "BaseAddress" &&
                    SymbolEqualityComparer.Default.Equals(symbol, model.GetSymbolInfo(member.Expression).Symbol))
                    basis = assignment.Right;
        if (basis == null) return url;
        return Uri.TryCreate(Value(basis, model), UriKind.Absolute, out var baseUri) &&
            baseUri.Scheme is "http" or "https" && Uri.TryCreate(baseUri, url, out var combined)
            ? combined.AbsoluteUri : null;
    }

    /// <summary>True when the local is written again before the call, so its initializer no longer holds.</summary>
    private static bool Reassigned(ILocalSymbol local, SyntaxNode site, SemanticModel model)
    {
        if (site.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>() is not { } method) return true;
        foreach (var assignment in method.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.SpanStart > site.SpanStart) continue;
            if (assignment.Left is IdentifierNameSyntax left &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(left).Symbol, local)) return true;
        }
        return false;
    }

    private string? Lookup(SyntaxNode node, string filename, string key)
    {
        if (root.Length == 0) return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(node.SyntaxTree.FilePath));
        while (directory != null)
        {
            var path = Path.Combine(directory, filename);
            if (!SqliteVssDatabase.InRoot(root, path)) break;
            if (File.Exists(path))
            {
                if (!cache.TryGetValue(path, out var values)) cache[path] = values = Load(path);
                return values.GetValueOrDefault(key);
            }
            directory = Path.GetDirectoryName(directory);
        }
        return null;
    }

    private static Dictionary<string, string> Load(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget != null || file.Length > MaxConfigBytes) return values;
            using var stream = file.OpenRead();
            if (path.EndsWith(".config", StringComparison.Ordinal))
            {
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                    { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxConfigBytes });
                var section = XDocument.Load(reader).Root?.Element("appSettings");
                if (section != null)
                    foreach (var item in section.Elements("add"))
                        if ((string?)item.Attribute("key") is string key && (string?)item.Attribute("value") is string value)
                            values.Add(key, value);
            }
            else
            {
                using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
                    { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                void Visit(JsonElement element, string prefix)
                {
                    if (element.ValueKind == JsonValueKind.String) values.Add(prefix, element.GetString()!);
                    if (element.ValueKind == JsonValueKind.Object)
                        foreach (var p in element.EnumerateObject())
                            Visit(p.Value, prefix.Length == 0 ? p.Name : prefix + ":" + p.Name);
                }
                Visit(doc.RootElement, "");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or XmlException or ArgumentException)
        {
            values.Clear();
        }
        return values;
    }
}
