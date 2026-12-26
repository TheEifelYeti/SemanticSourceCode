using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using SemanticSourceCode.Models;

namespace SemanticSourceCode.Services;

internal sealed record ReferenceSite(string Target, string File, int Line, int Column, string Kind, string? ChunkId = null, TypeEdge? Edge = null, TypeFacts? Facts = null, List<ReflectionUse>? Lookups = null, bool IsCall = false, List<RestSite>? Rest = null);

internal static class SymbolReferences
{
    internal static void Collect(Dictionary<SyntaxTree, SemanticModel> models,
        Dictionary<ISymbol, CodeChunk> chunks, List<ReferenceSite> sites, string root)
    {
        var rest = new RestRoutes(root, models);
        var facts = new Dictionary<string, TypeFacts>();
        var lookups = new Dictionary<SyntaxNode, List<ReflectionUse>>();
        var owners = new Dictionary<SyntaxNode, string>();
        var targets = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        foreach (var (tree, model) in models)
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is InvocationExpressionSyntax map) rest.RegisterMap(map, model);
            if (node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or
                MethodDeclarationSyntax or ConstructorDeclarationSyntax or PropertyDeclarationSyntax) &&
                node is not VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax }) continue;
            var symbol = model.GetDeclaredSymbol(node);
            if (symbol?.GetDocumentationCommentId() is not string key) continue;
            targets[symbol.OriginalDefinition] = key;
            TypeFacts? metadata = null;
            if (symbol is INamedTypeSymbol type)
            {
                owners[node] = key;
                lookups[node] = [];
                if (!facts.TryGetValue(key, out metadata))
                    facts[key] = metadata = TypeFacts.Describe(type);
            }
            chunks.TryGetValue(symbol.OriginalDefinition, out var chunk);
            // Declarations carry their own location, so two parts of one partial method stay
            // distinct rows and each part's chunk ID resolves.
            var declared = node.GetLocation().GetLineSpan().StartLinePosition;
            sites.Add(new(key, tree.FilePath, declared.Line + 1, declared.Character + 1, "declaration", chunk?.Id,
                symbol is INamedTypeSymbol ? new TypeEdge(key, key, "declaration") : null, metadata, lookups.GetValueOrDefault(node)));
            if (metadata != null) rest.Initialize(node, key, model);
        }

        rest.CompleteMaps();
        foreach (var (tree, model) in models)
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is InvocationExpressionSyntax http) rest.Inspect(http, model);
            if (node is InvocationExpressionSyntax invocation &&
                ReflectionUse.Inspect(invocation, model, targets) is { } use &&
                node.Ancestors().FirstOrDefault(lookups.ContainsKey) is { } owner)
                lookups[owner].Add(use);
            if (node is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax))
                continue;
            if (node.Parent is NameEqualsSyntax alias && alias.Parent is UsingDirectiveSyntax) continue;
            var bound = model.GetSymbolInfo(node).Symbol;
            if (bound is IAliasSymbol a) bound = a.Target;
            if (bound is IMethodSymbol method) bound = method.ReducedFrom ?? method;
            if (bound == null) continue;
            bool viaType = false;
            if (!targets.TryGetValue(bound.OriginalDefinition, out var target))
            {
                // An attribute name binds to its constructor, and an implicit constructor is never
                // indexed. The indexed type is still a use of that type.
                if (node is not SimpleNameSyntax) continue;
                if ((bound as IMethodSymbol)?.ContainingType is not INamedTypeSymbol declaring ||
                    !targets.TryGetValue(declaring.OriginalDefinition, out target)) continue;
                viaType = true;
            }
            var position = node.GetLocation().GetLineSpan().StartLinePosition;
            var kind = viaType ? "type" : bound switch
            {
                INamedTypeSymbol => "type",
                IFieldSymbol => "field",
                IPropertySymbol => "property",
                IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
                _ => "method"
            };
            sites.Add(new(target, tree.FilePath, position.Line + 1, position.Character + 1, kind,
                Edge: TypeEdge.From(node, bound, owners, targets, viaType),
                IsCall: kind == "method" && (node.Parent is InvocationExpressionSyntax ||
                    node.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax } access && access.Name == node ||
                    node.Parent is MemberBindingExpressionSyntax { Parent: InvocationExpressionSyntax })));
        }

        // Calls are collected after the declarations, so the REST evidence is attached
        // here instead of through an alias into a list that is still being filled.
        // A partial type has one declaration per part: each part reports only the calls
        // that sit in its own file, and only the first declaration of a file writes them.
        var covered = new HashSet<(string Type, string File)>();
        for (int index = 0; index < sites.Count; index++)
            if (sites[index] is { Facts: not null } declaration &&
                rest.SitesFor(declaration.Target) is { Count: > 0 } calls)
            {
                var own = calls.Where(call => call.File == declaration.File).ToList();
                if (own.Count > 0 && covered.Add((declaration.Target, declaration.File)))
                    sites[index] = declaration with { Rest = own };
            }
    }

    internal static void Replace(SqliteConnection db, SqliteTransaction tx, string root, List<ReferenceSite> sites)
    {
        var files = new List<string>();
        using (var read = new SqliteCommand("SELECT DISTINCT File FROM SymbolReferences", db, tx))
        using (var rows = read.ExecuteReader())
            while (rows.Read())
                if (SqliteVssDatabase.InRoot(root, rows.GetString(0))) files.Add(rows.GetString(0));
        using var clear = new SqliteCommand("DELETE FROM RestSites WHERE File=$file; DELETE FROM ReflectionSites WHERE File=$file; DELETE FROM ArchitectureTypes WHERE File=$file; DELETE FROM TypeEdges WHERE File=$file; DELETE FROM SymbolReferences WHERE File=$file", db, tx);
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
        using var edge = new SqliteCommand("""
            INSERT OR IGNORE INTO TypeEdges(Source,Target,Scope,Reason,File,Line,Col,SiteKind)
            VALUES($source,$target,$scope,$reason,$file,$line,$col,$site)
            """, db, tx);
        edge.Parameters.AddWithValue("$scope", insert.Parameters["$scope"].Value);
        edge.Parameters.Add("$source", SqliteType.Text);
        edge.Parameters.Add("$target", SqliteType.Text);
        edge.Parameters.Add("$line", SqliteType.Integer);
        edge.Parameters.Add("$col", SqliteType.Integer);
        edge.Parameters.Add("$site", SqliteType.Text);
        edge.Parameters.Add("$reason", SqliteType.Text);
        edge.Parameters.Add("$file", SqliteType.Text);
        using var facts = new SqliteCommand("""
            INSERT OR IGNORE INTO ArchitectureTypes(Scope,Id,File,Namespace,Kind,Methods)
            VALUES($scope,$id,$file,$ns,$kind,$methods)
            """, db, tx);
        facts.Parameters.AddWithValue("$scope", insert.Parameters["$scope"].Value);
        foreach (var name in new[] { "$id", "$file", "$ns", "$kind" })
            facts.Parameters.Add(name, SqliteType.Text);
        facts.Parameters.Add("$methods", SqliteType.Integer);
        using var reflection = new SqliteCommand("""
            INSERT OR IGNORE INTO ReflectionSites(Scope,File,Line,Col,Source,Target,Api)
            VALUES($scope,$file,$line,$col,$source,$target,$api)
            """, db, tx);
        reflection.Parameters.AddWithValue("$scope", insert.Parameters["$scope"].Value);
        foreach (var name in new[] { "$file", "$source", "$target", "$api" })
            reflection.Parameters.Add(name, SqliteType.Text);
        reflection.Parameters.Add("$line", SqliteType.Integer);
        reflection.Parameters.Add("$col", SqliteType.Integer);
        using var rest = new SqliteCommand("""
            INSERT INTO RestSites(Scope,File,Line,Col,Source,Target,Verb,ActionId)
            VALUES($scope,$file,$line,$col,$source,$target,$verb,$action)
            """, db, tx);
        rest.Parameters.AddWithValue("$scope", insert.Parameters["$scope"].Value);
        foreach (var name in new[] { "$file", "$source", "$target", "$verb", "$action" })
            rest.Parameters.Add(name, SqliteType.Text);
        rest.Parameters.Add("$line", SqliteType.Integer);
        rest.Parameters.Add("$col", SqliteType.Integer);
        var seen = new HashSet<(string, TypeEdge)>();
        foreach (var site in sites)
        {
            target.Value = site.Target;
            file.Value = Path.GetFullPath(site.File);
            line.Value = site.Line;
            col.Value = site.Column;
            kind.Value = site.Kind;
            chunk.Value = (object?)site.ChunkId ?? DBNull.Value;
            insert.ExecuteNonQuery();
            if (site.Rest is { } calls)
                foreach (var call in calls)
                {
                    rest.Parameters["$source"].Value = site.Target;
                    rest.Parameters["$target"].Value = (object?)call.Target ?? DBNull.Value;
                    rest.Parameters["$verb"].Value = call.Verb;
                    rest.Parameters["$action"].Value = (object?)call.Action ?? DBNull.Value;
                    rest.Parameters["$file"].Value = Path.GetFullPath(call.File);
                    rest.Parameters["$line"].Value = call.Line;
                    rest.Parameters["$col"].Value = call.Column;
                    rest.ExecuteNonQuery();
                }
            if (site.Lookups is { } uses)
                foreach (var use in uses)
                {
                    reflection.Parameters["$source"].Value = site.Target;
                    reflection.Parameters["$target"].Value = (object?)use.Target ?? DBNull.Value;
                    reflection.Parameters["$api"].Value = use.Api;
                    reflection.Parameters["$file"].Value = file.Value;
                    reflection.Parameters["$line"].Value = use.Line;
                    reflection.Parameters["$col"].Value = use.Column;
                    reflection.ExecuteNonQuery();
                }
            if (site.Facts is { } info)
            {
                facts.Parameters["$id"].Value = site.Target;
                facts.Parameters["$file"].Value = file.Value;
                facts.Parameters["$ns"].Value = info.Namespace;
                facts.Parameters["$kind"].Value = info.Kind;
                facts.Parameters["$methods"].Value = info.Methods;
                facts.ExecuteNonQuery();
            }
            if (site.Edge is not { } link || !seen.Add((site.File, link))) continue;
            edge.Parameters["$source"].Value = link.Source;
            edge.Parameters["$target"].Value = link.Target;
            edge.Parameters["$reason"].Value = link.Reason;
            edge.Parameters["$file"].Value = file.Value;
            edge.Parameters["$line"].Value = site.Line;
            edge.Parameters["$col"].Value = site.Column;
            edge.Parameters["$site"].Value = site.IsCall ? "call" : site.Kind;
            edge.ExecuteNonQuery();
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
