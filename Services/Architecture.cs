using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace SemanticSourceCode.Services;

internal sealed record TypeFacts(string Namespace, string Kind, int Methods)
{
    // Roslyn returns all parts of a partial type and one definition per partial method.
    internal static TypeFacts Describe(INamedTypeSymbol type) => new(
        type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(),
        type.TypeKind.ToString(),
        type.GetMembers().OfType<IMethodSymbol>().Count(m => !m.IsImplicitlyDeclared &&
            m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation &&
            m.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is MethodDeclarationSyntax)));
}

internal static class Architecture
{
    private sealed record Node(string Id, TypeFacts Facts)
    {
        public int Incoming { get; set; }
        public int Outgoing { get; set; }
    }

    private sealed record ReflectionReport(int Candidates, int Unresolved, List<object> Sites);

    internal static object Read(string path, string? scope, string? namespaceFilter, int limit)
    {
        if (limit is < 1 or > CallGraphQuery.MaxLimit)
            throw new ArgumentException($"limit must be 1..{CallGraphQuery.MaxLimit}.");
        scope = IndexScope.Normalize(scope);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var root = ResolveScope(db, tx, scope);
        var nodes = LoadTypes(db, tx, root);
        if (nodes.Count == 0)
            throw new ArgumentException("No architecture data for this scope. Run index with Index:References enabled.");

        bool Selected(string ns) => namespaceFilter == null || ns == namespaceFilter ||
            (namespaceFilter.Length > 0 && ns.StartsWith(namespaceFilter + ".", StringComparison.Ordinal));
        var selected = nodes.Values.Where(n => Selected(n.Facts.Namespace)).ToArray();
        var links = CountEdges(db, tx, root, nodes, Selected);
        var reflection = ReadReflection(db, tx, root, nodes, Selected, limit);
        var groups = selected.GroupBy(n => n.Facts.Namespace).OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
        return new
        {
            scope = root, totals = Counts(selected),
            namespaces = groups.Take(limit).Select(g => new { name = g.Key, counts = Counts(g) }),
            dependencies = links.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Source, StringComparer.Ordinal)
                .ThenBy(p => p.Key.Target, StringComparer.Ordinal).Take(limit)
                .Select(p => new { p.Key.Source, p.Key.Target, pairs = p.Value }),
            topTypes = selected.OrderByDescending(n => n.Incoming + n.Outgoing).ThenByDescending(n => n.Incoming)
                .ThenBy(n => n.Id, StringComparer.Ordinal).Take(limit)
                .Select(n => new { n.Id, incoming = n.Incoming, outgoing = n.Outgoing }),
            reflection = new { reflection.Candidates, reflection.Unresolved, sites = reflection.Sites },
            truncated = new
            {
                reflection = reflection.Candidates + reflection.Unresolved > limit,
                namespaces = groups.Length > limit,
                dependencies = links.Count > limit,
                topTypes = selected.Length > limit
            }
        };
    }

    /// <summary>Pick the only indexed root, or insist on an explicit one when there are several.</summary>
    internal static string ResolveScope(SqliteConnection db, SqliteTransaction tx, string? scope)
    {
        if (scope != null) return scope;
        using var roots = new SqliteCommand("SELECT DISTINCT Scope FROM ArchitectureTypes LIMIT 2", db, tx);
        using var reader = roots.ExecuteReader();
        if (!reader.Read()) return string.Empty;
        var root = reader.GetString(0);
        if (reader.Read()) throw new ArgumentException("Multiple roots. Supply the absolute scope.");
        return root;
    }

    /// <summary>One node per type; partial declarations collapse here, so the counts stay whole-type.</summary>
    private static Dictionary<string, Node> LoadTypes(SqliteConnection db, SqliteTransaction tx, string scope)
    {
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        using var types = new SqliteCommand("""
            SELECT DISTINCT Id, Namespace, Kind, Methods FROM ArchitectureTypes WHERE Scope=$scope
            """, db, tx);
        types.Parameters.AddWithValue("$scope", scope);
        using var rows = types.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            nodes[id] = new(id, new(rows.GetString(1), rows.GetString(2), rows.GetInt32(3)));
        }
        return nodes;
    }

    /// <summary>Directed namespace links, each counted once per distinct source/target type pair.</summary>
    private static Dictionary<(string Source, string Target), int> CountEdges(SqliteConnection db,
        SqliteTransaction tx, string scope, Dictionary<string, Node> nodes, Func<string, bool> selected)
    {
        var links = new Dictionary<(string Source, string Target), int>();
        using var edges = new SqliteCommand("""
            SELECT DISTINCT Source, Target FROM TypeEdges WHERE Scope=$scope AND Source<>Target
            """, db, tx);
        edges.Parameters.AddWithValue("$scope", scope);
        using var rows = edges.ExecuteReader();
        while (rows.Read())
        {
            if (!nodes.TryGetValue(rows.GetString(0), out var source) ||
                !nodes.TryGetValue(rows.GetString(1), out var target)) continue;
            source.Outgoing++;
            target.Incoming++;
            var pair = (source.Facts.Namespace, target.Facts.Namespace);
            if (pair.Item1 != pair.Item2 && (selected(pair.Item1) || selected(pair.Item2)))
                links[pair] = links.GetValueOrDefault(pair) + 1;
        }
        return links;
    }

    /// <summary>Reflection evidence for the selection: counts before limiting, sites capped by the limit.</summary>
    private static ReflectionReport ReadReflection(SqliteConnection db, SqliteTransaction tx, string scope,
        Dictionary<string, Node> nodes, Func<string, bool> selected, int limit)
    {
        using var sites = new SqliteCommand("""
            SELECT Source,Target,Api,File,Line,Col FROM ReflectionSites
            WHERE Scope=$scope ORDER BY File,Line,Col
            """, db, tx);
        sites.Parameters.AddWithValue("$scope", scope);
        var shown = new List<object>();
        int candidates = 0, unresolved = 0;
        using var rows = sites.ExecuteReader();
        while (rows.Read())
        {
            var source = rows.GetString(0);
            var target = rows.IsDBNull(1) ? null : rows.GetString(1);
            if (!nodes.TryGetValue(source, out var caller)) continue;
            // A target that this root does not declare cannot be verified here.
            if (target != null && !nodes.ContainsKey(target)) target = null;
            if (!selected(caller.Facts.Namespace) &&
                (target == null || !selected(nodes[target].Facts.Namespace))) continue;
            if (target == null) unresolved++;
            else candidates++;
            if (shown.Count < limit)
                shown.Add(new { source, target, api = rows.GetString(2), file = rows.GetString(3),
                    line = rows.GetInt32(4), column = rows.GetInt32(5) });
        }
        return new ReflectionReport(candidates, unresolved, shown);
    }

    private static object Counts(IEnumerable<Node> items)
    {
        int types = 0, classes = 0, interfaces = 0, structs = 0, enums = 0, delegates = 0, methods = 0;
        foreach (var node in items)
        {
            types++;
            switch (node.Facts.Kind)
            {
                case "Class": classes++; break;
                case "Interface": interfaces++; break;
                case "Struct": structs++; break;
                case "Enum": enums++; break;
                case "Delegate": delegates++; break;
            }
            methods += node.Facts.Methods;
        }
        return new { types, classes, interfaces, structs, enums, delegates, methods };
    }
}
