using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class DictationFeedbackTests
{
    [Theory]
    [InlineData("F8")]
    [InlineData("Ctrl+Shift+Space")]
    public void Quiet_feedback_is_a_notice_and_never_an_error(string key)
    {
        Assert.Equal(FloatingIndicatorState.Notice, FloatingIndicatorStateClassifier.Classify(DictationFeedback.HoldHint(key), false, false));
        Assert.Equal(FloatingIndicatorState.Notice, FloatingIndicatorStateClassifier.Classify(DictationFeedback.NothingHeard, false, false));
        Assert.Equal(FloatingIndicatorState.Recording, FloatingIndicatorStateClassifier.Classify(DictationFeedback.NothingHeard, true, false));
    }

    [Fact]
    public void A_reset_graphics_card_is_a_notice_that_fits_the_pill()
    {
        Assert.Equal(FloatingIndicatorState.Notice, FloatingIndicatorStateClassifier.Classify(DictationFeedback.GraphicsCardReset, false, false));
        Assert.True(FloatingIndicatorLayout.StatusWidthFor(DictationFeedback.GraphicsCardReset) < FloatingIndicatorLayout.StatusWidthMax);
    }

    [Fact]
    public void Other_statuses_are_not_quiet_feedback()
    {
        Assert.False(DictationFeedback.IsNotice(null));
        Assert.False(DictationFeedback.IsNotice("Hold to dictate"));
        Assert.False(DictationFeedback.IsNotice("Ready"));
    }

    [Fact]
    public void A_tap_with_double_tap_off_is_a_quick_tap()
    {
        var state = new DictationHotkeyStateMachine();
        state.KeyDown(doubleTapEnabled: false);
        Assert.Equal(DictationHotkeyAction.Cancel, state.KeyUp(doubleTapEnabled: false));
        Assert.True(state.EndedAsQuickTap);

        state.Reset();
        Assert.False(state.EndedAsQuickTap);
    }

    [Fact]
    public void A_single_tap_is_a_quick_tap_only_after_the_double_tap_window()
    {
        var state = new DictationHotkeyStateMachine();
        state.KeyDown(doubleTapEnabled: true);
        state.KeyUp(doubleTapEnabled: true);
        Assert.False(state.EndedAsQuickTap);

        Assert.Equal(DictationHotkeyAction.Cancel, state.DoubleTapWindowElapsed());
        Assert.True(state.EndedAsQuickTap);
    }

    [Fact]
    public void Another_key_or_a_real_hold_is_not_a_quick_tap()
    {
        var combination = new DictationHotkeyStateMachine();
        combination.KeyDown(doubleTapEnabled: false);
        combination.OtherKeyWhileArmed();
        Assert.False(combination.EndedAsQuickTap);

        var hold = new DictationHotkeyStateMachine();
        hold.KeyDown(doubleTapEnabled: false);
        hold.StartDelayElapsed();
        Assert.Equal(DictationHotkeyAction.StopRecording, hold.KeyUp(doubleTapEnabled: false));
        Assert.False(hold.EndedAsQuickTap);
    }

    [Fact]
    public void Hold_hint_shows_at_most_once_a_minute()
    {
        var clock = new ManualClock();
        var throttle = new HoldHintThrottle(clock);

        Assert.True(throttle.TryShow());
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(throttle.TryShow());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryShow());
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
