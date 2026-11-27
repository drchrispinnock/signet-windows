using Microsoft.UI.Xaml.Controls;
using Signet.Services;

namespace Signet.App.Services;

/// <summary>
/// Windows: the in-app half of upstream's <c>DomainReminderService</c> (<c>deliverDue</c>, <c>showTest</c>) and
/// <c>SignetApp</c>'s daily check. <c>WalletHomeView</c> checks at launch and every 24 hours, lists
/// the names due soon on the dashboard and queues the alert with its other dialogs, so it waits
/// while any sheet is open. Settings asks for a check when its switch changes, and for a test
/// alert, which shows once Settings is closed (WinUI shows one dialog at a time).
/// </summary>
public static class DomainReminderAlerts
{
    public static DomainReminderService Service { get; } = new();

    /// <summary>Settings' switch changed: check again now.</summary>
    public static event Action? CheckRequested;
    /// <summary>"Show a test reminder": the alert for the soonest name, as a test.</summary>
    public static event Action<IReadOnlyList<DomainReminderService.OwnedName>>? TestRequested;

    public static void RequestCheck() => CheckRequested?.Invoke();
    public static void RequestTest(IReadOnlyList<DomainReminderService.OwnedName> names) => TestRequested?.Invoke(names);

    /// <summary>The alert: the reminder (or the list of names), Renew… or Open Tezos Domains, and OK.</summary>
    public static ContentDialog Dialog(DomainReminderService.AlertContent content, bool test = false)
    {
        var dialog = new ContentDialog
        {
            Title = (test ? "Test: " : "") + content.Title,
            Content = new TextBlock { Text = content.Message, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, MaxWidth = 440 },
            PrimaryButtonText = content.ActionTitle,
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.PrimaryButtonClick += async (_, _) =>
        {
            if (content.Url is { } url) await Windows.System.Launcher.LaunchUriAsync(url);
        };
        return dialog;
    }
}
