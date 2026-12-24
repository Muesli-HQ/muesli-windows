namespace Muesli.Windows.Services;

public enum PasteTargetKind
{
    Text,
    NotText,
    Unknown
}

public sealed record PasteFocus(string WindowClass, string FocusClass, bool HasCaret);

public interface IPasteFocusAdapter
{
    PasteFocus? ReadFocus(IntPtr window);
}

public sealed class NoPasteTargetException() : InvalidOperationException("Nothing that accepts text has the keyboard focus.");

public static class PasteTargetProbe
{
    private const string WindowsFormsPrefix = "WindowsForms10.";
    private const string ExplorerContent = "DirectUIHWND";

    private static readonly HashSet<string> TextControls = new(StringComparer.OrdinalIgnoreCase) { "Edit", "Scintilla", "ComboBoxEx32" };

    private static readonly HashSet<string> OtherControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "SysListView32", "SysTreeView32", "SysTabControl32", "SysHeader32", "ToolbarWindow32", "msctls_trackbar32", "ListBox"
    };

    private static readonly HashSet<string> ShellSurfaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "SHELLDLL_DefView"
    };

    private static readonly HashSet<string> ExplorerWindows = new(StringComparer.OrdinalIgnoreCase) { "CabinetWClass", "ExploreWClass" };

    public static PasteTargetKind Classify(PasteFocus? focus)
    {
        if (focus is null) return PasteTargetKind.Unknown;
        var control = ControlClass(focus.FocusClass);
        if (focus.HasCaret || TextControls.Contains(control) || control.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase))
            return PasteTargetKind.Text;
        if (OtherControls.Contains(control)) return PasteTargetKind.NotText;
        if (ExplorerWindows.Contains(focus.WindowClass) && control.Equals(ExplorerContent, StringComparison.OrdinalIgnoreCase))
            return PasteTargetKind.NotText;
        return ShellSurfaces.Contains(focus.WindowClass) && (control.Length == 0 || ShellSurfaces.Contains(control))
            ? PasteTargetKind.NotText
            : PasteTargetKind.Unknown;
    }

    private static string ControlClass(string className)
    {
        if (!className.StartsWith(WindowsFormsPrefix, StringComparison.OrdinalIgnoreCase)) return className;
        var name = className[WindowsFormsPrefix.Length..];
        var end = name.IndexOf('.');
        return end < 0 ? name : name[..end];
    }
}
