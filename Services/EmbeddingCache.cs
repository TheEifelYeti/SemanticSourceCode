using Microsoft.Data.Sqlite;
using SemanticSourceCode.Models;
using System.Runtime.InteropServices;

namespace SemanticSourceCode.Services;

/// <summary>Reuse active vectors first. Only displaced vectors occupy history slots.</summary>
internal static class EmbeddingCache
{
    internal const int DefaultCapacity = 10000;

    internal static bool Valid(byte[]? blob, int dimension)
    {
        if (blob == null || blob.Length == 0 || blob.Length % sizeof(float) != 0 ||
            (dimension != 0 && blob.Length / sizeof(float) != dimension)) return false;
        foreach (var value in MemoryMarshal.Cast<byte, float>(blob))
            if (!float.IsFinite(value)) return false;
        return true;
    }

    internal static List<CodeChunk> Restore(SqliteConnection db, List<CodeChunk> changed,
        string model, bool sameModel, ref int dimension)
    {
        using var active = new SqliteCommand("""
            SELECT Embedding FROM CodeChunks WHERE ContentHash=$hash AND Content=$text LIMIT 1
            """, db);
        var hash = active.Parameters.Add("$hash", SqliteType.Text);
        var text = active.Parameters.Add("$text", SqliteType.Text);
        using var history = new SqliteCommand("""
            SELECT Embedding FROM EmbeddingCache WHERE Model=$model AND ContentHash=$hash
                AND length(Embedding)=Dimensions*4
            """, db);
        history.Parameters.AddWithValue("$model", model);
        var past = history.Parameters.Add("$hash", SqliteType.Text);
        var misses = new List<CodeChunk>();
        foreach (var group in changed.GroupBy(c => c.Content, StringComparer.Ordinal))
        {
            var first = group.First();
            hash.Value = past.Value = first.ContentHash;
            text.Value = first.Content;
            var blob = sameModel ? active.ExecuteScalar() as byte[] : null;
            if (!Valid(blob, dimension)) blob = history.ExecuteScalar() as byte[];
            if (!Valid(blob, dimension))
            {
                misses.AddRange(group);
                continue;
            }
            dimension = blob!.Length / sizeof(float);
            foreach (var chunk in group) chunk.Embedding = blob;
        }
        return misses;
    }

    internal static void Archive(SqliteConnection db, SqliteTransaction tx, string? previous,
        IEnumerable<string> displaced)
    {
        if (previous == null) return;
        using var save = new SqliteCommand("""
            INSERT OR REPLACE INTO EmbeddingCache(Model,ContentHash,Embedding,Dimensions)
            SELECT $model,ContentHash,Embedding,length(Embedding)/4 FROM CodeChunks
            WHERE Id=$id AND length(ContentHash)=64 AND length(Embedding)>0 AND length(Embedding)%4=0
            """, db, tx);
        save.Parameters.AddWithValue("$model", previous);
        var id = save.Parameters.Add("$id", SqliteType.Text);
        foreach (var key in displaced)
        {
            id.Value = key;
            save.ExecuteNonQuery();
        }
    }

    internal static void Trim(SqliteConnection db, SqliteTransaction tx, string model, int capacity)
    {
        using var prune = new SqliteCommand("""
            DELETE FROM EmbeddingCache WHERE Model=$model AND EXISTS
                (SELECT 1 FROM CodeChunks WHERE ContentHash=EmbeddingCache.ContentHash);
            DELETE FROM EmbeddingCache WHERE rowid IN
                (SELECT rowid FROM EmbeddingCache ORDER BY rowid DESC LIMIT -1 OFFSET $capacity);
            """, db, tx);
        prune.Parameters.AddWithValue("$model", model);
        prune.Parameters.AddWithValue("$capacity", capacity);
        prune.ExecuteNonQuery();
    }
}
