using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Takt.Windows.Localization;

namespace Takt.Windows;

public sealed partial class MainWindow
{
    private (string Workspace, string Reason)? lastSyncFailure;

    private string SyncFailureReason()
    {
        var reasons = library.Queue.Select(change => change.Error).Append(noteState.Error);
        if (lastSyncFailure is { } failure && failure.Workspace == library.Workspace)
            reasons = reasons.Prepend(failure.Reason);
        return string.Join("\n", reasons.Where(reason => !string.IsNullOrWhiteSpace(reason)).Distinct());
    }

    private void UpdateSyncStatus()
    {
        var failed = SyncFailureReason().Length > 0;
        var status = syncing ? LabelExtension.Get("Syncing…") : failed ? LabelExtension.Get("Synchronization error") :
            library.Profile is null ? LabelExtension.Get("Saved on this device") :
            library.Queue.Count > 0 || noteState.Pending > 0 ? LabelExtension.Get("Pending synchronization") : LabelExtension.Get("Up to date");
        SyncStatus.Text = LabelExtension.Get(status);
        StatusButton.IsEnabled = failed && !syncing;
    }

    private async void Status_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var reason = SyncFailureReason();
        if (reason.Length == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = LabelExtension.Get("Synchronization error"),
            Content = new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = LabelExtension.Get("Retry synchronization"),
            IsPrimaryButtonEnabled = library.Profile is not null,
            SecondaryButtonText = library.Queue.Any(q => q.Error is not null) ? LabelExtension.Get("Review failed changes") : "",
            CloseButtonText = LabelExtension.Get("Close")
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary) await SynchronizeAsync();
        else if (result == ContentDialogResult.Secondary) Queue_Click(sender, e);
    });
}
