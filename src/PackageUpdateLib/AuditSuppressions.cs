/// <summary>
/// The advisory urls suppressed by <c>NuGetAuditSuppress</c> items, which NuGetAudit leaves out of its
/// NU1901-NU1904 warnings, so the vulnerability warnings here leave them out too.
/// </summary>
/// <remarks>
/// Read from every project and MSBuild file under the Directory.Packages.props directory, and from the
/// Directory.Build.props and Directory.Build.targets above it. MSBuild evaluates the items per project,
/// but here one suppression anywhere suppresses the advisory for every package, since a central version
/// is shared by every project. Conditions are not evaluated, and an Include that uses a property or item
/// (<c>$(...)</c> or <c>@(...)</c>) is skipped.
/// </remarks>
static class AuditSuppressions
{
    static string[] patterns = ["*.props", "*.targets", "*.csproj", "*.fsproj", "*.vbproj"];

    public static HashSet<string> Read(string directory)
    {
        var suppressions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in FileSystem.FindMSBuildFiles(directory, patterns))
        {
            AddFrom(file, suppressions);
        }

        for (var parent = Directory.GetParent(directory); parent != null; parent = parent.Parent)
        {
            foreach (var name in (string[])["Directory.Build.props", "Directory.Build.targets"])
            {
                var file = Path.Combine(parent.FullName, name);
                if (File.Exists(file))
                {
                    AddFrom(file, suppressions);
                }
            }
        }

        return suppressions;
    }

    internal static void AddFrom(string file, HashSet<string> suppressions)
    {
        XDocument document;
        try
        {
            document = XDocument.Load(file);
        }
        // A file that cannot be read suppresses nothing. Restore or the build reports it
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        var includes = document
            .Descendants()
            .Where(_ => _.Name.LocalName == "NuGetAuditSuppress")
            .Select(_ => _.Attribute("Include")?.Value);

        foreach (var include in includes)
        {
            if (include == null)
            {
                continue;
            }

            foreach (var url in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (url.Contains("$(") ||
                    url.Contains("@("))
                {
                    continue;
                }

                suppressions.Add(url);
            }
        }
    }
}
