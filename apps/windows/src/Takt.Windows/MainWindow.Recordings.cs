using Takt.Windows.Localization;
using Microsoft.UI.Xaml;

namespace Takt.Windows;

public sealed partial class MainWindow
{
    private void UpdateGlobalRecording()
    {
        GlobalRecording.Visibility = NotesView.IsRecording ? Visibility.Visible : Visibility.Collapsed;
        GlobalRecordingTime.Text = NotesView.RecordingElapsed;
        GlobalRecordingStatus.Text = NotesView.IsRecordingPaused ? LabelExtension.Get("Paused") : NotesView.RecordingTitle;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(GlobalRecording, NotesView.RecordingSummary);
        GlobalPauseIcon.Glyph = NotesView.IsRecordingPaused ? "\uE768" : "\uE769";
        var label = LabelExtension.Get(NotesView.IsRecordingPaused ? "Resume" : "Pause");
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(GlobalRecordingPause, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(GlobalRecordingPause, label);
    }
    private void GlobalRecordingPause_Click(object sender, RoutedEventArgs e)
    { NotesView.ToggleRecordingPause(); UpdateGlobalRecording(); }
    private async void GlobalRecordingStop_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    { await NotesView.StopRecordingAndSaveAsync(); UpdateGlobalRecording(); });
}
