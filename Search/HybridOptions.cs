namespace SemanticSourceCode.Search;

public class HybridOptions
{
    internal SearchTrace? Trace { get; set; }
    private float _agreementFactor = .1f;
    public float AgreementFactor
    {
        get => _agreementFactor;
        set => _agreementFactor = float.IsFinite(value) && value >= 0 && value <= 1
            ? value : throw new ArgumentOutOfRangeException(nameof(AgreementFactor), "Expected a fraction from 0 to 1.");
    }

    public bool UseRrf { get; set; }
    public float SemanticWeight { get; set; } = 0.7f;
    public float KeywordWeight { get; set; } = 0.3f;
}
