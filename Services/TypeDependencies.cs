using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace SemanticSourceCode.Services;

internal sealed record TypeEdge(string Source, string Target, string Reason)
{
    internal static TypeEdge? From(SyntaxNode node, ISymbol bound,
        Dictionary<SyntaxNode, string> owners, Dictionary<ISymbol, string> targets, bool typeUse = false)
    {
        var owner = node.Ancestors().FirstOrDefault(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);
        var type = bound as INamedTypeSymbol ?? bound.ContainingType;
        if (owner == null || !owners.TryGetValue(owner, out var source) || type == null ||
            !targets.TryGetValue(type.OriginalDefinition, out var target) || target == source) return null;

        string reason;
        if (typeUse) reason = "type";
        else if (bound is INamedTypeSymbol)
        {
            var parameter = node.FirstAncestorOrSelf<ParameterSyntax>();
            reason = parameter?.Type?.Span.Contains(node.Span) == true &&
                parameter.Parent?.Parent is ConstructorDeclarationSyntax or TypeDeclarationSyntax
                ? "constructorParameter"
                : node.FirstAncestorOrSelf<BaseTypeSyntax>() != null ? "baseList" : "type";
        }
        else if (bound is IMethodSymbol { MethodKind: MethodKind.Constructor }) reason = "construction";
        else reason = "member";
        return new(source, target, reason);
    }

    internal static object Find(string path, string id, string? scope, int limit, bool reverse)
    {
        if (!id.StartsWith("T:", StringComparison.Ordinal) || id.Length == 2)
            throw new ArgumentException("Supply a type ID such as T:Demo.Order.");
        if (limit is < 1 or > CallGraphQuery.MaxLimit)
            throw new ArgumentException($"limit must be 1..{CallGraphQuery.MaxLimit}.");
        // Stored scopes are normalised absolute roots.
        if (!string.IsNullOrWhiteSpace(scope)) scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var schema = new SqliteCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name='TypeEdges'", db, tx);
        if (schema.ExecuteScalar() == null) throw new ArgumentException("Run --mode index to enable dependencies.");
        // A self row marks a known type even when it has no neighbours.
        using var lookup = new SqliteCommand("""
            SELECT DISTINCT Scope FROM TypeEdges WHERE Source=$id AND Target=$id
            AND ($scope IS NULL OR Scope=$scope) LIMIT 2
            """, db, tx);
        lookup.Parameters.AddWithValue("$id", id);
        lookup.Parameters.AddWithValue("$scope", (object?)scope ?? DBNull.Value);
        using var match = lookup.ExecuteReader();
        if (!match.Read())
            throw new ArgumentException(scope == null
                ? "Unknown type. Reindex with Index:References enabled."
                : "No dependency data for this type in this scope.");
        var root = match.GetString(0);
        if (match.Read()) throw new ArgumentException("Multiple roots match. Supply scope as an absolute index root.");
        match.Close();

        var (from, to) = reverse ? ("Target", "Source") : ("Source", "Target");
        using var query = new SqliteCommand($"""
            SELECT {to}, group_concat(DISTINCT Reason) FROM TypeEdges
            WHERE {from}=$id AND Scope=$scope AND Source<>Target
            GROUP BY {to} ORDER BY {to} LIMIT $take
            """, db, tx);
        query.Parameters.AddWithValue("$id", id);
        query.Parameters.AddWithValue("$scope", root);
        query.Parameters.AddWithValue("$take", limit + 1);
        using var rows = query.ExecuteReader();
        var results = new List<object>();
        while (results.Count < limit && rows.Read())
            results.Add(new { id = rows.GetString(0), reasons = rows.GetString(1).Split(',').Order(StringComparer.Ordinal).ToArray() });
        return new { id, scope = root, results, truncated = results.Count == limit && rows.Read() };
    }
}
