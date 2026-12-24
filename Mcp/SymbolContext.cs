using System.Text.Json;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Mcp;

internal static class SymbolContext
{
    internal const int MinBytes = 1024, DefaultBytes = 16384, MaxBytes = 65536;
    private sealed record Neighbor(CallGraphQuery.Member Symbol, int? CallLine);

    internal static string Build(string database, string id, int limit, int maxBytes)
    {
        if (maxBytes is < MinBytes or > MaxBytes)
            throw new ArgumentException($"maxBytes must be {MinBytes}..{MaxBytes}.");
        var (up, down) = CallGraphQuery.Context(database, id, limit);
        List<Neighbor> callers = [], callees = [];
        var options = JsonSerializerOptions.Web;
        object Payload(bool callersTruncated, bool calleesTruncated) =>
            new { root = up.Root, callers, callees, callersTruncated, calleesTruncated };

        // Reserve both longer boolean literals. Measure escaped UTF-8, including array commas.
        int remaining = maxBytes - JsonSerializer.SerializeToUtf8Bytes(Payload(false, false), options).Length;
        if (remaining < 0)
            throw new ArgumentException("Declaration exceeds maxBytes. Increase maxBytes or use get_chunk_by_id.");

        void Append(CallGraphQuery.Report report, List<Neighbor> list, int index)
        {
            // Keep a deterministic prefix in each direction, even if an entry cannot fit.
            if (index != list.Count || index >= report.Results.Count) return;
            var hit = report.Results[index];
            var item = new Neighbor(hit.Symbol, hit.CallLine);
            int bytes = JsonSerializer.SerializeToUtf8Bytes(item, options).Length + (index == 0 ? 0 : 1);
            if (bytes > remaining) return;
            remaining -= bytes;
            list.Add(item);
        }

        for (int i = 0; i < Math.Max(up.Results.Count, down.Results.Count); i++)
        {
            Append(up, callers, i);
            Append(down, callees, i);
        }
        return JsonSerializer.Serialize(Payload(up.Truncated || callers.Count < up.Results.Count,
            down.Truncated || callees.Count < down.Results.Count), options);
    }
}
