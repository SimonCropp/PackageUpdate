static class ForkDetector
{
    static ConcurrentDictionary<string, bool> cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool ShouldSkip(string targetDirectory, string solutionPath) =>
        ShouldSkip(targetDirectory, solutionPath, false);

    // With alwaysSkip, a fork is skipped even when explicitly targeted, as for one of several
    // directories updated together, where none of them is targeted on its own. A submodule is
    // part of the repository it is checked out in, so one in a fork is skipped as the fork is,
    // though its own remotes, the project it was taken from, include no upstream
    public static bool ShouldSkip(string targetDirectory, string solutionPath, bool alwaysSkip)
    {
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        for (var gitRoot = FileSystem.FindGitRoot(solutionDir); gitRoot != null; gitRoot = Superproject(gitRoot))
        {
            if (!cache.GetOrAdd(gitRoot, HasUpstreamRemote))
            {
                continue;
            }

            if (alwaysSkip)
            {
                return true;
            }

            // Skip if target is above the git root (fork was discovered via scanning)
            // Don't skip if target is at or below the git root (fork was explicitly targeted)
            if (!FileSystem.IsTargeted(targetDirectory, gitRoot))
            {
                return true;
            }
        }

        return false;
    }

    // The repository a submodule is checked out in. Null for a checkout that is not a submodule:
    // one whose .git is a directory, or a linked worktree, which can be anywhere
    static string? Superproject(string gitRoot)
    {
        var gitDir = FileSystem.LinkedGitDirectory(gitRoot);
        if (gitDir == null ||
            FileSystem.IsWorktreeGitDirectory(gitDir))
        {
            return null;
        }

        var parent = Path.GetDirectoryName(gitRoot);
        if (parent == null)
        {
            return null;
        }

        return FileSystem.FindGitRoot(parent);
    }

    // A submodule's config is in its git directory, under the .git/modules of the repository
    // holding it, not in a .git directory of its own
    static bool HasUpstreamRemote(string gitRoot)
    {
        var gitDir = FileSystem.LinkedGitDirectory(gitRoot) ?? Path.Combine(gitRoot, ".git");
        var configPath = Path.Combine(gitDir, "config");
        if (!File.Exists(configPath))
        {
            return false;
        }

        var content = File.ReadAllText(configPath);
        return content.Contains("[remote \"upstream\"]", StringComparison.OrdinalIgnoreCase);
    }
}
