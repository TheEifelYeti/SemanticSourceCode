using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SemanticSourceCode.Services;

// Evidence of a lookup, never proof that the runtime loaded or invoked the target.
internal sealed record ReflectionUse(string Api, string? Target, int Line, int Column)
{
    internal static ReflectionUse? Inspect(InvocationExpressionSyntax call, SemanticModel model,
        Dictionary<ISymbol, string> targets)
    {
        var name = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        if (name?.Identifier.ValueText is not ("GetType" or "CreateInstance" or "GetMethod" or
            "GetProperty" or "GetField" or "GetConstructor" or "GetEvent" or "GetMember" or "InvokeMember"))
            return null;
        if (model.GetOperation(call) is not IInvocationOperation op) return null;
        var method = op.TargetMethod;
        var owner = method.ContainingType.ToDisplayString();
        if (method.ContainingAssembly.Equals(model.Compilation.Assembly, SymbolEqualityComparer.Default)) return null;
        var api = owner + "." + method.Name;

        INamedTypeSymbol? ByName()
        {
            var arg = op.Arguments.FirstOrDefault(a => a.Parameter?.Name is "name" or "typeName");
            if (arg?.Value.ConstantValue is not { HasValue: true, Value: string text } || string.IsNullOrWhiteSpace(text)) return null;
            // Do not guess assembly identity or construct generic types from runtime strings.
            if (text.IndexOfAny([',', '[', ']', '\0']) >= 0) return null;
            return model.Compilation.Assembly.GetTypeByMetadataName(text);
        }

        static INamedTypeSymbol? Literal(IOperation? value) =>
            value is ITypeOfOperation literal ? literal.TypeOperand as INamedTypeSymbol : null;

        INamedTypeSymbol? type;
        if (api is "System.Type.GetType" or "System.Reflection.Assembly.GetType" or
            "System.Reflection.Assembly.CreateInstance")
            type = ByName();
        else if (api == "System.Activator.CreateInstance")
            type = method.IsGenericMethod ? method.TypeArguments[0] as INamedTypeSymbol :
                Literal(op.Arguments.FirstOrDefault(a => a.Parameter?.Name == "type")?.Value) ?? ByName();
        else if (owner == "System.Type" && method.Name != "GetType")
            type = Literal(op.Instance);
        else return null;

        string? target = null;
        if (type != null) targets.TryGetValue(type.OriginalDefinition, out target);
        var position = name.GetLocation().GetLineSpan().StartLinePosition;
        return new(api, target, position.Line + 1, position.Character + 1);
    }
}
