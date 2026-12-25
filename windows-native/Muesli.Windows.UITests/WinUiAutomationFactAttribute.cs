namespace Muesli.Windows.UITests;

/// <summary>
/// xUnit fact for the WinUI 3 shell. Adds the packaged-host prerequisite (a registered
/// development slot) on top of
/// <see cref="UiAutomationEnvironment"/>'s interactive-desktop gate, and names the missing
/// prerequisite in the skip reason instead of reporting a pass that never ran.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public class WinUiAutomationFactAttribute : FactAttribute
{
    public WinUiAutomationFactAttribute()
    {
        if (UiAutomationEnvironment.SkipReason is { } reason)
        {
            Skip = reason;
            return;
        }

        if (!PackagedSlot.IsRegistered)
        {
            Skip = $"Skipped because the test slot is not registered. Run {PackagedSlot.RegisterCommand}, then close it.";
            return;
        }

        if (RequireUnpackagedBuild && TestPaths.TryFindWinUiExecutable() is null)
        {
            Skip = "Skipped because the unpackaged WinUI shell is not built. " +
                   "Run scripts/run-winui-preview.ps1 (or build Muesli.Windows.WinUI.csproj with " +
                   "-p:WindowsPackageType=None -p:BaseOutputPath=bin/unpackaged/) first.";
        }
    }

    /// <summary>
    /// True only for tests that explicitly qualify behavior without package identity
    /// (loose-executable launch, MSIX-unavailable reporting, executable-level redirection).
    /// </summary>
    public bool RequireUnpackagedBuild { get; set; }
}
