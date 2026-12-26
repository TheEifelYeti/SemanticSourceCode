using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SemanticSourceCode.Services;

internal sealed record RestSite(string Verb, string? Target, string? Action, int Line, int Column, string File);

/// <summary>Matches supported HTTP client calls against attributed controller routes while indexing.</summary>
internal sealed partial class RestRoutes(string root, IReadOnlyDictionary<SyntaxTree, SemanticModel> models)
{
    internal const string Parameter = "__ssc_dynamic_segment__";
    private sealed record Endpoint(string Type, string Action, string[] Segments);

    /// <summary>The model for a node, also when an attribute lives in another part of a partial type.</summary>
    private SemanticModel? ModelFor(SyntaxNode node) => models.GetValueOrDefault(node.SyntaxTree);

    // One table serves route attributes and client method names. RestSharp takes
    // the verb from the request, so its generic Execute keeps the unknown marker.
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.Ordinal)
    {
        ["HttpGet"] = "GET", ["GetAsync"] = "GET", ["GetStringAsync"] = "GET",
        ["GetByteArrayAsync"] = "GET", ["GetStreamAsync"] = "GET", ["GetFromJsonAsync"] = "GET",
        ["DownloadData"] = "GET", ["DownloadString"] = "GET",
        ["DownloadDataTaskAsync"] = "GET", ["DownloadStringTaskAsync"] = "GET",
        ["HttpPost"] = "POST", ["PostAsync"] = "POST", ["PostAsJsonAsync"] = "POST",
        ["UploadString"] = "POST", ["UploadData"] = "POST",
        ["HttpPut"] = "PUT", ["PutAsync"] = "PUT", ["PutAsJsonAsync"] = "PUT",
        ["HttpDelete"] = "DELETE", ["DeleteAsync"] = "DELETE",
        ["HttpPatch"] = "PATCH", ["PatchAsync"] = "PATCH",
        ["Execute"] = "?", ["ExecuteAsync"] = "?",
        ["ExecuteGetAsync"] = "GET", ["ExecutePostAsync"] = "POST"
    };

    private readonly Dictionary<(string Verb, int Length), List<Endpoint>> routes = [];
    private readonly Dictionary<SyntaxNode, string> declarations = [];
    private readonly Dictionary<string, List<RestSite>> sites = [];
    private readonly RestSettings settings = new(root);

    /// <summary>The calls found inside the type with this ID; empty when none resolved.</summary>
    internal List<RestSite> SitesFor(string typeId) => sites.GetValueOrDefault(typeId) ?? [];

    private static string Name(AttributeSyntax attribute)
    {
        var name = attribute.Name.ToString().Split('.').Last();
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    /// <summary>Remembers the enclosing type so later calls can be attributed to its chunk.</summary>
    internal void Initialize(SyntaxNode node, string id, SemanticModel model)
    {
        declarations[node] = id;
        sites[id] = [];
        if (node is not TypeDeclarationSyntax type) return;
        var name = type.Identifier.ValueText;
        var symbol = model.GetDeclaredSymbol(type);
        // Attributes of a partial type may sit in another part, so the symbol is authoritative.
        var routes = Routes(type, symbol, model);
        if (!name.EndsWith("Controller", StringComparison.Ordinal) &&
            !Attributes(symbol).Any(a => SymbolName(a) == "ApiController") &&
            !InheritsController(symbol))
            return;
        if (name.EndsWith("Controller", StringComparison.Ordinal)) name = name[..^10];
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            AddAction(method, name, routes, model, symbol?.BaseType?.Name == "ApiController");
    }

    private static IEnumerable<AttributeData> Attributes(INamedTypeSymbol? symbol) =>
        symbol?.GetAttributes() ?? [];

    /// <summary>Attribute name without the suffix, also for unresolved attribute types.</summary>
    private static string SymbolName(AttributeData attribute)
    {
        var name = attribute.AttributeClass?.Name ?? "";
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    /// <summary>Class-level route templates from this declaration, or from the symbol for a partial type.</summary>
    private string[] Routes(TypeDeclarationSyntax type, INamedTypeSymbol? symbol, SemanticModel model)
    {
        var declared = type.AttributeLists.SelectMany(x => x.Attributes)
            .Where(a => Name(a) is "RoutePrefix" or "Route").ToArray();
        // Constants resolve through the model, so [Route(Paths.Prefix)] keeps working.
        if (declared.Length > 0)
            return declared.Select(a => Template(a, model)).ToArray();
        var inherited = Attributes(symbol)
            .Where(a => SymbolName(a) is "Route" or "RoutePrefix")
            .Select(a => a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Value is string text
                ? text
                : a.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax
                    ? Template(syntax, ModelFor(syntax))
                    : null)
            .OfType<string>()
            .ToArray();
        return inherited.Length > 0 ? inherited : [""];
    }

    private static string? Template(AttributeSyntax attribute, SemanticModel? model)
    {
        var first = attribute.ArgumentList?.Arguments.FirstOrDefault(x => x.NameEquals == null);
        if (first == null) return "";
        if (model != null && model.GetConstantValue(first.Expression) is { HasValue: true, Value: string text }) return text;
        return first.Expression is LiteralExpressionSyntax literal && literal.Token.Value is string value ? value : null;
    }

    private static bool InheritsController(INamedTypeSymbol? symbol)
    {
        for (var type = symbol?.BaseType; type != null; type = type.BaseType)
            if (type.Name is "ControllerBase" or "Controller" or "ApiController") return true;
        return false;
    }

    private void AddAction(MethodDeclarationSyntax method, string name, string[] prefixes, SemanticModel model, bool legacy)
    {
        if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || method.Modifiers.Any(SyntaxKind.StaticKeyword)) return;
        var attributes = method.AttributeLists.SelectMany(x => x.Attributes).ToArray();
        if (attributes.Any(a => Name(a) == "NonAction")) return;
        var action = method.Identifier.ValueText;
        var symbol = model.GetDeclaredSymbol(method)?.GetDocumentationCommentId();
        if (symbol == null) return;
        var paths = attributes.Where(a => Name(a) == "Route").Select(a => Template(a, model)).ToArray();
        var owner = declarations[method.Ancestors().OfType<TypeDeclarationSyntax>().First()];
        if (legacy && LegacyVerb(attributes, action) is { } inferred)
        {
            if (paths.Length == 0 && !attributes.Any(a => Name(a) == "ActionName"))
                pending.Add((method, name, owner, symbol, inferred));
            if (!attributes.Any(a => Name(a).StartsWith("Http", StringComparison.Ordinal)))
                foreach (var suffix in paths)
                foreach (var prefix in prefixes)
                    if (suffix != null && prefix != null)
                        AddEndpoint(inferred, owner, symbol, Split(suffix.StartsWith("~/", StringComparison.Ordinal)
                            ? suffix[2..] : prefix.TrimEnd('/') + "/" + suffix));
        }
        foreach (var attribute in attributes)
        {
            if (Verbs.GetValueOrDefault(Name(attribute)) is not { } verb || verb == "?") continue;
            var template = Template(attribute, model);
            if (template == null) continue;
            foreach (var suffix in template.Length == 0 && paths.Length > 0 ? paths : new[] { template })
            foreach (var prefix in prefixes)
            {
                if (suffix == null || prefix == null) continue;
                var full = suffix.StartsWith('/') || suffix.StartsWith("~/", StringComparison.Ordinal)
                    ? suffix.TrimStart('~') : prefix.TrimEnd('/') + "/" + suffix;
                full = full.Replace("[controller]", name, StringComparison.OrdinalIgnoreCase)
                    .Replace("[action]", action, StringComparison.OrdinalIgnoreCase);
                var parts = Split(full);
                if (parts.Length == 0 && prefix.Length == 0 && suffix.Length == 0) continue;
                AddEndpoint(verb, owner, symbol, parts);
            }
        }
    }

    private static string[] Split(string path) => path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool Matches(string pattern, string value)
    {
        if (!pattern.StartsWith('{') || !pattern.EndsWith('}'))
            return pattern.Equals(value, StringComparison.OrdinalIgnoreCase);
        if (value == Parameter) return true;
        // One parameter may carry several constraints, as in {id:int:min(1)}.
        // Unknown constraints are not evaluated and accept any value.
        return pattern[1..^1].Split(':').Skip(1).All(constraint => constraint switch
        {
            "int" => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            "long" => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            "guid" => Guid.TryParse(value, out _),
            _ => true
        });
    }

    private Endpoint? Resolve(string verb, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsolutePath : url.Split('?', '#')[0];
        // An unknown prefix can contain any number of segments, including the host.
        if (path.StartsWith(Parameter, StringComparison.Ordinal)) return null;
        var parts = Split(path);
        if (!routes.TryGetValue((verb, parts.Length), out var list)) return null;
        var hits = list.Where(e => e.Segments.Zip(parts, Matches).All(ok => ok))
            .DistinctBy(e => e.Action).Take(2).ToArray();
        return hits.Length == 1 ? hits[0] : null;
    }

    internal void Inspect(InvocationExpressionSyntax call, SemanticModel model)
    {
        if (call.Expression is not MemberAccessExpressionSyntax access) return;
        var method = access.Name.Identifier.ValueText;
        if (method is "Create" or "CreateHttp")
        {
            InspectFactory(call, access, model);
            return;
        }
        if (Verbs.GetValueOrDefault(method) is not { } verb || call.ArgumentList.Arguments.Count == 0) return;
        if (Client(call, access, model, method, verb) is not { } resolved) return;
        if (call.Ancestors().FirstOrDefault(declarations.ContainsKey) is not { } owner) return;
        var url = settings.Value(resolved.Address, model, site: call);
        if (url != null && !url.StartsWith('/') && !Uri.IsWellFormedUriString(url, UriKind.Absolute) &&
            access.Expression is IdentifierNameSyntax variable)
            url = settings.WithBase(variable, call, model, url);
        var endpoint = Resolve(resolved.Verb, url);
        var pos = access.Name.GetLocation().GetLineSpan().StartLinePosition;
        // A partial type spans several declarations; the call belongs to the file that holds it.
        sites[declarations[owner]].Add(new(resolved.Verb, endpoint?.Type, endpoint?.Action, pos.Line + 1,
            pos.Character + 1, call.SyntaxTree.FilePath));
    }

    /// <summary>Returns the verb and address expression, or null when the receiver is not a supported client.</summary>
    private (string Verb, ExpressionSyntax Address)? Client(InvocationExpressionSyntax call,
        MemberAccessExpressionSyntax access, SemanticModel model, string method, string verb)
    {
        var receiver = model.GetTypeInfo(access.Expression).Type;
        var client = receiver?.ToDisplayString().TrimEnd('?');
        var args = call.ArgumentList.Arguments;
        var address = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "requestUri" or "address")?.Expression
            ?? args[0].Expression;
        // The lightweight compilation may lack SDK-generated global usings.
        if (client == "System.Net.Http.HttpClient" || receiver?.TypeKind == TypeKind.Error && client == "HttpClient")
        {
            if (verb == "?" || !method.EndsWith("Async", StringComparison.Ordinal) ||
                method.StartsWith("Download", StringComparison.Ordinal) ||
                receiver!.TypeKind != TypeKind.Error && receiver.ContainingAssembly.Name != "System.Net.Http")
                return null;
            return (verb, address);
        }
        if (client == "System.Net.WebClient")
        {
            if (!method.StartsWith("Download", StringComparison.Ordinal) &&
                !method.StartsWith("Upload", StringComparison.Ordinal)) return null;
            if (method.StartsWith("Upload", StringComparison.Ordinal) && args.Count >= 3)
                verb = RestSettings.Verb(model.GetConstantValue(args[1].Expression));
            return (verb, address);
        }
        if (client is "RestSharp.RestClient" or "RestSharp.IRestClient" ||
            receiver?.TypeKind == TypeKind.Error && client is "RestClient" or "IRestClient" &&
            call.SyntaxTree.GetCompilationUnitRoot().Usings.Any(u => u.Name?.ToString() == "RestSharp"))
            return Request(call, model, method, address);
        return null;
    }

    /// <summary>Unwraps a RestRequest, inline or from a local, and reads its verb.</summary>
    private (string Verb, ExpressionSyntax Address)? Request(InvocationExpressionSyntax call, SemanticModel model,
        string method, ExpressionSyntax address)
    {
        if (address is IdentifierNameSyntax name &&
            model.GetSymbolInfo(name).Symbol is ILocalSymbol local &&
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax declaration &&
            declaration.SyntaxTree == call.SyntaxTree && declaration.Initializer != null)
            address = declaration.Initializer.Value;
        if (address is not ObjectCreationExpressionSyntax request ||
            request.Type.ToString().Split('.').Last() != "RestRequest") return null;
        // The verb sits in the constructor or, for a simple request, in an initializer.
        var argument = request.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(a => a.Left.ToString() == "Method")?.Right
            ?? (request.ArgumentList?.Arguments.Count > 1 ? request.ArgumentList!.Arguments[1].Expression : null);
        var verb = method switch
        {
            "ExecutePostAsync" => "POST",
            "ExecuteGetAsync" => "GET",
            "Execute" or "ExecuteAsync" => argument == null ? "GET" : RestSettings.Verb(SyntaxVerb(argument)),
            _ => "?"
        };
        return (verb, request.ArgumentList?.Arguments.FirstOrDefault()?.Expression ?? address);
    }

    private static Optional<object?> SyntaxVerb(ExpressionSyntax expression) =>
        new(expression.ToString().Split('.').Last());
}
