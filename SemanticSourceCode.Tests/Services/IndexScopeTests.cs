using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class IndexScopeTests
{
    [Fact]
    public void NormalisesAbsoluteRootsAndRejectsRelativeOnes()
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        Assert.Equal(root, IndexScope.Normalize(root));
        Assert.Equal(root, IndexScope.Normalize(root + Path.DirectorySeparatorChar));
        Assert.Null(IndexScope.Normalize(null));
        Assert.Null(IndexScope.Normalize("   "));
        var relative = Assert.Throws<ArgumentException>(() => IndexScope.Normalize("src"));
        Assert.Contains("absolute", relative.Message, StringComparison.OrdinalIgnoreCase);
    }
}
