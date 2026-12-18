using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace SemanticSourceCode.Cli;

/// <summary>Coalesce bursts into serialized scans so a rename commits as one snapshot.</summary>
public static class WatchCommand
{
    // Default directories that should never be watched (build output, VCS, etc.)
    private static readonly HashSet<string> _excludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", "node_modules", ".next", "dist", "build"
    };

    private const int DebounceMilliseconds = 500;

    /// <summary>
    /// Entry point for `--mode watch --path X`.
    /// </summary>
    public static async Task<int> RunAsync(IServiceProvider services, string path, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
        {
            logger.LogError("Directory not found: {Path}", path);
            return 1;
        }

        var signals = Channel.CreateBounded<bool>(1);
        using var watcher = new FileSystemWatcher(path, "*.cs")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024
        };
        void Queue(string file)
        {
            if (IsInExcludedDirectory(file, path)) return;
            signals.Writer.TryWrite(true);
        }
        watcher.Created += (_, e) => Queue(e.FullPath);
        watcher.Changed += (_, e) => Queue(e.FullPath);
        watcher.Deleted += (_, e) => Queue(e.FullPath);
        watcher.Renamed += (_, e) => { Queue(e.OldFullPath); Queue(e.FullPath); };
        watcher.Error += (_, e) =>
        {
            logger.LogWarning(e.GetException(), "Watcher overflow. Scheduling full scan.");
            signals.Writer.TryWrite(true);
        };
        watcher.EnableRaisingEvents = true;
        if (await IndexCommand.RunAsync(services, path, logger) == 1) return 1;
        logger.LogInformation("Watching {Path} for C# changes", path);
        try
        {
            while (await signals.Reader.WaitToReadAsync(cancellationToken))
            {
                signals.Reader.TryRead(out _);
                do { await Task.Delay(DebounceMilliseconds, cancellationToken); }
                while (signals.Reader.TryRead(out _));
                try
                {
                    await IndexCommand.RunAsync(services, path, logger);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Watch update failed. Waiting for next change.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        return 0;
    }

    private static bool IsInExcludedDirectory(string fullPath, string rootPath)
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(rootPath))
        {
            return false;
        }

        var relative = Path.GetRelativePath(rootPath, fullPath);
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return false; // outside the watched root
        }

        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(segment => _excludedDirectories.Contains(segment));
    }
}
