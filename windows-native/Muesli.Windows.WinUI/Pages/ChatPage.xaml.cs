using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Muesli.Windows.WinUI.Pages;

/// <summary>
/// The Chat section of the sidebar: every conversation, and a composer that needs no meeting. The chat
/// itself belongs to the app, so leaving this page neither stops an answer nor loses a draft.
/// </summary>
public sealed partial class ChatPage : Page
{
    public ChatPage()
    {
        InitializeComponent();
        if (App.MeetingChat is not null) return;
        Chat.Visibility = Visibility.Collapsed;
        Unavailable.Visibility = Visibility.Visible;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // Back from a cited meeting arrives here with the rail still on Meetings.
        (App.Window as MainWindow)?.ShellPage?.MarkSelected("chat");
    }
}
