namespace SemanticSourceCode.Models;

public class CodeChunk
{
    /// <summary>
    /// Semantic ID for the chunk. Should be set by CodeAnalyzer.ComputeSemanticId
    /// based on file path, namespace, class, member, type and chunk index.
    /// Stable across re-indexing runs.
    /// </summary>
    public string Id { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string NamespaceName { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public string MemberName { get; set; } = string.Empty;
    public string MemberType { get; set; } = string.Empty; // Method, Property, Constructor, etc.
    public string Content { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string Documentation { get; set; } = string.Empty;
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public byte[]? Embedding { get; set; }
    /// <summary>
    /// ASP.NET route information (if applicable).
    /// </summary>
    public string? RouteTemplate { get; set; }

    /// <summary>
    /// HTTP methods (GET, POST, etc.) for controller actions.
    /// </summary>
    public string? HttpMethods { get; set; }

    /// <summary>
    /// Whether this is an ASP.NET controller.
    /// </summary>
    public bool IsController { get; set; }

    /// <summary>
    /// Whether this is a DI service.
    /// </summary>
    public bool IsService { get; set; }

    /// <summary>
    /// Whether this is middleware.
    /// </summary>
    public bool IsMiddleware { get; set; }

    /// <summary>
    /// IDs of chunks that this chunk calls (call graph).
    /// </summary>
    public List<string> CallsTo { get; set; } = new();
    internal HashSet<string> Contracts { get; } = new();
    internal HashSet<(string Target, int Line)> CallSites { get; } = new();

    /// <summary>
    /// Index of this chunk within a method (0 for first chunk, 1 for second, etc.).
    /// Used when a long method is split into multiple chunks.
    /// </summary>
    public int ChunkIndex { get; set; } = 0;

    /// <summary>
    /// Total number of chunks for the parent method. 1 if not split.
    /// </summary>
    public int TotalChunks { get; set; } = 1;

    /// <summary>
    /// Stable ID of the first chunk for continuation chunks.
    /// Empty for primary chunks and unsplit members.
    /// </summary>
    public string ParentChunkId { get; set; } = string.Empty;

    public DateTime IndexedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// SHA256 hash of the Content field. Used to detect changes without re-embedding.
    /// </summary>
    public string ContentHash { get; set; } = string.Empty;
}
