using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SemanticSourceCode.Models;
using SemanticSourceCode.Search;
using SemanticSourceCode.Services;

namespace SemanticSourceCode.Cli;

public static class IndexCommand
{
    // Scope reuse to one provider call. Never mix embeddings across model changes.
    internal static async Task<float[][]> EmbedDistinctAsync(
        IEmbeddingService provider, IReadOnlyList<string> contents)
    {
        var unique = contents.Distinct(StringComparer.Ordinal).ToList();
        var vectors = await provider.GenerateEmbeddingsAsync(unique);
        if (vectors.Length != unique.Count)
            throw new InvalidDataException(
                $"Expected {unique.Count} embeddings, received {vectors.Length}.");

        if (unique.Count == contents.Count)
            return vectors;

        var byText = unique.Zip(vectors).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);
        return contents.Select(text => byText[text]).ToArray();
    }

    /// <summary>
    /// Entry point for `--mode index --path X`.
    /// Runs a full directory index with cleanup of deleted files.
    /// </summary>
    public static async Task<int> RunAsync(IServiceProvider services, string path, ILogger logger)
    {
        var analyzer = services.GetRequiredService<ICodeAnalyzer>();
        var database = services.GetRequiredService<IVectorDatabase>();
        var keywordIndex = services.GetRequiredService<IKeywordIndex>();
        var embeddingService = services.GetRequiredService<IEmbeddingService>();

        await database.InitializeAsync();

        if (!Directory.Exists(path))
        {
            logger.LogError("Directory not found: {Path}", path);
            return 1;
        }

        if (database is SqliteVssDatabase sqlite && keywordIndex is KeywordIndexService terms)
        {
            try
            {
                int capacity = services.GetService<IConfiguration>()?.GetValue<int?>("Embedding:CacheMaxEntries")
                    ?? EmbeddingCache.DefaultCapacity;
                if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
                bool references = services.GetService<IConfiguration>()?.GetValue<bool?>("Index:References") ?? true;
                return await sqlite.ReconcileAsync(Path.GetFullPath(path), analyzer, embeddingService, terms, logger, capacity, references);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Index update aborted. Previous snapshot retained.");
                return 1;
            }
        }

        // Step 1: Remove chunks for deleted/renamed files
        logger.LogInformation("Cleaning up chunks for missing files...");
        var removedFiles = await database.DeleteChunksForNonExistentFilesAsync();
        if (removedFiles > 0)
        {
            logger.LogInformation("Removed chunks for {Count} missing files", removedFiles);
        }

        // Step 2: Load existing content hashes for change detection
        logger.LogInformation("Loading existing index state...");
        var existingHashes = await database.GetAllContentHashesAsync();

        logger.LogInformation("Analyzing C# files...");
        var chunks = await analyzer.AnalyzeDirectoryAsync(path);
        logger.LogInformation("Found {Count} code chunks", chunks.Count);

        if (chunks.Count == 0)
        {
            logger.LogWarning("No C# files found to index.");
            return 2;
        }

        // Step 3 + 4: Identify and process changed chunks (delegated to shared logic)
        return await ProcessChunksAsync(chunks, existingHashes, embeddingService, database, keywordIndex, logger);
    }

    /// <summary>
    /// Shared embedding + DB insert loop used by both `IndexCommand` and `WatchCommand`.
    /// Filters out chunks whose ContentHash matches the existing hash and only
    /// embeds + persists the changed ones.
    /// </summary>
    /// <returns>0 on success, non-zero on error.</returns>
    public static async Task<int> ProcessChunksAsync(
        List<CodeChunk> chunks,
        Dictionary<string, string> existingHashes,
        IEmbeddingService embeddingService,
        IVectorDatabase database,
        IKeywordIndex keywordIndex,
        ILogger logger)
    {
        // Identify chunks that need re-indexing (new or changed content)
        var changedChunks = chunks.Where(c =>
            !existingHashes.TryGetValue(c.Id, out var existingHash) || existingHash != c.ContentHash
        ).ToList();

        var skippedCount = chunks.Count - changedChunks.Count;
        logger.LogInformation("{Skipped} chunks unchanged, {Changed} chunks need re-indexing",
            skippedCount, changedChunks.Count);

        if (changedChunks.Count == 0)
        {
            logger.LogInformation("No changes detected. Index is up to date.");
            return 0;
        }

        // Generate embeddings in a single batch call to leverage the
        // /api/embed endpoint (10-30x faster than per-chunk requests).
        logger.LogInformation("Generating embeddings for {Count} changed chunks...", changedChunks.Count);

        var contents = changedChunks.Select(c => c.Content).ToList();
        float[][] embeddings;
        try
        {
            embeddings = await EmbedDistinctAsync(embeddingService, contents);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Batch embedding generation failed");
            return 1;
        }

        // Attach embeddings + persist chunks in bulk.
        // Issue #21: use the single-transaction bulk APIs to avoid N
        // connections / implicit transactions with their own fsync per chunk.
        // Collect chunks with non-empty embeddings first; empty ones get skipped
        // (and logged) without polluting the batch.
        var chunksToPersist = new List<CodeChunk>(changedChunks.Count);
        for (int i = 0; i < changedChunks.Count; i++)
        {
            var chunk = changedChunks[i];
            var embedding = embeddings[i];

            if (embedding == null || embedding.Length == 0)
            {
                logger.LogWarning("Empty embedding for {FilePath} - {MemberName}. Skipping.",
                    chunk.FilePath, chunk.MemberName);
                continue;
            }

            chunk.Embedding = ConvertFloatArrayToByteArray(embedding);
            chunksToPersist.Add(chunk);
        }

        var processed = 0;
        var success = true;
        try
        {
            await database.InsertChunksAsync(chunksToPersist).ConfigureAwait(false);
            await keywordIndex.IndexChunksAsync(chunksToPersist).ConfigureAwait(false);
            processed = chunksToPersist.Count;
            logger.LogInformation("Processed {Processed}/{Total} chunks (single transaction)...",
                processed, changedChunks.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during bulk insert of {Count} chunks",
                chunksToPersist.Count);
            success = false;
        }

        logger.LogInformation("Successfully indexed {Processed} code chunks ({Skipped} unchanged).",
            processed, skippedCount);
        return success ? 0 : 1;
    }

    private static byte[] ConvertFloatArrayToByteArray(float[] floats)
    {
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
