namespace Muesli.Windows.UITests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RealKeysFactAttribute : WinUiAutomationFactAttribute
{
    private const string EnableVariable = "MUESLI_UI_REAL_KEYS";

    public RealKeysFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable)?.Trim() != "1")
            Skip ??= $"Skipped because this test presses F8 and Escape for the whole PC and records the microphone. Set {EnableVariable}=1 to run it.";
    }
}
