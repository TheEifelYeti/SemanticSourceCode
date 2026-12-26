using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SemanticSourceCode.Services;

internal sealed record RestSite(string Verb, string? Target, string? Action, int Line, int Column);

internal sealed class RestRoutes(string root)
{
    internal const string Parameter = "__ssc_dynamic_segment__";
    private sealed record Endpoint(string Type, string Action, string[] Segments);
    private readonly Dictionary<(string Verb, int Length), List<Endpoint>> routes = [];
    private readonly Dictionary<SyntaxNode, List<RestSite>> owners = [];
    private readonly RestSettings settings = new(root);

    private static string Name(AttributeSyntax a)
    {
        var name = a.Name.ToString().Split('.').Last();
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    private static string? Template(AttributeSyntax a, SemanticModel model)
    {
        var first = a.ArgumentList?.Arguments.FirstOrDefault(x => x.NameEquals == null);
        return first == null ? "" : model.GetConstantValue(first.Expression) is { HasValue: true, Value: string s } ? s : null;
    }

    internal List<RestSite> Register(SyntaxNode node, string id, SemanticModel model)
    {
        var sites = owners[node] = [];
        if (node is not ClassDeclarationSyntax type) return sites;
        var name = type.Identifier.ValueText;
        var attributes = type.AttributeLists.SelectMany(x => x.Attributes).ToArray();
        if (!name.EndsWith("Controller", StringComparison.Ordinal) &&
            !attributes.Any(a => Name(a) == "ApiController") &&
            type.BaseList?.Types.Any(t => t.Type.ToString().Split('.').Last() is "ControllerBase" or "ApiController" or "Controller") != true)
            return sites;
        if (name.EndsWith("Controller", StringComparison.Ordinal)) name = name[..^10];
        var prefixes = attributes.Where(a => Name(a) is "RoutePrefix" or "Route")
            .Select(a => Template(a, model)).DefaultIfEmpty("").ToArray();
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
        {
            if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
            var attrs = method.AttributeLists.SelectMany(x => x.Attributes).ToArray();
            if (attrs.Any(a => Name(a) == "NonAction")) continue;
            var action = method.Identifier.ValueText;
            var symbol = model.GetDeclaredSymbol(method)?.GetDocumentationCommentId();
            if (symbol == null) continue;
            var paths = attrs.Where(a => Name(a) == "Route").Select(a => Template(a, model)).ToArray();
            foreach (var attr in attrs)
            {
                var verb = Name(attr) switch
                {
                    "HttpGet" => "GET", "HttpPost" => "POST", "HttpPut" => "PUT",
                    "HttpDelete" => "DELETE", "HttpPatch" => "PATCH", _ => null
                };
                if (verb == null) continue;
                var template = Template(attr, model);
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
                    if (parts.Length == 0 && prefix == "" && suffix == "") continue;
                    var key = (verb, parts.Length);
                    if (!routes.TryGetValue(key, out var list)) routes[key] = list = [];
                    list.Add(new(id, symbol, parts));
                }
            }
        }
        return sites;
    }

    private static string[] Split(string path) => path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool Matches(string pattern, string value)
    {
        if (!pattern.StartsWith('{') || !pattern.EndsWith('}'))
            return pattern.Equals(value, StringComparison.OrdinalIgnoreCase);
        if (value == Parameter) return true;
        var parts = pattern[1..^1].Split(':');
        return parts.Length == 1 || parts.Length == 2 && parts[1] switch
        {
            "int" => int.TryParse(value, out _),
            "long" => long.TryParse(value, out _),
            "guid" => Guid.TryParse(value, out _),
            _ => false
        };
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
        var verb = method switch
        {
            "GetAsync" or "GetStringAsync" or "GetByteArrayAsync" or "GetStreamAsync" or "GetFromJsonAsync"
                or "DownloadData" or "DownloadString" or "DownloadStringTaskAsync" or "DownloadDataTaskAsync" => "GET",
            "PostAsync" or "PostAsJsonAsync" or "UploadString" or "UploadData" => "POST",
            "PutAsync" or "PutAsJsonAsync" => "PUT", "DeleteAsync" => "DELETE", "PatchAsync" => "PATCH",
            "Execute" or "ExecuteAsync" or "ExecuteGetAsync" or "ExecutePostAsync" => "?",
            _ => null
        };
        if (verb == null || call.ArgumentList.Arguments.Count == 0) return;
        var receiver = model.GetTypeInfo(access.Expression).Type;
        var client = receiver?.ToDisplayString().TrimEnd('?');
        var args = call.ArgumentList.Arguments;
        ExpressionSyntax? address = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "requestUri" or "address")?.Expression
            ?? args[0].Expression;
        // The lightweight compilation may lack SDK-generated global usings.
        if (client == "System.Net.Http.HttpClient" || receiver?.TypeKind == TypeKind.Error && client == "HttpClient")
        {
            if (verb == "?" || !method.EndsWith("Async", StringComparison.Ordinal) ||
                method.StartsWith("Download") || receiver!.TypeKind != TypeKind.Error && receiver.ContainingAssembly.Name != "System.Net.Http") return;
        }
        else if (client == "System.Net.WebClient")
        {
            if (!method.StartsWith("Download") && !method.StartsWith("Upload")) return;
            if (method.StartsWith("Upload") && args.Count >= 3)
                verb = RestSettings.Verb(model.GetConstantValue(args[1].Expression));
        }
        else if (client is "RestSharp.RestClient" or "RestSharp.IRestClient" ||
                 receiver?.TypeKind == TypeKind.Error && client is "RestClient" or "IRestClient" &&
                 call.SyntaxTree.GetCompilationUnitRoot().Usings.Any(u => u.Name?.ToString() == "RestSharp"))
        {
            if (address is IdentifierNameSyntax requestName &&
                model.GetSymbolInfo(requestName).Symbol is ILocalSymbol local &&
                local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax variableDecl &&
                variableDecl.SyntaxTree == call.SyntaxTree && variableDecl.Initializer != null)
                address = variableDecl.Initializer.Value;
            if (address is not ObjectCreationExpressionSyntax request ||
                request.Type.ToString().Split('.').Last() != "RestRequest") return;
            var parameters = request.ArgumentList?.Arguments;
            if (request.Initializer != null) return;
            address = parameters?.FirstOrDefault()?.Expression;
            verb = method switch
            {
                "ExecutePostAsync" => "POST", "ExecuteGetAsync" => "GET",
                "Execute" or "ExecuteAsync" => parameters?.Count > 1
                    ? RestSettings.Verb(new Optional<object?>(parameters.Value[1].Expression.ToString().Split('.').Last())) : "GET",
                _ => verb
            };
        }
        else return;

        if (call.Ancestors().FirstOrDefault(owners.ContainsKey) is not { } owner) return;
        var url = address == null ? null : settings.Value(address, model);
        if (url != null && !url.StartsWith('/') && !Uri.IsWellFormedUriString(url, UriKind.Absolute) &&
            access.Expression is IdentifierNameSyntax variable)
            url = settings.WithBase(variable, call, model, url);
        var endpoint = Resolve(verb, url);
        var pos = access.Name.GetLocation().GetLineSpan().StartLinePosition;
        owners[owner].Add(new(verb, endpoint?.Type, endpoint?.Action, pos.Line + 1, pos.Character + 1));
    }
}
