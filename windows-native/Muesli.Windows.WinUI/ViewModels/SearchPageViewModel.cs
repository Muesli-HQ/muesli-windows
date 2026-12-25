using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed partial class SearchKindFilter(string label, LibrarySearchKind? kind, bool isPeople = false) : ObservableObject
{
    public string Label { get; } = label;
    public LibrarySearchKind? Kind { get; } = kind;
    public bool IsPeople { get; } = isPeople;
    public string AutomationId => $"Search{Label}Tab";

    [ObservableProperty] public partial int Count { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }

    public bool HasCount => Count > 0;
    public string CountLabel => Count.ToString("N0");
    public string AccessibleName => HasCount ? $"{Label}, {CountLabel}" : Label;

    partial void OnCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(AccessibleName));
    }
}

public sealed partial class SearchPageViewModel : ObservableObject
{
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan CopiedTime = TimeSpan.FromSeconds(2);

    private readonly WinUiLibraryContext _library;
    private readonly IClipboardService _clipboard;
    private readonly LibrarySearch _search;
    private readonly IReadOnlyList<LibrarySearchKind> _kinds;
    private CancellationTokenSource? _running;
    private LibrarySearchResult _found = LibrarySearchResult.Empty;
    private string _peopleQuery = "";

    public SearchPageViewModel(WinUiLibraryContext library, IClipboardService clipboard, bool includesAutoType, bool includesChat)
    {
        _library = library;
        _clipboard = clipboard;
        _search = new LibrarySearch((SqliteLibraryHistoryAdapter)library.History);
        _kinds = [.. Enum.GetValues<LibrarySearchKind>().Where(kind => includesChat || kind != LibrarySearchKind.Chat)];
        KindFilters =
        [
            new("All", null) { IsSelected = true },
            new("Dictations", LibrarySearchKind.Dictation),
            new("Meetings", LibrarySearchKind.Meeting),
            new("People", null, isPeople: true),
            new("Commands", LibrarySearchKind.Command),
            .. includesAutoType ? new[] { new SearchKindFilter("AutoType", LibrarySearchKind.AutoType) } : [],
            .. includesChat ? new[] { new SearchKindFilter("Chat", LibrarySearchKind.Chat) } : []
        ];
        Filter = KindFilters[0];
    }

    [ObservableProperty] public partial string Query { get; private set; } = "";
    [ObservableProperty] public partial SearchKindFilter Filter { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SearchResultItem> Results { get; private set; } = [];
    [ObservableProperty] public partial SearchResultItem? SelectedResult { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MeetingPerson> People { get; private set; } = [];
    [ObservableProperty] public partial MeetingPerson? HighlightedPerson { get; set; }
    [ObservableProperty] public partial MeetingPerson? SelectedPerson { get; private set; }
    [ObservableProperty] public partial SearchResultItem? PreviewResult { get; private set; }
    [ObservableProperty] public partial string CopyLabel { get; private set; } = "Copy text";
    [ObservableProperty] public partial int PeriodIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<DictationApp> Apps { get; private set; } = [];
    [ObservableProperty] public partial DictationApp? SelectedApp { get; set; }
    [ObservableProperty] public partial bool IsSearching { get; private set; }
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial string PersistenceWarning { get; private set; } = "";
    [ObservableProperty] public partial string OpenError { get; private set; } = "";

    public IReadOnlyList<SearchKindFilter> KindFilters { get; }

    public IReadOnlyList<string> Periods { get; } = ["Any time", "Today", "Past 7 days", "Past 30 days"];

    public bool HasQuery => Query.Length > 0;
    public bool HasPreview => PreviewResult is not null;
    public string PreviewSource => PreviewResult?.Source ?? "";
    public string PreviewText => PreviewResult?.FullText ?? "";
    public bool PreviewIsListedInDictations => PreviewResult?.IsListedInDictations == true;
    public bool HasSelectedPerson => SelectedPerson is not null;
    public string SelectedPersonName => SelectedPerson?.Name ?? "";
    public bool HasPersistenceWarning => PersistenceWarning.Length > 0;
    public bool HasOpenError => OpenError.Length > 0;
    public bool ListsPeople => Filter.IsPeople && !HasSelectedPerson;
    public bool ShowPeople => ListsPeople && People.Count > 0 && !HasError;
    public bool ShowResults => !ListsPeople && Results.Count > 0 && !HasError && !HasPreview;
    public bool ShowEmptyState => !ShowPeople && !ShowResults && !HasError && !HasPreview;
    public bool ShowPeriods => !ListsPeople;
    public bool ShowApps => !Filter.IsPeople && Apps.Count > 0;
    public bool ShowRefinements => ShowPeriods || ShowApps || HasSelectedPerson;

    public string PageTitle =>
        SelectedPerson is { } person ? $"Meetings with {person.Name}"
        : HasQuery ? $"Search results for “{Query}”"
        : "Search";

    public string Status =>
        HasPreview || HasError || IsIdle ? ""
        : ListsPeople ? Plural(People.Count, "person", "people")
        : MatchCount > Results.Count ? $"Top {Results.Count:N0} matches · narrow your search for more"
        : Plural(Results.Count, "match", "matches");

    public string EscapeHint => HasPreview || HasSelectedPerson ? "Esc Back" : "Esc Close";

    public string EmptyTitle =>
        IsSearching ? "Searching…"
        : ListsPeople ? "No people found."
        : IsIdle ? _kinds.Contains(LibrarySearchKind.Chat) ? "Search your words, meetings and chats" : "Search your words and meetings"
        : MatchesOtherKinds ? $"No matching {KindName}"
        : HasQuery ? "No matches. Try another word or filter."
        : "No meetings in this period";

    public string EmptyBody =>
        IsSearching ? ""
        : ListsPeople ? "People you add to a meeting appear here."
        : IsIdle ? "Type in the search box at the top of the sidebar to find anything you said, wrote or recorded."
        : MatchesOtherKinds ? "Other results match this search. Choose All to see them."
        : HasQuery ? ""
        : "Try another word or filter.";

    public string ErrorMessage => ListsPeople ? "People couldn’t load. Try again." : "Search couldn’t load. Try again.";

    public Task Completion { get; private set; } = Task.CompletedTask;

    private bool IsIdle => !HasQuery && !HasSelectedPerson && !ListsPeople;

    private int MatchCount => ShownKinds.Sum(_found.Count);

    private bool MatchesOtherKinds => Filter.Kind is not null && _kinds.Any(kind => _found.Count(kind) > 0);

    private string KindName => Filter.Kind == LibrarySearchKind.AutoType ? "AutoType text" : Filter.Label.ToLowerInvariant();

    private IReadOnlyList<LibrarySearchKind> ShownKinds =>
        HasSelectedPerson ? [LibrarySearchKind.Meeting]
        : Filter.Kind is { } only ? [only]
        : _kinds;

    private static string Plural(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";

    public void Search(string? query)
    {
        var isTyping = HasQuery;
        Query = query?.Trim() ?? "";
        PreviewResult = null;
        Refresh(isTyping ? TypingPause : TimeSpan.Zero);
    }

    public void Reload() => Refresh();

    public void Choose(SearchKindFilter filter)
    {
        if (HasSelectedPerson) LeavePerson();
        foreach (var item in KindFilters) item.IsSelected = item == filter;
        Filter = filter;
        PreviewResult = null;
        Refresh();
    }

    public void OpenPerson(MeetingPerson? person)
    {
        if (person is null) return;
        _peopleQuery = Query;
        Query = "";
        SelectedPerson = person;
        PeriodIndex = 0;
        Refresh();
    }

    public void ClosePerson()
    {
        if (!HasSelectedPerson) return;
        LeavePerson();
        Refresh();
    }

    private void LeavePerson()
    {
        if (!HasQuery) Query = _peopleQuery;
        SelectedPerson = null;
    }

    public void ShowPreview(SearchResultItem? item) => PreviewResult = item is { FullText.Length: > 0 } ? item : null;

    public void ClosePreview() => PreviewResult = null;

    [RelayCommand]
    private void Retry() => Refresh();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CopyPreviewAsync()
    {
        if (PreviewResult is not { } copied) return;
        // Prompt 9 CR-01: see AboutPageViewModel.CopyDiagnosticsAsync — a busy clipboard throws.
        try
        {
            await _clipboard.SetTextAsync(copied.FullText);
        }
        catch (Exception exception)
        {
            OpenError = $"The text couldn’t be copied: {WinUiClipboardService.DescribeFailure(exception)}";
            return;
        }

        OpenError = "";
        CopyLabel = "Copied";
        await Task.Delay(CopiedTime);
        if (PreviewResult == copied) CopyLabel = "Copy text";
    }

    public void ReportMissing() => OpenError = "This item is no longer available.";

    public bool HasMeeting(string id) => _library.ReadSnapshot().Meetings.Any(meeting => meeting.Id == id);

    public void MoveSelection(int step)
    {
        if (ShowPeople) HighlightedPerson = Next(People, HighlightedPerson, step);
        else if (ShowResults) SelectedResult = Next(Results, SelectedResult, step);
    }

    private static T Next<T>(IReadOnlyList<T> items, T? current, int step) where T : class
    {
        var index = current is null ? -1 : items.ToList().IndexOf(current);
        return items[index < 0 ? 0 : Math.Clamp(index + step, 0, items.Count - 1)];
    }

    partial void OnPeriodIndexChanged(int value) => Refresh();
    partial void OnSelectedAppChanged(DictationApp? value) => Refresh();
    partial void OnAppsChanged(IReadOnlyList<DictationApp> value) => NotifyDerived();
    partial void OnSelectedPersonChanged(MeetingPerson? value) => NotifyDerived();

    partial void OnPreviewResultChanged(SearchResultItem? value)
    {
        CopyLabel = "Copy text";
        OpenError = "";
        NotifyDerived();
    }

    partial void OnOpenErrorChanged(string value) => OnPropertyChanged(nameof(HasOpenError));

    private void Refresh(TimeSpan wait = default) => Completion = RefreshAsync(wait);

    private async Task RefreshAsync(TimeSpan wait)
    {
        _running?.Cancel();
        var running = _running = new CancellationTokenSource();
        HasError = false;
        OpenError = "";
        if (IsIdle)
        {
            Show(LibrarySearchResult.Empty, [], "");
            return;
        }

        IsSearching = true;
        NotifyDerived();
        var text = Query;
        var request = new LibrarySearchRequest
        {
            Text = text,
            Kinds = ShownKinds.ToHashSet(),
            Since = LibrarySearchRequest.StartOf((LibrarySearchPeriod)Math.Clamp(PeriodIndex, 0, Periods.Count - 1), DateTimeOffset.Now),
            AppId = ShowApps ? SelectedApp?.Id : null,
            MeetingIds = SelectedPerson?.MeetingIds.ToHashSet(StringComparer.Ordinal)
        };
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, running.Token);
            var (found, people, apps, warning) = await Task.Run(() => (
                _search.Search(request, running.Token),
                _search.People(_library.Profile.RootDirectory, text),
                HistoryApps.Distinct(_library.ReadSnapshot().Dictations.Select(item => HistoryApps.Of(item.AppId, item.AppName))),
                _library.History.LastWarning?.Trim() ?? ""), running.Token);
            if (running.IsCancellationRequested) return;
            if (!apps.SequenceEqual(Apps)) Apps = apps;
            Show(found, people, warning);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (running.IsCancellationRequested) return;
            new AppLogService().Error("Search failed.", exception);
            Show(LibrarySearchResult.Empty, [], "");
            HasError = true;
            NotifyDerived();
        }
    }

    private void Show(LibrarySearchResult found, IReadOnlyList<MeetingPerson> people, string warning)
    {
        IsSearching = false;
        PersistenceWarning = warning;
        _found = found;
        foreach (var filter in KindFilters)
        {
            filter.Count = !HasQuery ? 0
                : filter.IsPeople ? people.Count
                : filter.Kind is { } kind ? found.Count(kind)
                : _kinds.Sum(found.Count);
        }

        var (chosen, person) = (SelectedResult, HighlightedPerson);
        People = people;
        Results = [.. found.Hits.Where(hit => ShownKinds.Contains(hit.Kind)).Select(SearchResultItem.From)];
        SelectedResult = Results.FirstOrDefault(item => item.Kind == chosen?.Kind && item.Id == chosen.Id) ?? Results.FirstOrDefault();
        HighlightedPerson = People.FirstOrDefault(item => item.Id == person?.Id) ?? People.FirstOrDefault();
        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HasQuery));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(PreviewIsListedInDictations));
        OnPropertyChanged(nameof(HasSelectedPerson));
        OnPropertyChanged(nameof(SelectedPersonName));
        OnPropertyChanged(nameof(HasPersistenceWarning));
        OnPropertyChanged(nameof(ListsPeople));
        OnPropertyChanged(nameof(ShowPeople));
        OnPropertyChanged(nameof(ShowResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowPeriods));
        OnPropertyChanged(nameof(ShowApps));
        OnPropertyChanged(nameof(ShowRefinements));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(EscapeHint));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyBody));
        OnPropertyChanged(nameof(ErrorMessage));
    }
}

public sealed record SearchResultItem
{
    private const int HeadingLength = 100;

    public required LibrarySearchKind Kind { get; init; }
    public required string Id { get; init; }
    public required SearchExcerpt Heading { get; init; }
    public required SearchExcerpt Excerpt { get; init; }
    public required string FullText { get; init; }
    public required string Source { get; init; }
    public required string Caption { get; init; }

    public bool IsDictation => Kind == LibrarySearchKind.Dictation;
    public bool HasExcerpt => Excerpt.Text.Length > 0;
    public bool IsListedInDictations => Kind is LibrarySearchKind.Dictation or LibrarySearchKind.Command;
    public string AccessibleName => $"{Heading.Text}, {Caption}";

    public static SearchResultItem From(LibrarySearchHit hit)
    {
        var heading = HeadingOf(hit);
        var source = $"{KindName(hit.Kind)} · {HistoryFormat.DateAndTime(hit.CreatedAt.UtcDateTime)}";
        return new SearchResultItem
        {
            Kind = hit.Kind,
            Id = hit.Id,
            Heading = heading,
            Excerpt = heading == hit.Excerpt ? SearchExcerpt.Empty : hit.Excerpt,
            FullText = hit.FullText,
            Source = source,
            Caption = string.Join(" · ", new[]
            {
                source,
                hit.Kind == LibrarySearchKind.Meeting && hit.DurationMs > 0 ? MeetingBrowser.Duration(hit.DurationMs) : "",
                hit.App?.Name ?? "",
                hit.MatchedIn
            }.Where(part => part.Length > 0))
        };
    }

    private static SearchExcerpt HeadingOf(LibrarySearchHit hit) => hit.Kind switch
    {
        LibrarySearchKind.AutoType => new SearchExcerpt("AutoType writing", []),
        LibrarySearchKind.Meeting or LibrarySearchKind.Chat => string.IsNullOrWhiteSpace(hit.Title)
            ? new SearchExcerpt(hit.Kind == LibrarySearchKind.Chat ? "New chat" : "Untitled meeting", [])
            : new SearchExcerpt(hit.Title, hit.TitleHighlights),
        _ when hit.Title.Length <= HeadingLength => hit.Excerpt,
        _ => new SearchExcerpt(ShortText.Shorten(hit.Title, HeadingLength), [])
    };

    private static string KindName(LibrarySearchKind kind) => kind switch
    {
        LibrarySearchKind.Meeting => "Meeting",
        LibrarySearchKind.Command => "Command",
        LibrarySearchKind.AutoType => "AutoType",
        LibrarySearchKind.Chat => "Chat",
        _ => "Dictation"
    };
}
