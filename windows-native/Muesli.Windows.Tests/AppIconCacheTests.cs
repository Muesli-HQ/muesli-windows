using System.Xml.Linq;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>The icons kept for the apps dictations are pasted into.</summary>
public sealed class AppIconCacheTests
{
    [Fact]
    public void A_store_logo_prefers_the_unplated_variant_nearest_the_row_size()
    {
        string[] files =
        [
            @"C:\pkg\Assets\AppList.png",
            @"C:\pkg\Assets\AppList.scale-200.png",
            @"C:\pkg\Assets\AppList.targetsize-24_altform-unplated.png",
            @"C:\pkg\Assets\AppList.targetsize-48.png",
            @"C:\pkg\Assets\AppList.targetsize-48_altform-unplated.png",
            @"C:\pkg\Assets\AppList.targetsize-48_altform-lightunplated.png",
            @"C:\pkg\Assets\AppList.targetsize-256_altform-unplated.png",
            @"C:\pkg\Assets\AppList.targetsize-48_contrast-black.png",
            @"C:\pkg\Assets\AppListWide.targetsize-48.png",
        ];

        Assert.Equal(@"C:\pkg\Assets\AppList.targetsize-48_altform-unplated.png",
            AppIconCache.PickPackageLogo(files, "AppList.png", 48));
    }

    [Fact]
    public void A_store_logo_falls_back_to_a_scale_then_the_plain_file_and_never_to_high_contrast()
    {
        Assert.Equal(@"C:\a\Logo.scale-200.png", AppIconCache.PickPackageLogo(
            [@"C:\a\Logo.png", @"C:\a\Logo.scale-100.png", @"C:\a\Logo.scale-200.png"], "Logo.png", 48));
        Assert.Equal(@"C:\a\Logo.png", AppIconCache.PickPackageLogo([@"C:\a\Logo.png"], "Logo.png", 48));
        Assert.Null(AppIconCache.PickPackageLogo([@"C:\a\Logo.scale-200_contrast-white.png"], "Logo.png", 48));
    }

    [Fact]
    public void The_manifest_logo_is_the_one_of_the_application_that_was_pasted_into()
    {
        var manifest = XDocument.Parse("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
              <Applications>
                <Application Id="Helper" Executable="helper.exe">
                  <uap:VisualElements Square44x44Logo="Assets/Helper.png" />
                </Application>
                <Application Id="App" Executable="App\Main.exe">
                  <uap:VisualElements Square44x44Logo="Assets/Main.png" />
                </Application>
              </Applications>
            </Package>
            """);

        Assert.Equal(Path.Combine("Assets", "Main.png"), AppIconCache.ManifestLogo(manifest, @"app\main.exe"));
        Assert.Equal(Path.Combine("Assets", "Helper.png"), AppIconCache.ManifestLogo(manifest, "other.exe"));
    }

    [Fact]
    public void Only_a_plain_app_id_names_an_icon_file()
    {
        var cache = new AppIconCache(@"C:\profile\app-icons");

        Assert.Equal(@"C:\profile\app-icons\slack.png", cache.PathFor("slack"));
        Assert.Null(cache.PathFor(null));
        Assert.Null(cache.PathFor("Slack"));
        Assert.Null(cache.PathFor(@"..\settings"));
        Assert.Null(cache.PathFor(".."));
    }

    [Fact]
    public void An_executable_icon_is_saved_once_as_a_png()
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Assert.True(File.Exists(explorer));
        using var directory = new TestDirectory();
        var cache = new AppIconCache(directory.File("app-icons"));
        var app = DictationApps.FromExecutable(explorer, "Windows Explorer", null)!;

        Assert.True(cache.Save(app));
        var saved = File.ReadAllBytes(cache.PathFor("explorer")!);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], saved[..4]);
        Assert.False(cache.Save(app));
        Assert.Empty(Directory.GetFiles(directory.File("app-icons"), "*.tmp"));
    }

    [Fact]
    public void A_store_app_keeps_its_package_logo_once_even_when_the_logo_file_is_old()
    {
        using var directory = new TestDirectory();
        var package = directory.File("WhatsApp_1.0_x64");
        Directory.CreateDirectory(Path.Combine(package, "Assets"));
        File.WriteAllText(Path.Combine(package, "AppxManifest.xml"), """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
              <Applications>
                <Application Id="App" Executable="WhatsApp.exe">
                  <uap:VisualElements Square44x44Logo="Assets\AppList.png" />
                </Application>
              </Applications>
            </Package>
            """);
        var executable = Path.Combine(package, "WhatsApp.exe");
        File.WriteAllBytes(executable, []);
        var logo = Path.Combine(package, "Assets", "AppList.targetsize-48_altform-unplated.png");
        File.WriteAllBytes(logo, [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3]);
        File.SetLastWriteTimeUtc(logo, DateTime.UtcNow.AddYears(-1));
        var cache = new AppIconCache(directory.File("app-icons"));
        var app = new DictationApp("whatsapp", "WhatsApp", executable);

        Assert.True(cache.Save(app));
        Assert.Equal(File.ReadAllBytes(logo), File.ReadAllBytes(cache.PathFor("whatsapp")!));
        Assert.False(cache.Save(app));
    }

    [Fact]
    public void A_packaged_desktop_app_deep_in_its_vfs_layout_still_uses_its_package_logo()
    {
        using var directory = new TestDirectory();
        var package = directory.File("Vendor.Product_1.0_x64");
        var program = Path.Combine(package, "VFS", "ProgramFilesX64", "Vendor", "Product");
        Directory.CreateDirectory(program);
        Directory.CreateDirectory(Path.Combine(package, "Assets"));
        File.WriteAllText(Path.Combine(package, "AppxManifest.xml"), """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
              <Applications>
                <Application Id="App" Executable="VFS\ProgramFilesX64\Vendor\Product\Product.exe">
                  <uap:VisualElements Square44x44Logo="Assets\Square44x44Logo.png" />
                </Application>
              </Applications>
            </Package>
            """);
        var executable = Path.Combine(program, "Product.exe");
        File.WriteAllBytes(executable, []);
        var logo = Path.Combine(package, "Assets", "Square44x44Logo.targetsize-48.png");
        File.WriteAllBytes(logo, [0x89, (byte)'P', (byte)'N', (byte)'G', 9]);
        var cache = new AppIconCache(directory.File("app-icons"));

        Assert.True(cache.Save(new DictationApp("product", "Product", executable)));
        Assert.Equal(File.ReadAllBytes(logo), File.ReadAllBytes(cache.PathFor("product")!));
    }

    [Fact]
    public void Pruning_deletes_only_icons_no_dictation_names_and_leaves_icons_being_written()
    {
        using var directory = new TestDirectory();
        var icons = directory.File("app-icons");
        Directory.CreateDirectory(icons);
        foreach (var name in new[] { "slack.png", "chrome.png", "notepad.png", "code.png.1a2b3c4d.tmp" })
            File.WriteAllBytes(Path.Combine(icons, name), [1]);
        var cache = new AppIconCache(icons);

        Assert.Equal(2, cache.Prune(() => ["slack", null, "code"]));

        Assert.Equal(
            ["code.png.1a2b3c4d.tmp", "slack.png"],
            Directory.GetFiles(icons).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(0, new AppIconCache(directory.File("never-created")).Prune(() => []));
    }

    [Fact]
    public void Abandoned_temporary_icons_are_deleted_and_fresh_ones_are_left_to_their_writer()
    {
        using var directory = new TestDirectory();
        var icons = directory.File("app-icons");
        Directory.CreateDirectory(icons);
        var abandoned = Path.Combine(icons, "slack.png.1a2b3c4d.tmp");
        var writing = Path.Combine(icons, "code.png.5e6f7a8b.tmp");
        File.WriteAllBytes(abandoned, [1]);
        File.WriteAllBytes(writing, [1]);
        File.WriteAllBytes(Path.Combine(icons, "slack.png"), [1]);
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddMinutes(-5));
        var cache = new AppIconCache(icons);

        // A deletion's pruning takes abandoned temporaries along with unused icons.
        Assert.Equal(0, cache.Prune(() => ["slack"]));
        Assert.False(File.Exists(abandoned));
        Assert.True(File.Exists(writing));
        Assert.True(File.Exists(Path.Combine(icons, "slack.png")));

        // At startup nothing can be writing, so every temporary goes.
        Assert.Equal(1, cache.DeleteAbandonedTemporaryFiles(TimeSpan.Zero));
        Assert.False(File.Exists(writing));
    }

    [Fact]
    public void An_icon_is_not_kept_for_an_app_whose_dictation_was_deleted_while_it_was_read()
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var directory = new TestDirectory();
        var stillUsed = false;
        var cache = new AppIconCache(directory.File("app-icons"), _ => stillUsed);
        var app = DictationApps.FromExecutable(explorer, "Windows Explorer", null)!;

        Assert.False(cache.Save(app));
        Assert.Empty(Directory.GetFiles(directory.File("app-icons")));

        stillUsed = true;
        Assert.True(cache.Save(app));
        Assert.True(File.Exists(cache.PathFor("explorer")));
    }

    [Fact]
    public void An_app_without_a_known_executable_saves_nothing()
    {
        using var directory = new TestDirectory();
        var cache = new AppIconCache(directory.File("app-icons"));

        Assert.False(cache.Save(new DictationApp("slack", "Slack")));
        Assert.False(cache.Save(new DictationApp("missing", "Missing", @"C:\does-not-exist\missing.exe")));
        Assert.False(Directory.Exists(directory.File("app-icons")) && Directory.GetFiles(directory.File("app-icons")).Length > 0);
    }
}
