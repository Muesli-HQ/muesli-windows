using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record MeetingPersonListItem(MeetingPerson Person)
{
    public string Name => Person.Name;
    public string Email => Person.Email ?? "";
    public bool HasEmail => Person.Email is not null;
    public string DeleteLabel => $"Delete {Name}";
    public string AccessibleName => HasEmail ? $"{Name}, {Email}" : Name;

    public override string ToString() => AccessibleName;
}

public sealed record PersonMeetingListItem(string Id, string Title, string TimeLabel)
{
    public override string ToString() => $"{Title}, {TimeLabel}";
}

public sealed record DuplicatePeopleListItem(DuplicateMeetingPeople Pair)
{
    public string Names => $"{Pair.First.Name} · {Pair.Second.Name}";
    public string Evidence => $"Same email: {Pair.SharedEmail}";
    public string ReviewLabel => $"Review {Pair.First.Name} and {Pair.Second.Name}";
}

public sealed record MergedPeopleListItem(MeetingPeopleMerge Merge)
{
    public string Names => $"{Merge.SourceName} → {Merge.TargetName}";
    public string UndoLabel => $"Undo merging {Merge.SourceName} into {Merge.TargetName}";
}

public partial class MeetingPeopleViewModel(string profileRoot, IAppDialogService dialogs) : ObservableObject
{
    private IReadOnlyList<MeetingListItem> _meetings = [];
    private IReadOnlyList<MeetingPerson> _people = [];
    private string? _selectedId;

    [ObservableProperty]
    public partial ObservableCollection<object> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial MeetingPersonListItem? Selected { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<DuplicatePeopleListItem> Duplicates { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<MergedPeopleListItem> Merges { get; private set; } = [];

    [ObservableProperty]
    public partial string Error { get; private set; } = "";

    public bool ShowsDirectory => Selected is null;
    public bool ShowsPerson => Selected is not null;
    public bool HasDuplicates => Duplicates.Count > 0;
    public bool HasMerges => Merges.Count > 0;
    public bool HasError => Error.Length > 0;
    public string SelectedName => Selected?.Name ?? "";
    public string SelectedEmails => Selected is null ? "" : string.Join(", ", Selected.Person.Emails);
    public bool HasSelectedEmails => SelectedEmails.Length > 0;
    public bool HasRows => Rows.Count > 0;

    public string EmptyLabel =>
        ShowsPerson ? "No meetings found."
        : _people.Count == 0 ? "No people found. People you add to a meeting appear here."
        : "No people found.";

    public void Load(IReadOnlyList<MeetingListItem> meetings)
    {
        _meetings = meetings;
        var directory = MeetingPeople.Read(profileRoot, meetings.Select(meeting => meeting.Id).ToHashSet(StringComparer.Ordinal));
        _people = directory.People;
        Duplicates = directory.Duplicates.Select(pair => new DuplicatePeopleListItem(pair)).ToList();
        Merges = directory.Merges.Select(merge => new MergedPeopleListItem(merge)).ToList();
        Show();
    }

    public void ShowAll()
    {
        _selectedId = null;
        Query = "";
        Show();
    }

    public void Open(MeetingPersonListItem person)
    {
        _selectedId = person.Person.Id;
        Show();
    }

    [RelayCommand]
    private void Close()
    {
        _selectedId = null;
        Show();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ReviewAsync(DuplicatePeopleListItem? item)
    {
        if (item?.Pair is not { } pair) return;
        var choice = await dialogs.ChooseAsync(
            "Choose a name for the merged person. Their meetings and email addresses will be combined. You can undo this from Merged people.",
            "Merge these people?", $"Merge as {pair.First.Name}", $"Merge as {pair.Second.Name}", "Cancel");
        if (choice == AppDialogChoice.Primary) Change(() => MeetingPeople.Merge(profileRoot, pair.First, pair.Second));
        else if (choice == AppDialogChoice.Secondary) Change(() => MeetingPeople.Merge(profileRoot, pair.Second, pair.First));
    }

    [RelayCommand]
    private void UndoMerge(MergedPeopleListItem? item)
    {
        if (item is not null) Change(() => MeetingPeople.UndoMerge(profileRoot, item.Merge.Id));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DeleteAsync(MeetingPersonListItem? person)
    {
        if (person is null) return;
        var choice = await dialogs.ConfirmDestructiveAsync(
            $"This removes {person.Name} from People and unlinks them from their meetings. Transcripts are not affected.",
            $"Delete {person.Name}?", "Delete Person", "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        Change(() => MeetingPeople.Delete(profileRoot, person.Person.Id));
    }

    private void Change(Action change)
    {
        var error = "";
        try
        {
            change();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = exception.Message;
        }
        Load(_meetings);
        Error = error;
    }

    private void Show()
    {
        Error = "";
        var person = _people.FirstOrDefault(person => person.Id == _selectedId);
        _selectedId = person?.Id;
        Selected = person is null ? null : new MeetingPersonListItem(person);
        Rows = new ObservableCollection<object>(person is null
            ? _people.Where(candidate => candidate.Matches(Query)).Select(match => new MeetingPersonListItem(match))
            : MeetingsOf(person));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(EmptyLabel));
    }

    private IEnumerable<PersonMeetingListItem> MeetingsOf(MeetingPerson person)
    {
        var ids = person.MeetingIds.ToHashSet(StringComparer.Ordinal);
        return _meetings.Where(meeting => ids.Contains(meeting.Id))
            .OrderByDescending(meeting => meeting.Timestamp)
            .Select(meeting => new PersonMeetingListItem(meeting.Id, meeting.Title,
                MeetingBrowser.Timestamp(meeting.Timestamp, System.Globalization.CultureInfo.CurrentCulture)));
    }

    partial void OnQueryChanged(string value)
    {
        if (ShowsDirectory) Show();
    }

    partial void OnSelectedChanged(MeetingPersonListItem? value)
    {
        OnPropertyChanged(nameof(ShowsDirectory));
        OnPropertyChanged(nameof(ShowsPerson));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedEmails));
        OnPropertyChanged(nameof(HasSelectedEmails));
    }

    partial void OnDuplicatesChanged(IReadOnlyList<DuplicatePeopleListItem> value) => OnPropertyChanged(nameof(HasDuplicates));

    partial void OnMergesChanged(IReadOnlyList<MergedPeopleListItem> value) => OnPropertyChanged(nameof(HasMerges));

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));
}
