using System.Runtime.CompilerServices;

namespace Muesli.Windows.Tests;

internal static class TestProfile
{
    private const string ProfileVariable = "MUESLI_PROFILE_ROOT";
    private static readonly string Root = Path.Combine(Path.GetTempPath(), $"muesli-tests-{Environment.ProcessId}");

    [ModuleInitializer]
    internal static void KeepTestsOutOfTheRealProfile()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ProfileVariable))) return;
        Environment.SetEnvironmentVariable(ProfileVariable, Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteRoot();
    }

    private static void DeleteRoot()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
