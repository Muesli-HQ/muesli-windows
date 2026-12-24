using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Mcp;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// macOS MCPConnectionsSettings (e4a58e1): add, inspect and remove MCP connections, and choose which of their tools
/// chat may use. Differs from macOS: a connection can be turned off as a whole, an access token can be entered here
/// because it is kept in Windows Credential Manager, and a check that takes long can be cancelled.
/// </summary>
public sealed partial class McpConnectionsView : UserControl
{
    private static McpConnections Connections => App.McpConnections;
    private static McpConnectionStore Store => App.McpConnections.Store;

    private readonly ContentControl _body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly StackPanel _rows = new() { Spacing = 14 };
    private readonly StackPanel _busy = new() { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
    private readonly TextBlock _busyText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock _intro;
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly Dictionary<string, McpConnection> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Button> _inspectButtons = [];
    private IReadOnlyList<string> _unreadable = [];
    private (string Name, Guid Revision, IReadOnlyList<McpToolInfo> Tools)? _inspected;
    private CancellationTokenSource? _work;
    private bool _messageIsError;

    public McpConnectionsView()
    {
        _intro = Text("Import a connection, then choose which tools chat can use. Inspecting a local server runs its command on this PC.", 12);
        _intro.IsTextSelectionEnabled = true;

        var fromUrl = new MenuFlyoutItem { Text = "From server URL…" };
        fromUrl.Click += async (_, _) => await AddRemoteAsync();
        var fromFile = new MenuFlyoutItem { Text = "From Codex JSON file…" };
        fromFile.Click += async (_, _) => await AddFileAsync();
        AutomationProperties.SetAutomationId(fromUrl, "McpAddFromUrl");
        AutomationProperties.SetAutomationId(fromFile, "McpAddFromFile");
        var add = new DropDownButton { Content = "Add connection", Flyout = new MenuFlyout { Items = { fromUrl, fromFile } } };
        AutomationProperties.SetAutomationId(add, "McpAddConnection");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Action("Import from Codex…", "McpImportCodex", async () => await ImportAsync(McpImportSource.Codex)));
        actions.Children.Add(Action("Import from Claude Code…", "McpImportClaude", async () => await ImportAsync(McpImportSource.ClaudeCode)));
        actions.Children.Add(add);
        SizeChanged += (_, args) => actions.Orientation = args.NewSize.Width < 520 ? Orientation.Vertical : Orientation.Horizontal;

        _busy.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
        _busy.Children.Add(_busyText);
        _busy.Children.Add(Action("Cancel", "McpCancel", () => _work?.Cancel()));
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_message, "McpMessage");

        _body.Content = new StackPanel { Spacing = 14, Children = { actions, _rows } };
        Content = new StackPanel { Spacing = 14, Children = { _intro, _busy, _message, _body } };

        Loaded += async (_, _) => { App.Window.Activated += Window_Activated; await RefreshAsync(force: true); };
        Unloaded += (_, _) => { App.Window.Activated -= Window_Activated; _work?.Cancel(); };
        ActualThemeChanged += (_, _) => Render();
    }

    /// <summary>Another copy of this profile's window may have changed the connections meanwhile.</summary>
    private async void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated && _work is null) await RefreshAsync();
    }

    private async Task RefreshAsync(bool force = false)
    {
        try
        {
            var (connections, unreadable) = await Task.Run(Store.Inventory);
            if (!force && Signature(connections, unreadable) == Signature(_items.Values, _unreadable)) return;
            _items.Clear();
            foreach (var item in connections) _items[item.Name] = item;
            _unreadable = unreadable;
            Render();
        }
        catch (Exception exception) { Report(exception); }
    }

    private static string Signature(IEnumerable<McpConnection> connections, IEnumerable<string> unreadable) =>
        string.Join("|", connections.Select(item => $"{item.Name}{item.Revision}").Concat(unreadable).Order(StringComparer.Ordinal));

    // ── Rows ────────────────────────────────────────────────────────────────────────────────────

    private void Render()
    {
        _intro.Foreground = _busyText.Foreground = Brush("MuesliTextSecondaryBrush");
        _message.Foreground = Brush(_messageIsError ? "MuesliWarningTextBrush" : "MuesliTextSecondaryBrush");
        _rows.Children.Clear();
        _inspectButtons.Clear();
        foreach (var item in _items.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)) _rows.Children.Add(Card(ConnectionRows(item)));
        foreach (var name in _unreadable)
        {
            var remove = Action("Remove", "McpRemove_" + name, async () =>
            {
                if (await ConfirmRemoveAsync(name)) await RunAsync("Removing…", _ => Task.Run(() => Store.RemoveUnreadable(name)));
            });
            AutomationProperties.SetName(remove, "Remove " + name);
            _rows.Children.Add(Card(Row(name, "Couldn’t read this connection. Remove it to import it again.", remove)));
        }
        if (_rows.Children.Count == 0) _rows.Children.Add(Text("No connections yet.", 13));
    }

    private StackPanel ConnectionRows(McpConnection item)
    {
        var name = item.Name;
        var inspect = Action("Inspect tools", "McpInspect_" + name, async () => await InspectAsync(name));
        AutomationProperties.SetName(inspect, "Inspect tools of " + name);
        _inspectButtons[name] = inspect;
        var remove = Action("Remove", "McpRemove_" + name, async () =>
        {
            if (_items.GetValueOrDefault(name) is { } current && await ConfirmRemoveAsync(name)) await RunAsync("Removing…", _ => Task.Run(() => Store.Remove(current)));
        });
        AutomationProperties.SetName(remove, "Remove " + name);
        var enabled = Switch(item.Enabled, $"Use {name} in chat", "McpEnabled_" + name, on => SaveAsync(name, current => Store.SetEnabled(current, on)));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { inspect, remove, enabled } };
        var rows = new StackPanel();
        rows.Children.Add(Row(name, item.IsLocal ? $"Runs {item.Destination} on this PC" : "Connects to " + item.Destination, actions));
        if (item.IsLocal) rows.Children.Add(Arguments(item));

        var catalog = _inspected is { } seen && seen.Name == name && seen.Revision == item.Revision ? seen.Tools : null;
        var tools = (catalog ?? []).Concat(item.Tools.Where(granted => catalog?.Any(tool => tool.Name == granted.Name) != true)).ToList();
        if (tools.Count == 0)
        {
            var none = Text(catalog is null ? "No tools enabled. Inspect the tools to choose some." : "This server has no available tools.", 12);
            none.Margin = new Thickness(16, 0, 16, 12);
            rows.Children.Add(none);
        }
        foreach (var tool in tools)
        {
            rows.Children.Add(new Border { Height = 1, Margin = new Thickness(16, 0, 16, 0), Background = Brush("MuesliBorderSoftBrush") });
            var allow = Switch(item.Tools.Any(granted => granted.Name == tool.Name), $"Let chat use {tool.Name} from {name}", $"McpTool_{name}_{tool.Name}",
                on => SaveAsync(name, current => Store.SetTools(current, [.. current.Tools.Where(granted => granted.Name != tool.Name), .. on ? new[] { tool } : []])));
            var row = Row(tool.Name, tool.Description, allow, oneLine: true);
            // The server wrote this text. It is shown as plain text and nothing more.
            if (tool.Description.Length > 0) ToolTipService.SetToolTip(row, tool.Description);
            rows.Children.Add(row);
        }
        return rows;
    }

    /// <summary>What a local server is started with. It can hold credentials, so it is read only when opened.</summary>
    private Expander Arguments(McpConnection item)
    {
        var text = Text("", 12);
        text.FontFamily = (FontFamily)Application.Current.Resources["MuesliMonoFontFamily"];
        text.IsTextSelectionEnabled = true;
        var expander = new Expander
        {
            Header = "Command arguments", Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(16, 0, 16, 12)
        };
        AutomationProperties.SetName(expander, "Command arguments of " + item.Name);
        expander.Expanding += async (_, _) =>
        {
            if (_items.GetValueOrDefault(item.Name) is not { } current) return;
            try
            {
                var definition = await Task.Run(() => Store.Definition(current));
                text.Text = definition.Transport.Args is { Count: > 0 } arguments ? string.Join('\n', arguments) : "None";
            }
            catch (Exception exception) { text.Text = Describe(exception); }
        };
        return expander;
    }

    // ── Actions ─────────────────────────────────────────────────────────────────────────────────

    private async Task InspectAsync(string name)
    {
        if (_items.GetValueOrDefault(name) is not { } item) return;
        await RunAsync($"Checking {name}…", async cancellationToken =>
        {
            var tools = await Connections.InspectAsync(item, cancellationToken);
            _inspected = (item.Name, item.Revision, tools);
            Say($"{name} answered with {tools.Count} available tool{(tools.Count == 1 ? "" : "s")}.");
        });
        if (_inspectButtons.TryGetValue(name, out var button)) button.Focus(FocusState.Programmatic);
    }

    /// <summary>Saves a switch. The rows stay as they are, so the keyboard focus does too.</summary>
    private async Task SaveAsync(string name, Func<McpConnection, McpConnection> change)
    {
        await _saving.WaitAsync();
        try
        {
            if (_items.GetValueOrDefault(name) is not { } current) return;
            var saved = await Task.Run(() => change(current));
            _items[name] = saved;
            if (_inspected is { } seen && seen.Name == name) _inspected = (name, saved.Revision, seen.Tools);
            Say("");
        }
        catch (Exception exception)
        {
            Report(exception);
            await RefreshAsync(force: true);
        }
        finally { _saving.Release(); }
    }

    private async Task RunAsync(string label, Func<CancellationToken, Task> action)
    {
        if (_work is not null) return;
        using var work = _work = new CancellationTokenSource();
        Say("");
        _busyText.Text = label;
        _busy.Visibility = Visibility.Visible;
        _body.IsEnabled = false;
        try { await action(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { Say("Cancelled."); }
        catch (Exception exception) { Report(exception); }
        finally
        {
            _work = null;
            _busy.Visibility = Visibility.Collapsed;
            _body.IsEnabled = true;
        }
        await RefreshAsync(force: true);
    }

    private static async Task<bool> ConfirmRemoveAsync(string name) =>
        await App.Dialogs.ConfirmDestructiveAsync("Chat can no longer use it, and its saved address, arguments and credentials are deleted from this PC.",
            $"Remove {name}?", "Remove", "Cancel") == AppDialogChoice.Primary;

    private async Task AddFileAsync()
    {
        if (await App.FilePickers.PickOpenFileAsync(new FilePickerRequest("Add a connection", [".json"])) is not { } picked) return;
        await RunAsync("Adding connection…", async _ => Added(await Task.Run(() => Store.Add(McpServerDefinition.ReadFile(picked.Path)))));
    }

    private void Added(McpConnection connection) => Say($"Added {connection.Name}. Inspect its tools, then choose which ones chat can use.");

    private async Task AddRemoteAsync()
    {
        var name = new TextBox { Header = "Connection name", MaxLength = 100 };
        var url = new TextBox { Header = "MCP endpoint URL", PlaceholderText = "https://" };
        var token = new PasswordBox { Header = "Access token (optional)", PlaceholderText = "Kept in Windows Credential Manager" };
        var variable = new TextBox { Header = "Or an environment variable that holds the token (optional)" };
        AutomationProperties.SetAutomationId(name, "McpRemoteName");
        AutomationProperties.SetAutomationId(url, "McpRemoteUrl");
        AutomationProperties.SetAutomationId(token, "McpRemoteToken");
        var problem = Problem();
        var dialog = Dialog("Add a hosted MCP server", new StackPanel { Spacing = 12, Width = 440, Children = { name, url, token, variable, problem } });
        dialog.PrimaryButtonText = "Add connection";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;
        void Changed(object sender, TextChangedEventArgs args) => dialog.IsPrimaryButtonEnabled = name.Text.Trim().Length > 0 && url.Text.Trim().Length > 0;
        name.TextChanged += Changed;
        url.TextChanged += Changed;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var definition = McpImportDiscovery.Remote(name.Text.Trim(), url.Text.Trim(), token.Password.Trim(), variable.Text.Trim());
                Added(await Task.Run(() => Store.Add(definition)));
            }
            catch (Exception exception)
            {
                problem.Text = Describe(exception);
                args.Cancel = true;
            }
            finally { deferral.Complete(); }
        };
        if (await dialog.ShowInTurnAsync() == ContentDialogResult.Primary) await RefreshAsync(force: true);
    }

    /// <summary>macOS MCPImportSheet: the servers another app has set up, in its own settings or in one project.</summary>
    private async Task ImportAsync(McpImportSource source)
    {
        var claude = App.Settings.Load().ClaudeCodeExecutablePath;
        var discovery = new McpImportDiscovery(Connections.Launcher, () => ClaudeCodeSummarizer.LocateExecutable(claude));
        var existing = _items.Keys.Concat(_unreadable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? project = null;
        CancellationTokenSource? work = null;

        var folder = Text("User configuration", 13);
        folder.TextTrimming = TextTrimming.CharacterEllipsis;
        folder.TextWrapping = TextWrapping.NoWrap;
        var choose = Action("Choose project…", "McpChooseProject", () => { });
        var ring = new ProgressRing { Width = 16, Height = 16 };
        var status = Text("", 13);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var progress = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ring, status } };
        var list = new StackPanel { Spacing = 10 };
        var problem = Problem();
        var body = new StackPanel { Spacing = 12, Width = 460, Children = { Row(folder, choose) } };
        if (source == McpImportSource.ClaudeCode) body.Children.Add(Text("Claude Code checks configured servers when listing connections.", 12));
        body.Children.Add(progress);
        body.Children.Add(new ScrollViewer { MaxHeight = 300, Content = list });
        body.Children.Add(problem);
        var dialog = Dialog("Import from " + McpImportDiscovery.DisplayName(source), body);
        dialog.CloseButtonText = "Close";

        void Show(string text, bool busy)
        {
            status.Text = text;
            ring.IsActive = busy;
            ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            progress.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Each start replaces what was running, so a late answer never fills in another folder's list.
        async Task StartAsync(string label, Func<CancellationToken, Task> action)
        {
            work?.Cancel();
            using var current = work = new CancellationTokenSource();
            problem.Text = "";
            Show(label, busy: true);
            try
            {
                await action(current.Token);
                if (work == current) Show(list.Children.Count == 0 ? "No MCP servers found in this configuration." : "", busy: false);
            }
            catch (Exception exception)
            {
                if (work != current) return;
                Show("", busy: false);
                if (!current.IsCancellationRequested) problem.Text = Describe(exception);
            }
            finally { if (work == current) work = null; }
        }

        Task FindAsync()
        {
            list.Children.Clear();
            return StartAsync("Finding servers…", async cancellationToken =>
            {
                foreach (var candidate in await discovery.DiscoverAsync(source, project, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FrameworkElement action = Text(existing.Contains(candidate.Name) ? "Already added" : "", 12);
                    if (!existing.Contains(candidate.Name) && candidate.Unavailable is null)
                    {
                        var import = Action("Import", "McpImport_" + candidate.Name, async () =>
                        {
                            list.IsHitTestVisible = false;
                            await StartAsync($"Importing {candidate.Name}…", async token =>
                            {
                                var definition = await discovery.DefinitionAsync(candidate, source, project, token);
                                token.ThrowIfCancellationRequested();
                                Added(await Task.Run(() => Store.Add(definition), CancellationToken.None));
                                dialog.Hide();
                            });
                            list.IsHitTestVisible = true;
                        });
                        AutomationProperties.SetName(import, "Import " + candidate.Name);
                        action = import;
                    }
                    list.Children.Add(Row(candidate.Name, candidate.Unavailable ?? candidate.Detail, action, padded: false));
                }
            });
        }

        choose.Click += async (_, _) =>
        {
            if (await App.FilePickers.PickFolderAsync("Choose a project") is not { Length: > 0 } picked) return;
            project = folder.Text = picked;
            await FindAsync();
        };
        dialog.Opened += async (_, _) => await FindAsync();
        await dialog.ShowInTurnAsync();
        work?.Cancel();
        await RefreshAsync(force: true);
    }

    // ── Shared pieces ───────────────────────────────────────────────────────────────────────────

    /// <summary>Only messages written for the user are shown. They never quote a credential or a server's own text.</summary>
    private static string Describe(Exception exception)
    {
        if (exception is McpConnectionException) return exception.Message;
        App.LogMcp("Connection settings failed. type=" + exception.GetType().Name);
        return "Windows couldn’t save or read this connection. Try again.";
    }

    private void Report(Exception exception) => Say(Describe(exception), error: true);

    private void Say(string text, bool error = false)
    {
        _messageIsError = error;
        _message.Text = text;
        _message.Foreground = Brush(error ? "MuesliWarningTextBrush" : "MuesliTextSecondaryBrush");
        _message.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Brush Brush(string key) => ThemeBrushes.Get(key, ActualTheme);

    private TextBlock Text(string text, double size, string brush = "MuesliTextSecondaryBrush") =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush(brush) };

    private TextBlock Problem()
    {
        var problem = Text("", 13, "MuesliWarningTextBrush");
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);
        AutomationProperties.SetAutomationId(problem, "McpDialogProblem");
        return problem;
    }

    private static Button Action(string label, string id, Action click)
    {
        var button = new Button { Content = label, Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"], VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => click();
        return button;
    }

    private static ToggleSwitch Switch(bool on, string name, string id, Func<bool, Task> save)
    {
        var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 40, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name);
        ToolTipService.SetToolTip(toggle, name);
        AutomationProperties.SetAutomationId(toggle, id);
        toggle.Toggled += async (_, _) => await save(toggle.IsOn);
        return toggle;
    }

    private static Border Card(UIElement content) => new()
    {
        Style = (Style)Application.Current.Resources["MuesliSettingsGroupStyle"], CornerRadius = new CornerRadius(10), Child = content
    };

    private Grid Row(string title, string detail, FrameworkElement action, bool oneLine = false, bool padded = true)
    {
        var heading = Text(title, 14, "MuesliTextPrimaryBrush");
        if (!oneLine) heading.FontWeight = FontWeights.SemiBold;
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { heading } };
        if (detail.Length > 0)
        {
            var help = Text(detail, 12);
            if (oneLine) (help.MaxLines, help.TextWrapping, help.TextTrimming) = (1, TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
            text.Children.Add(help);
        }
        var row = Row(text, action);
        if (padded) row.Padding = new Thickness(16, 10, 16, 10);
        return row;
    }

    private static Grid Row(FrameworkElement text, FrameworkElement action)
    {
        var row = new Grid { ColumnSpacing = 16, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        Grid.SetColumn(action, 1);
        row.Children.Add(text);
        row.Children.Add(action);
        return row;
    }

    private ContentDialog Dialog(string title, object content)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = content };
        AutomationProperties.SetName(dialog, title);
        return dialog;
    }
}
