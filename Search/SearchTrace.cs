namespace SemanticSourceCode.Search;

// Created only for one diagnostic MCP request. Never retain code or embeddings.
internal sealed record StageHit(string Id, float Score);

internal sealed class SearchTrace : Dictionary<string, StageHit[]>
{
    internal void Capture(string stage, IEnumerable<HybridResult> results, Func<HybridResult, float> score)
        => this[stage] = results.Select(r => new StageHit(r.Chunk.Id, score(r))).ToArray();
}
