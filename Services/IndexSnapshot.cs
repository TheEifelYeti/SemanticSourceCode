using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SemanticSourceCode.Cli;
using SemanticSourceCode.Models;
using SemanticSourceCode.Search;

namespace SemanticSourceCode.Services;

public partial class SqliteVssDatabase
{
    private static bool LoadVectorModule(SqliteConnection db)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "vec0.so");
        if (!File.Exists(path) || !OperatingSystem.IsLinux()) return false;
        try
        {
            db.LoadExtension(path);
            return true;
        }
        catch (SqliteException) { return false; }
    }

    private static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = new SqliteCommand(sql, db, tx);
        return cmd.ExecuteScalar();
    }

    private static bool HasTable(SqliteConnection db, string table)
    {
        using var cmd = new SqliteCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name", db);
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() != null;
    }

    private static string? Model(SqliteConnection db) => HasTable(db, "IndexModel")
        ? Scalar(db, "SELECT Name FROM IndexModel LIMIT 1") as string : null;

    internal async Task CheckModelAsync(string model)
    {
        await using var db = await _factory.OpenAsync();
        if (Model(db) is string previous && previous != model)
            throw new InvalidOperationException($"Index uses {previous}, requested {model}. Run --mode index first.");
    }

    internal static bool InRoot(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal async Task<int> ReconcileAsync(string root, ICodeAnalyzer analyzer,
        IEmbeddingService provider, KeywordIndexService terms, ILogger logger, int capacity,
        bool references = true)
    {
        await using var db = await _factory.OpenAsync();
        var version = Scalar(db, "PRAGMA data_version");
        var model = provider.ModelIdentity;
        var previous = Model(db);
        var native = LoadVectorModule(db);
        var hasVectors = HasTable(db, "vec_embeddings");
        if (hasVectors && !native)
            throw new InvalidOperationException("Existing vec_embeddings requires a compatible vec0.so.");

        // A new overload can change a call in an untouched file.
        List<ReferenceSite>? sites = null;
        List<CodeChunk> chunks;
        if (references && analyzer is CodeAnalyzer roslyn)
        {
            sites = [];
            chunks = await roslyn.ScanAsync(root, "*.cs", sites);
        }
        else
        {
            chunks = await analyzer.AnalyzeDirectoryAsync(root);
        }
        var current = chunks.ToDictionary(c => c.Id);
        var movedLines = new List<CodeChunk>();
        var stale = new HashSet<string>();
        var pending = new HashSet<string>(current.Keys);
        int dimension = 0;
        using (var read = new SqliteCommand(
            "SELECT Id,FilePath,ContentHash,StartLine,EndLine,length(Embedding) FROM CodeChunks", db))
        using (var rows = read.ExecuteReader())
        {
            while (rows.Read())
            {
                var id = rows.GetString(0);
                var file = Path.GetFullPath(rows.GetString(1));
                if (!InRoot(root, file))
                {
                    if (previous != model)
                        throw new InvalidOperationException("Model change requires indexing all roots together or a separate database.");
                    int outsideSize = rows.GetInt32(5) / sizeof(float);
                    if (dimension != 0 && outsideSize != dimension)
                        throw new InvalidDataException("Mixed vector dimensions.");
                    dimension = outsideSize;
                    continue;
                }
                if (!current.TryGetValue(id, out var chunk))
                {
                    stale.Add(id);
                    continue;
                }
                if (previous != model || rows.IsDBNull(2) || rows.GetString(2) != chunk.ContentHash ||
                    rows.IsDBNull(5) || rows.GetInt32(5) <= 0 || rows.GetInt32(5) % 4 != 0) continue;
                int size = rows.GetInt32(5) / sizeof(float);
                if (dimension != 0 && dimension != size) throw new InvalidDataException("Mixed vector dimensions.");
                dimension = size;
                if (rows.GetInt32(3) != chunk.StartLine || rows.GetInt32(4) != chunk.EndLine)
                    movedLines.Add(chunk);
                pending.Remove(id);
            }
        }

        // Complete all network operations before taking the SQLite writer lock.
        var changed = chunks.Where(c => pending.Contains(c.Id)).ToList();
        var misses = capacity == 0 ? changed :
            EmbeddingCache.Restore(db, changed, model, previous == model, ref dimension);
        if (misses.Count > 0)
        {
            var vectors = await IndexCommand.EmbedDistinctAsync(provider, misses.Select(c => c.Content).ToList());
            for (int i = 0; i < vectors.Length; i++)
            {
                var vector = vectors[i];
                if (vector == null || vector.Length == 0 || vector.Any(x => !float.IsFinite(x)) ||
                    (dimension != 0 && vector.Length != dimension))
                    throw new InvalidDataException("Invalid or inconsistent embedding. Check the model.");
                dimension = vector.Length;
                misses[i].Embedding = System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();
            }
        }

        using var tx = db.BeginTransaction();
        if (!Equals(version, Scalar(db, "PRAGMA data_version", tx)))
            throw new InvalidOperationException("Concurrent index update detected. Retry indexing.");
        void Run(string sql)
        {
            using var cmd = new SqliteCommand(sql, db, tx);
            cmd.ExecuteNonQuery();
        }

        if (capacity > 0)
            EmbeddingCache.Archive(db, tx, previous, stale.Concat(pending));
        using (var delete = new SqliteCommand("DELETE FROM CodeChunks WHERE Id=$id", db, tx))
        {
            var id = delete.Parameters.Add("$id", SqliteType.Text);
            foreach (var key in stale)
            {
                id.Value = key;
                delete.ExecuteNonQuery();
            }
        }
        using (var update = new SqliteCommand("UPDATE CodeChunks SET StartLine=$start, EndLine=$end WHERE Id=$id", db, tx))
        {
            foreach (var chunk in movedLines)
            {
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$start", chunk.StartLine);
                update.Parameters.AddWithValue("$end", chunk.EndLine);
                update.Parameters.AddWithValue("$id", chunk.Id);
                update.ExecuteNonQuery();
            }
        }
        await WriteRowsAsync(db, tx, changed, false);
        await terms.WriteTermsAsync(db, tx, changed);
        ReplaceCallSites(db, tx, chunks);
        if (sites != null) SymbolReferences.Replace(db, tx, root, sites);
        Run("""
            DELETE FROM KeywordIndex WHERE ChunkId NOT IN (SELECT Id FROM CodeChunks);
            DELETE FROM CallEdges WHERE SourceChunkId NOT IN (SELECT Id FROM CodeChunks)
                OR TargetChunkId NOT IN (SELECT Id FROM CodeChunks);
            DELETE FROM IndexModel;
            """);
        using (var save = new SqliteCommand("INSERT INTO IndexModel VALUES ($model)", db, tx))
        {
            save.Parameters.AddWithValue("$model", model);
            save.ExecuteNonQuery();
        }

        if (native && (!hasVectors || previous != model || dimension == 0 || _embeddingDimensions != dimension))
        {
            // vec0 has no FK cascade. Rebuild from validated blobs inside the same transaction.
            Run("DROP TABLE IF EXISTS vec_embeddings");
            if (dimension > 0)
            {
                Run($"CREATE VIRTUAL TABLE vec_embeddings USING vec0(embedding FLOAT[{dimension}] distance_metric=cosine, chunk_id TEXT)");
                Run("INSERT INTO vec_embeddings(embedding,chunk_id) SELECT Embedding,Id FROM CodeChunks");
            }
        }
        else if (native && (changed.Count > 0 || stale.Count > 0))
        {
            // Replace only modified vectors. vec0 does not support UPSERT.
            Run("DELETE FROM vec_embeddings WHERE chunk_id NOT IN (SELECT Id FROM CodeChunks)");
            using var remove = new SqliteCommand("DELETE FROM vec_embeddings WHERE chunk_id=$id", db, tx);
            var id = remove.Parameters.Add("$id", SqliteType.Text);
            foreach (var chunk in changed)
            {
                id.Value = chunk.Id;
                remove.ExecuteNonQuery();
                await InsertVecEmbeddingAsync(db, tx, chunk);
            }
        }
        EmbeddingCache.Trim(db, tx, model, capacity);
        tx.Commit();
        logger.LogInformation("Embedding reuse: {Hits} cached chunks, {Fresh} new vectors",
            changed.Count - misses.Count, misses.Select(c => c.Content).Distinct(StringComparer.Ordinal).Count());
        logger.LogInformation("Index committed: {Changed} updated, {Removed} removed, {Kept} unchanged",
            changed.Count, stale.Count, chunks.Count - changed.Count);
        return 0;
    }

    private static void ReplaceCallSites(SqliteConnection db, SqliteTransaction tx, List<CodeChunk> chunks)
    {
        // Only replace outgoing edges owned by this scan. Removed IDs are
        // handled by the existing orphan cleanup, including incoming edges.
        using var clear = new SqliteCommand(
            "DELETE FROM CallEdges WHERE SourceChunkId=$source AND CallType IN ('roslyn-call','roslyn-implements')", db, tx);
        using var insert = new SqliteCommand("""
            INSERT INTO CallEdges(SourceChunkId,TargetChunkId,CallType,LineNumber)
            VALUES($source,$target,$kind,$line)
            """, db, tx);
        var owner = clear.Parameters.Add("$source", SqliteType.Text);
        var source = insert.Parameters.Add("$source", SqliteType.Text);
        var target = insert.Parameters.Add("$target", SqliteType.Text);
        var kind = insert.Parameters.Add("$kind", SqliteType.Text);
        var line = insert.Parameters.Add("$line", SqliteType.Integer);
        foreach (var chunk in chunks)
        {
            owner.Value = chunk.Id;
            clear.ExecuteNonQuery();
            source.Value = chunk.Id;
            kind.Value = "roslyn-implements";
            line.Value = DBNull.Value;
            foreach (var contract in chunk.Contracts)
            {
                target.Value = contract;
                insert.ExecuteNonQuery();
            }
            kind.Value = "roslyn-call";
            foreach (var site in chunk.CallSites)
            {
                target.Value = site.Target;
                line.Value = site.Line;
                insert.ExecuteNonQuery();
            }
        }
    }

    internal static int Doctor(string path)
    {
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            var native = LoadVectorModule(db);
            var vectors = HasTable(db, "vec_embeddings");
            if (vectors && !native) throw new InvalidOperationException("Cannot verify vec_embeddings without vec0.");
            using var tx = db.BeginTransaction(deferred: true);
            var ok = (string?)Scalar(db, "PRAGMA integrity_check", tx) == "ok";
            Console.WriteLine($"SQLite integrity: {ok}");
            void Check(string name, string sql)
            {
                var count = (long)Scalar(db, sql, tx)!;
                Console.WriteLine($"{name}: {count}");
                ok &= count == 0;
            }
            if (Scalar(db, "SELECT 1 FROM pragma_table_info('CodeChunks') WHERE name='ParentChunkId'", tx) != null)
                Check("Invalid graph owners", """
                    SELECT count(*) FROM CodeChunks child LEFT JOIN CodeChunks parent ON parent.Id=child.ParentChunkId
                    WHERE child.ParentChunkId IS NOT NULL AND (parent.Id IS NULL OR parent.ParentChunkId IS NOT NULL)
                    """);
            if (Scalar(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='EmbeddingCache'", tx) != null)
            {
                using var inspect = new SqliteCommand("SELECT Dimensions,Embedding FROM EmbeddingCache", db, tx);
                using var entries = inspect.ExecuteReader();
                int count = 0, invalid = 0;
                while (entries.Read())
                {
                    count++;
                    if (entries.GetInt32(0) <= 0 ||
                        !EmbeddingCache.Valid(entries.GetValue(1) as byte[], entries.GetInt32(0))) invalid++;
                }
                Console.WriteLine($"Embedding cache: {count} entries, {invalid} invalid");
                ok &= invalid == 0;
            }
            Check("Orphan keywords", "SELECT count(*) FROM KeywordIndex WHERE ChunkId NOT IN (SELECT Id FROM CodeChunks)");
            Check("Orphan edges", "SELECT count(*) FROM CallEdges WHERE SourceChunkId NOT IN (SELECT Id FROM CodeChunks) OR TargetChunkId NOT IN (SELECT Id FROM CodeChunks)");
            Check("Invalid embeddings", "SELECT count(*) FROM CodeChunks WHERE Embedding IS NULL OR length(Embedding)=0 OR length(Embedding)%4<>0 OR length(Embedding)<>(SELECT max(length(Embedding)) FROM CodeChunks)");
            if (vectors)
            {
                Check("Orphan vectors", "SELECT count(*) FROM vec_embeddings WHERE chunk_id NOT IN (SELECT Id FROM CodeChunks)");
                Check("Missing vectors", "SELECT count(*) FROM CodeChunks WHERE Id NOT IN (SELECT chunk_id FROM vec_embeddings)");
                Check("Duplicate vectors", "SELECT count(*)-count(DISTINCT chunk_id) FROM vec_embeddings");
            }
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
