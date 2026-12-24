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

    [ObservableProperty] public partial int Count { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

public partial class SearchPageViewModel(WinUiLibraryContext library, IClipboardService clipboard) : ObservableObject
{
    public const int AllFilter = 0;
    public const int DictationsFilter = 1;
    public const int MeetingsFilter = 2;
    public const int PeopleFilter = 3;

    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(200);
    private static readonly LibrarySearchKind[] RowsThePageDraws = [LibrarySearchKind.Dictation, LibrarySearchKind.Command, LibrarySearchKind.Meeting];

    private readonly LibrarySearch _search = new(library.History);
    private CancellationTokenSource? _running;
    private LibrarySearchResult _found = LibrarySearchResult.Empty;
    private bool _drawsEveryKind;

    [ObservableProperty] public partial string Query { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<SearchResultItem> Results { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SearchResultItem> VisibleResults { get; private set; } = [];
    [ObservableProperty] public partial int FilterIndex { get; set; }
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial string ErrorMessage { get; private set; } = "";
    [ObservableProperty] public partial string PersistenceWarning { get; private set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial bool IsSearching { get; private set; }
    [ObservableProperty] public partial int PeriodIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<DictationTargetApp> Apps { get; private set; } = [];
    [ObservableProperty] public partial DictationTargetApp? SelectedApp { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MeetingPerson> People { get; private set; } = [];
    [ObservableProperty] public partial MeetingPerson? SelectedPerson { get; private set; }
    [ObservableProperty] public partial SearchResultItem? SelectedResult { get; set; }
    [ObservableProperty] public partial SearchResultItem? PreviewResult { get; private set; }

    public IReadOnlyList<SearchKindFilter> KindFilters { get; } =
    [
        new("All", null) { IsSelected = true },
        new("Dictations", LibrarySearchKind.Dictation),
        new("Meetings", LibrarySearchKind.Meeting),
        new("People", null, isPeople: true),
        new("Commands", LibrarySearchKind.Command),
        new("AutoType", LibrarySearchKind.AutoType),
        new("Chat", LibrarySearchKind.Chat)
    ];

    public IReadOnlyList<string> Periods { get; } = ["Any time", "Today", "Past 7 days", "Past 30 days"];

    public bool HasQuery => Query.Length > 0;
    public bool HasPersistenceWarning => PersistenceWarning.Length > 0;
    public bool HasVisibleResults => VisibleResults.Count > 0;
    public bool ShowsPeople => KindFilters[FilterIndex].IsPeople && SelectedPerson is null;
    public bool HasSelectedPerson => SelectedPerson is not null;
    public bool HasPreview => PreviewResult is not null;
    public bool HasApps => Apps.Count > 0;
    public bool ShowResults => HasVisibleResults && !HasError && !ShowsPeople;
    public bool ShowPeople => ShowsPeople && People.Count > 0 && !HasError;
    public bool ShowEmptyState => !HasError && !ShowResults && !ShowPeople;
    public int DictationCount => _found.Count(LibrarySearchKind.Dictation) + _found.Count(LibrarySearchKind.Command);
    public int MeetingCount => _found.Count(LibrarySearchKind.Meeting);

    public string ResultStatus =>
        !HasQuery && SelectedPerson is null ? ""
        : ShowsPeople ? Plural(People.Count, "person", "people")
        : MatchCount > VisibleResults.Count ? $"Top {VisibleResults.Count} matches · narrow your search for more"
        : Plural(MatchCount, "match", "matches");

    private int MatchCount => DrawnKinds.Where(kind => KindFilters[FilterIndex].Kind is not { } only || Covers(only, kind)).Sum(_found.Count);

    private IReadOnlyList<LibrarySearchKind> DrawnKinds => _drawsEveryKind ? Enum.GetValues<LibrarySearchKind>() : RowsThePageDraws;

    private bool Covers(LibrarySearchKind filter, LibrarySearchKind kind) =>
        kind == filter || (!_drawsEveryKind && filter == LibrarySearchKind.Dictation && kind == LibrarySearchKind.Command);

    public string PageTitle =>
        SelectedPerson is { } person ? $"Meetings with {person.Name}"
        : HasQuery ? $"Search results for \"{Query}\""
        : "Search";

    /// <summary>
    /// P2-06 — "1 meetings" was printing on every single-result search. Both halves are
    /// pluralised from their own count.
    /// </summary>
    public string PageSummary => Plural(DictationCount, "dictation") + " · " + Plural(MeetingCount, "meeting");

    private static string Plural(int count, string noun, string? plural = null) =>
        count.ToString("N0") + " " + (count == 1 ? noun : plural ?? noun + "s");

    public string SectionHeadline => FilterIndex switch
    {
        1 => "DICTATIONS (" + DictationCount + ")",
        2 => "MEETINGS (" + MeetingCount + ")",
        PeopleFilter => "PEOPLE",
        > PeopleFilter => $"{KindFilters[FilterIndex].Label.ToUpperInvariant()} ({KindFilters[FilterIndex].Count})",
        _ => "RESULTS"
    };

    public bool ShowPageSectionLabel => ShowResults && FilterIndex != 0;

    public string EmptyTitle
    {
        get
        {
            if (IsSearching)
            {
                return "Searching…";
            }

            if (ShowsPeople)
            {
                return "No people found.";
            }

            if (!HasQuery && SelectedPerson is null)
            {
                return "Search your words, meetings and chats";
            }

            if (FilterIndex == 1 && DictationCount == 0 && MeetingCount > 0)
            {
                return "No matching dictations";
            }

            if (FilterIndex == 2 && MeetingCount == 0 && DictationCount > 0)
            {
                return "No matching meetings";
            }

            return $"No results for \"{Query}\"";
        }
    }

    public string EmptyBody
    {
        get
        {
            if (IsSearching)
            {
                return "";
            }

            if (ShowsPeople)
            {
                return "People you add to a meeting appear here.";
            }

            if (!HasQuery && SelectedPerson is null)
            {
                return "Type in the search box at the top of the sidebar to find anything you said, wrote or recorded.";
            }

            if (FilterIndex == 1 && DictationCount == 0 && MeetingCount > 0)
            {
                return "Meetings still match this query. Switch tabs to view them.";
            }

            if (FilterIndex == 2 && MeetingCount == 0 && DictationCount > 0)
            {
                return "Dictations still match this query. Switch tabs to view them.";
            }

            return "Try another word or filter.";
        }
    }

    public string ResultCount => PageSummary;

    public void ShowEveryKind()
    {
        _drawsEveryKind = true;
        RebuildVisible();
    }

    partial void OnFilterIndexChanged(int value)
    {
        foreach (var (filter, index) in KindFilters.Select((filter, index) => (filter, index))) filter.IsSelected = index == value;
        Refresh();
    }

    partial void OnPeriodIndexChanged(int value) => Refresh();

    partial void OnSelectedAppChanged(DictationTargetApp? value) => Refresh();

    public void Search(string? query)
    {
        var changed = Query.Length > 0;
        Query = query?.Trim() ?? "";
        PreviewResult = null;
        Refresh(changed ? TypingPause : TimeSpan.Zero);
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    private void Refresh(TimeSpan wait = default) => Completion = RefreshAsync(wait);

    private async Task RefreshAsync(TimeSpan wait)
    {
        _running?.Cancel();
        var running = _running = new CancellationTokenSource();
        HasError = false;
        ErrorMessage = "";
        if (Query.Length == 0 && SelectedPerson is null && !ShowsPeople)
        {
            Show(LibrarySearchResult.Empty, [], "");
            return;
        }

        IsSearching = true;
        NotifyDerived();
        var text = Query;
        var kinds = KindFilters[FilterIndex].Kind is { } only ? DrawnKinds.Where(kind => Covers(only, kind)) : DrawnKinds;
        var request = new LibrarySearchRequest
        {
            Text = text,
            Kinds = kinds.ToHashSet(),
            Since = LibrarySearchRequest.StartOf((LibrarySearchPeriod)Math.Clamp(PeriodIndex, 0, Periods.Count - 1), DateTimeOffset.Now),
            AppId = SelectedApp?.AppId,
            MeetingIds = SelectedPerson?.MeetingIds.ToHashSet(StringComparer.Ordinal)
        };
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, running.Token);
            var (found, people, apps, warning) = await Task.Run(() =>
            {
                var targets = DictationTargetApps.LoadAll(library.Profile.RootDirectory);
                var matches = _search.Search(
                    request with { DictationApps = targets.ToDictionary(item => item.Key, item => new LibrarySearchApp(item.Value.Name, item.Value.AppId)) },
                    running.Token);
                return (
                    matches,
                    _search.People(library.Profile.RootDirectory, text),
                    DictationTargetApps.Distinct(targets.Values.Reverse()),
                    library.History.LastWarning?.Trim() ?? "");
            }, running.Token);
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
            ErrorMessage = "Search couldn't load. Try again.";
            NotifyDerived();
        }
    }

    private void Show(LibrarySearchResult found, IReadOnlyList<MeetingPerson> people, string warning)
    {
        IsSearching = false;
        PersistenceWarning = warning;
        People = people;
        _found = found;
        foreach (var filter in KindFilters)
        {
            filter.Count = filter.IsPeople ? people.Count
                : filter.Kind is { } kind ? DrawnKinds.Where(drawn => Covers(kind, drawn)).Sum(found.Count)
                : DrawnKinds.Sum(found.Count);
        }

        RebuildVisible();
    }

    [RelayCommand]
    private void Retry() => Refresh();

    [RelayCommand]
    private void OpenPerson(MeetingPerson? person)
    {
        if (person is null) return;
        Query = "";
        SelectedPerson = person;
        if (FilterIndex == MeetingsFilter) Refresh();
        else FilterIndex = MeetingsFilter;
    }

    [RelayCommand]
    private void ClearPerson()
    {
        if (SelectedPerson is null) return;
        SelectedPerson = null;
        FilterIndex = PeopleFilter;
    }

    public void MoveSelection(int step)
    {
        if (VisibleResults.Count == 0) return;
        var current = SelectedResult is { } selected ? VisibleResults.ToList().FindIndex(item => item.Kind == selected.Kind && item.Id == selected.Id) : -1;
        SelectedResult = VisibleResults[current < 0 ? (step > 0 ? 0 : VisibleResults.Count - 1) : Math.Clamp(current + step, 0, VisibleResults.Count - 1)];
    }

    [RelayCommand]
    private void ShowPreview(SearchResultItem? item) => PreviewResult = item is { CopyText.Length: > 0 } ? item : null;

    [RelayCommand]
    private void ClosePreview() => PreviewResult = null;

    [RelayCommand]
    private Task CopyPreviewAsync(CancellationToken cancellationToken) => CopyDictationAsync(PreviewResult, cancellationToken);

    partial void OnPreviewResultChanged(SearchResultItem? value) => OnPropertyChanged(nameof(HasPreview));

    partial void OnSelectedPersonChanged(MeetingPerson? value) => NotifyDerived();

    partial void OnAppsChanged(IReadOnlyList<DictationTargetApp> value) => OnPropertyChanged(nameof(HasApps));

    [RelayCommand]
    private async Task CopyDictationAsync(SearchResultItem? item, CancellationToken cancellationToken)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.CopyText))
        {
            return;
        }

        // Prompt 9 CR-01: see AboutPageViewModel.CopyDiagnosticsAsync — a busy clipboard throws,
        // and this runs from an async void click handler (SearchPage.xaml.cs), so it must not escape.
        try
        {
            await clipboard.SetTextAsync(item.CopyText, cancellationToken);
            IsStatusError = false;
            StatusMessage = "Copied";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            IsStatusError = true;
            StatusMessage = $"Could not copy the text: {WinUiClipboardService.DescribeFailure(exception)}";
        }
        IsStatusOpen = true;
    }

    private void RebuildVisible()
    {
        var kinds = KindFilters[FilterIndex].Kind is { } only ? DrawnKinds.Where(kind => Covers(only, kind)) : DrawnKinds;
        Results = _found.Hits.Where(hit => kinds.Contains(hit.Kind)).Select(hit => SearchResultItem.From(hit, Query)).ToList();
        VisibleResults = KindFilters[FilterIndex].Kind is null
            ? Results.GroupBy(item => !_drawsEveryKind && item.IsCommand ? KindFilters[DictationsFilter].Label : item.SectionName)
                .SelectMany(section => TagGroup(section.ToList(), SectionLabel(section.Key), showSectionHeader: true))
                .ToList()
            : TagGroup(Results, "", showSectionHeader: false);
        SelectedResult = VisibleResults.FirstOrDefault(item => item.Kind == SelectedResult?.Kind && item.Id == SelectedResult.Id) ?? VisibleResults.FirstOrDefault();
        NotifyDerived();
    }

    private string SectionLabel(string name)
    {
        var total = KindFilters.First(filter => filter.Label == name).Count;
        return $"{name.ToUpperInvariant()} ({total})";
    }

    private static IReadOnlyList<SearchResultItem> TagGroup(
        IReadOnlyList<SearchResultItem> items,
        string label,
        bool showSectionHeader)
    {
        if (items.Count == 0)
        {
            return items;
        }

        return items
            .Select((item, index) => item with
            {
                ShowSectionHeader = showSectionHeader && index == 0,
                SectionLabel = label,
                IsGroupStart = index == 0,
                IsGroupEnd = index == items.Count - 1
            })
            .ToList();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HasQuery));
        OnPropertyChanged(nameof(HasPersistenceWarning));
        OnPropertyChanged(nameof(HasVisibleResults));
        OnPropertyChanged(nameof(ShowResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(DictationCount));
        OnPropertyChanged(nameof(MeetingCount));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSummary));
        OnPropertyChanged(nameof(SectionHeadline));
        OnPropertyChanged(nameof(ShowPageSectionLabel));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyBody));
        OnPropertyChanged(nameof(ResultCount));
        OnPropertyChanged(nameof(ResultStatus));
        OnPropertyChanged(nameof(ShowsPeople));
        OnPropertyChanged(nameof(ShowPeople));
        OnPropertyChanged(nameof(HasSelectedPerson));
    }
}

public sealed record SearchResultItem(
    string Kind,
    string Id,
    string Title,
    string HighlightSource,
    string Query,
    string CopyText,
    string ModelLabel,
    string Metadata,
    DateTime Timestamp,
    bool ShowSectionHeader = false,
    string SectionLabel = "",
    bool IsGroupStart = false,
    bool IsGroupEnd = false)
{
    public LibrarySearchKind SearchKind { get; init; }
    public string SectionName { get; init; } = "";
    public string MatchedIn { get; init; } = "";
    public string AppName { get; init; } = "";
    public string? MeetingId { get; init; }
    public IReadOnlyList<TextHighlight> Highlights { get; init; } = [];

    public bool IsDictation => Kind == "Dictation";
    public bool IsMeeting => Kind == "Meeting";
    public bool IsCommand => SearchKind == LibrarySearchKind.Command;
    public bool IsAutoType => SearchKind == LibrarySearchKind.AutoType;
    public bool IsChat => SearchKind == LibrarySearchKind.Chat;
    public bool HasMatchedIn => MatchedIn.Length > 0;
    public bool HasAppName => AppName.Length > 0;

    public string TimeLabel => Timestamp.ToLocalTime().ToString("hh:mm tt");

    public string TimestampLabel => Timestamp.ToLocalTime().ToString("MMM d, yyyy · h:mm tt");

    public static SearchResultItem From(LibrarySearchHit hit, string query)
    {
        var isMeeting = hit.Kind == LibrarySearchKind.Meeting;
        var title = hit.Title.Trim();
        var duration = FormatDuration(hit.DurationMs);
        return new SearchResultItem(
            hit.Kind switch
            {
                LibrarySearchKind.Meeting => "Meeting",
                LibrarySearchKind.AutoType => "AutoType",
                LibrarySearchKind.Chat => "Chat",
                _ => "Dictation"
            },
            hit.Id,
            title.Length > 0 ? title : isMeeting ? "Untitled meeting" : hit.Kind == LibrarySearchKind.Chat ? "New chat" : "Untitled dictation",
            hit.Excerpt.Text,
            hit.Excerpt.FirstMatch is { Length: > 0 } matched ? matched : query,
            hit.FullText,
            string.IsNullOrWhiteSpace(hit.ModelProfile) ? "Local model" : hit.ModelProfile,
            isMeeting
                ? string.Join(" • ", new[] { hit.CreatedAt.LocalDateTime.ToString("d MMM yyyy 'at' h:mm:ss tt"), duration }.Where(part => part.Length > 0))
                : duration,
            hit.CreatedAt.UtcDateTime)
        {
            SearchKind = hit.Kind,
            SectionName = hit.Kind switch
            {
                LibrarySearchKind.Meeting => "Meetings",
                LibrarySearchKind.Command => "Commands",
                LibrarySearchKind.AutoType => "AutoType",
                LibrarySearchKind.Chat => "Chat",
                _ => "Dictations"
            },
            MatchedIn = hit.MatchedIn,
            AppName = hit.App?.Name ?? "",
            MeetingId = hit.MeetingId,
            Highlights = hit.Excerpt.Highlights
        };
    }

    private static string FormatDuration(int durationMs)
    {
        var seconds = Math.Max(0, (int)Math.Round(durationMs / 1000.0));
        if (seconds >= 3600)
        {
            return $"{seconds / 3600}h {(seconds % 3600) / 60}m";
        }

        if (seconds >= 60)
        {
            var minutes = seconds / 60;
            var remaining = seconds % 60;
            return remaining == 0 ? $"{minutes}m" : $"{minutes}m {remaining}s";
        }

        return durationMs <= 0 ? "" : $"{seconds}s";
    }
}
