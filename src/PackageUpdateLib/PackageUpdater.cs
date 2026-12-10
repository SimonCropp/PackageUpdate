public static class PackageUpdater
{
    public static Task<UpdateResult> Run(string directory, string? package, bool build) =>
        Run(directory, package, build, null, null);

    public static Task<UpdateResult> Run(string directory, string? package, bool build, IProgress<UpdateProgress>? progress) =>
        Run(directory, package, build, progress, null);

    /// <summary>
    /// Updates the packages of every solution under the directory, then the tools of every
    /// dotnet-tools.json under it, reporting each file and each package as it starts on it.
    /// </summary>
    /// <param name="directory">Searched recursively for solutions and dotnet-tools.json files.</param>
    /// <param name="package">Only this package or tool is updated, matched case-insensitively. Every one when null.</param>
    /// <param name="build">Builds each solution after its packages are updated, when any of them changed.</param>
    /// <param name="progress">Told each file, and each package or tool in it, as work on it starts. Nothing is reported when null.</param>
    /// <param name="logger">Told what is updated, skipped, or fails. Nothing is logged when null.</param>
    /// <returns>
    /// What was changed, and what was skipped or failed. A solution or tool manifest that throws is
    /// in <see cref="UpdateResult.Problems"/> rather than thrown, and the rest are still worked on.
    /// </returns>
    public static Task<UpdateResult> Run(string directory, string? package, bool build, IProgress<UpdateProgress>? progress, ILogger? logger) =>
        Run(directory, package, build, progress, logger, false);

    /// <summary>
    /// Updates the packages of every solution under the directory, then the tools of every
    /// dotnet-tools.json under it, reporting each file and each package as it starts on it.
    /// </summary>
    /// <param name="directory">Searched recursively for solutions and dotnet-tools.json files.</param>
    /// <param name="package">Only this package or tool is updated, matched case-insensitively. Every one when null.</param>
    /// <param name="build">Builds each solution after its packages are updated, when any of them changed.</param>
    /// <param name="progress">Told each file, and each package or tool in it, as work on it starts. Nothing is reported when null.</param>
    /// <param name="logger">Told what is updated, skipped, or fails. Nothing is logged when null.</param>
    /// <param name="alwaysSkipForksAndWorktrees">
    /// When true, a fork or a linked git worktree is skipped even when the directory is in it. Pass it
    /// when updating several directories together, so a fork or worktree among them is not updated as
    /// though it was targeted on its own. When false, one is skipped only when found by scanning a
    /// directory above it.
    /// </param>
    /// <returns>
    /// What was changed, and what was skipped or failed. A solution or tool manifest that throws is
    /// in <see cref="UpdateResult.Problems"/> rather than thrown, and the rest are still worked on.
    /// </returns>
    public static Task<UpdateResult> Run(string directory, string? package, bool build, IProgress<UpdateProgress>? progress, ILogger? logger, bool alwaysSkipForksAndWorktrees) =>
        Run(directory, package, build, progress, logger, alwaysSkipForksAndWorktrees, UpdatePlan.Latest);

    /// <summary>
    /// Finds what <see cref="Run(string, string?, bool, IProgress{UpdateProgress}?, ILogger?, bool)"/>
    /// would change, writing nothing, for a person to pick from before <see cref="Apply"/> makes the
    /// changes picked. Each change says when the version it moves to was published. Where a source's
    /// minimum publish age holds back a version newer than Run would move to, from every source that
    /// has it, that version is offered instead, its <see cref="PackageChange.MinPublishAge"/> the age
    /// it hasn't reached, so a person can pick it knowingly, or leave it.
    /// </summary>
    /// <param name="directory">Searched recursively for solutions and dotnet-tools.json files.</param>
    /// <param name="package">Only this package or tool is looked at, matched case-insensitively. Every one when null.</param>
    /// <param name="progress">Told each file, and each package or tool in it, as work on it starts. Nothing is reported when null.</param>
    /// <param name="logger">Told what would be updated, what is skipped, and what fails. Nothing is logged when null.</param>
    /// <param name="alwaysSkipForksAndWorktrees">As for <see cref="Run(string, string?, bool, IProgress{UpdateProgress}?, ILogger?, bool)"/>.</param>
    /// <returns>
    /// What would be changed, though none of it is written, and what would be skipped or fail. A
    /// vulnerability is of the version a package would be left at, with every change made.
    /// </returns>
    public static Task<UpdateResult> Preview(string directory, string? package = null, IProgress<UpdateProgress>? progress = null, ILogger? logger = null, bool alwaysSkipForksAndWorktrees = false) =>
        Run(directory, package, false, progress, logger, alwaysSkipForksAndWorktrees, UpdatePlan.Preview);

    /// <summary>
    /// Makes the changes picked from what <see cref="Preview"/> found, each to the version it found,
    /// even where a newer one has been published since, and even where a source's minimum publish age
    /// holds it back, as it was picked. A package or tool is changed only where one of
    /// <paramref name="changes"/> is of the same kind, in the same file, from the version it is at
    /// now; the rest are left as they are, though still checked for vulnerabilities.
    /// </summary>
    /// <param name="directory">The directory given to <see cref="Preview"/>.</param>
    /// <param name="changes">The changes to make, as <see cref="Preview"/> returned them.</param>
    /// <param name="build">Builds each solution after its packages are updated, when any of them changed.</param>
    /// <param name="progress">Told each file, and each package or tool in it, as work on it starts. Nothing is reported when null.</param>
    /// <param name="logger">Told what is updated, skipped, or fails. Nothing is logged when null.</param>
    /// <param name="alwaysSkipForksAndWorktrees">As given to <see cref="Preview"/>.</param>
    /// <returns>What was changed, and what was skipped or failed.</returns>
    public static Task<UpdateResult> Apply(string directory, IReadOnlyCollection<PackageChange> changes, bool build = false, IProgress<UpdateProgress>? progress = null, ILogger? logger = null, bool alwaysSkipForksAndWorktrees = false) =>
        Run(directory, null, build, progress, logger, alwaysSkipForksAndWorktrees, UpdatePlan.Picked(changes));

    static async Task<UpdateResult> Run(string directory, string? package, bool build, IProgress<UpdateProgress>? progress, ILogger? logger, bool alwaysSkipForksAndWorktrees, UpdatePlan plan)
    {
        logger ??= NullLogger.Instance;
        if (!plan.Writes)
        {
            logger.LogInformation("Preview: nothing is written");
        }

        logger.LogInformation("TargetDirectory: {TargetDirectory}", directory);
        if (package != null)
        {
            logger.LogInformation("Package: {Package}", package);
        }

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Target directory does not exist: {directory}");
        }

        var totalStopwatch = Stopwatch.StartNew();
        using var cache = new SourceCacheContext
        {
            RefreshMemoryCache = true
        };
        // Multiple solutions can resolve to the same props file, so only update it once.
        // Each props file maps to whether its update changed anything, so every solution
        // sharing it knows whether it needs a build
        var updatedProps = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var result = new UpdateResult();

        // Found up front, so progress can say how many there are.
        var solutions = WithoutForksOrWorktrees(directory, FileSystem.FindSolutions(directory), alwaysSkipForksAndWorktrees, logger);

        // Tool manifests are scanned independently of solutions, since `.config/dotnet-tools.json`
        // usually sits at the repository root while the solution sits in a sub directory
        var manifests = WithoutForksOrWorktrees(directory, FileSystem.FindToolManifests(directory), alwaysSkipForksAndWorktrees, logger);

        var fileCount = solutions.Count + manifests.Count;
        var fileNumber = 0;
        foreach (var solution in solutions)
        {
            fileNumber++;
            var packageStarted = ReportStart(progress, solution, fileNumber, fileCount);
            await TryProcessSolution(cache, solution, package, build, directory, updatedProps, packageStarted, logger, plan, result);
        }

        foreach (var manifest in manifests)
        {
            fileNumber++;
            var packageStarted = ReportStart(progress, manifest, fileNumber, fileCount);
            await TryProcessToolManifest(cache, manifest, package, packageStarted, logger, plan, result);
        }

        // Only solutions whose props file changed were built, so otherwise no build server was started
        if (build && updatedProps.ContainsValue(true))
        {
            await DotnetStarter.Shutdown(logger);
        }

        logger.LogInformation("Completed in {Elapsed}", Formatter.FormatElapsed(totalStopwatch.Elapsed));
        return result;
    }

    static List<string> WithoutForksOrWorktrees(string directory, IEnumerable<string> files, bool alwaysSkipForksAndWorktrees, ILogger logger)
    {
        var kept = new List<string>();
        foreach (var file in files)
        {
            if (ForkDetector.ShouldSkip(directory, file, alwaysSkipForksAndWorktrees))
            {
                logger.LogInformation("  Skipping fork: {File}", file);
                continue;
            }

            if (WorktreeDetector.ShouldSkip(directory, file, alwaysSkipForksAndWorktrees))
            {
                logger.LogInformation("  Skipping worktree: {File}", file);
                continue;
            }

            kept.Add(file);
        }

        return kept;
    }

    // Reports the start of a file, and returns what reports each package in it.
    static Action<string, int, int>? ReportStart(IProgress<UpdateProgress>? progress, string file, int fileNumber, int fileCount)
    {
        if (progress == null)
        {
            return null;
        }

        progress.Report(new(file, fileNumber, fileCount, null, 0, 0));
        return (package, packageNumber, packageCount) =>
            progress.Report(new(file, fileNumber, fileCount, package, packageNumber, packageCount));
    }

    static async Task TryProcessSolution(SourceCacheContext cache, string solution, string? package, bool build, string targetDirectory, Dictionary<string, bool> updatedProps, Action<string, int, int>? packageStarted, ILogger logger, UpdatePlan plan, UpdateResult result)
    {
        try
        {
            await ProcessSolution(cache, solution, package, build, targetDirectory, updatedProps, packageStarted, logger, plan, result);
        }
        catch (Exception e)
        {
            logger.LogError(
                """
                Failed to process solution: {Solution}.
                Error: {Message}
                """,
                solution,
                e.Message);
            result.Add(
                new UpdateProblem(UpdateProblemKind.Failed, solution, $"Failed to process solution. Error: {e.Message}")
                {
                    Exception = e
                });
        }
    }

    static async Task TryProcessToolManifest(SourceCacheContext cache, string manifest, string? package, Action<string, int, int>? packageStarted, ILogger logger, UpdatePlan plan, UpdateResult result)
    {
        try
        {
            await ProcessToolManifest(cache, manifest, package, packageStarted, logger, plan, result);
        }
        catch (Exception e)
        {
            logger.LogError(
                """
                Failed to process tool manifest: {Manifest}.
                Error: {Message}
                """,
                manifest,
                e.Message);
            result.Add(
                new UpdateProblem(UpdateProblemKind.Failed, manifest, $"Failed to process tool manifest. Error: {e.Message}")
                {
                    Exception = e
                });
        }
    }

    static async Task ProcessToolManifest(SourceCacheContext cache, string manifest, string? package, Action<string, int, int>? packageStarted, ILogger logger, UpdatePlan plan, UpdateResult result)
    {
        if (Excluder.ShouldExclude(manifest))
        {
            logger.LogInformation("  Exclude: {Manifest}", manifest);
            return;
        }

        logger.LogInformation("  {Manifest}", manifest);

        var stopwatch = Stopwatch.StartNew();
        await ToolUpdater.Update(cache, manifest, package, packageStarted, logger, plan, result);
        logger.LogInformation("    Updated in {Elapsed}", Formatter.FormatElapsed(stopwatch.Elapsed));
    }

    static async Task ProcessSolution(SourceCacheContext cache, string solution, string? package, bool build, string targetDirectory, Dictionary<string, bool> updatedProps, Action<string, int, int>? packageStarted, ILogger logger, UpdatePlan plan, UpdateResult result)
    {
        if (Excluder.ShouldExclude(solution))
        {
            logger.LogInformation("  Exclude: {Solution}", solution);
            return;
        }

        logger.LogInformation("  {Solution}", solution);

        var solutionDirectory = Directory.GetParent(solution)!.FullName;

        var propsLocation = FileSystem.FindPropsFile(solutionDirectory, targetDirectory);
        if (propsLocation is null)
        {
            logger.LogError("    Only central packages supported. Skipping: {Solution}", solution);
            result.Add(new UpdateProblem(UpdateProblemKind.NotCentralPackages, solution, "Only central packages supported. Skipped"));
            return;
        }

        if (!updatedProps.TryGetValue(propsLocation, out var changed))
        {
            var stopwatch = Stopwatch.StartNew();
            // Changes to the props file and to its csproj files (VersionOverride, migrations)
            // are all added to the result during this call
            var changeCount = result.Changes.Count;
            try
            {
                await Updater.Update(cache, propsLocation, package, packageStarted, logger, plan, result);
            }
            finally
            {
                // Recorded even when the update throws, so it is not attempted again for
                // another solution sharing the props file
                changed = result.Changes.Count > changeCount;
                updatedProps[propsLocation] = changed;
            }

            logger.LogInformation("    Updated {Props} in {Elapsed}", propsLocation, Formatter.FormatElapsed(stopwatch.Elapsed));
        }
        else
        {
            logger.LogInformation("    Already updated: {Props}", propsLocation);
        }

        if (!build)
        {
            return;
        }

        if (changed)
        {
            await DotnetStarter.Build(solution, logger);
        }
        else
        {
            logger.LogInformation("    No changes. Skipping build: {Solution}", solution);
        }
    }
}
