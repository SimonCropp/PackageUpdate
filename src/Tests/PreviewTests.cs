using TUnit.Assertions.Enums;

// PackageUpdater.Preview finds what Run would change without writing it, and PackageUpdater.Apply
// makes only the changes picked from it, at the versions it found. Against a local feed, which gives
// a version the last write time of its nupkg as its publish date.
public class PreviewTests
{
    static DateTime now = DateTime.UtcNow;

    // Each kind of change but a migration, which a local feed can't say a package is deprecated for.
    // Each says when the version it moves to was published, and no file is written.
    [Test]
    public async Task Preview_WritesNothing()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        var before = await Read(files.All);

        var result = await PackageUpdater.Preview(directory);

        await Assert.That(await Read(files.All)).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(result.Problems).IsEmpty();
        // nuget.config sets no minimum publish age, so none held any version back
        await Assert.That(result.Changes.Where(_ => _.MinPublishAge != null)).IsEmpty();
        await Verify(
            result.Changes.Select(_ => new
            {
                Kind = _.Kind.ToString(),
                File = Path.GetRelativePath(directory, _.File).Replace('\\', '/'),
                _.Package,
                From = _.From.ToString(),
                To = _.To.ToString(),
                PublishedDaysAgo = (int) Math.Round((now - _.Published!.Value.UtcDateTime).TotalDays)
            }));
    }

    // Alpha and the tool are picked, Beta and the VersionOverride left. Alpha 3.0.0 is published after
    // the preview, but Alpha still goes to the 2.0.0 that was picked.
    [Test]
    public async Task Apply_MakesOnlyThePickedChanges_AtTheVersionsPreviewed()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        var preview = await PackageUpdater.Preview(directory);
        var picked = preview.Changes
            .Where(_ => _.Package is "Alpha" or "Delta.Tool")
            .ToList();
        LocalFeed.WritePackage(Path.Combine(directory, "feed"), "Alpha", "3.0.0");

        var result = await PackageUpdater.Apply(directory, picked);

        await Assert.That(result.Problems).IsEmpty();
        await Assert.That(result.Changes.Select(_ => $"{_.Package} {_.From} -> {_.To}"))
            .IsEquivalentTo(["Alpha 1.0.0 -> 2.0.0", "Delta.Tool 1.0.0 -> 3.0.0"], CollectionOrdering.Matching);
        var props = await File.ReadAllTextAsync(files.Props);
        await Assert.That(props).Contains("""<PackageVersion Include="Alpha" Version="2.0.0" />""");
        await Assert.That(props).Contains("""<PackageVersion Include="Beta" Version="1.0.0" />""");
        await Assert.That(await File.ReadAllTextAsync(files.Project)).Contains("""VersionOverride="1.0.0" """);
        await Assert.That(await File.ReadAllTextAsync(files.Manifest)).Contains("\"version\": \"3.0.0\"");
    }

    // Alpha is moved on by hand after the preview, so its pick, from 1.0.0, no longer applies, and it
    // is left at what it was moved to.
    [Test]
    public async Task Apply_LeavesAPackageMovedOnSinceThePreview()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        var preview = await PackageUpdater.Preview(directory);
        var props = await File.ReadAllTextAsync(files.Props);
        await File.WriteAllTextAsync(
            files.Props,
            props.Replace("""Include="Alpha" Version="1.0.0" """, """Include="Alpha" Version="1.5.0" """));

        var result = await PackageUpdater.Apply(directory, preview.Changes);

        await Assert.That(result.Changes.Select(_ => _.Package))
            .IsEquivalentTo(["Beta", "Gamma", "Delta.Tool"], CollectionOrdering.Matching);
        await Assert.That(await File.ReadAllTextAsync(files.Props)).Contains("""<PackageVersion Include="Alpha" Version="1.5.0" />""");
    }

    // The feed holds versions to 72 hours, but for Gamma, exempt from it, and a second feed, which holds
    // them to nothing, has Beta 1.1.0, a day old. Each change says what nuget.config held its version
    // to: Alpha and the tool 72 hours, Gamma none, and Beta, from the second feed, nothing at all.
    [Test]
    public async Task Preview_SaysTheMinimumPublishAgeEachWasHeldTo()
    {
        using var directory = new TempDirectory();
        await Write(directory);
        var fresh = Path.Combine(directory, "fresh");
        Directory.CreateDirectory(fresh);
        LocalFeed.WritePackage(fresh, "Beta", "1.1.0", now.AddDays(-1));
        await File.WriteAllTextAsync(
            Path.Combine(directory, "nuget.config"),
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources>
                 <clear />
                 <add key="local" value="{Path.Combine(directory, "feed")}" minPublishAgeHours="72" />
                 <add key="fresh" value="{fresh}" />
               </packageSources>
               <minPublishAgeExceptions>
                 <package pattern="Gamma" />
               </minPublishAgeExceptions>
             </configuration>
             """);

        var result = await PackageUpdater.Preview(directory);

        await Assert.That(result.Problems).IsEmpty();
        await Assert.That(result.Changes.Select(_ => $"{_.Package} {_.To}: {_.MinPublishAge?.TotalHours}"))
            .IsEquivalentTo(["Alpha 2.0.0: 72", "Beta 1.1.0: ", "Gamma 1.5.0: 0", "Delta.Tool 3.0.0: 72"], CollectionOrdering.Matching);
    }

    // The feed holds versions to 72 hours. Beta's 1.1.0, a day old, is held back, and so is Alpha's
    // 2.1.0, two days old, though Run would move Alpha to 2.0.0, 10 days old. Preview offers the
    // newest of each all the same, saying the age each hasn't reached, as Run moves to neither.
    [Test]
    public async Task Preview_OffersAVersionTheMinimumPublishAgeHoldsBack()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        LocalFeed.WritePackage(Path.Combine(directory, "feed"), "Alpha", "2.1.0", now.AddDays(-2));
        await HoldTo72Hours(directory);

        var preview = await PackageUpdater.Preview(directory);
        var run = await PackageUpdater.Run(directory, null, false);

        await Assert.That(preview.Problems).IsEmpty();
        await Assert.That(preview.Changes.Select(_ => $"{_.Package} {_.To}: {_.MinPublishAge?.TotalHours}, {(int) Math.Round((now - _.Published!.Value.UtcDateTime).TotalDays)} days old"))
            .IsEquivalentTo(["Alpha 2.1.0: 72, 2 days old", "Beta 1.1.0: 72, 1 days old", "Gamma 1.5.0: 72, 20 days old", "Delta.Tool 3.0.0: 72, 5 days old"], CollectionOrdering.Matching);
        await Assert.That(run.Changes.Select(_ => $"{_.Package} {_.To}"))
            .IsEquivalentTo(["Alpha 2.0.0", "Gamma 1.5.0", "Delta.Tool 3.0.0"], CollectionOrdering.Matching);
        await Assert.That(await File.ReadAllTextAsync(files.Props)).Contains("""<PackageVersion Include="Beta" Version="1.0.0" />""");
    }

    // Beta's 1.1.0, a day old, previewed under the 72 hours the feed holds versions to, is picked, so
    // Apply moves to it.
    [Test]
    public async Task Apply_MakesAPickedVersionTheMinimumPublishAgeHoldsBack()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        await HoldTo72Hours(directory);
        var preview = await PackageUpdater.Preview(directory);

        var result = await PackageUpdater.Apply(directory, preview.Changes.Where(_ => _.Package == "Beta").ToList());

        await Assert.That(result.Problems).IsEmpty();
        await Assert.That(result.Changes.Select(_ => $"{_.Package} {_.To}: {_.MinPublishAge?.TotalHours}"))
            .IsEquivalentTo(["Beta 1.1.0: 72"], CollectionOrdering.Matching);
        await Assert.That(await File.ReadAllTextAsync(files.Props)).Contains("""<PackageVersion Include="Beta" Version="1.1.0" />""");
    }

    // The preview is made with nothing held back, then nuget.config holds versions to 72 hours, but
    // Apply still moves Beta to its 1.1.0, a day old, as it was picked.
    [Test]
    public async Task Apply_MakesAPickedVersionHeldBackSinceThePreview()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        var preview = await PackageUpdater.Preview(directory);
        await HoldTo72Hours(directory);

        var result = await PackageUpdater.Apply(directory, preview.Changes);

        await Assert.That(result.Changes.Select(_ => _.Package))
            .IsEquivalentTo(["Alpha", "Beta", "Gamma", "Delta.Tool"], CollectionOrdering.Matching);
        await Assert.That(await File.ReadAllTextAsync(files.Props)).Contains("""<PackageVersion Include="Beta" Version="1.1.0" />""");
    }

    // The feed Write makes, held to 72 hours.
    static Task HoldTo72Hours(string directory) =>
        File.WriteAllTextAsync(
            Path.Combine(directory, "nuget.config"),
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources>
                 <clear />
                 <add key="local" value="{Path.Combine(directory, "feed")}" minPublishAgeHours="72" />
               </packageSources>
             </configuration>
             """);

    // Nothing picked, nothing written.
    [Test]
    public async Task Apply_NothingPicked()
    {
        using var directory = new TempDirectory();
        var files = await Write(directory);
        var before = await Read(files.All);

        var result = await PackageUpdater.Apply(directory, []);

        await Assert.That(result.Changes).IsEmpty();
        await Assert.That(await Read(files.All)).IsEquivalentTo(before, CollectionOrdering.Matching);
    }

    // Against nuget.org, where WindowsAzure.Storage is deprecated. Previewed, the migration renames
    // nothing, but names the csproj it would. Not picked, nothing changes. Picked, both are renamed,
    // to the alternative and version previewed.
    [Test]
    public async Task Migration_PreviewedThenApplied()
    {
        using var directory = new TempDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(directory, "nuget.config"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
              </packageSources>
            </configuration>
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "Sample.slnx"), "<Solution />");
        var props = Path.Combine(directory, "Directory.Packages.props");
        await File.WriteAllTextAsync(
            props,
            """
            <Project>
              <ItemGroup>
                <PackageVersion Include="WindowsAzure.Storage" Version="9.3.3" />
              </ItemGroup>
            </Project>
            """);
        var project = Path.Combine(directory, "Sample.csproj");
        await File.WriteAllTextAsync(
            project,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="WindowsAzure.Storage" />
              </ItemGroup>
            </Project>
            """);
        var files = new[]
        {
            props,
            project
        };
        var before = await Read(files);

        var preview = await PackageUpdater.Preview(directory);

        var migration = preview.Changes.Single();
        await Assert.That(migration.Kind).IsEqualTo(PackageChangeKind.Migration);
        await Assert.That(migration.Projects.Single()).IsEqualTo(project);
        await Assert.That(migration.Published).IsNotNull();
        await Assert.That(await Read(files)).IsEquivalentTo(before, CollectionOrdering.Matching);

        var notPicked = await PackageUpdater.Apply(directory, []);

        await Assert.That(notPicked.Changes).IsEmpty();
        await Assert.That(await Read(files)).IsEquivalentTo(before, CollectionOrdering.Matching);

        var picked = await PackageUpdater.Apply(directory, [migration]);

        var applied = picked.Changes.Single();
        await Assert.That(applied.Alternative).IsEqualTo(migration.Alternative);
        await Assert.That(applied.To).IsEqualTo(migration.To);
        await Assert.That(await File.ReadAllTextAsync(props)).Contains($"""<PackageVersion Include="{migration.Alternative}" Version="{migration.To}" />""");
        await Assert.That(await File.ReadAllTextAsync(project)).Contains($"""<PackageReference Include="{migration.Alternative}" />""");
    }

    record Files(string Props, string Project, string Manifest)
    {
        public string[] All => [Props, Project, Manifest];
    }

    static Task<string[]> Read(string[] paths) =>
        Task.WhenAll(paths.Select(_ => File.ReadAllTextAsync(_)));

    // A solution with Alpha and Beta central, a csproj with a VersionOverride of Gamma, and a tool
    // manifest with Delta.Tool, each a version behind in the feed.
    static async Task<Files> Write(string directory)
    {
        var feed = Path.Combine(directory, "feed");
        Directory.CreateDirectory(feed);
        var old = now.AddDays(-100);
        LocalFeed.WritePackage(feed, "Alpha", "1.0.0", old);
        LocalFeed.WritePackage(feed, "Alpha", "2.0.0", now.AddDays(-10));
        LocalFeed.WritePackage(feed, "Beta", "1.0.0", old);
        LocalFeed.WritePackage(feed, "Beta", "1.1.0", now.AddDays(-1));
        LocalFeed.WritePackage(feed, "Gamma", "1.0.0", old);
        LocalFeed.WritePackage(feed, "Gamma", "1.5.0", now.AddDays(-20));
        LocalFeed.WritePackage(feed, "Delta.Tool", "1.0.0", old);
        LocalFeed.WritePackage(feed, "Delta.Tool", "3.0.0", now.AddDays(-5));

        await File.WriteAllTextAsync(
            Path.Combine(directory, "nuget.config"),
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources>
                 <clear />
                 <add key="local" value="{feed}" />
               </packageSources>
             </configuration>
             """);
        await File.WriteAllTextAsync(Path.Combine(directory, "Sample.slnx"), "<Solution />");
        var props = Path.Combine(directory, "Directory.Packages.props");
        await File.WriteAllTextAsync(
            props,
            """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Alpha" Version="1.0.0" />
                <PackageVersion Include="Beta" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var project = Path.Combine(directory, "Sample.csproj");
        await File.WriteAllTextAsync(
            project,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Gamma" VersionOverride="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var config = Directory.CreateDirectory(Path.Combine(directory, ".config")).FullName;
        var manifest = Path.Combine(config, "dotnet-tools.json");
        await File.WriteAllTextAsync(
            manifest,
            """
            {
              "version": 1,
              "isRoot": true,
              "tools": {
                "Delta.Tool": {
                  "version": "1.0.0",
                  "commands": [
                    "delta"
                  ]
                }
              }
            }
            """);
        return new(props, project, manifest);
    }
}
