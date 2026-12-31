using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;
using Windows.System;

namespace Muesli.Windows.WinUI.Controls;

public sealed record DictionaryAliasItem(string Text)
{
    public string RemoveName => $"Remove {Text.Trim()}";
}

/// <summary>
/// The fields of one word or voice shortcut, shown in a dialog. Presentation only: what may be saved
/// is decided by <see cref="DictionaryEntryDraft"/>, and a refusal is shown here with the text kept.
/// </summary>
public sealed partial class DictionaryEntryEditor : UserControl
{
    private readonly DictionaryEntryDraft _initial;
    private readonly Func<DictionaryEntryDraft, string?> _save;
    private readonly ObservableCollection<DictionaryAliasItem> _aliases = [];
    private readonly bool _shortcut;
    private double? _movedThreshold;

    public event Action? CloseRequested;

    public DictionaryEntryEditor(DictionaryEntryDraft draft, Func<DictionaryEntryDraft, string?> save)
    {
        _initial = draft;
        _save = save;
        _shortcut = draft.Kind == DictionaryEntryKind.Shortcut;
        InitializeComponent();

        PhraseBox.Header = _shortcut ? "Spoken phrase" : "Preferred spelling";
        PhraseBox.PlaceholderText = _shortcut ? "For example, my signature" : "For example, Muesli";
        PhraseBox.Text = draft.Phrase;
        ReplacementBox.Visibility = _shortcut ? Visibility.Visible : Visibility.Collapsed;
        ReplacementBox.Text = draft.Replacement;

        AliasHeader.Text = _shortcut ? "Alternate spoken phrases" : "Common mishearings";
        AliasBox.PlaceholderText = _shortcut ? "Alternate spoken phrase" : "Misheard word or phrase";
        AutomationProperties.SetName(AliasBox, AliasBox.PlaceholderText);
        AutomationProperties.SetName(AliasList, AliasHeader.Text);
        foreach (var alias in draft.Aliases) _aliases.Add(new DictionaryAliasItem(alias));
        AliasList.ItemsSource = _aliases;
        ShowAliases();

        ThresholdPanel.Visibility = _shortcut ? Visibility.Collapsed : Visibility.Visible;
        ThresholdSlider.Minimum = DictionaryCorrectionService.MinimumThreshold;
        ThresholdSlider.Maximum = DictionaryCorrectionService.MaximumThreshold;
        ThresholdSlider.Value = Math.Clamp(draft.MatchingThreshold, ThresholdSlider.Minimum, ThresholdSlider.Maximum);
        ShowThreshold();
        // Hooked up last: a stored threshold outside the slider's range is kept unless it is moved.
        ThresholdSlider.ValueChanged += (_, args) =>
        {
            _movedThreshold = Math.Round(args.NewValue, 2);
            ShowThreshold();
        };

        // Only imported entries can be off, so the switch is offered only for those.
        EnabledBox.Visibility = draft.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        EnabledBox.IsChecked = draft.IsEnabled;
        EnabledBox.Content = _shortcut ? "Use this shortcut" : "Use this word";
    }

    public void FocusPhrase()
    {
        PhraseBox.Focus(FocusState.Programmatic);
        PhraseBox.SelectionStart = PhraseBox.Text.Length;
    }

    private void ShowThreshold() => ThresholdText.Text = $"{Math.Round(ThresholdSlider.Value * 100):0}%";

    private void ShowAliases() => AliasScroller.Visibility = _aliases.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private bool CommitAlias()
    {
        var alias = AliasBox.Text.Trim();
        if (alias.Length == 0) return true;
        if (DictionaryEntryRules.SamePhrase(alias, PhraseBox.Text) ||
            _aliases.Any(item => DictionaryEntryRules.SamePhrase(item.Text, alias)))
        {
            ShowError($"“{alias}” is already listed.");
            return false;
        }
        if (!DictionaryEntryRules.IsSpeakable(alias))
        {
            ShowError($"“{alias}” cannot be spoken. Start with a letter or number.");
            return false;
        }
        _aliases.Add(new DictionaryAliasItem(alias));
        AliasBox.Text = "";
        ShowAliases();
        return true;
    }

    private void Save()
    {
        // Text left in the alias box was meant to be part of the entry.
        if (!CommitAlias()) return;
        var error = _save(_initial with
        {
            Phrase = PhraseBox.Text,
            Replacement = ReplacementBox.Text,
            Aliases = _aliases.Select(item => item.Text).ToArray(),
            MatchingThreshold = _movedThreshold ?? _initial.MatchingThreshold,
            IsEnabled = EnabledBox.IsChecked == true
        });
        if (error is null) CloseRequested?.Invoke();
        else ShowError(error);
    }

    private void ShowError(string message)
    {
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
        FrameworkElementAutomationPeer.CreatePeerForElement(ValidationText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        // TextChanged can fire while the XAML tree is still being constructed.
        if (ValidationText is not null) ValidationText.Visibility = Visibility.Collapsed;
    }

    private void Phrase_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        Save();
    }

    private void Alias_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        CommitAlias();
    }

    private void Editor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    private void AddAlias_Click(object sender, RoutedEventArgs e)
    {
        CommitAlias();
        AliasBox.Focus(FocusState.Programmatic);
    }

    private void RemoveAlias_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DictionaryAliasItem item) return;
        _aliases.Remove(item);
        ShowAliases();
        if (ValidationText.Visibility == Visibility.Visible) ValidationText.Visibility = Visibility.Collapsed;
        // The button that had focus is gone; keep the keyboard in the dialog.
        AliasBox.Focus(FocusState.Programmatic);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
