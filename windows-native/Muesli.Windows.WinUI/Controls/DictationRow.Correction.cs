using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Themes;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class DictationRow
{
    private static readonly TimeSpan SelectionSettleTime = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan DoubleTapTime = TimeSpan.FromMilliseconds(300);

    private DispatcherQueueTimer _selectionSettled = null!;
    private DispatcherQueueTimer _singleTap = null!;
    private Flyout? _correctionFlyout;
    private DictationCorrectionSelection? _dismissedSelection;
    private bool _restoringSelection;

    private void InitializeCorrection()
    {
        FullText.SelectionFlyout = null;
        FullText.AddHandler(TappedEvent, new TappedEventHandler(FullText_Tapped), handledEventsToo: true);
        _selectionSettled = Timer(SelectionSettleTime, OfferCorrection);
        _singleTap = Timer(DoubleTapTime, ActivateUnlessSelecting);
    }

    private void FullText_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (FullText.SelectionLength == 0) _singleTap.Start();
    }

    private void ActivateUnlessSelecting()
    {
        if (FullText.SelectionLength == 0 && _correctionFlyout is null) Activate();
    }

    private void TextMenu_Opening(object? sender, object e)
    {
        _selectionSettled.Stop();
        CorrectMenuItem.IsEnabled = CaptureCorrection() is not null;
    }

    private void Correct_Click(object sender, RoutedEventArgs e) => ShowCorrectionEditor();

    private void CopySelection_Click(object sender, RoutedEventArgs e)
    {
        if (FullText.SelectionLength > 0) FullText.CopySelectionToClipboard();
        else Copy();
    }

    private DictationCorrectionSelection? CaptureCorrection()
    {
        if (Item is not { } item) return null;
        var selection = DictationCorrectionService.CaptureSelection(
            item.Id, item.Text, FullText.Text, FullText.SelectionStart, FullText.SelectionLength);
        return DictationCorrectionService.ValidateSelection(selection) is null ? selection : null;
    }

    private void FullText_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_restoringSelection || _correctionFlyout is not null) return;
        _selectionSettled.Stop();
        var selection = CaptureCorrection();
        if (selection is null) _dismissedSelection = null;
        else if (selection != _dismissedSelection) _selectionSettled.Start();
    }

    private void OfferCorrection()
    {
        if (!FullText.IsLoaded || FullText.FocusState == FocusState.Unfocused) return;
        if (FullText.PointerCaptures?.Count > 0 || IsDown(VirtualKey.LeftButton) || IsDown(VirtualKey.Shift)) _selectionSettled.Start();
        else ShowCorrectionEditor();
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void ShowCorrectionEditor()
    {
        _selectionSettled.Stop();
        if (_correctionFlyout is not null || !FullText.IsLoaded || CaptureCorrection() is not { } selection) return;
        var (start, length) = (FullText.SelectionStart, FullText.SelectionLength);
        var editor = new DictationCorrectionEditor(
            selection.Original,
            (replacement, remember, conflicts) => Correct(selection, replacement, remember, conflicts));
        var flyout = new Flyout
        {
            Content = editor,
            FlyoutPresenterStyle = CorrectionPresenterStyle(),
            LightDismissOverlayMode = LightDismissOverlayMode.Off,
            ShouldConstrainToRootBounds = true
        };
        var restoreFocus = false;
        editor.CloseRequested += saved =>
        {
            restoreFocus = !saved;
            flyout.Hide();
        };
        flyout.Opened += (_, _) => editor.FocusReplacement();
        flyout.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_correctionFlyout, flyout)) return;
            _correctionFlyout = null;
            _dismissedSelection = selection;
            if (Item?.Id == selection.DictationId && FullText.IsLoaded) RestoreSelection(start, length, restoreFocus);
        };
        _correctionFlyout = flyout;
        var caret = FullText.GetRectFromCharacterIndex(start, false);
        flyout.ShowAt(FullText, new FlyoutShowOptions
        {
            Position = new global::Windows.Foundation.Point(caret.X, caret.Bottom + 6),
            ExclusionRect = caret,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard
        });
    }

    private static DictationCorrectionResult Correct(
        DictationCorrectionSelection selection, string replacement, bool remember, IReadOnlyList<DictionaryEntryRecord>? conflicts)
    {
        var result = App.Library.CorrectDictation(selection, replacement, remember, conflicts);
        if (result.Succeeded) _corrected = (selection.DictationId, remember ? "Corrected and remembered" : "Corrected");
        return result;
    }

    private void RestoreSelection(int start, int length, bool focus)
    {
        _restoringSelection = true;
        try
        {
            FullText.Select(start, length);
            if (focus) FullText.Focus(FocusState.Programmatic);
        }
        finally { _restoringSelection = false; }
    }

    private void CloseCorrection()
    {
        _selectionSettled.Stop();
        _singleTap.Stop();
        _dismissedSelection = null;
        var flyout = _correctionFlyout;
        _correctionFlyout = null;
        flyout?.Hide();
    }

    private static Style CorrectionPresenterStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(10)));
        style.Setters.Add(new Setter(CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(BackgroundProperty, ThemeBrushes.Get("MuesliSurfaceBrush")));
        style.Setters.Add(new Setter(BorderBrushProperty, ThemeBrushes.Get("MuesliBorderBrush")));
        return style;
    }
}
