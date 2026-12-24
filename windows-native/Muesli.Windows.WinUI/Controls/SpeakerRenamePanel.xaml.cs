using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed record SpeakerSuggestionRow(string Name, string Email, SpeakerSuggestionState State)
{
    public bool IsAvailable => State == SpeakerSuggestionState.Available;
    public bool HasEmail => Email.Length > 0;
    public string Badge => State switch
    {
        SpeakerSuggestionState.Current => "Current",
        SpeakerSuggestionState.InUse => "In use",
        SpeakerSuggestionState.Invalid => "Invalid",
        _ => ""
    };
    public string AccessibleName => Badge.Length == 0 ? $"Rename speaker to {Name}" : $"{Name}, {Badge}";
}

public sealed record SpeakerRenameChoice(string Name, string? Email, bool AddToPeople);

public sealed partial class SpeakerRenamePanel : UserControl
{
    private readonly SpeakerRename _rename;

    public SpeakerRenamePanel(SpeakerRename rename)
    {
        _rename = rename;
        InitializeComponent();
        CurrentName.Text = rename.Current;
        RenamedBadge.Visibility = Shown(rename.IsRenamed);
        NameBox.PlaceholderText = rename.Placeholder;
        NameBox.Text = rename.InitialDraft;
        RevertSection.Visibility = Shown(rename.CanRevert);
        RevertLabel.Text = rename.RevertLabel;
        ToolTipService.SetToolTip(RevertButton, $"Show this speaker as {rename.Source} again");
        AutomationProperties.SetName(RevertButton, rename.RevertLabel);
        Refresh();
        Loaded += (_, _) => { NameBox.Focus(FocusState.Programmatic); NameBox.SelectAll(); };
    }

    public event EventHandler<SpeakerRenameChoice>? Applied;
    public event EventHandler? Reverted;
    public event EventHandler? Cancelled;

    private static Visibility Shown(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void Refresh()
    {
        var draft = NameBox.Text;
        var error = _rename.Error(draft);
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = Shown(error is not null);
        ApplyButton.IsEnabled = _rename.CanApply(draft);
        var people = _rename.Matching(draft == _rename.InitialDraft ? "" : draft);
        Suggestions.ItemsSource = people.Select(person => new SpeakerSuggestionRow(person.Name, person.Email ?? "", _rename.StateOf(person))).ToList();
        SuggestionSection.Visibility = Shown(people.Count > 0);
        var add = _rename.AddToPeopleLabel(draft);
        AddToPeople.Content = add ?? "";
        AddToPeople.Visibility = Shown(add is not null);
        if (add is null) AddToPeople.IsChecked = false;
    }

    private void Apply(string name)
    {
        if (!_rename.CanApply(name)) return;
        Applied?.Invoke(this, new SpeakerRenameChoice(SpeakerTranscript.CleanLabel(name), _rename.EmailFor(name), AddToPeople.IsChecked == true));
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs args) => Refresh();

    private void NameBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != global::Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        Apply(NameBox.Text);
    }

    private void Suggestion_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string name }) Apply(name);
    }

    private void Apply_Click(object sender, RoutedEventArgs args) => Apply(NameBox.Text);
    private void Cancel_Click(object sender, RoutedEventArgs args) => Cancelled?.Invoke(this, EventArgs.Empty);
    private void Revert_Click(object sender, RoutedEventArgs args) => Reverted?.Invoke(this, EventArgs.Empty);
}
