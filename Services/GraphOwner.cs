using Microsoft.Data.Sqlite;

namespace SemanticSourceCode.Services;

/// <summary>Map only graph requests to the declaration. Source retrieval keeps the selected chunk.</summary>
internal static class GraphOwner
{
    internal static string PrimaryId(SqliteDataReader row) =>
        CodeAnalyzer.ComputeSemanticId(row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetString(5), 0, row.GetString(6));

    internal static string Resolve(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        // Graph-only clients open the DB read-only and cannot run schema migrations.
        using var schema = new SqliteCommand(
            "SELECT 1 FROM pragma_table_info('CodeChunks') WHERE name='ParentChunkId'", db, tx);
        if (schema.ExecuteScalar() != null)
        {
            using var owner = new SqliteCommand("SELECT ParentChunkId FROM CodeChunks WHERE Id=$id", db, tx);
            owner.Parameters.AddWithValue("$id", id);
            return owner.ExecuteScalar() as string ?? id;
        }

        using var lookup = new SqliteCommand("""
            SELECT Id,FilePath,NamespaceName,ClassName,MemberName,MemberType,Signature
            FROM CodeChunks WHERE Id=$id AND MemberType='Method'
            """, db, tx);
        lookup.Parameters.AddWithValue("$id", id);
        string parent;
        using (var row = lookup.ExecuteReader())
        {
            if (!row.Read()) return id;
            parent = PrimaryId(row);
        }
        if (parent == id) return id;
        using var exists = new SqliteCommand("SELECT 1 FROM CodeChunks WHERE Id=$parent", db, tx);
        exists.Parameters.AddWithValue("$parent", parent);
        return exists.ExecuteScalar() == null ? id : parent;
    }
}
