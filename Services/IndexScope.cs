namespace SemanticSourceCode.Services;

/// <summary>
/// Normalises the index root a caller passes as <c>scope</c>. Every graph tool stores roots
/// as absolute paths without a trailing separator, so anything else is rejected instead of
/// being resolved against the process working directory.
/// </summary>
internal static class IndexScope
{
    internal static string? Normalize(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return null;
        if (!Path.IsPathFullyQualified(scope) || scope.Contains('\0'))
            throw new ArgumentException("Use an absolute scope.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
    }
}
