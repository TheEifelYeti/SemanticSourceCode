namespace SemanticSourceCode.Search;

public class HybridOptions
{
    internal SearchTrace? Trace { get; set; }
    public bool UseRrf { get; set; }
    public float SemanticWeight { get; set; } = 0.7f;
    public float KeywordWeight { get; set; } = 0.3f;
}
