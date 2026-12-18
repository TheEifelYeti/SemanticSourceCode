using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

public class RealTreeCallGraphTests
{
    /// <summary>
    /// Regression for the real-tree edge loss found by E2E: calls inside the
    /// repository's own sources must resolve. Without NuGet/MSBuild evaluation
    /// Roslyn reported OverloadResolutionFailure with a single recovered
    /// candidate (Symbol == null) for e.g. Scalar(db, ..., tx) and lost ALL
    /// edges of ReconcileAsync/CheckModelAsync. The fix accepts a candidate
    /// set only when every candidate agrees on one method definition.
    ///
    /// This test intentionally scans the repo's real Services/ tree — the
    /// project's primary index target is its own codebase, and the bug was
    /// invisible to every small synthetic fixture.
    /// </summary>
    [Fact]
    public async Task ReconcileAsyncResolvesItsHelperCallsOnTheRealTree()
    {
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var services = Path.Combine(repo, "Services");
        if (!Directory.Exists(services))
        {
            Assert.Fail("Services-Baum nicht gefunden: " + services);
            return;
        }

        var chunks = await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).AnalyzeDirectoryAsync(services);

        var reconciles = chunks.Where(c => c.MemberName == "ReconcileAsync" && c.MemberType == "Method").ToList();
        Assert.NotEmpty(reconciles);
        var callTargets = reconciles.SelectMany(c => c.CallsTo).ToHashSet();

        // The helpers ReconcileAsync calls are all indexed members of the same
        // tree; pre-fix every one of these edges was missing.
        foreach (var helper in new[] { "Model", "Scalar", "HasTable", "InRoot", "LoadVectorModule",
                     "ReplaceCallSites", "WriteRowsAsync", "InsertVecEmbeddingAsync" })
        {
            var ids = chunks.Where(c => c.MemberName == helper).Select(c => c.Id).ToList();
            Assert.NotEmpty(ids);
            Assert.True(ids.Any(id => callTargets.Contains(id)),
                $"ReconcileAsync muss eine Kante zu {helper} haben. Vorhandene Ziele: {callTargets.Count}");
        }

        // CheckModelAsync lost its single Model(db) edge pre-fix.
        var check = chunks.Single(c => c.MemberName == "CheckModelAsync");
        Assert.Contains(chunks.Single(c => c.MemberName == "Model" && c.FilePath.EndsWith("IndexSnapshot.cs")).Id,
            check.CallsTo);
    }
}
