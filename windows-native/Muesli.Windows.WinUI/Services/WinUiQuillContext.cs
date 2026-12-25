using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// macOS Quill: highlight text, hold the Quill shortcut and say how to change it, release, and the
/// selection is replaced with the rewrite. With nothing highlighted, the spoken request is written
/// at the cursor. The instruction is transcribed locally. The rewrite runs on this PC with Qwen Basic (macOS's
/// default local backend), or goes to the signed-in ChatGPT account when the user chose it.
/// </summary>
public sealed class WinUiQuillContext : IDisposable
{
    private readonly WinUiSettingsContext _settings;
    private readonly WinUiDictationContext _dictation;
    private readonly WinUiComputerUseContext _computerUse;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppLogService _log = new();
    private readonly GlobalHotkeyService _hotkey = new();

    public bool ShortcutPaused
    {
        set
        {
            _hotkey.Paused = value;
            if (value) StopListening();
        }
    }

    private readonly Win32ClipboardAdapter _clipboard;
    private readonly ActiveAppPasteService _paste;
    // Its own model instance: the dictation cleanup service may hold a different cleanup model.
    private readonly NativeTextCleanupService _writer;
    private CancellationTokenSource? _run;
    private IntPtr _target;
    private bool _listening;
    private bool _starting;
    private Func<Task>? _onceStarted;
    private bool _running;
    private int _disposed;

    public WinUiQuillContext(WinUiSettingsContext settings, WinUiDictationContext dictation, WinUiComputerUseContext computerUse, IUiDispatcher dispatcher)
    {
        _settings = settings;
        _dictation = dictation;
        _computerUse = computerUse;
        _dispatcher = dispatcher;
        _clipboard = new Win32ClipboardAdapter();
        _paste = new ActiveAppPasteService(_clipboard, new NativeWindowActivationAdapter(),
            new NativeKeyboardInputAdapter());
        _writer = new NativeTextCleanupService(_log);
        _dictation.Changed += OnDictationChanged;
    }

    /// <summary>
    /// Why Quill can't run with its selected backend, or null. macOS gates Quill on its own model, not on hosted
    /// dictation credentials: local needs the general model downloaded, ChatGPT needs a sign-in.
    /// </summary>
    public static string? Unavailable(MuesliSettings settings, bool chatGptSignedIn) =>
        QuillBackends.Normalize(settings.QuillBackend) == QuillBackends.ChatGpt
            ? chatGptSignedIn ? null : "Sign in to ChatGPT in Settings to use Quill with ChatGPT."
            : LocalModelPath() is null
                ? "Quill's on-device model isn't downloaded. Download Qwen Basic Cleanup in Models → Cleanup, or choose ChatGPT as the writing model."
                : null;

    private static string? LocalModelPath() =>
        CleanupModelCatalog.ResolveInstalledModelPath(QuillBackends.LocalModelId);

    public event EventHandler? Changed;
    public string Status { get; private set; } = "";
    public bool IsListening => _listening;
    public bool IsRunning => _running;
    /// <summary>How the last rewrite ended, for the floating pill; null once a new one starts.</summary>
    public ComputerUseOutcome? Outcome { get; private set; }

    /// <summary>Installs or removes the Quill shortcut from settings; returns why it failed, or null.</summary>
    public string? RegisterShortcut()
    {
        StopListening();
        var settings = _settings.Load();
        if (!settings.QuillEnabled)
        {
            _hotkey.Dispose();
            return null;
        }
        try
        {
            _hotkey.Register(settings.QuillHotkey,
                () => _dispatcher.TryEnqueue(() => _ = StartAsync()),
                () => _dispatcher.TryEnqueue(() => _ = FinishAsync()),
                () => _listening || _starting || _running,
                () => _dispatcher.TryEnqueue(() => _ = CancelAsync()),
                () => _dispatcher.TryEnqueue(() => _ = CancelAsync()));
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return exception.Message;
        }
    }

    private async Task StartAsync()
    {
        if (_listening || _running || _starting) return;
        Outcome = null;
        var settings = _settings.Load();
        if (Unavailable(settings, _computerUse.ChatGpt.IsSignedIn) is { } unavailable) { Fail(unavailable); return; }
        if (_dictation.IsRecording || _dictation.IsBusy || _dictation.IsTranscribing) { Fail("Finish the active dictation first."); return; }
        // The app the user is editing; Muesli itself never becomes the target.
        _target = _paste.CaptureForegroundWindow();
        _starting = true;
        _onceStarted = null;
        _ = Task.Run(FocusedTextSelection.WakeAccessibility);
        try
        {
            await _dictation.StartAuxiliaryAsync(settings.MicrophoneName);
            _listening = _dictation.IsRecording;
            if (!_listening) throw new InvalidOperationException("The microphone did not start.");
            Report("Quill is listening…");
        }
        catch (Exception exception)
        {
            _listening = false;
            Fail($"Could not start the microphone ({exception.GetType().Name}).");
        }
        finally
        {
            _starting = false;
        }
        // A quick tap can release the key before the microphone finished opening.
        if (_listening && _onceStarted is { } next) await next();
    }

    private async Task FinishAsync()
    {
        if (_starting) { _onceStarted ??= FinishAsync; return; }
        if (!_listening) return;
        _listening = false;
        _running = true;
        _run?.Dispose();
        var run = _run = new CancellationTokenSource();
        try
        {
            Report("Transcribing your instruction…");
            var instruction = await _dictation.StopWithoutPersistingAsync(run.Token, reportResult: false);
            if (string.IsNullOrWhiteSpace(instruction)) throw new QuillException("Quill did not hear a spoken instruction.");
            var target = await ReadTargetAsync(run.Token);
            var selected = target.SelectedText;
            Report(selected.Length > 0 ? "Rewriting…" : "Writing…");
            var local = QuillBackends.Normalize(_settings.Load().QuillBackend) == QuillBackends.Local;
            var replacement = local
                ? await QuillTransformation.TransformAsync(selected, instruction,
                    (system, user, token) => _writer.GenerateAsync(
                        LocalModelPath() ?? throw new QuillException("The selected Quill model is not downloaded or configured."),
                        system, user, token),
                    run.Token, QuillBackends.LocalMaximumInputCharacters)
                : await QuillTransformation.TransformAsync(selected, instruction,
                    (system, user, token) => MeetingSummaryService.CompleteWithChatGptAsync(system, user, null, token, answerLimit: ChatGptAnswerLimit), run.Token);
            run.Token.ThrowIfCancellationRequested();
            target.RequireUnchanged(await ReadTargetAsync(run.Token));
            await PasteAsync(replacement, run.Token);
            Outcome = new(selected.Length > 0 ? "Rewrote the selection" : "Inserted text", true);
            Report(Outcome.Message);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            Report("Quill cancelled.");
        }
        catch (QuillException exception) { Fail(exception.Message); }
        catch (SummaryProviderException exception) { Fail(ChatGptFailure(exception.SafeReason)); }
        catch (HttpRequestException) { Fail(ChatGptFailure("provider-error")); }
        catch (Exception exception)
        {
            _log.Error("Quill failed.", exception);
            Fail(exception is InvalidOperationException ? exception.Message : $"Quill failed ({exception.GetType().Name}). Nothing was pasted.");
        }
        finally
        {
            _running = false;
            Report(Status);
        }
    }

    private static readonly TimeSpan ChatGptAnswerLimit = TimeSpan.FromMinutes(2);

    private static string ChatGptFailure(string reason) =>
        $"{ProviderFailureText.Describe(reason, SummaryProviderDisclosure.ChatGpt)} Nothing was pasted.";

    private async Task PasteAsync(string text, CancellationToken cancellationToken)
    {
        try { await _paste.PasteTextAsync(text, _target, cancellationToken, _settings.Load().PasteShortcut); }
        catch (InvalidOperationException exception) when (exception is not (PasteBlockedByElevationException or NoPasteTargetException))
        {
            _log.Error("Quill could not paste.", exception);
            throw new QuillException("Windows did not let Quill paste the text here. Check the text, then try again.");
        }
    }

    private async Task<QuillTarget> ReadTargetAsync(CancellationToken cancellationToken)
    {
        await FocusedTextSelection.WaitForModifiersReleasedAsync(TimeSpan.FromSeconds(1), cancellationToken);
        RequireTargetInFront();
        var (field, selected) = await Task.Run(FocusedTextSelection.ReadFieldAndSelection, cancellationToken);
        RequireTargetInFront();
        return new(_target, field, selected ?? await CopySelectionAsync(cancellationToken));
    }

    /// <summary>
    /// UI Automation reads the selection without touching the clipboard. Apps that do not expose it
    /// get a copy whose clipboard change is detected by sequence number and then undone; terminals
    /// never get one, because Ctrl+C there interrupts the running program.
    /// </summary>
    private async Task<string> CopySelectionAsync(CancellationToken cancellationToken)
    {
        if (FocusedTextSelection.IsTerminal(_target)) return "";

        var saved = await _clipboard.CaptureAsync(cancellationToken);
        var before = FocusedTextSelection.ClipboardSequence;
        var copied = before;
        try
        {
            if (!FocusedTextSelection.SendCopy()) return "";
            for (var waited = 0; waited < 500 && FocusedTextSelection.ClipboardSequence == before; waited += 25)
                await Task.Delay(25, cancellationToken);
            copied = FocusedTextSelection.ClipboardSequence;
            if (copied == before) return "";
            var text = await _clipboard.ReadTextAsync(cancellationToken) ?? "";
            var wholeLine = Win32ClipboardAdapter.IsLineCopiedWithoutSelection(await _clipboard.CaptureAsync(cancellationToken));
            copied = FocusedTextSelection.ClipboardSequence;
            RequireTargetInFront();
            return wholeLine ? "" : text;
        }
        finally
        {
            if (copied != before && FocusedTextSelection.ClipboardSequence == copied)
                await _clipboard.RestoreAsync(saved, CancellationToken.None);
        }
    }

    private void RequireTargetInFront() => QuillTarget.RequireInFront(_target, _paste.CaptureForegroundWindow());

    private void StopListening()
    {
        if (_listening || _starting) _ = CancelAsync();
    }

    public async Task CancelAsync()
    {
        if (_starting) { _onceStarted = CancelAsync; return; }
        _run?.Cancel();
        if (_listening && _dictation.IsRecording) await _dictation.CancelAsync();
        _listening = false;
        Report("Quill cancelled.");
    }

    /// <summary>Escape reaches the dictation hook first and cancels the shared capture.</summary>
    private void OnDictationChanged(object? sender, EventArgs e)
    {
        if (!_listening || _dictation.IsRecording) return;
        _listening = false;
        Report("Quill cancelled.");
    }

    private void Fail(string message)
    {
        Outcome = new(message, false);
        Report(message);
    }

    private void Report(string status)
    {
        Status = status;
        _dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _dictation.Changed -= OnDictationChanged;
        _run?.Cancel();
        _run?.Dispose();
        _hotkey.Dispose();
        _writer.Dispose();
    }
}
