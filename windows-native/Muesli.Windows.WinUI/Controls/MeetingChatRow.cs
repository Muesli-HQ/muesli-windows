using CommunityToolkit.Mvvm.ComponentModel;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatRow(Guid id) : ObservableObject
{
    public Guid Id { get; } = id;

    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial bool IsPending { get; private set; }
    [ObservableProperty] public partial bool IsCurrent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSelected))]
    public partial bool IsSelected { get; private set; }

    public bool IsNotSelected => !IsSelected;

    public void Update(MeetingChatSession session, MeetingChatMutation? mutation, bool isSelected, bool isCurrent)
    {
        Title = session.Title;
        Detail = mutation switch
        {
            MeetingChatMutation.Renaming => "Renaming\u2026",
            MeetingChatMutation.Deleting => "Deleting\u2026",
            _ => MeetingChatFormat.MonthDay(session.UpdatedAt)
        };
        IsPending = mutation is not null;
        IsSelected = isSelected;
        IsCurrent = isCurrent;
    }

    public override string ToString() => $"{Title}, {Detail}{(IsSelected ? ", selected" : "")}";
}

public sealed record MeetingChatMentionRow(MeetingChatSourceChoice Meeting, bool IsAttached)
{
    public string Title => Meeting.Title;
    public string Date { get; } = MeetingChatFormat.AbbreviatedDate(Meeting.StartDate);

    public override string ToString() => $"Attach {Title}, {Date}{(IsAttached ? ", attached" : "")}";
}
