using SemanticSourceCode.Models;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Search;

/// <summary>
/// Combines semantic (cosine similarity) and keyword search into a unified hybrid score.
/// Applies re-ranking with structural signals.
/// </summary>
public class HybridSearchService : IHybridSearchService
{
    private readonly IVectorDatabase _vectorDatabase;
    private readonly IKeywordIndex _keywordIndex;
    private readonly IResultRanker _ranker;

    public HybridSearchService(
        IVectorDatabase vectorDatabase,
        IKeywordIndex keywordIndex,
        IResultRanker ranker)
    {
        _vectorDatabase = vectorDatabase;
        _keywordIndex = keywordIndex;
        _ranker = ranker;
    }

    public async Task<List<HybridResult>> SearchAsync(
        float[] queryEmbedding,
        string query,
        int topK = 20,
        SearchFilter? filter = null,
        HybridOptions? hybridOptions = null,
        RankerOptions? rankerOptions = null)
    {
        var hybridOpts = hybridOptions ?? new HybridOptions();
        var rankerOpts = rankerOptions ?? new RankerOptions();

        // 1. Get semantic results
        var semanticResults = await _vectorDatabase.SearchSimilarWithScoresAsync(queryEmbedding, topK * 2);

        // 2. Get keyword results
        var keywordResults = await _keywordIndex.SearchKeywordMatchesAsync(query, topK * 2);

        // 3. Combine into hybrid results
        var hybridResults = CombineResults(semanticResults, keywordResults, hybridOpts);

        if (semanticResults.Count > 1 && !string.IsNullOrWhiteSpace(query) &&
            query.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries).Length == 3)
        {
            var leader = hybridResults.First(r => r.Chunk.Id == semanticResults[0].Item1.Id);
            var runnerUp = semanticResults[1].Item2;
            RewardAgreement(leader, runnerUp, hybridOpts);
        }

        if (hybridOpts.Trace is { } trace)
        {
            trace["vector"] = semanticResults.Select(r => new StageHit(r.Item1.Id, r.Item2)).ToArray();
            trace["keyword"] = keywordResults.Select(r => new StageHit(r.Item1.Id, r.Item2)).ToArray();
            // The ranker consumes unsorted candidates. Sort only the diagnostic view.
            var fused = hybridResults.OrderByDescending(r => r.FusionScore ?? r.HybridScore);
            trace.Capture("fusion", fused, r => r.FusionScore ?? r.HybridScore);
        }

        // 4. Apply filters
        if (filter != null && !filter.IsEmpty)
        {
            hybridResults = ApplyFilter(hybridResults, filter);
        }

        // 5. Re-rank
        var rankedResults = _ranker.Rank(hybridResults, query, rankerOpts);

        hybridOpts.Trace?.Capture("reranked", rankedResults, r => r.FinalScore);

        // 6. Return topK
        return rankedResults.Take(topK).ToList();
    }

    internal static void RewardAgreement(HybridResult leader, float runnerUp, HybridOptions options)
    {
        if (options.AgreementFactor == 0 || leader.SemanticScore <= 0 || leader.SemanticScore <= runnerUp || leader.KeywordScore <= 0 ||
            options.SemanticWeight <= 0 || options.KeywordWeight <= 0) return;

        // Preserve the configured score range. RRF remains a separate ranking signal.
        var ceiling = options.SemanticWeight + options.KeywordWeight;
        leader.BaseHybridScore = leader.HybridScore;
        leader.HybridScore += options.AgreementFactor * Math.Max(0f, ceiling - leader.HybridScore);
    }

    internal List<HybridResult> CombineResults(
        List<(CodeChunk Chunk, float Similarity)> semanticResults,
        List<(CodeChunk Chunk, float Score)> keywordResults,
        HybridOptions options)
    {
        var resultMap = new Dictionary<string, HybridResult>();

        // Add semantic results
        foreach (var (chunk, score) in semanticResults)
        {
            resultMap[chunk.Id] = new HybridResult
            {
                Chunk = chunk,
                SemanticScore = score,
                KeywordScore = 0f
            };
        }

        // Add or merge keyword results
        foreach (var (chunk, score) in keywordResults)
        {
            if (resultMap.TryGetValue(chunk.Id, out var existing))
            {
                existing.KeywordScore = score;
            }
            else
            {
                resultMap[chunk.Id] = new HybridResult
                {
                    Chunk = chunk,
                    SemanticScore = 0f,
                    KeywordScore = score
                };
            }
        }

        // Compute hybrid score
        foreach (var result in resultMap.Values)
        {
            result.HybridScore = options.SemanticWeight * result.SemanticScore
                               + options.KeywordWeight * result.KeywordScore;
        }

        // Preserve the magnitude-based HybridScore used by adaptive thresholds.
        if (options.UseRrf)
        {
            AddRanks(semanticResults, options.SemanticWeight);
            AddRanks(keywordResults, options.KeywordWeight);
        }

        return resultMap.Values.ToList();

        void AddRanks(List<(CodeChunk Chunk, float Score)> hits, float weight)
        {
            const float k = 60f;
            int rank = 0;
            foreach (var hit in hits.OrderByDescending(h => h.Score)
                         .ThenBy(h => h.Chunk.Id, StringComparer.Ordinal)
                         .DistinctBy(h => h.Chunk.Id))
            {
                var result = resultMap[hit.Chunk.Id];
                rank++;
                result.FusionScore = (result.FusionScore ?? 0f) + weight * (k + 1f) / (k + rank);
            }
        }
    }

    internal List<HybridResult> ApplyFilter(List<HybridResult> results, SearchFilter filter)
    {
        var filtered = results.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(filter.Namespace))
        {
            filtered = filtered.Where(r => r.Chunk.NamespaceName.Contains(filter.Namespace, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.ClassName))
        {
            filtered = filtered.Where(r => r.Chunk.ClassName.Contains(filter.ClassName, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.HttpMethod))
        {
            filtered = filtered.Where(r =>
                r.Chunk.HttpMethods != null &&
                r.Chunk.HttpMethods.Contains(filter.HttpMethod, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.FilePathPattern))
        {
            var pattern = filter.FilePathPattern.Replace("*", "").Replace("?", "");
            filtered = filtered.Where(r => r.Chunk.FilePath.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.ChunkType))
        {
            filtered = filtered.Where(r =>
                r.Chunk.MemberType.Equals(filter.ChunkType, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.IsController.HasValue)
        {
            filtered = filtered.Where(r => r.Chunk.IsController == filter.IsController.Value);
        }

        if (filter.IsService.HasValue)
        {
            filtered = filtered.Where(r => r.Chunk.IsService == filter.IsService.Value);
        }

        if (filter.IsMiddleware.HasValue)
        {
            filtered = filtered.Where(r => r.Chunk.IsMiddleware == filter.IsMiddleware.Value);
        }

        return filtered.ToList();
    }
}
