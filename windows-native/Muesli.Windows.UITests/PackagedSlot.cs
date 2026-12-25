using System.Runtime.InteropServices;

namespace Muesli.Windows.UITests;

internal static class PackagedSlot
{
    public static readonly string Letter = Environment.GetEnvironmentVariable("MUESLI_UI_SLOT") ?? "A";

    public static readonly string RegisterCommand = $"scripts/run-windows-dev.ps1 -Slot {Letter}";

    private static readonly string PackageName = $"MuesliDev{Letter}";

    public static readonly string Folder = Path.Combine(
        TestPaths.RepositoryRoot, "windows-native", "Muesli.Windows.WinUI", "bin", "dev-slots", PackageName) + Path.DirectorySeparatorChar;

    private static string? FamilyName => Directory
        .GetDirectories(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages"), $"{PackageName}_*")
        .Select(Path.GetFileName)
        .FirstOrDefault();

    public static bool IsRegistered => Directory.Exists(Folder) && FamilyName is not null;

    public static Process Launch(string arguments)
    {
        var manager = (IApplicationActivationManager)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!)!;
        var result = manager.ActivateApplication($"{FamilyName}!App", arguments, 0, out var processId);
        if (result < 0)
            throw new InvalidOperationException($"{PackageName} did not start (0x{result:X8}). Register it with {RegisterCommand}.");
        return Process.GetProcessById((int)processId);
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication(
            [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments,
            int options,
            out uint processId);
    }
}
