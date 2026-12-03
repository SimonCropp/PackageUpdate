static class ForkDetector
{
    static ConcurrentDictionary<string, bool> cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool ShouldSkip(string targetDirectory, string solutionPath) =>
        ShouldSkip(targetDirectory, solutionPath, false);

    // With alwaysSkip, a fork is skipped even when explicitly targeted, as for one of several
    // directories updated together, where none of them is targeted on its own
    public static bool ShouldSkip(string targetDirectory, string solutionPath, bool alwaysSkip)
    {
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        var gitRoot = FileSystem.FindGitRoot(solutionDir);
        if (gitRoot == null)
        {
            return false;
        }

        if (!cache.GetOrAdd(gitRoot, HasUpstreamRemote))
        {
            return false;
        }

        if (alwaysSkip)
        {
            return true;
        }

        // Skip if target is above the git root (fork was discovered via scanning)
        // Don't skip if target is at or below the git root (fork was explicitly targeted)
        return !FileSystem.IsTargeted(targetDirectory, gitRoot);
    }

    static bool HasUpstreamRemote(string gitRoot)
    {
        var configPath = Path.Combine(gitRoot, ".git", "config");
        if (!File.Exists(configPath))
        {
            return false;
        }

        var content = File.ReadAllText(configPath);
        return content.Contains("[remote \"upstream\"]", StringComparison.OrdinalIgnoreCase);
    }
}
