using System.Xml.Linq;
using Muesli.Windows.ComputerUse;

namespace Muesli.Windows.Services;

public sealed record StartMenuEntry(string Name, string AppUserModelId, string? ShortcutTarget, string? PackageFolder);

public static class InstalledApps
{
    private const string NamelessShortcut = ".lnk";
    private const string LinkTarget = "System.Link.TargetParsingPath";
    private const string PackageFolder = "System.AppUserModel.PackageInstallPath";

    public static IReadOnlyList<DictationApp> Find() => FromEntries(Sta.Run(StartMenu), File.Exists);

    public static IReadOnlyList<DictationApp> FromEntries(IEnumerable<StartMenuEntry> entries, Func<string, bool> exists) =>
        entries
            .Where(entry => entry.Name != NamelessShortcut && !entry.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
            .Select(entry => (entry.Name, Path: Executable(entry)))
            .Where(entry => entry.Path is { } path && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exists(path))
            .Select(entry => DictationApps.FromExecutable(entry.Path, entry.Name, null))
            .OfType<DictationApp>()
            .Where(app => !app.Id.EndsWith("_proxy", StringComparison.Ordinal))
            .GroupBy(app => app.Id, StringComparer.Ordinal)
            .Select(group => group.MinBy(app => app.Name.Length)!)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public static string? ManifestExecutable(XDocument manifest, string applicationId) =>
        manifest.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "Application" && (string?)element.Attribute("Id") == applicationId)
            ?.Attribute("Executable")?.Value;

    private static string? Executable(StartMenuEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.ShortcutTarget)) return entry.ShortcutTarget;
        if (string.IsNullOrWhiteSpace(entry.PackageFolder) || entry.AppUserModelId.Split('!') is not [_, var applicationId]) return null;
        try
        {
            var manifest = XDocument.Load(Path.Combine(entry.PackageFolder, "AppxManifest.xml"));
            return ManifestExecutable(manifest, applicationId) is { } relative ? Path.Combine(entry.PackageFolder, relative) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static IReadOnlyList<StartMenuEntry> StartMenu()
    {
        var entries = new List<StartMenuEntry>();
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        foreach (var item in shell.NameSpace("shell:AppsFolder").Items())
            entries.Add(new StartMenuEntry((string)item.Name, (string)item.Path,
                item.ExtendedProperty(LinkTarget) as string, item.ExtendedProperty(PackageFolder) as string));
        return entries;
    }
}
