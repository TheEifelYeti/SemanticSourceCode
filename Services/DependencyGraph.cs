using Microsoft.Data.Sqlite;

namespace SemanticSourceCode.Services;

internal sealed record DependencyNode(string Id, string Kind, string Namespace);
internal sealed record DependencyEdge(string Source, string? Target, string Kind, string Confidence,
    string File, int? Line, int? Column, string? SiteKind,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ActionId = null);

internal static class DependencyGraph
{
    /// <summary>One page of the directed graph: up to <paramref name="limit"/> edges, types and all page endpoints.</summary>
    internal static object ReadPage(string path, string? scope, int limit, int offset)
    {
        CheckLimit(limit);
        if (offset < 0) throw new ArgumentException("Use a nonnegative offset.");
        using var db = Open(path);
        using var tx = db.BeginTransaction(deferred: true);
        var (root, nodes) = Load(db, tx, scope);

        // Page edges and types independently, but with one cursor: every page carries its endpoints.
        var page = Edges(db, tx, root, nodes).Skip(offset).Take(limit + 1).ToList();
        bool moreEdges = page.Count > limit;
        if (moreEdges) page.RemoveAt(limit);
        var ordered = nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray();
        var ids = ordered.Skip(offset).Take(limit).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var edge in page)
        {
            ids.Add(edge.Source);
            if (edge.Target != null) ids.Add(edge.Target);
        }
        long nextOffset = (long)offset + limit;
        bool truncated = moreEdges || nextOffset < ordered.Length;
        return new
        {
            scope = root,
            nodes = ids.Order(StringComparer.Ordinal).Select(id => nodes[id]),
            edges = page, truncated,
            nextOffset = truncated ? nextOffset : (long?)null
        };
    }

    /// <summary>One shortest directed path by hop count; candidates only when asked for.</summary>
    internal static object ReadPath(string path, string? scope, string source, string target, int limit,
        bool includeCandidates)
    {
        CheckLimit(limit);
        using var db = Open(path);
        using var tx = db.BeginTransaction(deferred: true);
        var (root, nodes) = Load(db, tx, scope);
        if (!nodes.ContainsKey(source) || !nodes.ContainsKey(target))
            throw new ArgumentException("Unknown source or target type ID in this scope.");
        var steps = Shortest(Edges(db, tx, root, nodes), source, target, includeCandidates);
        return new
        {
            scope = root, source, target,
            found = steps != null, hops = steps?.Count,
            edges = steps?.Take(limit).ToArray() ?? [], truncated = steps?.Count > limit
        };
    }

    private static void CheckLimit(int limit)
    {
        if (limit is < 1 or > CallGraphQuery.MaxLimit)
            throw new ArgumentException($"limit must be 1..{CallGraphQuery.MaxLimit}.");
    }

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        return db;
    }

    private static (string Root, Dictionary<string, DependencyNode> Nodes) Load(SqliteConnection db,
        SqliteTransaction tx, string? scope)
    {
        var root = Architecture.ResolveScope(db, tx, IndexScope.Normalize(scope));
        var nodes = new Dictionary<string, DependencyNode>(StringComparer.Ordinal);
        using var types = new SqliteCommand("""
            SELECT DISTINCT Id,Kind,Namespace FROM ArchitectureTypes WHERE Scope=$scope ORDER BY Id
            """, db, tx);
        types.Parameters.AddWithValue("$scope", root);
        using var rows = types.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            nodes[id] = new(id, rows.GetString(1), rows.GetString(2));
        }
        if (nodes.Count == 0)
            throw new ArgumentException("No graph for this scope. Run index with Index:References enabled.");
        return (root, nodes);
    }

    /// <summary>Ordered edge stream; one query keeps parallel evidence and equally short paths reproducible.</summary>
    private static IEnumerable<DependencyEdge> Edges(SqliteConnection db, SqliteTransaction tx, string scope,
        Dictionary<string, DependencyNode> nodes)
    {
        // A read-only MCP session can still open a v8 index before its next reindex.
        using var schema = new SqliteCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name='RestSites'", db, tx);
        var rest = schema.ExecuteScalar() == null ? "" : """
            UNION ALL
            SELECT Source,Target,'rest',CASE WHEN Target IS NULL THEN 'unresolved' ELSE 'candidate' END,
                   File,Line,Col,Verb,ActionId FROM RestSites WHERE Scope=$scope AND (Target IS NULL OR Target<>Source)
            """;
        using var query = new SqliteCommand($"""
            SELECT Source,Target,Reason AS Kind,'resolved' AS Confidence,File,Line,Col,SiteKind,NULL AS ActionId
            FROM TypeEdges WHERE Scope=$scope AND Source<>Target
            UNION ALL
            SELECT Source,Target,'reflection',CASE WHEN Target IS NULL THEN 'unresolved' ELSE 'candidate' END,
                   File,Line,Col,Api,NULL FROM ReflectionSites WHERE Scope=$scope
            {rest}
            ORDER BY Source,Target,Confidence DESC,Kind,File,Line,Col,SiteKind
            """, db, tx);
        query.Parameters.AddWithValue("$scope", scope);
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var from = rows.GetString(0);
            var to = rows.IsDBNull(1) ? null : rows.GetString(1);
            if (!nodes.ContainsKey(from)) continue;
            if (to != null && !nodes.ContainsKey(to)) to = null;
            yield return new(from, to, rows.GetString(2), to == null ? "unresolved" : rows.GetString(3),
                rows.GetString(4), rows.IsDBNull(5) ? null : rows.GetInt32(5),
                rows.IsDBNull(6) ? null : rows.GetInt32(6), rows.IsDBNull(7) ? null : rows.GetString(7),
                to == null || rows.IsDBNull(8) ? null : rows.GetString(8));
        }
    }

    internal static List<DependencyEdge>? Shortest(IEnumerable<DependencyEdge> edges,
        string source, string target, bool includeCandidates)
    {
        if (source == target) return [];
        var outgoing = edges.Where(e => e.Target != null &&
            (e.Confidence == "resolved" || includeCandidates && e.Confidence == "candidate"))
            .ToLookup(e => e.Source, StringComparer.Ordinal);
        var queue = new Queue<string>();
        var previous = new Dictionary<string, DependencyEdge>(StringComparer.Ordinal);
        queue.Enqueue(source);
        while (queue.TryDequeue(out var current))
            foreach (var edge in outgoing[current])
            {
                var next = edge.Target!;
                if (next == source || !previous.TryAdd(next, edge)) continue;
                if (next != target) { queue.Enqueue(next); continue; }
                var path = new List<DependencyEdge>();
                for (var id = target; id != source; id = previous[id].Source) path.Add(previous[id]);
                path.Reverse();
                return path;
            }
        return null;
    }
}
