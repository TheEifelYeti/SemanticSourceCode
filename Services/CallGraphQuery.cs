using Microsoft.Data.Sqlite;

namespace SemanticSourceCode.Services;

/// <summary>Read a bounded, consistent snapshot without creating or migrating a database.</summary>
internal static class CallGraphQuery
{
    internal const int MaxDepth = 10;
    internal const int MaxLimit = 200;
    internal const int DefaultDepth = 3;
    internal const int DefaultLimit = 50;

    internal sealed record Member(string Id, string File, string Namespace, string ClassName,
        string MemberName, string Signature, int StartLine);
    internal sealed record Hit(Member Symbol, int Depth, int? CallLine, string[] Path);
    internal sealed record Report(Member? Root, IReadOnlyList<Hit> Results, bool Truncated, int MaxDepth);

    private const string Columns = "c.Id,c.FilePath,c.NamespaceName,c.ClassName,c.MemberName,c.Signature,c.StartLine";

    private static Member Read(SqliteDataReader row) => new(row.GetString(0), row.GetString(1),
        row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5), row.GetInt32(6));

    internal static Report Run(string database, string tool, string key, int limit = DefaultLimit,
        int depth = DefaultDepth, string? className = null)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Supply a non-empty ID or name.");
        if (limit is < 1 or > MaxLimit) throw new ArgumentException($"limit must be 1..{MaxLimit}.");
        if (depth is < 1 or > MaxDepth) throw new ArgumentException($"depth must be 1..{MaxDepth}.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var hits = new List<Hit>();
        if (tool == "find_symbol")
        {
            using var find = new SqliteCommand($"""
                SELECT {Columns} FROM CodeChunks c
                WHERE c.MemberName=$name AND ($class IS NULL OR c.ClassName=$class)
                ORDER BY c.FilePath,c.StartLine,c.Id LIMIT $take
                """, db, tx);
            find.Parameters.AddWithValue("$name", key);
            find.Parameters.AddWithValue("$class", (object?)className ?? DBNull.Value);
            find.Parameters.AddWithValue("$take", limit + 1);
            using var matches = find.ExecuteReader();
            while (matches.Read())
            {
                if (hits.Count == limit) return new(null, hits, true, 0);
                hits.Add(new(Read(matches), 0, null, []));
            }
            return new(null, hits, false, 0);
        }

        var root = Lookup(db, tx, key);
        return Traverse(db, tx, root, tool, limit, depth);
    }

    private static Member Lookup(SqliteConnection db, SqliteTransaction tx, string key)
    {
        using var lookup = new SqliteCommand($"SELECT {Columns} FROM CodeChunks c WHERE c.Id=$id", db, tx);
        lookup.Parameters.AddWithValue("$id", GraphOwner.Resolve(db, tx, key));
        using var row = lookup.ExecuteReader();
        if (!row.Read()) throw new ArgumentException("Unknown chunk ID. Use find_symbol first.");
        return Read(row);
    }

    internal static (Report Callers, Report Callees, Report Contracts, Report Implementations) Context(string database, string key, int limit)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Supply a non-empty ID.");
        if (limit is < 1 or > MaxLimit) throw new ArgumentException($"limit must be 1..{MaxLimit}.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var root = Lookup(db, tx, key);
        return (Traverse(db, tx, root, "find_callers", limit, 1),
                Traverse(db, tx, root, "find_callees", limit, 1),
                Traverse(db, tx, root, "find_contracts", limit, 1),
                Traverse(db, tx, root, "find_implementations", limit, 1));
    }

    private static Report Traverse(SqliteConnection db, SqliteTransaction tx, Member root,
        string tool, int limit, int depth)
    {
        var key = root.Id;
        var hits = new List<Hit>();
        bool impact = tool == "analyze_impact";
        bool mapping = tool is "find_implementations" or "find_contracts";
        bool outgoing = tool is "find_callees" or "find_contracts";
        if (!mapping && !impact && !outgoing && tool != "find_callers") throw new ArgumentException("Unknown graph operation.");
        if (!impact) depth = 1;
        string adjacent = outgoing ? "TargetChunkId" : "SourceChunkId";
        string current = outgoing ? "SourceChunkId" : "TargetChunkId";
        using var edges = new SqliteCommand($"""
            SELECT {Columns},MIN(e.LineNumber)
            FROM CallEdges e JOIN CodeChunks c ON c.Id=e.{adjacent}
            WHERE e.{current}=$id AND e.CallType=$kind
            GROUP BY c.Id ORDER BY c.FilePath,c.StartLine,c.Id LIMIT $take
            """, db, tx);
        edges.Parameters.AddWithValue("$kind", mapping ? "roslyn-implements" : "roslyn-call");
        var id = edges.Parameters.Add("$id", SqliteType.Text);
        // At most limit + 1 members can already be visited, including the root.
        edges.Parameters.AddWithValue("$take", limit + 2);
        var queue = new Queue<string[]>();
        var seen = new HashSet<string>();
        if (impact) seen.Add(key);
        queue.Enqueue([key]);
        while (queue.TryDequeue(out var path))
        {
            id.Value = path[0];
            using var rows = edges.ExecuteReader();
            while (rows.Read())
            {
                var member = Read(rows);
                if (!seen.Add(member.Id)) continue;
                if (hits.Count == limit) return new(root, hits, true, depth);
                string[] chain = outgoing ? [key, member.Id] : [member.Id, .. path];
                hits.Add(new(member, path.Length, rows.IsDBNull(7) ? null : rows.GetInt32(7), chain));
                if (path.Length < depth) queue.Enqueue(chain);
            }
        }
        return new(root, hits, false, depth);
    }
}
