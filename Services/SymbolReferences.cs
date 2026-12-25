using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using SemanticSourceCode.Models;

namespace SemanticSourceCode.Services;

internal sealed record ReferenceSite(string Target, string File, int Line, int Column, string Kind, string? ChunkId = null);

internal static class SymbolReferences
{
    internal static void Collect(Dictionary<SyntaxTree, SemanticModel> models,
        Dictionary<ISymbol, CodeChunk> chunks, List<ReferenceSite> sites)
    {
        var targets = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        foreach (var (tree, model) in models)
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or
                MethodDeclarationSyntax or ConstructorDeclarationSyntax or PropertyDeclarationSyntax) &&
                node is not VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax }) continue;
            var symbol = model.GetDeclaredSymbol(node);
            if (symbol?.GetDocumentationCommentId() is not string key) continue;
            targets[symbol.OriginalDefinition] = key;
            chunks.TryGetValue(symbol.OriginalDefinition, out var chunk);
            // Declarations carry their own location, so two parts of one partial method stay
            // distinct rows and each part's chunk ID resolves.
            var declared = node.GetLocation().GetLineSpan().StartLinePosition;
            sites.Add(new(key, tree.FilePath, declared.Line + 1, declared.Character + 1, "declaration", chunk?.Id));
        }

        foreach (var (tree, model) in models)
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax))
                continue;
            if (node.Parent is NameEqualsSyntax alias && alias.Parent is UsingDirectiveSyntax) continue;
            var bound = model.GetSymbolInfo(node).Symbol;
            if (bound is IAliasSymbol a) bound = a.Target;
            if (bound is IMethodSymbol method) bound = method.ReducedFrom ?? method;
            if (bound == null || !targets.TryGetValue(bound.OriginalDefinition, out var target)) continue;
            var position = node.GetLocation().GetLineSpan().StartLinePosition;
            var kind = bound switch
            {
                INamedTypeSymbol => "type",
                IFieldSymbol => "field",
                IPropertySymbol => "property",
                IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
                _ => "method"
            };
            sites.Add(new(target, tree.FilePath, position.Line + 1, position.Character + 1, kind));
        }
    }

    internal static void Replace(SqliteConnection db, SqliteTransaction tx, string root, List<ReferenceSite> sites)
    {
        var files = new List<string>();
        using (var read = new SqliteCommand("SELECT DISTINCT File FROM SymbolReferences", db, tx))
        using (var rows = read.ExecuteReader())
            while (rows.Read())
                if (SqliteVssDatabase.InRoot(root, rows.GetString(0))) files.Add(rows.GetString(0));
        using var clear = new SqliteCommand("DELETE FROM SymbolReferences WHERE File=$file", db, tx);
        var file = clear.Parameters.Add("$file", SqliteType.Text);
        foreach (var path in files)
        {
            file.Value = path;
            clear.ExecuteNonQuery();
        }
        using var insert = new SqliteCommand("""
            INSERT OR IGNORE INTO SymbolReferences(Target,Scope,File,Line,Col,Kind,ChunkId)
            VALUES($target,$scope,$file,$line,$col,$kind,$chunk)
            """, db, tx);
        insert.Parameters.AddWithValue("$scope", Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        var target = insert.Parameters.Add("$target", SqliteType.Text);
        file = insert.Parameters.Add("$file", SqliteType.Text);
        var line = insert.Parameters.Add("$line", SqliteType.Integer);
        var col = insert.Parameters.Add("$col", SqliteType.Integer);
        var kind = insert.Parameters.Add("$kind", SqliteType.Text);
        var chunk = insert.Parameters.Add("$chunk", SqliteType.Text);
        foreach (var site in sites)
        {
            target.Value = site.Target;
            file.Value = Path.GetFullPath(site.File);
            line.Value = site.Line;
            col.Value = site.Column;
            kind.Value = site.Kind;
            chunk.Value = (object?)site.ChunkId ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
    }

    internal static object Find(string path, string id, int limit)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Supply an ID.");
        if (limit is < 1 or > CallGraphQuery.MaxLimit)
            throw new ArgumentException($"limit must be 1..{CallGraphQuery.MaxLimit}.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var schema = new SqliteCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name='SymbolReferences'", db, tx);
        if (schema.ExecuteScalar() == null) throw new ArgumentException("Run --mode index to enable references.");
        var key = GraphOwner.Resolve(db, tx, id);
        using var lookup = new SqliteCommand("""
            SELECT DISTINCT Target,Scope FROM SymbolReferences
            WHERE Kind='declaration' AND (ChunkId=$id OR Target=$id) LIMIT 2
            """, db, tx);
        lookup.Parameters.AddWithValue("$id", key);
        using var match = lookup.ExecuteReader();
        if (!match.Read())
            throw new ArgumentException("Unknown symbol. Verify the ID and run --mode index after upgrading.");
        var target = match.GetString(0);
        var scope = match.GetString(1);
        if (match.Read()) throw new ArgumentException("Multiple roots match. Supply a chunk ID.");
        match.Close();
        using var query = new SqliteCommand("""
            SELECT File,Line,Col,Kind FROM SymbolReferences
            WHERE Target=$target AND Scope=$scope AND Kind<>'declaration'
            ORDER BY File,Line,Col,Kind LIMIT $take
            """, db, tx);
        query.Parameters.AddWithValue("$target", target);
        query.Parameters.AddWithValue("$scope", scope);
        query.Parameters.AddWithValue("$take", limit + 1);
        using var rows = query.ExecuteReader();
        var results = new List<object>();
        while (results.Count < limit && rows.Read())
            results.Add(new { file = rows.GetString(0), line = rows.GetInt32(1),
                column = rows.GetInt32(2), kind = rows.GetString(3) });
        return new { target, results, truncated = results.Count == limit && rows.Read() };
    }
}
