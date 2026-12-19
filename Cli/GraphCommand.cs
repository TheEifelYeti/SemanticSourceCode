using SemanticSourceCode.Services;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace SemanticSourceCode.Cli;

internal static class GraphCommand
{
    private sealed record Site(string Id, string File, string ClassName, string Signature, int CallLine);

    internal static int Impact(string database, string[] args)
    {
        try
        {
            int Number(string flag, int fallback)
            {
                if (!CliArguments.HasFlag(args, flag)) return fallback;
                if (int.TryParse(CliArguments.GetValue(args, flag), out int value)) return value;
                throw new ArgumentException($"Expected an integer after {flag}.");
            }

            var report = CallGraphQuery.Run(database, "analyze_impact",
                CliArguments.GetValue(args, "--id") ?? throw new ArgumentException("Supply --id."),
                Number("--limit", CallGraphQuery.DefaultLimit), Number("--depth", CallGraphQuery.DefaultDepth));
            Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or SqliteException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static int Run(string path, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            Console.Error.WriteLine("Supply --id with a chunk ID from search.");
            return 1;
        }
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
            db.Open();
            using var tx = db.BeginTransaction(deferred: true);
            id = GraphOwner.Resolve(db, tx, id);
            using var exists = new SqliteCommand("SELECT 1 FROM CodeChunks WHERE Id=$id", db, tx);
            exists.Parameters.AddWithValue("$id", id);
            if (exists.ExecuteScalar() == null)
            {
                Console.Error.WriteLine("Unknown chunk ID.");
                return 1;
            }

            List<Site> Read(bool incoming)
            {
                var member = incoming ? "SourceChunkId" : "TargetChunkId";
                var filter = incoming ? "TargetChunkId" : "SourceChunkId";
                using var query = new SqliteCommand($"""
                    SELECT c.Id,c.FilePath,c.ClassName,c.Signature,e.LineNumber
                    FROM CallEdges e JOIN CodeChunks c ON c.Id=e.{member}
                    WHERE e.{filter}=$id AND e.CallType='roslyn-call'
                    ORDER BY c.FilePath,e.LineNumber,c.Id
                    """, db, tx);
                query.Parameters.AddWithValue("$id", id);
                using var rows = query.ExecuteReader();
                var sites = new List<Site>();
                while (rows.Read())
                    sites.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                        rows.GetString(3), rows.GetInt32(4)));
                return sites;
            }

            Console.WriteLine(JsonSerializer.Serialize(new { id, callers = Read(true), callees = Read(false) },
                JsonSerializerOptions.Web));
            return 0;
        }
        catch (SqliteException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
