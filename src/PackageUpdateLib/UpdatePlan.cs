/// <summary>
/// What an update writes: the latest version of every package, as
/// <see cref="PackageUpdater.Run(string, string?, bool)"/> does; nothing, as
/// <see cref="PackageUpdater.Preview"/> does, though it finds the same changes, and those to a newer
/// version a source's minimum publish age holds back; or only the changes picked from a preview, each
/// to the version the preview found, as <see cref="PackageUpdater.Apply"/> does.
/// </summary>
sealed class UpdatePlan
{
    // Null for every package to move to its latest version
    List<PackageChange>? picked;

    UpdatePlan(bool writes, bool holdsBack, List<PackageChange>? picked)
    {
        Writes = writes;
        HoldsBack = holdsBack;
        this.picked = picked;
    }

    public static UpdatePlan Latest { get; } = new(true, true, null);

    public static UpdatePlan Preview { get; } = new(false, false, null);

    public static UpdatePlan Picked(IEnumerable<PackageChange> changes) =>
        new(true, false, [.. changes]);

    /// <summary>Whether files are written. False for a preview, which only says what would change.</summary>
    public bool Writes { get; }

    /// <summary>
    /// Whether a version that hasn't reached its source's minimum publish age is left out, as it is
    /// by an update. A preview offers it all the same, for a person to pick knowingly, and a version
    /// picked is moved to whatever its age.
    /// </summary>
    public bool HoldsBack { get; }

    /// <summary>Whether only the picked changes are made, rather than every package moving to its latest.</summary>
    public bool IsPicked => picked != null;

    /// <summary>
    /// The change picked for a package in a file, of that kind, from the version it is at now. Null
    /// when none was, or when the file has moved on from the version the preview found.
    /// </summary>
    public PackageChange? Find(PackageChangeKind kind, string file, string package, NuGetVersion current) =>
        picked?.FirstOrDefault(_ => _.Kind == kind &&
                                    _.From == current &&
                                    string.Equals(_.Package, package, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(_.File, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a change of that kind may be made to a package: always, but where only picked changes
    /// are made, only when one was picked.
    /// </summary>
    public bool Allows(PackageChangeKind kind, string file, string package, NuGetVersion current) =>
        !IsPicked ||
        Find(kind, file, package, current) != null;
}
