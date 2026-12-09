public static class Updater
{
    /// <summary>
    /// Updates the versions in a Directory.Packages.props, migrating deprecated packages, then the
    /// VersionOverrides in the csproj files under it.
    /// </summary>
    /// <param name="cache">Version lookups are cached for its life, so calls that share it look each package up once.</param>
    /// <param name="directoryPackagesPropsPath">The Directory.Packages.props to update. The csproj files under its directory have their VersionOverrides updated.</param>
    /// <param name="packageName">Only this package is updated, matched case-insensitively. Every package when null.</param>
    /// <param name="packageStarted">Told each package, its position from 1, and how many there are, as checking it starts.</param>
    /// <param name="logger">Told what is updated, skipped, or fails. Nothing is logged when null.</param>
    /// <returns>What was changed, and what was skipped.</returns>
    public static async Task<UpdateResult> Update(
        SourceCacheContext cache,
        string directoryPackagesPropsPath,
        string? packageName,
        Action<string, int, int>? packageStarted = null,
        ILogger? logger = null)
    {
        var result = new UpdateResult();
        await Update(cache, directoryPackagesPropsPath, packageName, packageStarted, logger ?? NullLogger.Instance, UpdatePlan.Latest, result);
        return result;
    }

    // Adds to the result as each file is saved, so a later file throwing still leaves what was written.
    // A preview saves nothing, but adds to the result where it would have saved.
    internal static async Task Update(
        SourceCacheContext cache,
        string directoryPackagesPropsPath,
        string? packageName,
        Action<string, int, int>? packageStarted,
        ILogger logger,
        UpdatePlan plan,
        UpdateResult result)
    {
        var directory = Path.GetDirectoryName(directoryPackagesPropsPath)!;

        // Load the XML document. The editor splices updates into the original text so
        // formatting, including attributes spread over multiple lines, is preserved
        var editor = XmlEditor.Load(directoryPackagesPropsPath);
        var xml = editor.Document;

        // Read current package versions, filtered to a specific package if requested
        var allVersions = xml.Descendants("PackageVersion")
            .Select(element => new
            {
                Element = element,
                Package = element.Attribute("Include")?.Value,
                CurrentVersion = element.Attribute("Version")?.Value,
                Pinned = IsPinned(element)
            })
            .Where(_ => _.Package != null &&
                        _.CurrentVersion != null &&
                        IsSelected(_.Package, packageName))
            .ToList();

        var packageVersions = allVersions
            .Where(_ => !_.Pinned)
            .ToList();

        // Never updated, only checked for vulnerabilities
        var pinnedVersions = allVersions
            .Where(_ => _.Pinned)
            .Select(_ => (Package: _.Package!, CurrentVersion: NuGetVersion.TryParse(_.CurrentVersion, out var version) ? version : null))
            .Where(_ => _.CurrentVersion != null)
            .Select(_ => (_.Package, CurrentVersion: _.CurrentVersion!))
            .ToList();

        if (!string.IsNullOrEmpty(packageName))
        {
            if (allVersions.Count == 0)
            {
                logger.LogWarning("Package {Package} not found in {FilePath}", packageName, directoryPackagesPropsPath);
                result.Add(
                    new UpdateProblem(UpdateProblemKind.PackageNotFound, directoryPackagesPropsPath, $"Package {packageName} not found")
                    {
                        Package = packageName
                    });
                return;
            }
        }

        var sources = PackageSourceReader.ReadConfigured(directory);
        var audit = AuditSettings.Read(directory);

        // Look the packages up ahead of the loop below, which goes through them in order, so their
        // requests overlap rather than each waiting on the last
        await using var prefetch = Prefetch.Start(
            packageVersions,
            _ => PrefetchPackage(directoryPackagesPropsPath, _.Package!, _.CurrentVersion!, sources, plan, cache, logger));
        await using var pinnedPrefetch = Prefetch.Start(
            pinnedVersions,
            _ => GetPinnedMetadata(_.Package, _.CurrentVersion, sources, audit, cache, logger));

        // Added to the result once the file is saved
        var changes = new List<PackageChange>();

        // The version each package is left at, checked for vulnerabilities once the file is saved
        var finalVersions = new List<(string Package, IPackageSearchMetadata Metadata)>();

        // Track migrations for csproj updates. Projects is the list in the migration's change, so each
        // csproj is added to it as it is saved.
        var migrations = new List<(string OldPackage, string NewPackage, List<string> Projects)>();

        // Update each package
        var packageNumber = 0;
        foreach (var package in packageVersions)
        {
            packageNumber++;
            packageStarted?.Invoke(package.Package!, packageNumber, packageVersions.Count);

            if (!NuGetVersion.TryParse(package.CurrentVersion, out var currentVersion))
            {
                continue;
            }

            if (ReportIfUnmapped(sources, package.Package!, directoryPackagesPropsPath, logger, result))
            {
                continue;
            }

            // Check if current version is deprecated and attempt migration
            var currentMetadata = await GetPackageMetadata(
                package.Package!,
                currentVersion,
                sources.For(package.Package!),
                cache,
                logger);

            // Where only picked changes are made, a package is migrated only when its migration was picked
            if (currentMetadata != null &&
                plan.Allows(PackageChangeKind.Migration, directoryPackagesPropsPath, package.Package!, currentVersion))
            {
                var deprecation = await currentMetadata.GetDeprecationMetadataAsync();
                if (deprecation != null)
                {
                    var migration = await TryMigratePackage(
                        editor,
                        package.Element,
                        package.Package!,
                        currentVersion,
                        deprecation,
                        plan,
                        sources,
                        cache,
                        xml,
                        directoryPackagesPropsPath,
                        logger,
                        result);

                    if (migration != null)
                    {
                        var (alternative, alternativeTarget) = migration.Value;
                        finalVersions.Add((alternative, alternativeTarget.Metadata));
                        var projects = new List<string>();
                        changes.Add(
                            new(PackageChangeKind.Migration, directoryPackagesPropsPath, package.Package!, currentVersion, alternativeTarget.Version)
                            {
                                Alternative = alternative,
                                Projects = projects,
                                Published = alternativeTarget.Metadata.Published,
                                MinPublishAge = sources.MinPublishAge(alternative, alternativeTarget.Source)
                            });
                        migrations.Add((package.Package!, alternative, projects));
                        // Migration successful, skip normal version update
                        continue;
                    }
                    // If migration failed, continue with normal version update
                }
            }

            var target = await GetTarget(
                plan,
                PackageChangeKind.Version,
                directoryPackagesPropsPath,
                package.Package!,
                currentVersion,
                sources.For(package.Package!),
                cache,
                logger);

            if (target == null ||
                target.Version <= currentVersion)
            {
                if (currentMetadata != null)
                {
                    finalVersions.Add((package.Package!, currentMetadata));
                }

                continue;
            }

            var latestVersion = target.Version;

            // Update the Version attribute
            editor.SetAttribute(package.Element, "Version", latestVersion.ToString());
            logger.LogInformation("Updated {Package}: {NuGetVersion} -> {LatestVersion}", package.Package, currentVersion, latestVersion);
            changes.Add(
                new(PackageChangeKind.Version, directoryPackagesPropsPath, package.Package!, currentVersion, latestVersion)
                {
                    Published = target.Metadata.Published,
                    MinPublishAge = sources.MinPublishAge(package.Package!, target.Source)
                });
            finalVersions.Add((package.Package!, target.Metadata));
        }

        foreach (var (package, currentVersion) in pinnedVersions)
        {
            var metadata = await GetPinnedMetadata(package, currentVersion, sources, audit, cache, logger);
            if (metadata != null)
            {
                finalVersions.Add((package, metadata));
            }
        }

        if (plan.Writes)
        {
            await editor.Save(directoryPackagesPropsPath);
        }

        foreach (var change in changes)
        {
            result.Add(change);
        }

        foreach (var (finalPackage, metadata) in finalVersions)
        {
            ReportVulnerabilities(finalPackage, metadata, audit, directoryPackagesPropsPath, logger, result);
        }

        // Update PackageReference entries in csproj files for migrated packages
        if (migrations.Count > 0)
        {
            await UpdateCsprojFiles(directory, migrations, plan, logger);
        }

        // Update VersionOverride entries in csproj files (e.g. test projects tracking a pre-release)
        await UpdateVersionOverrides(directory, packageName, sources, audit, plan, cache, logger, result);
    }

    // The metadata of a pinned version, for the vulnerability check alone, so not looked up when
    // NuGetAudit is false. A pinned package mapped to no source is skipped without a warning, since it
    // is not being updated
    static Task<IPackageSearchMetadata?> GetPinnedMetadata(
        string package,
        NuGetVersion version,
        ConfiguredSources sources,
        AuditSettings audit,
        SourceCacheContext cache,
        ILogger logger)
    {
        if (!audit.Enabled ||
            sources.IsUnmapped(package))
        {
            return Task.FromResult<IPackageSearchMetadata?>(null);
        }

        return GetPackageMetadata(package, version, sources.For(package), cache, logger);
    }

    // Warns of each advisory of the version a package is left at that NuGetAudit would warn of: none
    // when NuGetAudit is false, and none below NuGetAuditLevel or suppressed by NuGetAuditSuppress.
    // Vulnerabilities come from the registration metadata, which nuget.org includes
    internal static void ReportVulnerabilities(
        string package,
        IPackageSearchMetadata metadata,
        AuditSettings audit,
        string file,
        ILogger logger,
        UpdateResult result)
    {
        if (!audit.Enabled ||
            metadata.Vulnerabilities == null)
        {
            return;
        }

        var version = metadata.Identity.Version;
        foreach (var vulnerability in metadata.Vulnerabilities)
        {
            var advisoryUrl = vulnerability.AdvisoryUrl;
            if (!audit.Reports(vulnerability.Severity, advisoryUrl))
            {
                continue;
            }

            var severity = SeverityName(vulnerability.Severity);
            logger.LogWarning(
                "Package {Package} {Version} has a known {Severity} severity vulnerability, {AdvisoryUrl}",
                package,
                version,
                severity,
                advisoryUrl);
            result.Add(
                new UpdateProblem(
                    UpdateProblemKind.Vulnerable,
                    file,
                    $"Package {package} {version} has a known {severity} severity vulnerability, {advisoryUrl}")
                {
                    Package = package,
                    AdvisoryUrl = advisoryUrl
                });
        }
    }

    // As NuGetAudit names them in NU1901-NU1904
    static string SeverityName(int severity) =>
        severity switch
        {
            0 => "low",
            1 => "moderate",
            2 => "high",
            3 => "critical",
            _ => "unknown"
        };

    // The lookups the loop in Update makes for a package: the metadata of its current version, for
    // the deprecation check, the alternative it would migrate to, and the version it would move to
    static async Task PrefetchPackage(string file, string package, string version, ConfiguredSources sources, UpdatePlan plan, SourceCacheContext cache, ILogger logger)
    {
        if (!NuGetVersion.TryParse(version, out var currentVersion) ||
            sources.IsUnmapped(package))
        {
            return;
        }

        var packageSources = sources.For(package);
        var currentMetadata = await GetPackageMetadata(package, currentVersion, packageSources, cache, logger);
        if (currentMetadata != null &&
            plan.Allows(PackageChangeKind.Migration, file, package, currentVersion))
        {
            var deprecation = await currentMetadata.GetDeprecationMetadataAsync();
            var alternative = deprecation?.AlternatePackage?.PackageId;
            if (alternative != null)
            {
                await GetAlternativeTarget(plan, file, package, currentVersion, alternative, sources, cache, logger);
            }
        }

        await GetTarget(plan, PackageChangeKind.Version, file, package, currentVersion, packageSources, cache, logger);
    }

    // Where a migration's alternative is looked up from, so any version of it is newer
    static NuGetVersion anyVersion = new(0, 0, 0);

    /// <summary>
    /// The version to move a package or tool to from the version it is at, and the source it was
    /// found in: its latest, or for a preview, a newer one a source's minimum publish age holds back,
    /// or, where only picked changes are made, the version picked for it, null when none was.
    /// </summary>
    internal static Task<FoundVersion?> GetTarget(
        UpdatePlan plan,
        PackageChangeKind kind,
        string file,
        string package,
        NuGetVersion currentVersion,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger)
    {
        if (!plan.IsPicked)
        {
            return GetOffered(plan, package, currentVersion, sources, cache, logger);
        }

        var picked = plan.Find(kind, file, package, currentVersion);
        if (picked == null)
        {
            return Task.FromResult<FoundVersion?>(null);
        }

        return FindPickedVersion(package, picked.To, sources, cache, logger);
    }

    // The version a deprecated package migrates to: the latest of its alternative, or for a preview,
    // a newer one a source's minimum publish age holds back, or, where only picked changes are made,
    // the version picked, so long as the alternative is still the one picked
    static Task<FoundVersion?> GetAlternativeTarget(
        UpdatePlan plan,
        string file,
        string package,
        NuGetVersion currentVersion,
        string alternative,
        ConfiguredSources sources,
        SourceCacheContext cache,
        ILogger logger)
    {
        var alternativeSources = sources.For(alternative);
        if (!plan.IsPicked)
        {
            return GetOffered(plan, alternative, anyVersion, alternativeSources, cache, logger);
        }

        var picked = plan.Find(PackageChangeKind.Migration, file, package, currentVersion);
        if (picked == null ||
            !string.Equals(picked.Alternative, alternative, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<FoundVersion?>(null);
        }

        return FindPickedVersion(alternative, picked.To, alternativeSources, cache, logger);
    }

    // The version picked, from the first source that has it in which it has reached the source's
    // minimum publish age. One that hasn't in any, as a preview offers, or from a nuget.config changed
    // since the preview, is still moved to, from the first source that has it, as it was picked
    static async Task<FoundVersion?> FindPickedVersion(
        string package,
        NuGetVersion version,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger)
    {
        FoundVersion? heldBack = null;
        foreach (var source in sources)
        {
            var metadata = await GetPackageMetadata(package, version, [source], cache, logger);
            if (metadata == null)
            {
                continue;
            }

            if (MinPublishAgeSkipReason(metadata.Published, source.MinPublishAge, DateTimeOffset.UtcNow) == null)
            {
                return new(metadata, source);
            }

            heldBack ??= new(metadata, source);
        }

        if (heldBack != null)
        {
            logger.LogInformation(
                "Picked {Package} {Version} from {Source}, though its minPublishAgeHours holds it back",
                package,
                version,
                heldBack.Source.Name);
        }

        return heldBack;
    }

    // The latest version to move to from the current version, as an update moves to, or for a plan
    // that doesn't hold back, a preview, the newest, where a source's minimum publish age holds it
    // back from every source that has it. Then the source is the first that has it, whose
    // minPublishAgeHours holds it back, so the change says what it was held to. With no source
    // holding any version back, there is nothing newer to look for.
    static async Task<FoundVersion?> GetOffered(
        UpdatePlan plan,
        string package,
        NuGetVersion currentVersion,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger)
    {
        var latestLookup = GetLatest(package, currentVersion, sources, cache, logger);
        if (plan.HoldsBack ||
            sources.All(_ => _.MinPublishAge <= TimeSpan.Zero))
        {
            return await latestLookup;
        }

        var newestLookup = LookupCache.For(cache, sources).Newest.GetOrStart(
            (package, currentVersion),
            () => FindLatestVersion(package, currentVersion, sources, cache, logger, holdBack: false));
        var latest = await latestLookup;
        var newest = await newestLookup;
        if (newest == null ||
            latest != null && latest.Version >= newest.Version)
        {
            return latest;
        }

        logger.LogInformation(
            "Offering {Package} {Version} from {Source}, though its minPublishAgeHours holds it back",
            package,
            newest.Version,
            newest.Source.Name);
        return newest;
    }

    /// <summary>
    /// The latest version to move to from the current version, or null when there is none.
    /// The result is reused for the life of the cache, for the same sources, and a lookup still in
    /// progress is shared with every caller that asks for the same one.
    /// </summary>
    public static async Task<IPackageSearchMetadata?> GetLatestVersion(
        string package,
        NuGetVersion currentVersion,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger? logger = null)
    {
        var latest = await GetLatest(package, currentVersion, sources, cache, logger ?? NullLogger.Instance);
        return latest?.Metadata;
    }

    // The latest version to move to from the current version, and the source it was found in
    static Task<FoundVersion?> GetLatest(
        string package,
        NuGetVersion currentVersion,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger) =>
        LookupCache.For(cache, sources).Latest.GetOrStart(
            (package, currentVersion),
            () => FindLatestVersion(package, currentVersion, sources, cache, logger, holdBack: true));

    // The latest listed version newer than the current version, and the first source it was found
    // in. With holdBack, of those that have reached their source's minimum publish age, otherwise of
    // all of them
    static async Task<FoundVersion?> FindLatestVersion(
        string package,
        NuGetVersion currentVersion,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger,
        bool holdBack)
    {
        FoundVersion? latest = null;

        foreach (var source in sources)
        {
            var (repository, metadataResource) = await RepositoryReader.Read(source);

            var condidates = await GetCondidates(package, currentVersion, cache, repository, logger);

            foreach (var candidate in condidates)
            {
                // Candidates are newest first, so once one is no newer than the best from an earlier
                // source, none of the rest can beat it either. Stop before fetching their metadata
                if (latest != null &&
                    candidate <= latest.Version)
                {
                    break;
                }

                var metadata = await metadataResource.GetMetadataAsync(
                    new(package, candidate),
                    cache,
                    new NuGetLogger(logger),
                    Cancel.None);

                // Skip unlisted packages
                if (metadata is not {IsListed: true})
                {
                    continue;
                }

                // Skip versions that haven't reached the source's minimum publish age
                var skip = MinPublishAgeSkipReason(metadata.Published, source.MinPublishAge, DateTimeOffset.UtcNow);
                if (holdBack &&
                    skip != null)
                {
                    logger.LogInformation(
                        "Skipped {Package} {Version} from {Source}: {Reason}",
                        package,
                        candidate,
                        source.Name,
                        skip);
                    continue;
                }

                // The newest selectable version from this source, and newer than any from earlier sources
                latest = new(metadata, source);
                break;
            }
        }

        return latest;
    }

    // Why a version cannot be selected under the source's minimum publish age, or null when it can.
    // NuGet errors on a version with no publish date rather than assume it is old enough. It is
    // skipped here instead, so one version without a date does not fail the whole file.
    internal static string? MinPublishAgeSkipReason(DateTimeOffset? published, TimeSpan minPublishAge, DateTimeOffset now)
    {
        if (minPublishAge <= TimeSpan.Zero)
        {
            return null;
        }

        if (published == null)
        {
            return "no publish date to check against minPublishAgeHours";
        }

        if (now - published.Value < minPublishAge)
        {
            return "published within minPublishAgeHours";
        }

        return null;
    }

    internal static Task<IPackageSearchMetadata?> GetPackageMetadata(
        string package,
        NuGetVersion version,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger) =>
        LookupCache.For(cache, sources).Metadata.GetOrStart(
            (package, version),
            () => FindPackageMetadata(package, version, sources, cache, logger));

    // From the first source that has it
    static async Task<IPackageSearchMetadata?> FindPackageMetadata(
        string package,
        NuGetVersion version,
        List<PackageSource> sources,
        SourceCacheContext cache,
        ILogger logger)
    {
        foreach (var source in sources)
        {
            var (_, metadataResource) = await RepositoryReader.Read(source);

            var metadata = await metadataResource.GetMetadataAsync(
                new(package, version),
                cache,
                new NuGetLogger(logger),
                Cancel.None);

            if (metadata != null)
            {
                return metadata;
            }
        }

        return null;
    }

    static async Task<(string Alternative, FoundVersion Target)?> TryMigratePackage(
        XmlEditor editor,
        XElement packageElement,
        string currentPackage,
        NuGetVersion currentVersion,
        PackageDeprecationMetadata deprecation,
        UpdatePlan plan,
        ConfiguredSources sources,
        SourceCacheContext cache,
        XDocument xml,
        string directoryPackagesPropsPath,
        ILogger logger,
        UpdateResult result)
    {
        var reasons = string.Join(", ", deprecation.Reasons);

        // Check if alternate package exists
        var alternateId = deprecation.AlternatePackage?.PackageId;
        if (alternateId == null)
        {
            logger.LogWarning(
                "Package {Package} is deprecated but has no alternative. Reasons: {Reasons}",
                currentPackage,
                reasons);
            result.Add(
                new UpdateProblem(
                    UpdateProblemKind.DeprecatedWithoutAlternative,
                    directoryPackagesPropsPath,
                    $"Package {currentPackage} is deprecated but has no alternative. Reasons: {reasons}")
                {
                    Package = currentPackage
                });
            return null;
        }

        // Check if alternate already exists in Directory.Packages.props
        var existingAlternate = xml.Descendants("PackageVersion")
            .FirstOrDefault(_ =>
                string.Equals(
                    _.Attribute("Include")?.Value,
                    alternateId,
                    StringComparison.OrdinalIgnoreCase));

        if (existingAlternate != null)
        {
            logger.LogWarning(
                "Package {Package} is deprecated with alternative {Alternative}, but alternative already exists",
                currentPackage,
                alternateId);
            result.Add(
                new UpdateProblem(
                    UpdateProblemKind.AlternativeAlreadyPresent,
                    directoryPackagesPropsPath,
                    $"Package {currentPackage} is deprecated with alternative {alternateId}, but alternative already exists")
                {
                    Package = currentPackage
                });
            return null;
        }

        // Verify alternate package exists in NuGet sources
        var alternateTarget = await GetAlternativeTarget(
            plan,
            directoryPackagesPropsPath,
            currentPackage,
            currentVersion,
            alternateId,
            sources,
            cache,
            logger);

        if (alternateTarget == null)
        {
            logger.LogWarning(
                "Package {Package} is deprecated with alternative {Alternative}, but alternative not found in sources",
                currentPackage,
                alternateId);
            result.Add(
                new UpdateProblem(
                    UpdateProblemKind.AlternativeNotFound,
                    directoryPackagesPropsPath,
                    $"Package {currentPackage} is deprecated with alternative {alternateId}, but alternative not found in sources")
                {
                    Package = currentPackage
                });
            return null;
        }

        // Perform migration: update Include attribute and Version
        editor.SetAttribute(packageElement, "Include", alternateId);

        // The latest version of the alternate package, or the version picked of it
        var targetVersion = alternateTarget.Version;
        editor.SetAttribute(packageElement, "Version", targetVersion.ToString());

        logger.LogInformation(
            "Migrated {OldPackage} -> {NewPackage} (Version: {Version}) [Deprecated: {Reasons}]",
            currentPackage,
            alternateId,
            targetVersion,
            reasons);

        return (alternateId, alternateTarget);
    }

    static async Task UpdateCsprojFiles(string directory, List<(string OldPackage, string NewPackage, List<string> Projects)> migrations, UpdatePlan plan, ILogger logger)
    {
        // Find all csproj files recursively
        var csprojFiles = EnumerateCsprojFiles(directory);

        foreach (var csprojPath in csprojFiles)
        {
            var editor = XmlEditor.Load(csprojPath);

            // The Projects of each migration that renamed a reference in this csproj
            var renamedIn = new List<List<string>>();

            foreach (var (oldPackage, newPackage, projects) in migrations)
            {
                var packageReferences = editor.Document.Descendants("PackageReference")
                    .Where(_ => string.Equals(
                        _.Attribute("Include")?.Value,
                        oldPackage,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var packageRef in packageReferences)
                {
                    editor.SetAttribute(packageRef, "Include", newPackage);
                    logger.LogInformation(
                        "Updated PackageReference {OldPackage} -> {NewPackage} in {File}",
                        oldPackage,
                        newPackage,
                        Path.GetFileName(csprojPath));
                }

                if (packageReferences.Count > 0)
                {
                    renamedIn.Add(projects);
                }
            }

            if (plan.Writes)
            {
                await editor.Save(csprojPath);
            }

            foreach (var projects in renamedIn)
            {
                projects.Add(csprojPath);
            }
        }
    }

    static async Task UpdateVersionOverrides(
        string directory,
        string? packageName,
        ConfiguredSources sources,
        AuditSettings audit,
        UpdatePlan plan,
        SourceCacheContext cache,
        ILogger logger,
        UpdateResult result)
    {
        // Look the overrides in every csproj up ahead of the loop below, since most csproj files
        // have only one or two
        await using var prefetch = Prefetch.Start(
            OverridesToPrefetch(directory, packageName, sources),
            _ => _.Pinned ? GetPinnedMetadata(_.Package, _.Version, sources, audit, cache, logger) : PrefetchOverride(_.File, _.Package, _.Version, sources, audit, plan, cache, logger));

        foreach (var csprojPath in EnumerateCsprojFiles(directory))
        {
            var editor = XmlEditor.Load(csprojPath);

            // Added to the result once the file is saved
            var changes = new List<PackageChange>();

            // The version each override is left at, checked for vulnerabilities once the file is saved
            var finalVersions = new List<(string Package, IPackageSearchMetadata Metadata)>();

            foreach (var packageOverride in ReadOverrides(editor.Document))
            {
                // Filter to specific package if requested
                if (!IsSelected(packageOverride.Package, packageName))
                {
                    continue;
                }

                if (!NuGetVersion.TryParse(packageOverride.CurrentOverride, out var currentVersion))
                {
                    continue;
                }

                // A pinned override is never updated, only checked for vulnerabilities
                if (packageOverride.Pinned)
                {
                    var pinnedMetadata = await GetPinnedMetadata(packageOverride.Package, currentVersion, sources, audit, cache, logger);
                    if (pinnedMetadata != null)
                    {
                        finalVersions.Add((packageOverride.Package, pinnedMetadata));
                    }

                    continue;
                }

                if (ReportIfUnmapped(sources, packageOverride.Package, csprojPath, logger, result))
                {
                    continue;
                }

                // An override follows the same rule as a central version: a stable override only moves
                // to a newer stable, a pre-release override also considers pre-releases
                var target = await GetTarget(
                    plan,
                    PackageChangeKind.VersionOverride,
                    csprojPath,
                    packageOverride.Package,
                    currentVersion,
                    sources.For(packageOverride.Package),
                    cache,
                    logger);

                if (target == null ||
                    target.Version <= currentVersion)
                {
                    // Only looked up for the vulnerability check, so not when NuGetAudit is false
                    if (audit.Enabled)
                    {
                        var currentMetadata = await GetPackageMetadata(
                            packageOverride.Package,
                            currentVersion,
                            sources.For(packageOverride.Package),
                            cache,
                            logger);
                        if (currentMetadata != null)
                        {
                            finalVersions.Add((packageOverride.Package, currentMetadata));
                        }
                    }

                    continue;
                }

                var latestVersion = target.Version;

                finalVersions.Add((packageOverride.Package, target.Metadata));
                editor.SetAttribute(packageOverride.Element, "VersionOverride", latestVersion.ToString());
                logger.LogInformation(
                    "Updated {Package} VersionOverride: {NuGetVersion} -> {LatestVersion} in {File}",
                    packageOverride.Package,
                    currentVersion,
                    latestVersion,
                    Path.GetFileName(csprojPath));
                changes.Add(
                    new(PackageChangeKind.VersionOverride, csprojPath, packageOverride.Package, currentVersion, latestVersion)
                    {
                        Published = target.Metadata.Published,
                        MinPublishAge = sources.MinPublishAge(packageOverride.Package, target.Source)
                    });
            }

            if (plan.Writes)
            {
                await editor.Save(csprojPath);
            }

            foreach (var change in changes)
            {
                result.Add(change);
            }

            foreach (var (package, metadata) in finalVersions)
            {
                ReportVulnerabilities(package, metadata, audit, csprojPath, logger, result);
            }
        }
    }

    // The lookups the loop in UpdateVersionOverrides makes for an override: the version it would move
    // to, and the metadata of its current version when it is not updated, for the vulnerability check
    static async Task PrefetchOverride(string file, string package, NuGetVersion currentVersion, ConfiguredSources sources, AuditSettings audit, UpdatePlan plan, SourceCacheContext cache, ILogger logger)
    {
        var packageSources = sources.For(package);
        var target = await GetTarget(plan, PackageChangeKind.VersionOverride, file, package, currentVersion, packageSources, cache, logger);
        if (audit.Enabled &&
            (target == null ||
             target.Version <= currentVersion))
        {
            await GetPackageMetadata(package, currentVersion, packageSources, cache, logger);
        }
    }

    // The PackageReferences with a VersionOverride. Pinned ones are only checked for vulnerabilities
    static List<(XElement Element, string Package, string CurrentOverride, bool Pinned)> ReadOverrides(XDocument document)
    {
        var overrides = new List<(XElement Element, string Package, string CurrentOverride, bool Pinned)>();
        foreach (var element in document.Descendants("PackageReference"))
        {
            var package = element.Attribute("Include")?.Value;
            var currentOverride = element.Attribute("VersionOverride")?.Value;
            if (package != null &&
                currentOverride != null)
            {
                overrides.Add((element, package, currentOverride, IsPinned(element)));
            }
        }

        return overrides;
    }

    // The VersionOverrides the loop in UpdateVersionOverrides looks up, all read before it starts. Not
    // read as the prefetch goes, since on Windows a csproj still being read there cannot be saved by
    // the loop. A csproj that cannot be read is left out, for the loop to fail on in order
    static List<(string File, string Package, NuGetVersion Version, bool Pinned)> OverridesToPrefetch(string directory, string? packageName, ConfiguredSources sources)
    {
        var items = new List<(string File, string Package, NuGetVersion Version, bool Pinned)>();
        foreach (var csprojPath in EnumerateCsprojFiles(directory))
        {
            List<(XElement Element, string Package, string CurrentOverride, bool Pinned)> overrides;
            try
            {
                overrides = ReadOverrides(XmlEditor.Load(csprojPath).Document);
            }
            catch
            {
                continue;
            }

            foreach (var (_, package, currentOverride, pinned) in overrides)
            {
                if (IsSelected(package, packageName) &&
                    NuGetVersion.TryParse(currentOverride, out var version) &&
                    !sources.IsUnmapped(package))
                {
                    items.Add((csprojPath, package, version, pinned));
                }
            }
        }

        return items;
    }

    // When --package is given, only that package is updated
    static bool IsSelected(string package, string? packageName) =>
        string.IsNullOrEmpty(packageName) ||
        string.Equals(package, packageName, StringComparison.OrdinalIgnoreCase);

    // Under packageSourceMapping, a package mapped to no source cannot be restored, so it is not looked
    // up. Reported as a warning, rather than skipped silently, so the missing mapping can be fixed
    internal static bool ReportIfUnmapped(
        ConfiguredSources sources,
        string package,
        string file,
        ILogger logger,
        UpdateResult result)
    {
        if (!sources.IsUnmapped(package))
        {
            return false;
        }

        logger.LogWarning("Package {Package} is mapped to no package source by packageSourceMapping", package);
        result.Add(
            new UpdateProblem(
                UpdateProblemKind.NoMappedSource,
                file,
                $"Package {package} is mapped to no package source by packageSourceMapping")
            {
                Package = package
            });
        return true;
    }

    // MSBuild treats booleans case-insensitively, so Pinned="True" pins as well as Pinned="true"
    static bool IsPinned(XElement element) =>
        string.Equals(element.Attribute("Pinned")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    static IEnumerable<string> EnumerateCsprojFiles(string directory)
    {
        var stack = new Stack<string>();
        stack.Push(directory);

        while (stack.TryPop(out var current))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*.csproj", SearchOption.TopDirectoryOnly);
            }
            catch (UnauthorizedAccessException)
            {
                files = [];
            }

            foreach (var file in files)
            {
                yield return file;
            }

            IEnumerable<string> subdirectories;
            try
            {
                subdirectories = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly);
            }
            catch (UnauthorizedAccessException)
            {
                subdirectories = [];
            }

            foreach (var subdirectory in subdirectories)
            {
                stack.Push(subdirectory);
            }
        }
    }

    static async Task<List<NuGetVersion>> GetCondidates(string package, NuGetVersion currentVersion, SourceCacheContext cache, SourceRepository repository, ILogger logger)
    {
        // Use FindPackageByIdResource to efficiently get version list
        var findResource = await repository.GetResourceAsync<FindPackageByIdResource>() ??
                           throw new($"Could not resolve a {nameof(FindPackageByIdResource)} for source {repository.PackageSource.Source}");

        var versions = await findResource.GetAllVersionsAsync(
            package,
            cache,
            new NuGetLogger(logger),
            Cancel.None);

        return versions
            .Where(_ => ShouldConsiderVersion(_, currentVersion))
            .OrderDescending()
            .ToList();
    }

    static bool ShouldConsiderVersion(NuGetVersion candidate, NuGetVersion current)
    {
        // If current is stable, only consider stable or newer versions
        // If current is pre-release, consider any newer version
        if (!current.IsPrerelease && candidate.IsPrerelease)
        {
            return false;
        }

        return candidate > current;
    }
}
