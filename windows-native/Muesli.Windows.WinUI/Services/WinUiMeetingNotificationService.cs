using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Owns the single meeting-notification window, its dedup/suppression state, and the sanitized
/// logging for every outcome. It renders presentation state and forwards explicit user actions; it
/// never owns capture, persistence, or transcription.
/// </summary>
public sealed class WinUiMeetingNotificationService : IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly AppLogService _log;
    private readonly Func<bool> _detectionEnabled;
    private readonly Func<bool> _isRecording;
    private readonly Func<bool> _isBusy;
    private readonly MeetingNotificationSuppressionState _state = new();
    private MeetingNotificationWindow? _window;
    private (MeetingCompletionNotice Notice, Action<string> ViewNotes)? _pendingCompletion;
    private IMeetingLiveSurface? _watched;
    private Action<string>? _viewNotes;
    private string? _watchedMeetingId;
    private bool _sawProcessing;
    private int _disposed;

    public WinUiMeetingNotificationService(
        IUiDispatcher dispatcher,
        AppLogService log,
        Func<bool> detectionEnabled,
        Func<bool> isRecording,
        Func<bool> isBusy)
    {
        _dispatcher = dispatcher;
        _log = log;
        _detectionEnabled = detectionEnabled;
        _isRecording = isRecording;
        _isBusy = isBusy;
    }

    public bool IsVisible => _window is { IsPresenting: true };

    public MeetingNotificationOutcome? LastOutcome { get; private set; }

    /// <summary>
    /// Presents a prompt unless suppression rejects it, and returns the recorded outcome. The
    /// development-only preview passes <paramref name="bypassSuppression"/> so it renders even when
    /// live detection is disabled.
    /// </summary>
    public MeetingNotificationOutcome Present(
        MeetingNotificationRequest request,
        MeetingNotificationCallbacks callbacks,
        bool bypassSuppression = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return MeetingNotificationOutcome.SuppressedDisabled;
        }

        var decision = bypassSuppression
            ? new MeetingNotificationDecision(
                true,
                request.IsCompletion
                    ? MeetingNotificationOutcome.MeetingCompleted
                    : request.IsScheduled
                    ? MeetingNotificationOutcome.UpcomingScheduledMeeting
                    : MeetingNotificationOutcome.ActiveMeetingDetected,
                request.IsCompletion ? "meeting finished" : "preview",
                request.PromptId)
            : _state.Evaluate(request, _detectionEnabled(), _isRecording(), _isBusy());
        LastOutcome = decision.Outcome;
        Log(request, decision);
        if (!decision.Show)
        {
            return decision.Outcome;
        }

        // Replacing a prompt must suppress the old window's callbacks so it cannot act on the wrong
        // meeting.
        var previous = _window;
        if (previous is not null)
        {
            previous.SuppressCallbacks();
            _window = null;
        }

        MeetingNotificationWindow? window = null;
        window = new MeetingNotificationWindow(
            request,
            action =>
            {
                _state.MarkHidden();
                _state.MarkRecordingStarted(request.PromptId);
                ClearWindow(window!);
                callbacks.OnAction(action);
            },
            () =>
            {
                _state.MarkHidden();
                _state.SuppressForUser(request.PromptId);
                ClearWindow(window!);
                callbacks.OnDismiss();
            },
            () =>
            {
                _state.MarkHidden();
                _state.SuppressForAuto(request.PromptId);
                ClearWindow(window!);
                callbacks.OnAutoDismiss();
            },
            () =>
            {
                _state.MarkHidden();
                ClearWindow(window!);
            });

        if (Volatile.Read(ref _disposed) != 0)
        {
            window.SuppressCallbacks();
            return MeetingNotificationOutcome.SuppressedDisabled;
        }

        _window = window;
        _state.MarkShown(request.PromptId);
        window.ShowNotification();
        return decision.Outcome;
    }

    public void WatchCompletions(IMeetingLiveSurface meetings, Action<string> viewNotes)
    {
        if (_watched is not null) _watched.Changed -= OnWatchedMeetingChanged;
        _watched = meetings;
        _viewNotes = viewNotes;
        _watched.Changed += OnWatchedMeetingChanged;
    }

    public void PresentCompletion(MeetingCompletionNotice notice, Action<string> viewNotes)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (IsVisible)
        {
            _pendingCompletion = (notice, viewNotes);
            return;
        }
        Present(notice.ToRequest(), new MeetingNotificationCallbacks(
            OnAction: _ => viewNotes(notice.MeetingId),
            OnDismiss: () => { },
            OnAutoDismiss: () => { }), bypassSuppression: true);
    }

    private void OnWatchedMeetingChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(ObserveCompletion);

    private void ObserveCompletion()
    {
        if (_watched is not { } meetings || _viewNotes is not { } viewNotes || Volatile.Read(ref _disposed) != 0) return;
        if (meetings.MeetingId is { } id && id != _watchedMeetingId)
        {
            _watchedMeetingId = id;
            _sawProcessing = false;
        }
        if (_watchedMeetingId is null) return;
        var flags = meetings.Flags;
        if (flags.IsBusy || flags.IsRecording || flags.IsPaused)
        {
            _sawProcessing |= meetings.ProcessingStage.Length > 0;
            return;
        }
        var finished = _sawProcessing ? _watchedMeetingId : null;
        _watchedMeetingId = null;
        _sawProcessing = false;
        if (finished is not null && MeetingCompletionNotice.From(meetings.FindMeeting(finished)) is { } notice)
            PresentCompletion(notice, viewNotes);
    }

    private void ShowPendingCompletion()
    {
        if (_pendingCompletion is not { } pending || IsVisible) return;
        _pendingCompletion = null;
        PresentCompletion(pending.Notice, pending.ViewNotes);
    }

    /// <summary>Clears suppression once a detected meeting genuinely ended.</summary>
    public void Forget(string promptId)
    {
        if (_state.Forget(promptId))
        {
            _log.Info($"Meeting notification suppression cleared (meeting ended). promptHash={AppLogService.SensitiveTextFingerprint(promptId)}");
        }
    }

    /// <summary>Closes any visible prompt without invoking its callbacks.</summary>
    public void Close()
    {
        var window = _window;
        _window = null;
        _state.MarkHidden();
        window?.SuppressCallbacks();
        if (window is not null) _dispatcher.TryEnqueue(ShowPendingCompletion);
    }

    private void ClearWindow(MeetingNotificationWindow window)
    {
        if (ReferenceEquals(_window, window))
        {
            _window = null;
            _dispatcher.TryEnqueue(ShowPendingCompletion);
        }
    }

    private void Log(MeetingNotificationRequest request, MeetingNotificationDecision decision)
    {
        var promptHash = AppLogService.SensitiveTextFingerprint(request.PromptId);
        var kind = request.Kind.ToString();
        if (decision.Show)
        {
            _log.Info(
                $"Meeting notification shown. platform={request.Platform}; kind={kind}; promptHash={promptHash}");
        }
        else
        {
            _log.Info(
                $"Meeting notification suppressed. outcome={decision.Outcome}; reason={decision.Reason}; platform={request.Platform}; promptHash={promptHash}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_watched is not null) _watched.Changed -= OnWatchedMeetingChanged;
        _pendingCompletion = null;
        Close();
    }
}
