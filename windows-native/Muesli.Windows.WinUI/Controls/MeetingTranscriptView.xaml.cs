using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class TranscriptTurn : ObservableObject
{
    private const double TurnGap = 12;
    private const double SameSpeakerGap = 4;
    private readonly int _index;

    public TranscriptTurn(int index, TranscriptChatMessage message, TranscriptChatMessage? previous, bool allowsRename)
    {
        _index = index;
        Message = message;
        Show(message, previous, allowsRename);
    }

    public TranscriptChatMessage Message { get; private set; }
    public string Text => Message.Text;
    public string Speaker => Message.Speaker ?? "";
    public string Timestamp => Message.Timestamp ?? "";
    public bool StartsGroup { get; private set; }
    public bool ShowsHeader => StartsGroup && (Speaker.Length > 0 || Timestamp.Length > 0);
    public bool CanRename { get; private set; }
    public bool ShowsFixedName => !CanRename && Speaker.Length > 0;
    public Thickness Spacing => new(0, _index == 0 ? 0 : StartsGroup ? TurnGap : SameSpeakerGap, 0, 0);
    public string RenameLabel => $"Rename speaker {Speaker}";
    public string RenameId => $"MeetingTurnSpeaker{_index}";
    public string AccessibleText => string.Join(", ", new[] { Speaker, Timestamp, Text }.Where(part => part.Length > 0));

    [ObservableProperty] public partial bool IsHighlighted { get; set; }

    public void Show(TranscriptChatMessage message, TranscriptChatMessage? previous, bool allowsRename)
    {
        Message = message;
        StartsGroup = previous is null || message.Speaker is null || message.SourceSpeaker != previous.SourceSpeaker;
        CanRename = allowsRename && SpeakerRename.CanRename(message.SourceSpeaker);
        OnPropertyChanged("");
    }
}

public sealed partial class TranscriptTurnTemplates : DataTemplateSelector
{
    public DataTemplate? Yours { get; set; }
    public DataTemplate? Others { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is TranscriptTurn { Message.IsYou: true } ? Yours : Others;
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed record SpeakerRenameRequest(string SourceSpeaker, FrameworkElement Anchor);

public sealed partial class MeetingTranscriptView : UserControl
{
    public static readonly DependencyProperty MessagesProperty = DependencyProperty.Register(
        nameof(Messages), typeof(IReadOnlyList<TranscriptChatMessage>), typeof(MeetingTranscriptView),
        new PropertyMetadata(null, (view, _) => ((MeetingTranscriptView)view).Update()));

    public static readonly DependencyProperty AllowsRenameProperty = DependencyProperty.Register(
        nameof(AllowsRename), typeof(bool), typeof(MeetingTranscriptView),
        new PropertyMetadata(true, (view, _) => ((MeetingTranscriptView)view).Update()));

    private List<TranscriptTurn> _turns = [];

    public MeetingTranscriptView() => InitializeComponent();

    public event EventHandler<SpeakerRenameRequest>? RenameRequested;

    public IReadOnlyList<TranscriptChatMessage>? Messages
    {
        get => (IReadOnlyList<TranscriptChatMessage>?)GetValue(MessagesProperty);
        set => SetValue(MessagesProperty, value);
    }

    public bool AllowsRename
    {
        get => (bool)GetValue(AllowsRenameProperty);
        set => SetValue(AllowsRenameProperty, value);
    }

    public void Highlight(int? index)
    {
        for (var turn = 0; turn < _turns.Count; turn++) _turns[turn].IsHighlighted = turn == index;
        if (index is not { } target || target < 0 || target >= _turns.Count) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (target >= _turns.Count || !IsLoaded) return;
            var element = Turns.GetOrCreateElement(target);
            element.UpdateLayout();
            element.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false });
        });
    }

    private void Update()
    {
        var messages = Messages ?? [];
        TranscriptChatMessage? Before(int index) => index == 0 ? null : messages[index - 1];
        if (_turns.Count == messages.Count && _turns.Select(turn => turn.Message.IsYou).SequenceEqual(messages.Select(message => message.IsYou)))
        {
            for (var index = 0; index < messages.Count; index++) _turns[index].Show(messages[index], Before(index), AllowsRename);
            return;
        }
        _turns = messages.Select((message, index) => new TranscriptTurn(index, message, Before(index), AllowsRename)).ToList();
        Turns.ItemsSource = _turns;
    }

    private void Speaker_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: TranscriptTurn { Message.SourceSpeaker: { } source } } anchor)
            RenameRequested?.Invoke(this, new SpeakerRenameRequest(source, anchor));
    }
}
