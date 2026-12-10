using Takt.Windows.Localization;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Takt.Core.Notes;
using Takt.Windows.Services;
using global::Windows.Storage;
using global::Windows.Storage.Pickers;
using global::Windows.System;
using WinRT.Interop;

namespace Takt.Windows.Controls;

public sealed partial class NotesWorkspace
{
    private sealed record AudioContext(string Workspace, string NoteId, string Title);
    private readonly NoteAudioLibrary audio = new();
    private readonly NoteRecorder recorder = new();
    private readonly DispatcherTimer recordingClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? transcribing;
    private AudioContext? transcriptionContext;
    private TaskCompletionSource? transcriptionFinished;
    private string? recordingWorkspace, recordingNoteId, recordingTitle;
    private string? activeClipPath;
    private HashSet<string> insertedClips = [];
    private readonly Dictionary<string, (TranscriptionSegmentException Error, TranscriptionSettings Settings)> clipIssues = [];
    private TranscriptionProgress? clipProgress;
    private TextBlock? progressText;
    private bool startingTranscription;
    public bool IsRecordingPaused => recorder.IsPaused;
    public string RecordingSummary => (recorder.IsPaused ? LabelExtension.Get("Paused") : LabelExtension.Get("Recording")) + " · " + RecordingElapsed + " · " + (string.IsNullOrWhiteSpace(recordingTitle) ? LabelExtension.Get("New note") : recordingTitle);
    internal string RecordingTitle => string.IsNullOrWhiteSpace(recordingTitle) ? LabelExtension.Get("New note") : recordingTitle;
    public string RecordingElapsed => recorder.Duration.ToString(recorder.Duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
    public event EventHandler? RecordingChanged;
    public void ToggleRecordingPause()
    {
        recorder.TogglePause(); PauseRecording.Content = recorder.IsPaused ? LabelExtension.Get("Resume") : LabelExtension.Get("Pause");
        RecordingLabel.Text = RecordingSummary; RecordingChanged?.Invoke(this, EventArgs.Empty);
    }
    public Task StopRecordingAndSaveAsync() => SerializeAsync(StopRecordingAsync);
    private async Task StartRecordingAsync(bool call)
    {
        if (recorder.IsRecording) throw new InvalidOperationException("A recording is already running.");
        // Finish cleanup of a device failure before reusing the recorder.
        await StopRecordingAsync();
        await SaveCoreAsync(); if (draft is null) await CreateNoteCoreAsync();
        if (draft!.Document.DeletedAt is not null) throw new InvalidOperationException("Choose an editable note before recording.");
        if (call && !await Confirm(LabelExtension.Get("Record system audio and microphone?"), LabelExtension.Get("This captures sound from all applications on the current Windows output device, plus your microphone. The recording stays on this device until you explicitly send or export it."), LabelExtension.Get("Start recording"))) return;
        recordingWorkspace = library.Workspace; recordingNoteId = draft.Document.Id; recordingTitle = draft.Document.Title;
        recorder.Start(audio.NewPath(recordingWorkspace, recordingNoteId), call);
        RecordingCard.Visibility = Visibility.Visible; RecordingLabel.Text = RecordingSummary; PauseRecording.Content = LabelExtension.Get("Pause");
        RecordNoteButton.IsEnabled = RecordCallButton.IsEnabled = false;
        recordingClock.Tick -= Recording_Tick; recordingClock.Tick += Recording_Tick; recordingClock.Start();
        RecordingChanged?.Invoke(this, EventArgs.Empty);
    }
    private async void Recording_Tick(object? sender, object e)
    {
        RecordingLabel.Text = RecordingSummary; RecordingChanged?.Invoke(this, EventArgs.Empty);
        if (!recorder.IsRecording) await Run(StopRecordingAsync);
    }
    private async Task StopRecordingAsync()
    {
        recordingClock.Stop(); await recorder.StopAsync(); RecordingCard.Visibility = Visibility.Collapsed;
        // Audio remains in the original workspace/note directory even after the
        // user selects another note, switches sections, or opens Tasks.
        if (draft is not null && library.Workspace == recordingWorkspace && draft.Document.Id == recordingNoteId)
            RefreshAudioCards();
        recordingWorkspace = recordingNoteId = recordingTitle = null;
        RecordNoteButton.IsEnabled = RecordCallButton.IsEnabled = EditableDraft;
        RecordingChanged?.Invoke(this, EventArgs.Empty);
        if (recorder.Failure is not null) ShowProblem("Recording stopped", "Windows could not continue capturing audio. Any captured audio has been kept. Check microphone privacy settings and the selected devices.");
    }
    private async void RecordVoice_Click(object sender, RoutedEventArgs e) => await Run(() => StartRecordingAsync(false));
    private async void RecordCall_Click(object sender, RoutedEventArgs e) => await Run(() => StartRecordingAsync(true));
    private void PauseRecording_Click(object sender, RoutedEventArgs e) => ToggleRecordingPause();
    private async void StopRecording_Click(object sender, RoutedEventArgs e) => await Run(StopRecordingAsync);
    // Playback/settings/transcription dialogs must not hold the editor gate: a
    // button inside such a dialog can itself save, export, or append a transcript.
    private async Task RunAudioAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { ShowProblem("Transcription paused", "Completed segments and the preview are saved on this device. Choose Transcribe again to resume."); }
        catch (Exception error) { ShowProblem("Audio operation could not finish", error is ArgumentException or InvalidDataException or InvalidOperationException ? error.Message : "Your note, recording and saved transcription progress have been kept."); }
    }
    private bool Showing(AudioContext context) => library.Workspace == context.Workspace && draft?.Document.Id == context.NoteId;

    private void RefreshAudioCards()
    {
        AudioCards.Children.Clear();
        progressText = null;
        if (draft is not { } selected) return;
        var context = new AudioContext(library.Workspace, selected.Document.Id, selected.Document.Title);
        foreach (var clip in audio.List(context.Workspace, context.NoteId))
            AudioCards.Children.Add(RecordingTile(clip, context));
    }

    private static Button ClipAction(string label, string? glyph, Func<Task> click, bool primary = false)
    {
        string localized = LabelExtension.Get(label);
        var button = new Button { Style = (Style)Application.Current.Resources[primary ? "AccentButtonStyle" : "SubtleButtonStyle"],
            Padding = primary ? new Thickness(12, 4, 12, 4) : new Thickness(6, 2, 6, 2), MinHeight = primary ? 32 : 26,
            HorizontalAlignment = HorizontalAlignment.Left, Content = glyph is null ? localized : new FontIcon { Glyph = glyph, FontSize = 14 } };
        if (glyph is not null) { button.Width = 28; ToolTipService.SetToolTip(button, localized); }
        AutomationProperties.SetName(button, localized);
        button.Click += async (_, _) => await click();
        return button;
    }

    private Border RecordingTile(NoteAudioClip clip, AudioContext context)
    {
        var body = new StackPanel { Spacing = 6 };
        var border = new Border { Child = body, Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12) };
        AutomationProperties.SetAutomationId(border, "RecordingCard-" + clip.Id);
        var heading = new Grid { ColumnSpacing = 6 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = clip.DisplayName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        heading.Children.Add(title);
        var editor = new TextBox { Text = clip.DisplayName, MaxLength = 120, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(editor, LabelExtension.Get("Recording name"));
        heading.Children.Add(editor);
        Button Action(string label, string? icon, Func<Task> action, bool primary = false) =>
            ClipAction(label, icon, () => RunAudioAsync(action), primary);
        Button? rename = null;
        void SaveName()
        {
            if (!Showing(context) || !EditableDraft) return;
            audio.Rename(clip, editor.Text);
            RefreshAudioCards();
        }
        rename = Action("Rename", "\uE70F", () =>
        {
            if (editor.Visibility == Visibility.Visible) SaveName();
            else
            {
                title.Visibility = Visibility.Collapsed;
                editor.Visibility = Visibility.Visible; editor.Focus(FocusState.Programmatic); editor.SelectAll();
                rename!.Content = new FontIcon { Glyph = "\uE73E", FontSize = 14 };
                AutomationProperties.SetName(rename, LabelExtension.Get("Save name"));
                ToolTipService.SetToolTip(rename, LabelExtension.Get("Save name"));
            }
            return Task.CompletedTask;
        });
        editor.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter) { args.Handled = true; await RunAudioAsync(() => { SaveName(); return Task.CompletedTask; }); }
            else if (args.Key == VirtualKey.Escape) { args.Handled = true; RefreshAudioCards(); }
        };
        rename.IsEnabled = EditableDraft;
        Grid.SetColumn(rename, 1); heading.Children.Add(rename); body.Children.Add(heading);
        body.Children.Add(new TextBlock { Text = clip.Details, FontSize = 12 });
        bool running = activeClipPath == clip.Path;
        void Status(string value) => body.Children.Add(new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        NoteTranscription.ClipState? state = null;
        try { state = NoteTranscription.State(clip); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException)
        { Status(LabelExtension.Get("The saved transcription progress could not be read.")); }
        if (clipIssues.TryGetValue(clip.Path, out var issue))
        {
            Status(string.Format(LabelExtension.Get("Segment {0} of {1}. Completed segments are saved."), issue.Error.Index + 1, issue.Error.Total) + " " +
                LabelExtension.Get(issue.Error.InnerException?.Message ?? ""));
        }
        if (running)
        {
            progressText = new TextBlock { Text = ProgressCaption(), TextWrapping = TextWrapping.Wrap };
            body.Children.Add(progressText);
            body.Children.Add(Action("Pause transcription", "\uE769", () => { transcribing?.Cancel(); return Task.CompletedTask; }));
        }
        else if (insertedClips.Contains(clip.Id)) Status("✓ " + LabelExtension.Get("Transcript inserted"));
        else if (state?.Ready == true || state?.Total == 0 && NoteTranscription.HasPreview(clip))
        {
            if (state.HasSkipped) Status(LabelExtension.Get("The transcript contains skipped segments."));
            if (!state.Ready) Status(LabelExtension.Get("Saved transcript preview. Review the text before inserting it."));
            var preview = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180, MinHeight = 48, Visibility = Visibility.Collapsed, IsReadOnly = true };
            AutomationProperties.SetName(preview, LabelExtension.Get("Transcript"));
            Button? insert = EditableDraft ? Action("Insert into note", null, () => InsertTranscriptAsync(clip, context, preview)) : null;
            if (insert is not null) insert.IsEnabled = state.Ready;
            body.Children.Add(Action("View transcript", null, () =>
            {
                if (preview.Visibility == Visibility.Visible) preview.Visibility = Visibility.Collapsed;
                else
                {
                    preview.Text = NoteTranscription.ReadPreview(clip); preview.Visibility = Visibility.Visible;
                    if (insert is not null) insert.IsEnabled = !string.IsNullOrWhiteSpace(preview.Text);
                }
                return Task.CompletedTask;
            }));
            body.Children.Add(preview);
            if (insert is not null) body.Children.Add(insert);
        }
        if (!running && state is not null && !state.Ready && !insertedClips.Contains(clip.Id) && EditableDraft)
        {
            var transcribe = Action(state.Total > 0 || issue.Error is not null ? "Continue transcription" : "Transcribe", null, () => TranscribeAsync(clip, context), true);
            transcribe.IsEnabled = activeClipPath is null;
            body.Children.Add(transcribe);
            if (issue.Error?.CanSkip == true)
                body.Children.Add(Action("Skip segment", null, async () =>
                {
                    if (!Showing(context) || activeClipPath is not null) return;
                    await NoteTranscription.SkipSegmentAsync(clip, issue.Settings, issue.Error.Index, CancellationToken.None);
                    clipIssues.Remove(clip.Path); RefreshAudioCards();
                }));
        }
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        tools.Children.Add(Action("Show in File Explorer", "\uE8B7", async () =>
        {
            var file = await StorageFile.GetFileFromPathAsync(clip.Path);
            var options = new FolderLauncherOptions(); options.ItemsToSelect.Add(file);
            await Launcher.LaunchFolderAsync(await file.GetParentAsync(), options);
        }));
        if (EditableDraft && !running) tools.Children.Add(Action("Delete recording", "\uE74D", async () =>
        {
            if (Showing(context) && await Confirm("Delete recording?", "Delete this recording and its local transcription files?", "Delete") && Showing(context))
            { audio.Delete(clip); clipIssues.Remove(clip.Path); RefreshAudioCards(); }
        }));
        body.Children.Add(tools);
        return border;
    }

    private string ProgressCaption() => clipProgress is { } p
        ? string.Format(LabelExtension.Get("Segment {0} of {1} · {2} saved or skipped"), p.Current, p.Total, p.Completed)
        : LabelExtension.Get("Preparing saved progress…");

    private async Task<bool> ConfirmUploadAsync(NoteAudioClip clip, SavedChatConnection provider, TranscriptionSettings settings)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = string.Format(LabelExtension.Get("Send unfinished audio segments to {0} using {1}? Completed segments are reused. The provider may charge for transcription."), provider.DisplayName, settings.Model) };
        var export = ClipAction("Save a copy…", null, () => RunAudioAsync(async () =>
        {
            var picker = new FileSavePicker { SuggestedFileName = clip.DisplayName };
            picker.FileTypeChoices.Add("WAV", new List<string> { ".wav" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            if (await picker.PickSaveFileAsync() is { } destination)
                await (await StorageFile.GetFileFromPathAsync(clip.Path)).CopyAndReplaceAsync(destination);
        }));
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = LabelExtension.Get("Send recording for transcription?"),
            Content = new StackPanel { Spacing = 8, Children = { text, export } }, PrimaryButtonText = LabelExtension.Get("Transcribe"),
            CloseButtonText = LabelExtension.Get("Cancel") };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task TranscribeAsync(NoteAudioClip clip, AudioContext context)
    {
        if (startingTranscription || activeClipPath is not null || !Showing(context)) return;
        startingTranscription = true;
        try
        {
            var settings = TranscriptionSettings.Read();
            var state = NoteTranscription.State(clip);
            if (state.Total > 0 && state.Model is { } model && state.Endpoint is { } endpoint &&
                (settings.Model != model || settings.Endpoint != endpoint || state.ConnectionId is { } id && settings.ConnectionId != id))
            {
                var candidates = ChatSettings.Read(Preferences.DirectoryPath).Connections
                    .Where(p => state.ConnectionId is null || p.Id == state.ConnectionId)
                    .Select(p => new TranscriptionSettings(endpoint, model, p.Id))
                    .Where(s => s.ConnectedProvider() is not null).ToArray();
                settings = candidates.Length == 1 ? candidates[0] : new();
            }
            if (settings.ConnectedProvider() is null)
            {
                if (!await SelectSpeechModelAsync()) return;
                settings = TranscriptionSettings.Read();
            }
            if (settings.ConnectedProvider() is not { } provider || !Showing(context)) return;
            if (state.Total > 0 && (state.Endpoint != settings.Endpoint || state.Model != settings.Model ||
                state.ConnectionId is { } original && original != settings.ConnectionId))
                throw new InvalidOperationException(string.Format(LabelExtension.Get("To continue, choose {0} from the original provider."), state.Model));
            if (!await ConfirmUploadAsync(clip, provider, settings) || !Showing(context)) return;
            using var cancel = new CancellationTokenSource();
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transcriptionFinished = finished; transcribing = cancel; transcriptionContext = context;
            activeClipPath = clip.Path; clipIssues.Remove(clip.Path); clipProgress = null; RefreshAudioCards();
            try
            {
                await NoteTranscription.TranscribeAsync(clip, settings, cancel.Token, new Progress<TranscriptionProgress>(p =>
                {
                    if (transcribing != cancel) return;
                    clipProgress = p;
                    if (progressText is not null && Showing(context)) progressText.Text = ProgressCaption();
                }));
            }
            catch (TranscriptionSegmentException error) { clipIssues[clip.Path] = (error, settings); }
            finally
            {
                activeClipPath = null; transcribing = null; transcriptionContext = null; transcriptionFinished = null;
                finished.TrySetResult(); RefreshAudioCards();
            }
        }
        finally { startingTranscription = false; }
    }

    private Task InsertTranscriptAsync(NoteAudioClip clip, AudioContext context, TextBox preview) => SerializeAsync(async () =>
    {
        if (!Showing(context) || !EditableDraft || insertedClips.Contains(clip.Id)) return;
        var state = NoteTranscription.State(clip);
        string text = NoteTranscription.ReadPreview(clip);
        // Older backups contain the saved text without a segment journal. Insert only the text the user reviewed.
        if (!state.Ready && (state.Total != 0 || !NoteTranscription.HasPreview(clip) || preview.Text != text)) return;
        await SaveCoreAsync();
        var saved = await store.AppendTranscriptAsync(context.Workspace, context.NoteId, clip.Id, text);
        if (Showing(context)) await ShowAsync(saved);
        Changed?.Invoke(this, EventArgs.Empty);
    });
}
