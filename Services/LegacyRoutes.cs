using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SemanticSourceCode.Services;

internal sealed partial class RestRoutes
{
    private readonly HashSet<(string Template, bool Optional)> conventional = [];

    private readonly List<(MethodDeclarationSyntax Method, string Controller, string Type, string Action, string Verb)> pending = [];

    internal void CompleteMaps()
    {
        foreach (var item in pending)
            RegisterConventional(item.Method, item.Controller, item.Type, item.Action, item.Verb);
        pending.Clear();
    }

    // Scan registrations before matching callers, regardless of file order.
    internal void RegisterMap(InvocationExpressionSyntax call, SemanticModel model)
    {
        if (call.Expression is not MemberAccessExpressionSyntax access ||
            access.Name.Identifier.ValueText != "MapHttpRoute") return;
        var args = call.ArgumentList.Arguments;
        ExpressionSyntax? Argument(string name, int index) =>
            args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == name)?.Expression ??
            (args.Count > index && args[index].NameColon == null ? args[index].Expression : null);

        if (Argument("routeTemplate", 1) is not { } template ||
            model.GetConstantValue(template) is not { HasValue: true, Value: string text } ||
            !text.Contains("{controller}", StringComparison.OrdinalIgnoreCase) ||
            Argument("constraints", 3) != null || Argument("handler", 4) != null) return;
        var defaults = Argument("defaults", 2);
        if (defaults != null && defaults is not AnonymousObjectCreationExpressionSyntax) return;
        var optional = defaults is AnonymousObjectCreationExpressionSyntax obj &&
            obj.Initializers.Any(x => x.NameEquals?.Name.Identifier.ValueText == "id" &&
                x.Expression.ToString().EndsWith("RouteParameter.Optional", StringComparison.Ordinal));
        conventional.Add((text, optional));
    }

    private static string? LegacyVerb(AttributeSyntax[] attrs, string action)
    {
        if (attrs.Any(a => Name(a) == "AcceptVerbs")) return null;
        var verbs = attrs.Select(Name).Where(n => n is "HttpGet" or "HttpPost" or "HttpPut" or
            "HttpDelete" or "HttpPatch" or "HttpHead" or "HttpOptions").ToArray();
        if (verbs.Length != 0) return verbs.Length == 1 ? verbs[0][4..].ToUpperInvariant() : null;
        return new[] { "GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS" }
            .FirstOrDefault(v => action.StartsWith(v, StringComparison.OrdinalIgnoreCase)) ?? "POST";
    }

    private void RegisterConventional(MethodDeclarationSyntax method, string controller,
        string typeId, string methodId, string verb)
    {
        var parameters = method.ParameterList.Parameters;
        var id = parameters.FirstOrDefault(p => p.Identifier.ValueText.Equals("id", StringComparison.OrdinalIgnoreCase));
        foreach (var (template, optional) in conventional)
        {
            var segments = Split(template.Replace("{controller}", controller, StringComparison.OrdinalIgnoreCase)
                .Replace("{action}", method.Identifier.ValueText, StringComparison.OrdinalIgnoreCase));
            if (segments.Any(s => s.Contains('{') && !s.Equals("{id}", StringComparison.OrdinalIgnoreCase))) continue;
            bool hasId = segments.LastOrDefault()?.Equals("{id}", StringComparison.OrdinalIgnoreCase) == true;
            if (segments.Take(Math.Max(0, segments.Length - 1)).Any(s => s.Contains('{'))) continue;
            if (hasId && id != null)
            {
                segments[^1] = id.Type?.ToString() switch
                {
                    "int" or "Int32" => "{id:int}", "long" or "Int64" => "{id:long}",
                    "Guid" or "System.Guid" => "{id:guid}", _ => "{id}"
                };
                AddEndpoint(verb, typeId, methodId, segments);
            }
            // The id guard belongs to a template that ends in {id}. Elsewhere the parameter
            // binds from the query string, as in svc/{controller}/{action}.
            if (hasId && (!optional || id != null && id.Default == null)) continue;
            AddEndpoint(verb, typeId, methodId, hasId ? segments[..^1] : segments);
        }
    }

    private void AddEndpoint(string verb, string type, string action, string[] parts)
    {
        var key = (verb, parts.Length);
        if (!routes.TryGetValue(key, out var list)) routes[key] = list = [];
        list.Add(new(type, action, parts));
    }

    private void InspectFactory(InvocationExpressionSyntax call, MemberAccessExpressionSyntax access, SemanticModel model)
    {
        if (call.ArgumentList.Arguments.Count != 1 ||
            model.GetSymbolInfo(call).Symbol is not IMethodSymbol factory ||
            factory.ContainingType.ToDisplayString() != "System.Net.WebRequest" ||
            factory.ContainingAssembly.Name != "System.Net.Requests" ||
            call.Ancestors().FirstOrDefault(declarations.ContainsKey) is not { } owner) return;
        var url = settings.Value(call.ArgumentList.Arguments[0].Expression, model, site: call);
        var verb = RequestVerb(call, model);
        var endpoint = Resolve(verb, url);
        var pos = access.Name.GetLocation().GetLineSpan().StartLinePosition;
        sites[declarations[owner]].Add(new(verb, endpoint?.Type, endpoint?.Action, pos.Line + 1, pos.Character + 1, call.SyntaxTree.FilePath));
    }

    private static readonly HashSet<string> Sends = new(StringComparer.Ordinal)
        { "GetResponse", "GetResponseAsync", "GetRequestStream", "GetRequestStreamAsync", "BeginGetResponse" };

    // Track the local up to the first send call. Assignments and property writes in
    // between (Method, Headers, ContentType, Timeout) keep the verb usable; any other
    // use means the request may be mutated elsewhere, so the verb stays unknown.
    private static string RequestVerb(InvocationExpressionSyntax call, SemanticModel model)
    {
        var statement = call.FirstAncestorOrSelf<StatementSyntax>();
        if (statement is not LocalDeclarationStatementSyntax declaration ||
            statement.Parent is not BlockSyntax block ||
            call.FirstAncestorOrSelf<VariableDeclaratorSyntax>() is not { } variable ||
            model.GetDeclaredSymbol(variable) is not ILocalSymbol local)
            return call.Parent is MemberAccessExpressionSyntax direct && direct.Name.Identifier.ValueText == "GetResponse"
                ? "GET" : "?";

        bool RefersTo(ExpressionSyntax expression) =>
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(expression).Symbol, local);
        string verb = "GET";
        foreach (var next in block.Statements.Skip(block.Statements.IndexOf(declaration) + 1))
        {
            if (next is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment } &&
                assignment.Left is MemberAccessExpressionSyntax member && RefersTo(member.Expression))
            {
                if (member.Name.Identifier.ValueText == "Method")
                    verb = RestSettings.Verb(model.GetConstantValue(assignment.Right));
                continue;
            }
            foreach (var use in next.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(n => n.Identifier.ValueText == local.Name && RefersTo(n)))
            {
                if (use.Parent is not MemberAccessExpressionSyntax access) return "?";
                if (Sends.Contains(access.Name.Identifier.ValueText)) return verb;
            }
        }
        return verb;
    }
}
