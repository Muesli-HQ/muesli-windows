using System.Drawing;
using System.Xml.Linq;

namespace Muesli.Windows.Tests;

/// <summary>
/// Static contracts for the WinUI MSIX package. Each of these was a real packaging failure:
/// an extension category declared in the wrong namespace and a token that is only substituted
/// for the application executable both stopped <c>MakeAppx</c> before a package existed, and the
/// template's trimming default silently removed reflection-based JSON serialization the
/// persistence layer depends on.
/// </summary>
public sealed class WinUiPackagingContractTests
{
    private static readonly XNamespace Foundation =
        "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private static readonly XNamespace Uap5 =
        "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";

    [Fact]
    public void StartupTaskExtensionUsesTheUap5NamespaceAndARealExecutableName()
    {
        var manifest = XDocument.Load(WinUiPath("Package.appxmanifest"));
        var application = manifest
            .Descendants(Foundation + "Application")
            .Single();
        var extension = application
            .Descendants(Uap5 + "Extension")
            .Single(element => (string?)element.Attribute("Category") == "windows.startupTask");

        // desktop6:Extension does not accept windows.startupTask; deployment rejects the manifest.
        Assert.Equal(Uap5, extension.Name.Namespace);

        // $targetnametoken$ is only substituted for Application/@Executable. Inside an extension it
        // reaches MakeAppx verbatim and fails payload validation.
        var executable = (string?)extension.Attribute("Executable");
        Assert.Equal("Muesli.Windows.WinUI.exe", executable);
        Assert.Equal("Windows.FullTrustApplication", (string?)extension.Attribute("EntryPoint"));

        var startupTask = extension.Elements(Uap5 + "StartupTask").Single();
        Assert.Equal("MuesliWinUiStartup", (string?)startupTask.Attribute("TaskId"));
    }

    [Fact]
    public void TheCommandLineToolIsOnPathThroughAConsoleExecutionAlias()
    {
        XNamespace uap3 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/3";
        XNamespace desktop = "http://schemas.microsoft.com/appx/manifest/desktop/windows10";
        XNamespace desktop4 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/4";
        var manifest = XDocument.Load(WinUiPath("Package.appxmanifest"));

        // One application: the Store packager requires every application to carry the Store
        // display name, and the alias does not need an application of its own.
        var application = manifest.Descendants(Foundation + "Application").Single();
        var extension = application
            .Descendants(uap3 + "Extension")
            .Single(element => (string?)element.Attribute("Category") == "windows.appExecutionAlias");

        // The alias must start the tool, not the app, and the tool is a full-trust executable.
        Assert.Equal("muesli-cli.exe", (string?)extension.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)extension.Attribute("EntryPoint"));

        var alias = extension.Elements(uap3 + "AppExecutionAlias").Single();
        Assert.Equal("muesli-cli.exe", (string?)alias.Elements(desktop + "ExecutionAlias").Single().Attribute("Alias"));

        // MakeAppx accepts a console subsystem only with SupportsMultipleInstances on the
        // application, and the app must stay single-instance.
        Assert.Null(alias.Attribute(desktop4 + "Subsystem"));
        Assert.Null(application.Attribute(desktop4 + "SupportsMultipleInstances"));

        // A namespace the manifest does not declare ignorable stops installation on Windows
        // builds that predate it.
        var ignorable = ((string?)manifest.Root!.Attribute("IgnorableNamespaces") ?? "").Split(' ');
        Assert.Contains("uap3", ignorable);
        Assert.Contains("desktop", ignorable);
    }

    [Fact]
    public void TheCommandLineToolShipsInThePackageAndNeedsNoInstalledRuntime()
    {
        var app = XDocument.Load(WinUiPath("Muesli.Windows.WinUI.csproj"));
        Assert.Contains(
            app.Descendants("ProjectReference"),
            reference => ((string?)reference.Attribute("Include") ?? "").EndsWith("Muesli.Windows.Cli.csproj", StringComparison.Ordinal));

        // It starts from the .NET runtime the package carries, which only a self-contained build
        // for the app's own runtime identifier looks for beside itself.
        var tool = XDocument.Load(WinUiPath(Path.Combine("..", "Muesli.Windows.Cli", "Muesli.Windows.Cli.csproj")));
        Assert.Equal("true", tool.Descendants("SelfContained").Single().Value.Trim());
        Assert.Equal("win-x64", tool.Descendants("RuntimeIdentifier").Single().Value.Trim());
        Assert.Equal("muesli-cli", tool.Descendants("AssemblyName").Single().Value.Trim());
    }

    [Fact]
    public void ADevelopmentSlotGetsItsOwnCommandNameAndLeavesMuesliCliAlone()
    {
        var script = File.ReadAllText(WinUiPath(Path.Combine("..", "..", "scripts", "run-windows-dev.ps1")));

        Assert.Contains("muesli-cli-dev$($Slot.ToLowerInvariant()).exe", script);
        Assert.Contains(".SetAttribute('Alias', $slotAlias)", script);
    }

    [Fact]
    public void CodeThatLaunchNeedsStaysPrecompiled()
    {
        var project = XDocument.Load(WinUiPath("Muesli.Windows.WinUI.csproj"));
        var excluded = project.Descendants("PublishReadyToRunExclude")
            .SelectMany(item => ((string?)item.Attribute("Include") ?? "").Split(';', StringSplitOptions.TrimEntries))
            .ToList();

        // The SDK matches exact file names and ignores a name that matches nothing.
        Assert.NotEmpty(excluded);
        Assert.All(excluded, name => Assert.EndsWith(".dll", name, StringComparison.Ordinal));
        Assert.Equal(excluded.Count, excluded.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Without these two the dashboard compiles about 1,700 more methods at every launch.
        Assert.DoesNotContain("Microsoft.WinUI.dll", excluded);
        Assert.DoesNotContain("Microsoft.InteractiveExperiences.Projection.dll", excluded);
        // First dictation, transcription and history.
        Assert.DoesNotContain(excluded, name =>
            name.StartsWith("Muesli", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("NAudio", StringComparison.Ordinal) ||
            name is "sherpa-onnx.dll" or "Microsoft.Data.Sqlite.dll" or "WinRT.Runtime.dll" or "System.Numerics.Tensors.dll");
    }

    [Fact]
    public void OnlyRuntimeFilesNothingLoadsAreLeftOut()
    {
        // The app and the command line tool list the same runtime folder in their own deps.json;
        // .NET refuses to start a program whose list names a missing file.
        foreach (var project in new[] { "Muesli.Windows.WinUI.csproj", Path.Combine("..", "Muesli.Windows.Cli", "Muesli.Windows.Cli.csproj") })
        {
            Assert.Single(
                XDocument.Load(WinUiPath(project)).Descendants("Import"),
                import => (string?)import.Attribute("Project") == @"..\DotNetRuntimePayload.targets");
        }

        var targets = XDocument.Load(WinUiPath(Path.Combine("..", "DotNetRuntimePayload.targets")));
        var target = targets.Descendants("Target").Single();
        Assert.Equal("'$(Configuration)' != 'Debug'", (string?)target.Attribute("Condition"));
        var condition = (string?)target.Descendants("_UnusedDotNetRuntimeFile").Single().Attribute("Condition") ?? "";
        var pattern = System.Text.RegularExpressions.Regex.Match(condition, @"'(\^.+\$)'").Groups[1].Value;

        foreach (var unused in new[]
                 {
                     "Microsoft.DiaSymReader.Native.amd64.dll", "clrgc.dll", "clrgcexp.dll", "mscordbi.dll",
                     "mscordaccore_amd64_amd64_10.0.1126.37416.dll"
                 })
            Assert.Matches(pattern, unused);
        foreach (var needed in new[]
                 {
                     "coreclr.dll", "clrjit.dll", "clretwrc.dll", "mscordaccore.dll", "mscorrc.dll", "hostfxr.dll",
                     "hostpolicy.dll", "msquic.dll", "System.IO.Compression.Native.dll", "System.Private.CoreLib.dll"
                 })
            Assert.DoesNotMatch(pattern, needed);
    }

    [Fact]
    public void PackagedShellDoesNotTrimReflectionBasedSerialization()
    {
        var project = File.ReadAllText(WinUiPath("Muesli.Windows.WinUI.csproj"));
        var document = XDocument.Parse(project);
        var values = document
            .Descendants()
            .Where(element => element.Name.LocalName == "PublishTrimmed")
            .Select(element => element.Value.Trim())
            .ToList();

        Assert.NotEmpty(values);
        Assert.All(
            values,
            value => Assert.False(
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase),
                "The packaged WinUI shell must not be trimmed while settings and history are " +
                "serialized reflectively; trimming removes the required metadata silently."));
    }

    [Fact]
    public void PackageIconIsARealWindowsIconRatherThanTheTemplatePlaceholder()
    {
        var packaged = WinUiPath(Path.Combine("Assets", "AppIcon.ico"));
        Assert.True(File.Exists(packaged), $"The WinUI package icon is missing at {packaged}.");
        var bytes = File.ReadAllBytes(packaged);
        Assert.True(bytes.Length > 1024, "The product icon is unexpectedly small.");
        Assert.Equal(new byte[] { 0, 0, 1, 0 }, bytes[..4]);
    }

    [Fact]
    public void PackageIncludesCompleteStartAndTaskbarIconFamilies()
    {
        var assets = WinUiPath("Assets");
        var expectedSizes = new[] { 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256 };
        foreach (var size in expectedSizes)
        {
            AssertPngSize(Path.Combine(assets, $"Square44x44Logo.targetsize-{size}.png"), size, size);
            AssertPngSize(Path.Combine(assets, $"Square44x44Logo.targetsize-{size}_altform-unplated.png"), size, size);
            AssertPngSize(Path.Combine(assets, $"Square44x44Logo.targetsize-{size}_altform-lightunplated.png"), size, size);
        }

        var project = File.ReadAllText(WinUiPath("Muesli.Windows.WinUI.csproj"));
        Assert.Contains("Assets\\*.png", project, StringComparison.Ordinal);
        Assert.DoesNotContain("MuesliAppIcon.png", project, StringComparison.Ordinal);
    }

    [Fact]
    public void CanonicalIconSourceIsLargeEnoughForShellAssetGeneration()
    {
        AssertPngSize(WinUiPath(Path.Combine("Branding", "MuesliAppIcon.png")), 1024, 1024);
    }

    [Fact]
    public void SmallStartIconKeepsTheWaveformBarsDistinct()
    {
        using var image = new Bitmap(WinUiPath(Path.Combine(
            "Assets",
            "Square44x44Logo.targetsize-24.png")));
        var blueColumns = Enumerable.Range(0, image.Width)
            .Where(x => Enumerable.Range(0, image.Height).Any(y =>
            {
                var pixel = image.GetPixel(x, y);
                return pixel.A > 200 && pixel.B > 170 && pixel.B > pixel.R + 40;
            }))
            .ToList();

        var runs = 0;
        var previous = -2;
        foreach (var column in blueColumns)
        {
            if (column != previous + 1)
            {
                runs++;
            }

            previous = column;
        }

        Assert.True(runs >= 7, $"The 24px waveform collapsed into only {runs} visible blue run(s).");
    }

    [Fact]
    public void TaskbarIconKeepsTheWaveformBarsDistinctAtSmallSizes()
    {
        // AppWindow.SetIcon binds Assets\AppIcon.ico directly, so its 16/24px frames (not the
        // package Square44x44Logo assets) are what the taskbar and tray actually draw. A single
        // bicubic-downsampled raster collapses them into an unreadable "8".
        var iconPath = WinUiPath(Path.Combine("Assets", "AppIcon.ico"));
        using var icon = new Icon(iconPath, 16, 16);
        using var image = icon.ToBitmap();

        var blueColumns = Enumerable.Range(0, image.Width)
            .Where(x => Enumerable.Range(0, image.Height).Any(y =>
            {
                var pixel = image.GetPixel(x, y);
                return pixel.A > 200 && pixel.B > 170 && pixel.B > pixel.R + 40;
            }))
            .ToList();

        var runs = 0;
        var previous = -2;
        foreach (var column in blueColumns)
        {
            if (column != previous + 1)
            {
                runs++;
            }

            previous = column;
        }

        Assert.True(runs >= 5, $"The 16px taskbar icon collapsed into only {runs} visible blue run(s).");
    }

    [Fact]
    public void CoreRepairsTheMislinkedLLamaSharpNativeRuntimes()
    {
        var project = File.ReadAllText(Path.Combine(
            RepositoryRoot(),
            "windows-native",
            "Muesli.Windows.Core",
            "Muesli.Windows.Core.csproj"));

        // Without this target the backend package globs every platform's natives and links them
        // under "runtimes\\<rid>", which MakeAppx rejects and which ships unusable payload.
        Assert.Contains("NormalizeLLamaSharpNativeRuntimes", project, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMultimodalLlamaLibraryIsLeftOutAndNeverCalled()
    {
        var root = RepositoryRoot();
        var project = File.ReadAllText(Path.Combine(
            root, "windows-native", "Muesli.Windows.Core", "Muesli.Windows.Core.csproj"));
        Assert.Contains("== 'mtmd.dll'", project, StringComparison.Ordinal);

        var catalog = File.ReadAllText(Path.Combine(
            root, "windows-native", "Muesli.Windows.Core", "NativeRuntime", "public-cpu-native-catalog.json"));
        Assert.DoesNotContain("mtmd.dll", catalog, StringComparison.OrdinalIgnoreCase);

        // mtmd.dll is not shipped, so a call into LLamaSharp's multimodal API would fail at run time.
        foreach (var projectName in new[] { "Muesli.Windows.Core", "Muesli.Windows.Platform", "Muesli.Windows.WinUI" })
        {
            foreach (var source in TestRepositoryLayout.EnumerateSourceFiles(Path.Combine("windows-native", projectName)))
            {
                if (!source.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                var text = File.ReadAllText(source);
                Assert.DoesNotContain("Mtmd", text, StringComparison.Ordinal);
                Assert.DoesNotContain("LLava", text, StringComparison.Ordinal);
            }
        }
    }

    private static string WinUiPath(string relativePath) =>
        Path.Combine(RepositoryRoot(), "windows-native", "Muesli.Windows.WinUI", relativePath);

    private static void AssertPngSize(string path, int width, int height)
    {
        Assert.True(File.Exists(path), $"Expected package image is missing: {path}");
        using var image = Image.FromFile(path);
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
    }

    private static string RepositoryRoot() => TestRepositoryLayout.Root;
}
