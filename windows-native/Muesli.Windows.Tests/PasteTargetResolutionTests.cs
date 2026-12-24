using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class PasteTargetResolutionTests
{
    private sealed class FakeWindows : IWindowActivationAdapter, IWindowDescriptionAdapter, IPasteFocusAdapter
    {
        public PasteFocus? Focus { get; set; }
        public PasteFocus? ReadFocus(IntPtr window) => Focus;
        public IntPtr ForegroundWindow { get; set; }
        public Dictionary<IntPtr, PasteTargetInfo> Windows { get; } = [];
        public bool Exists(IntPtr window) => Windows.ContainsKey(window);
        public bool RequestForeground(IntPtr window) => true;
        public PasteTargetInfo DescribeWindow(IntPtr window) => Windows.GetValueOrDefault(window, PasteTargetInfo.Unknown);
    }

    private sealed class NoInput : IClipboardAdapter, IKeyboardInputAdapter
    {
        public uint Generation => 0;
        public Task<ClipboardSnapshot> CaptureAsync(CancellationToken cancellationToken) => Task.FromResult(new ClipboardSnapshot(null));
        public Task SetTextAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string?> ReadTextAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task RestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
        public int Pasted { get; private set; }
        public bool SendPasteShortcut(PasteChord chord) { Pasted++; return true; }
        public int Sent { get; private set; }
        public TextInputResult SendText(string text) { Sent++; return new(true, false); }
    }

    [Fact]
    public async Task NeverReportsAPasteIntoAnAdministratorWindowAsDone()
    {
        var windows = new FakeWindows();
        var input = new NoInput();
        var service = new ActiveAppPasteService(input, windows, input);
        IntPtr admin = 1;
        windows.Windows[admin] = new("regedit", 100, RunsAboveMuesli: true);
        windows.ForegroundWindow = admin;

        await Assert.ThrowsAsync<PasteBlockedByElevationException>(() => service.PasteTextAsync("hello", admin));
        Assert.Equal(0, input.Sent);
    }

    [Theory]
    [InlineData("Progman", "", false, PasteTargetKind.NotText)]
    [InlineData("Progman", "SysListView32", false, PasteTargetKind.NotText)]
    [InlineData("Progman", "Edit", false, PasteTargetKind.Text)]
    [InlineData("Shell_TrayWnd", "Shell_TrayWnd", false, PasteTargetKind.NotText)]
    [InlineData("CabinetWClass", "DirectUIHWND", false, PasteTargetKind.NotText)]
    [InlineData("CabinetWClass", "Microsoft.UI.Content.DesktopChildSiteBridge", false, PasteTargetKind.Unknown)]
    [InlineData("NUIDialog", "DirectUIHWND", false, PasteTargetKind.Unknown)]
    [InlineData("WindowsForms10.Window.8.app.0.1", "WindowsForms10.BUTTON.app.0.1", false, PasteTargetKind.NotText)]
    [InlineData("WindowsForms10.Window.8.app.0.1", "WindowsForms10.EDIT.app.0.1", false, PasteTargetKind.Text)]
    [InlineData("WordPadClass", "RICHEDIT50W", false, PasteTargetKind.Text)]
    [InlineData("SomeApp", "SysListView32", true, PasteTargetKind.Text)]
    [InlineData("Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", false, PasteTargetKind.Unknown)]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "Windows.UI.Input.InputSite.WindowClass", false, PasteTargetKind.Unknown)]
    [InlineData("XLMAIN", "EXCEL7", false, PasteTargetKind.Unknown)]
    [InlineData("ConsoleWindowClass", "ConsoleWindowClass", false, PasteTargetKind.Unknown)]
    public void OnlyAClearAnswerSaysThereIsNowhereToType(string window, string focus, bool caret, PasteTargetKind expected) =>
        Assert.Equal(expected, PasteTargetProbe.Classify(new PasteFocus(window, focus, caret)));

    [Fact]
    public async Task PastesUnlessNothingAcceptsText()
    {
        var windows = new FakeWindows();
        var input = new NoInput();
        var service = new ActiveAppPasteService(input, windows, input);
        IntPtr target = 1;
        windows.Windows[target] = new("app", 100);
        windows.ForegroundWindow = target;

        await service.PasteTextAsync("focus could not be read", target);
        windows.Focus = new PasteFocus("Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", false);
        await service.PasteTextAsync("browser", target);
        Assert.Equal(2, input.Pasted);

        windows.Focus = new PasteFocus("Progman", "SysListView32", false);
        await Assert.ThrowsAsync<NoPasteTargetException>(() => service.PasteTextAsync("desktop", target));
        Assert.Equal(2, input.Pasted);
        Assert.Equal(0, input.Sent);
    }

    [Fact]
    public void PastesWhereTheUserClickedIncludingMuesliButNeverIntoThePill()
    {
        var windows = new FakeWindows();
        var input = new NoInput();
        var service = new ActiveAppPasteService(input, windows, input);
        IntPtr claude = 1, notepad = 2, pill = 3, closed = 4, muesli = 5;
        windows.Windows[claude] = new("claude", 100);
        windows.Windows[notepad] = new("notepad", 200);
        windows.Windows[pill] = new("Muesli.Windows.Indicator.Wpf", 300);
        windows.Windows[muesli] = new("Muesli.Windows.WinUI", (uint)Environment.ProcessId);

        windows.ForegroundWindow = notepad;
        Assert.Equal(notepad, service.ResolvePasteTarget(claude));
        windows.ForegroundWindow = pill;
        Assert.Equal(claude, service.ResolvePasteTarget(claude));
        // MAC-20: Muesli's own editors (notes, Ask Meetings) take dictation like any app.
        windows.ForegroundWindow = muesli;
        Assert.Equal(muesli, service.ResolvePasteTarget(claude));
        windows.ForegroundWindow = closed;
        Assert.Equal(claude, service.ResolvePasteTarget(claude));
        windows.ForegroundWindow = IntPtr.Zero;
        Assert.Equal(claude, service.ResolvePasteTarget(claude));
    }
}
