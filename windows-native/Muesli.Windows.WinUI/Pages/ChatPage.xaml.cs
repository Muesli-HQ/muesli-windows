using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

/// <summary>
/// The Chat section of the sidebar. It opens on the recent chats; opening one shows only that
/// conversation, with a link back. A chat is about the meetings the user adds to it, one or
/// several, and is not tied to any meeting's page.
/// </summary>
public sealed partial class ChatPage : Page
{
    public ChatPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // Coming back from a cited meeting (its Back button) arrives here with the rail still on
        // Meetings, and should land on the chat the citation was in.
        (App.Window as MainWindow)?.ShellPage?.MarkSelected("chat");
        if (e.NavigationMode == NavigationMode.Back) Panel.Restore();
        else Panel.Load(e.Parameter as ChatPageRequest);
        DispatcherQueue.TryEnqueue(Panel.FocusQuestion);
    }

    private void BackToChats_Click(object sender, RoutedEventArgs e) => Panel.ViewModel.ShowAllChats();

    /// <summary>A new chat starts from the list of chats, where the composer is waiting.</summary>
    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        Panel.ViewModel.NewChatCommand.Execute(null);
        Panel.FocusQuestion();
    }

    private async void RenameChat_Click(object sender, RoutedEventArgs e)
    {
        if (!Panel.ViewModel.HasSavedChat) return;
        var name = new TextBox
        {
            Text = Panel.ViewModel.Title, MaxLength = 120, SelectionStart = 0, SelectionLength = Panel.ViewModel.Title.Length
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(name, "Chat name");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Rename chat",
            Content = name,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(name.Text))
            Panel.ViewModel.RenameCurrentChat(name.Text);
    }

    private async void DeleteChat_Click(object sender, RoutedEventArgs e)
    {
        if (!Panel.ViewModel.HasSavedChat) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Delete this chat?",
            Content = "Its questions and answers are removed from this PC. The meetings are not changed.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) Panel.ViewModel.DeleteCurrentChat();
    }
}
