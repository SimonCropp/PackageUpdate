/// <summary>
/// A version found to move a package to, and the source it was found in, whose minPublishAgeHours it
/// was held to.
/// </summary>
record FoundVersion(IPackageSearchMetadata Metadata, PackageSource Source)
{
    public NuGetVersion Version => Metadata.Identity.Version;
}
