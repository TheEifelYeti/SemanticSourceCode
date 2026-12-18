using SemanticSourceCode.Services;

namespace SemanticSourceCode.Tests.Services;

public class IndexSnapshotTests
{
    [Theory]
    [InlineData("src/a.cs", true)]
    [InlineData("src/sub/a.cs", true)]
    [InlineData("src2/a.cs", false)]
    [InlineData("src/../other/a.cs", false)]
    public void ScopeUsesDirectoryBoundaries(string file, bool expected) =>
        Assert.Equal(expected, SqliteVssDatabase.InRoot(Path.GetFullPath("src"), file));

    [Fact]
    public void DoctorDoesNotCreateMissingDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        Assert.Equal(1, SqliteVssDatabase.Doctor(path));
        Assert.False(File.Exists(path));
    }
}
