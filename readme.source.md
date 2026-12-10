# <img src="/src/icon.png" height="30px"> PackageUpdate

[![Build status](https://github.com/SimonCropp/PackageUpdate/actions/workflows/build.yml/badge.svg)](https://github.com/SimonCropp/PackageUpdate/actions/workflows/build.yml)
[![NuGet Status](https://img.shields.io/nuget/v/PackageUpdate.svg)](https://www.nuget.org/packages/PackageUpdate/)

A [dotnet tool](https://docs.microsoft.com/en-us/dotnet/core/tools/global-tools) that updates packages for all solutions in a directory.

**See [Milestones](../../milestones?state=closed) for release notes.**


## Requirements/Caveats

 * .net SDK 11 is required. https://dotnet.microsoft.com/en-us/download
 * Only solutions using [Central Package Management (CPM)](https://learn.microsoft.com/en-us/nuget/consume-packages/central-package-management) are supported.


## NuGet package

https://nuget.org/packages/PackageUpdate/


## Installation

Ensure [dotnet CLI is installed](https://docs.microsoft.com/en-us/dotnet/core/tools/).

Install [PackageUpdate](https://nuget.org/packages/PackageUpdate/)

```ps
dotnet tool install -g PackageUpdate
```

## Performance characteristics

73 seconds for the following scenario

 * 50 solutions
 * 2 NuGet sources
 * 384 nuget packages
 * Network (Mbps): 94 up / 35 down. 17ms ping



## Usage

```ps
packageupdate C:\Code\TargetDirectory
```

If no directory is passed the current directory will be used.


### Arguments


#### Target Directory

```ps
packageupdate C:\Code\TargetDirectory
```

```ps
packageupdate -t C:\Code\TargetDirectory
```

```ps
packageupdate --target-directory C:\Code\TargetDirectory
```


#### Package

The package name to update. If not specified, all packages will be updated.

```ps
packageupdate -p packageName
```

```ps
packageupdate --package packageName
```


#### Build

Build the solution after the update. A solution is only built when the update changed something

```ps
packageupdate -b
```

```ps
packageupdate --build
```


### Behavior

 * Recursively scan the target directory for `*.sln` and `*.slnx` files. `node_modules` and `.git` directories are not scanned.
 * Skip forked repositories, git worktrees, and any solution excluded via `PackageUpdateIgnores`.
 * For each remaining solution, parse the `Directory.Packages.props` beside it. Solutions without one are skipped.
 * Read the NuGet sources from the [nuget.config hierarchy](https://learn.microsoft.com/en-us/nuget/consume-packages/configuring-nuget-behavior#how-settings-are-applied).
 * For every `PackageVersion` that is not pinned, query those sources using the [NuGet client SDK](https://learn.microsoft.com/en-us/nuget/reference/nuget-client-sdk). A package whose current version is deprecated is migrated to its alternative. Every other package is moved to the highest listed version, where a stable version never moves to a pre-release.
 * Write `Directory.Packages.props` back, preserving the original newlines, indentation and comments.
 * In the `*.csproj` files under the solution, rename the `PackageReference` of any migrated package, and move every `VersionOverride` forward.
 * Warn of each [known vulnerability](#vulnerability-warnings) in the version a package or `VersionOverride` is left at, pinned ones included, unless `NuGetAudit`, `NuGetAuditLevel` or `NuGetAuditSuppress` leave it out.
 * Recursively scan the target directory for `dotnet-tools.json` manifests, and move every tool that is not pinned forward.
 * Optionally build each solution after it has been updated.
 * A solution or tool manifest that fails does not stop the rest. The exit code is 1 if any failed, otherwise 0. A failure is anything logged as an error, such as a solution without a `Directory.Packages.props`, a `Directory.Packages.props` or csproj that is not valid XML, a source that could not be reached, or a build that failed. A `dotnet-tools.json` that is not valid JSON is only a warning.


## PackageUpdateIgnores

When processing multiple directories, it is sometimes desirable to "always ignore" certain directories. This can be done by adding a `PackageUpdateIgnores` environment variable:

```
setx PackageUpdateIgnores "AspNetCore,EntityFrameworkCore"
```

The value is comma separated.


## Fork Skipping

When scanning a parent directory that contains multiple repositories, forked repositories are automatically skipped. A repository is detected as a fork if it has a git remote named `upstream` in its `.git/config`.

To update a forked repository, target its directory directly:

```ps
packageupdate C:\Code\MyForkedRepo
```

This ensures forks are only updated intentionally, preventing unexpected changes to repositories you don't own.

A caller of PackageUpdateLib that updates several directories together can pass `alwaysSkipForksAndWorktrees: true` to `PackageUpdater.Run`. A fork is then skipped even when the directory is in it, since being one of several directories is not targeting it on its own.


## Worktree Skipping

Linked git worktrees (created by `git worktree add`, or by tools such as Claude Code under `.claude/worktrees`) are also skipped when found by scanning a directory above them. A worktree is a second checkout of a repository, usually on a branch with work in progress, so updating it duplicates the update to the main checkout and leaves changes on that branch. A worktree is detected by its `.git` being a file that points into `.git/worktrees`. Submodules, whose `.git` file points into `.git/modules`, are not skipped.

To update a worktree, target its directory directly:

```ps
packageupdate C:\Code\MyRepo\.claude\worktrees\my-feature
```

As with forks, a caller of PackageUpdateLib that passes `alwaysSkipForksAndWorktrees: true` to `PackageUpdater.Run` has a worktree skipped even when the directory is in it.


## Preview and apply

A caller of PackageUpdateLib can show what an update would change before making any of it, and make only what is picked:

 * `PackageUpdater.Preview` finds what `PackageUpdater.Run` would change, writing nothing. It takes the same directory, package filter, progress, logger and `alwaysSkipForksAndWorktrees`, and returns an `UpdateResult` whose changes have not been written. Each change's `Published` is when the version it moves to was published, as its source says, and its `MinPublishAge` the [minimum publish age](#minimum-package-publication-age) nuget.config held that version to: the `minPublishAgeHours` of the source it was found in, zero where the package is exempt via `minPublishAgeExceptions`, and null where nuget.config sets neither. So a caller can hold back a version that hasn't reached a minimum publish age of its own where nuget.config sets none.
 * Where nuget.config's minimum publish age holds back a version newer than `Run` would move to, from every source that has it, `Preview` offers that version instead, so a person can pick it knowingly. Its `MinPublishAge` is the `minPublishAgeHours` of the first source that has it, which its `Published` hasn't reached, or is unknown. A caller holds it back by starting it unpicked. One older that has reached it, which `Run` would move to, is not offered as well.
 * `PackageUpdater.Apply` makes the changes passed to it, as `Preview` returned them, each to the version `Preview` found, even where a newer one has been published since, and even where a source's minimum publish age holds it back, as it was picked. A package or tool is changed only where one of them is of the same kind, in the same file, from the version it is at now, so one changed by hand since the preview is left as it is. The rest are left alone, though still checked for vulnerabilities. With `build`, each solution whose packages changed is built.

```cs
var preview = await PackageUpdater.Preview(directory);
// nuget.config's minimum publish age where it sets one, otherwise 7 days
var picked = preview.Changes
    .Where(_ => HasReached(_, _.MinPublishAge ?? TimeSpan.FromDays(7)))
    .ToList();
var result = await PackageUpdater.Apply(directory, picked);

// Unknown publish dates never have
static bool HasReached(PackageChange change, TimeSpan age) =>
    age <= TimeSpan.Zero ||
    DateTimeOffset.UtcNow - change.Published >= age;
```


## Add to Windows Explorer

Use [context-menu.reg](/src/context-menu.reg) to add PackageUpdate to the Windows Explorer context menu.

snippet: context-menu.reg


## Authenticated feed

To use authenticated feed, add the [packageSourceCredentials](https://docs.microsoft.com/en-us/nuget/reference/nuget-config-file#packagesourcecredentials) to the global nuget config:

```xml
<packageSourceCredentials>
<feedName>
    <add key="Username" value="username" />
    <add key="ClearTextPassword" value="api key" />
</feedName>
</packageSourceCredentials>
```


## Minimum package publication age

Sources can define a minimum publish age via the `minPublishAgeHours` attribute in `nuget.config`. Versions published more recently than that are not selected from that source. If no newer version is old enough, the package stays at its current version. [Preview](#preview-and-apply) offers such a version all the same, for a person to pick knowingly.

This follows the NuGet [minimum package publish age](https://learn.microsoft.com/nuget/consume-packages/minimum-package-publish-age) feature (NuGet 8.0, .NET SDK 11.0.100), and the settings are read with NuGet's own configuration API:

 * The value must be a whole number of hours. Any other value fails the solution, the same as restore.
 * Each source is judged on its own: a version old enough on any one source can be selected. Use [Package Source Mapping](#package-source-mapping) to stop a source with no minimum publish age supplying a package that should only come from one with a minimum publish age.
 * A version with no publish date is not selected from a source with a minimum publish age, since its age cannot be checked. NuGet reports an error in this case. PackageUpdate skips that version and logs why.

```xml
<packageSources>
  <add key="nuget.org" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="24" />
</packageSources>
```

This can be set via the CLI (.NET 11 SDK):

```
dotnet nuget update source nuget.org --min-publish-age-hours 24
```

Packages can be exempted from the minimum publish age, on every source, with `minPublishAgeExceptions`. Patterns use the [Package Source Mapping pattern syntax](https://learn.microsoft.com/nuget/consume-packages/package-source-mapping#package-pattern-syntax) and are case-insensitive. The closest `nuget.config` that has the section replaces any inherited list, so an empty section removes inherited exceptions.

```xml
<minPublishAgeExceptions>
  <package pattern="Contoso.*" />
</minPublishAgeExceptions>
```


## Package Source Mapping

When `nuget.config` has a [`packageSourceMapping`](https://learn.microsoft.com/nuget/consume-packages/package-source-mapping) section, each package and tool is looked up only in the sources it is mapped to, the same as restore. So a version is never taken from a source that restore would not use.

```xml
<packageSources>
  <clear />
  <add key="nuget.org" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="72" />
  <add key="contoso" value="https://contoso.test/nuget/v3/index.json" />
</packageSources>
<packageSourceMapping>
  <packageSource key="nuget.org">
    <package pattern="*" />
  </packageSource>
  <packageSource key="contoso">
    <package pattern="Contoso.*" />
  </packageSource>
</packageSourceMapping>
```

Here `Contoso.*` packages come only from `contoso`, with no minimum publish age. Every other package comes only from nuget.org, so it waits 72 hours even if `contoso` has a newer version.

A package or tool that is mapped to no source is not updated, and is reported as a warning, since restore cannot find it either.


## Vulnerability Warnings

After updating, the version each `PackageVersion` and `VersionOverride` is left at is checked for known vulnerabilities. Each advisory is logged as a warning, and returned as a `Vulnerable` problem with its `AdvisoryUrl`:

```
Package Newtonsoft.Json 12.0.3 has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr
```

A warning means even the latest version is vulnerable, or the package could not be moved past the vulnerable version. It does not fail the solution or change the exit code.

The [NuGetAudit settings](https://learn.microsoft.com/nuget/concepts/auditing-packages#configuring-nuget-audit) are respected, so what NuGetAudit does not report is not reported here either:

 * `<NuGetAudit>false</NuGetAudit>` turns the warnings off.
 * `<NuGetAuditLevel>` (`low`, `moderate`, `high` or `critical`) leaves out advisories below that severity.
 * [NuGetAuditSuppress](https://learn.microsoft.com/nuget/concepts/auditing-packages#excluding-advisories) leaves out an advisory:

```xml
<PropertyGroup>
  <NuGetAuditLevel>moderate</NuGetAuditLevel>
</PropertyGroup>
<ItemGroup>
  <NuGetAuditSuppress Include="https://github.com/advisories/GHSA-5crp-9r3c-p9vr" />
</ItemGroup>
```

 * The settings are read from every `*.props`, `*.targets` and project file under the `Directory.Packages.props` directory, and from any `Directory.Build.props` or `Directory.Build.targets` above it.
 * MSBuild applies a setting in a project file only to that project, but a central version is shared by every project, so the quietest setting found anywhere applies to the whole solution: `NuGetAudit` false in any file turns the warnings off, the highest `NuGetAuditLevel` wins, and a suppression anywhere applies to every package. Conditions are not evaluated, and a value that uses a property or item is ignored.
 * Vulnerability data comes from the package metadata of the source the version was found on. nuget.org includes it. Other feeds may not, and `auditSources` is not used.
 * Pinned packages and `VersionOverride`s are checked too, at their pinned version, though never updated. Dotnet tools are not checked.


## Package Version Pinning


### Overview

prevent specific packages from being automatically updated by adding the `Pinned="true"` attribute to package entries in the `Directory.Packages.props` file. The value is case-insensitive, like other MSBuild booleans, so `Pinned="True"` also pins.


### Usage


#### Pin a Single Package

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="System.ValueTuple" Version="4.5.0" Pinned="true" />
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
```

In this example:

- `System.ValueTuple` will remain at version `4.5.0` and will **not** be updated
- `Newtonsoft.Json` will be updated to the latest version when running the updater


#### Pin Multiple Packages

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="System.ValueTuple" Version="4.5.0" Pinned="true" />
    <PackageVersion Include="Microsoft.AspNetCore.App" Version="6.0.0" Pinned="true" />
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
```


#### Document Why a Package is Pinned

It's good practice to add comments explaining why a package is pinned:

```xml
<Project>
  <ItemGroup>
    <!-- Pinned: v4.6+ breaks compatibility with .NET Framework 4.6.1 -->
    <PackageVersion Include="System.ValueTuple" Version="4.5.0" Pinned="true" />
    
    <!-- Pinned: Newer versions require EF Core migration -->
    <PackageVersion Include="Microsoft.EntityFrameworkCore" Version="6.0.10" Pinned="true" />
    
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
```


### Behavior


#### When Running Update All Packages

```bash
dotnet run -- update
```

- All packages **without** `Pinned="true"` will be checked for updates
- Pinned packages are not updated, only [checked for vulnerabilities](#vulnerability-warnings)


#### When Running Update Specific Package

```bash
dotnet run -- update --package System.ValueTuple
```

- Even when explicitly targeting a pinned package, it will **not** be updated, only checked for vulnerabilities
- The pin is always respected, regardless of how the updater is invoked


### Common Use Cases


#### 1. Breaking Changes

Pin packages when newer versions introduce breaking changes you're not ready to handle:

```xml
<PackageVersion Include="AutoMapper" Version="10.1.1" Pinned="true" />
```


#### 2. Framework Constraints

Pin packages that have specific framework version requirements:

```xml
<!-- Required for .NET Framework 4.7.2 compatibility -->
<PackageVersion Include="System.Memory" Version="4.5.4" Pinned="true" />
```


#### 3. Security Fixes

Pin to a specific patched version while waiting for a proper migration:

```xml
<!-- Pinned to security patch - v8.x requires major refactoring -->
<PackageVersion Include="IdentityServer4" Version="4.1.2" Pinned="true" />
```


#### 4. Performance Regressions

Pin when a newer version causes performance issues:

```xml
<!-- v6.x has known performance regression in our scenario -->
<PackageVersion Include="Dapper" Version="2.0.123" Pinned="true" />
```


#### 5. Vendor Dependencies

Pin packages that must match versions used by third-party SDKs:

```xml
<!-- Must match version used by Acme.ThirdPartySDK -->
<PackageVersion Include="Newtonsoft.Json" Version="12.0.3" Pinned="true" />
```


### Unpinning a Package

To allow a package to be updated again, remove the `Pinned="true"` attribute:

```xml
<!-- Before -->
<PackageVersion Include="System.ValueTuple" Version="4.5.0" Pinned="true" />

<!-- After -->
<PackageVersion Include="System.ValueTuple" Version="4.5.0" />
```

The next time you run the updater, it will update to the latest version.


### Technical Details

- The `Pinned` attribute is a custom attribute used by this updater tool
- It has no effect on NuGet's normal package resolution
- The attribute follows MSBuild conventions (similar to how `Pinned` works in project files)
- Comments and formatting around pinned packages are preserved during updates


## Version Overrides


### Overview

Under Central Package Management, a project can reference a different version than the one declared centrally in `Directory.Packages.props` by adding a [`VersionOverride`](https://learn.microsoft.com/en-us/nuget/consume-packages/central-package-management#overriding-package-versions) attribute to its `PackageReference`.

PackageUpdate keeps these overrides up to date, independently of the central version. Each override is updated using the same rule applied to central versions:

- A stable override is only moved to a newer stable version.
- A pre-release override also considers pre-release versions.


### Example

A common use case is keeping the packable projects on the **stable** version of a dependency, while a test project tracks its **pre-release**.

`Directory.Packages.props` stays on the stable:

```xml
<PackageVersion Include="Verify.XunitV3" Version="31.25.0" />
```

`Tests/Tests.csproj` tracks the pre-release:

```xml
<PackageReference Include="Verify.XunitV3" VersionOverride="32.0.0-beta.1" />
```

When a newer pre-release is published, only the override in the test project is advanced; the central stable entry is left untouched.

Overrides that point at a stable version work the same way, and are moved to newer stable versions:

```xml
<PackageReference Include="Newtonsoft.Json" VersionOverride="13.0.1" />
```


### Behavior

- `VersionOverride` entries are updated in all `*.csproj` files under each solution directory.
- A `VersionOverride` is only skipped when the `PackageReference` itself has `Pinned="true"`. Pinning the central `PackageVersion` does not pin the override, so the deployed projects can stay fixed while a test project keeps floating.
- The `--package` filter also applies to override updates.


## Dotnet Tools


### Overview

[Local dotnet tools](https://learn.microsoft.com/en-us/dotnet/core/tools/global-tools#install-a-local-tool) are declared in a `dotnet-tools.json` manifest. PackageUpdate updates the version of every tool in every manifest found under the target directory.

Manifests are discovered independently of solutions, since `.config/dotnet-tools.json` usually sits at the root of a repository while the solution sits in a sub directory. Both `.config/dotnet-tools.json` and a `dotnet-tools.json` beside the solution are supported.


### Example

**Before:**

```json
{
  "version": 1,
  "isRoot": true,
  "tools": {
    "dotnet-ef": {
      "version": "8.0.0",
      "commands": [
        "dotnet-ef"
      ]
    }
  }
}
```

**After running `packageupdate`:**

```json
{
  "version": 1,
  "isRoot": true,
  "tools": {
    "dotnet-ef": {
      "version": "10.0.10",
      "commands": [
        "dotnet-ef"
      ]
    }
  }
}
```

Console output:

```
Updated tool dotnet-ef: 8.0.0 -> 10.0.10
```


### Pinning a Tool

Add `"pinned": true` to prevent a tool from being updated:

```json
"dotnet-ef": {
  "version": "8.0.0",
  "commands": [
    "dotnet-ef"
  ],
  "pinned": true
}
```

The dotnet CLI ignores the extra property, so `dotnet tool restore` and `dotnet tool list` continue to work.


### Behavior

 * Version selection follows the same rule as central package versions: a stable version only moves to a newer stable, a pre-release also considers pre-releases.
 * The `--package` filter also applies to tools, matched against the tool package id.
 * Only the version value is rewritten. The rest of the manifest, including indentation, property order and trailing newline, is left byte for byte identical.
 * A manifest that cannot be parsed is logged as a warning and left unchanged.


## Automatic Package Migration


### Overview

PackageUpdate automatically detects and migrates deprecated NuGet packages to their recommended alternatives. When a package is marked as deprecated on NuGet.org with an alternative package specified, the tool will automatically replace it during updates.


### How It Works

When updating packages, PackageUpdate:

1. Checks if the **current version** of each package is marked as deprecated
2. If an alternative package is specified in the deprecation metadata:
   - Verifies the alternative package exists in configured NuGet sources
   - Checks that the alternative doesn't already exist in `Directory.Packages.props`
   - Replaces the package reference with the alternative
   - Sets the version to the latest available version of the alternative
3. Logs the migration with the deprecation reason


### Example Migration

**Before:**

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="WindowsAzure.Storage" Version="9.3.3" />
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
```

**After running `packageupdate`:**

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="Azure.Storage.Common" Version="12.26.0" />
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
```

Console output:

```
Migrated WindowsAzure.Storage -> Azure.Storage.Common (Version: 12.26.0) [Deprecated: Legacy]
Updated Newtonsoft.Json: 13.0.1 -> 13.0.3
```


### Migration Behavior


#### Automatic by Default

Migrations happen automatically without requiring any flags or configuration. The tool detects deprecated packages and migrates them seamlessly.


#### Pinned Packages Are Never Migrated

If a package is pinned, it will not be migrated even if it's deprecated:

```xml
<PackageVersion Include="WindowsAzure.Storage" Version="9.3.3" Pinned="true" />
```

This package will remain unchanged.


#### When Alternative Already Exists

If the alternative package already exists in `Directory.Packages.props`, the migration is skipped:

```xml
<Project>
  <ItemGroup>
    <PackageVersion Include="WindowsAzure.Storage" Version="9.3.3" />
    <PackageVersion Include="Azure.Storage.Common" Version="12.0.0" />
  </ItemGroup>
</Project>
```

Output:

```
Package WindowsAzure.Storage is deprecated with alternative Azure.Storage.Common, but alternative already exists
```

Both packages remain in the file, and only `Azure.Storage.Common` gets updated to the latest version.


#### When No Alternative is Available

If a package is deprecated but has no alternative specified, the tool logs a warning and continues with normal version update:

```
Package SomeDeprecatedPackage is deprecated but has no alternative. Reasons: Legacy
```


#### Current Version Check

The tool only migrates if the **current** version you're using is deprecated. If you're on an older, non-deprecated version, and only newer versions are deprecated, no migration occurs. This prevents unnecessary migrations when you're deliberately staying on an older version.


#### Specific Package Flag

The migration feature works with the `--package` flag:

```bash
packageupdate --package WindowsAzure.Storage
```

If `WindowsAzure.Storage` is deprecated with an alternative, it will be migrated automatically.


### Common Scenarios


#### Scenario 1: Microsoft Azure SDK Packages

Many older Azure SDK packages have been deprecated in favor of the new Azure SDK:

- `WindowsAzure.Storage` → `Azure.Storage.Common` or `Azure.Storage.Blobs`
- `Microsoft.Azure.Storage.Blob` → `Azure.Storage.Blobs`
- `Microsoft.Azure.DocumentDB` → `Microsoft.Azure.Cosmos`

These migrations happen automatically when you run `packageupdate`.


#### Scenario 2: Preventing Migration

If you want to prevent migration of a deprecated package (e.g., you're not ready to migrate yet), pin the package:

```xml
<!-- Pinned: Not ready to migrate to Azure.Storage.Blobs yet -->
<PackageVersion Include="WindowsAzure.Storage" Version="9.3.3" Pinned="true" />
```


#### Scenario 3: Manual Review After Migration

After automatic migration, you may want to:

1. Review the changes in `Directory.Packages.props`
2. Update your code to use the new package's API (if breaking changes exist)
3. Test thoroughly before committing

The migration updates the package reference but doesn't modify your source code.


### Logging


#### Successful Migration

```
Migrated WindowsAzure.Storage -> Azure.Storage.Common (Version: 12.26.0) [Deprecated: Legacy]
```


#### Migration Skipped (Alternative Exists)

```
Package WindowsAzure.Storage is deprecated with alternative Azure.Storage.Common, but alternative already exists
```


#### Migration Skipped (No Alternative)

```
Package MyOldPackage is deprecated but has no alternative. Reasons: Legacy, Critical Bugs
```


#### Migration Skipped (Alternative Not Found)

```
Package OldPackage is deprecated with alternative NewPackage, but alternative not found in sources
```


### Technical Details

- Migration uses NuGet's official deprecation metadata API (`PackageDeprecationMetadata`)
- The `AlternatePackage` information comes directly from package authors via NuGet.org
- File formatting, comments, and XML structure are preserved during migration
- Migrations are logged distinctly from version updates for clarity


## Icon

[Update](https://thenounproject.com/search/?q=update&i=2060555) by [Andy Miranda](https://thenounproject.com/andylontuan88) from [The Noun Project](https://thenounproject.com/).
