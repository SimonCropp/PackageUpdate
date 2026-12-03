/// <summary>
/// The NuGetAudit settings of a solution, so the vulnerability warnings here leave out what NuGetAudit
/// leaves out of its NU1901-NU1904 warnings: everything when <c>NuGetAudit</c> is false, advisories below
/// <c>NuGetAuditLevel</c>, and the advisory urls of <c>NuGetAuditSuppress</c> items.
/// </summary>
/// <remarks>
/// Read from every project and MSBuild file under the Directory.Packages.props directory, and from the
/// Directory.Build.props and Directory.Build.targets above it. MSBuild evaluates these per project, but
/// here a central version is shared by every project, so the quietest setting found anywhere applies to
/// the whole solution: NuGetAudit false in any file turns warnings off, the highest NuGetAuditLevel wins,
/// and a suppression anywhere suppresses the advisory for every package. Conditions are not evaluated,
/// and a value that uses a property or item (<c>$(...)</c> or <c>@(...)</c>) is skipped, as is a
/// NuGetAuditLevel that is not low, moderate, high or critical.
/// </remarks>
class AuditSettings
{
    static string[] patterns = ["*.props", "*.targets", "*.csproj", "*.fsproj", "*.vbproj"];

    /// <summary>False when any file sets NuGetAudit to false.</summary>
    public bool Enabled { get; internal set; } = true;

    /// <summary>The lowest severity reported, as NuGet numbers them: 0 low, 1 moderate, 2 high, 3 critical.</summary>
    public int MinimumSeverity { get; internal set; }

    /// <summary>The advisory urls of NuGetAuditSuppress items, matched case-insensitively.</summary>
    public HashSet<string> Suppressions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static AuditSettings Read(string directory)
    {
        var settings = new AuditSettings();

        foreach (var file in FileSystem.FindMSBuildFiles(directory, patterns))
        {
            settings.AddFrom(file);
        }

        for (var parent = Directory.GetParent(directory); parent != null; parent = parent.Parent)
        {
            foreach (var name in (string[])["Directory.Build.props", "Directory.Build.targets"])
            {
                var file = Path.Combine(parent.FullName, name);
                if (File.Exists(file))
                {
                    settings.AddFrom(file);
                }
            }
        }

        return settings;
    }

    /// <summary>Whether an advisory of this severity and url is warned of.</summary>
    // An unknown severity (-1) is still reported, rather than dropped without a word, unless warnings are off
    public bool Reports(int severity, Uri advisoryUrl) =>
        Enabled &&
        (severity < 0 || severity >= MinimumSeverity) &&
        !Suppressions.Contains(advisoryUrl.OriginalString);

    internal void AddFrom(string file)
    {
        XDocument document;
        try
        {
            document = XDocument.Load(file);
        }
        // A file that cannot be read changes nothing. Restore or the build reports it
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var element in document.Descendants())
        {
            switch (element.Name.LocalName)
            {
                case "NuGetAuditSuppress":
                    AddSuppressions(element.Attribute("Include")?.Value);
                    break;
                case "NuGetAudit" when IsPropertyValue(element, out var value):
                    if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        Enabled = false;
                    }

                    break;
                case "NuGetAuditLevel" when IsPropertyValue(element, out var value):
                    var severity = ParseLevel(value);
                    if (severity > MinimumSeverity)
                    {
                        MinimumSeverity = severity.Value;
                    }

                    break;
            }
        }
    }

    // A property sits directly in a PropertyGroup. Its value is skipped when it uses another property
    static bool IsPropertyValue(XElement element, out string value)
    {
        value = element.Value.Trim();
        return element.Parent?.Name.LocalName == "PropertyGroup" &&
               !UsesProperty(value);
    }

    void AddSuppressions(string? include)
    {
        if (include == null)
        {
            return;
        }

        foreach (var url in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!UsesProperty(url))
            {
                Suppressions.Add(url);
            }
        }
    }

    static bool UsesProperty(string value) =>
        value.Contains("$(") ||
        value.Contains("@(");

    internal static int? ParseLevel(string value) =>
        value.ToLowerInvariant() switch
        {
            "low" => 0,
            "moderate" => 1,
            "high" => 2,
            "critical" => 3,
            _ => null
        };
}
