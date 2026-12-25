using System.Xml.Linq;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class InstalledAppsTests
{
    private static StartMenuEntry Shortcut(string name, string target) => new(name, name, target, null);

    [Fact]
    public void Only_real_programs_from_the_start_menu_can_be_chosen()
    {
        var apps = InstalledApps.FromEntries(
            [
                Shortcut("Word", @"C:\Office\WINWORD.EXE"),
                Shortcut("Uninstall Word", @"C:\Office\setup.exe"),
                Shortcut(".lnk", @"C:\Games\launcher.exe"),
                Shortcut("Read me", @"C:\Office\readme.txt"),
                Shortcut("Gone", @"C:\Gone\gone.exe"),
                new StartMenuEntry("A web page", "https://example.com", null, null)
            ],
            path => !path.Contains("Gone", StringComparison.Ordinal));

        Assert.Equal("Word", Assert.Single(apps).Name);
    }

    [Fact]
    public void One_program_with_several_shortcuts_is_listed_once_by_its_shortest_name()
    {
        var apps = InstalledApps.FromEntries(
            [Shortcut("Visual Studio Code (User)", @"C:\Code\Code.exe"), Shortcut("Code", @"C:\Code\Code.exe"), Shortcut("Anvil", @"C:\Anvil\anvil.exe")],
            _ => true);

        Assert.Equal(["Anvil", "Code"], apps.Select(app => app.Name));
    }

    [Fact]
    public void A_store_app_is_found_through_its_manifest()
    {
        var manifest = XDocument.Parse("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Applications>
                <Application Id="Helper" Executable="helper.exe" />
                <Application Id="App" Executable="app\main.exe" />
              </Applications>
            </Package>
            """);

        Assert.Equal(@"app\main.exe", InstalledApps.ManifestExecutable(manifest, "App"));
        Assert.Null(InstalledApps.ManifestExecutable(manifest, "Missing"));
    }
}
