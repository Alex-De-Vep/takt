using Takt.Windows.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Text;
using System.Text.Json;
using Takt.Core.Assistant;
using Takt.Windows.Services;
using global::Windows.System;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.UI.Core;

namespace Takt.Windows.Controls;

public sealed partial class ChatWorkspace : UserControl
{
    private readonly SemaphoreSlim stateGate = new(1, 1);
    private readonly ChatClient client = new();
    private ChatStore store = null!;
    private string directory = "", workspace = "local";
    private ChatSettings settings = ChatSettings.Empty;
    private ChatThread? thread;
    private Func<string?, string?, string?, Task<ChatContext>> captureSelection = null!;
    private Func<ChatContext, Task<string[]>> readFolder = null!;
    private Func<string, string, string, Task> openItem = null!;
    private Func<ChatContext?, Task<ChatContext>> captureContext = null!;
    private Func<ChatProposal, ChatContext, string, Task<string>> applyProposal = null!;
    private CancellationTokenSource? cancellation;
    private Task? generation, applying, settingsRequest, historyOperation, settingsOperation;
    private CancellationTokenSource? settingsCancellation;
    private ContentDialog? activeDialog;
    private long workspaceVersion, requestVersion, stopVersion, historyStopVersion;
    private bool refreshingPickers, loadingWorkspace;
    private readonly Dictionary<string, string> proposalResults = [];
    private readonly Dictionary<string, TextBlock> messageTexts = [];
    public bool IsBusy => generation is { IsCompleted: false } || applying is { IsCompleted: false } || settingsRequest is { IsCompleted: false } || historyOperation is { IsCompleted: false } || settingsOperation is { IsCompleted: false } || loadingWorkspace;
    public event EventHandler? Changed;
    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T> { public void Report(T value) => callback(value); }
    private sealed class ReviewFailure(string message) : Exception(message);
    public ChatWorkspace() { InitializeComponent(); Prompt.TextChanged += (_, _) => UpdateControls(); }
    public void Initialize(string directory, Window owner, Func<ChatContext?, Task<ChatContext>> captureContext, Func<ChatProposal, ChatContext, string, Task<string>> applyProposal, Func<string?, string?, string?, Task<ChatContext>> captureSelection, Func<ChatContext, Task<string[]>> readFolder, Func<string, string, string, Task> openItem)
    {
        if (store is not null) throw new InvalidOperationException("The chat workspace is already initialized.");
        this.captureSelection = captureSelection; this.readFolder = readFolder; this.openItem = openItem;
        this.directory = directory; this.captureContext = captureContext; this.applyProposal = applyProposal;
        store = new ChatStore(Path.Combine(directory, "assistant.db"));
        try { settings = ChatSettings.Read(directory); }
        catch (Exception) { Problem(LabelExtension.Get("Connections unavailable"), "The saved connection settings could not be read. Open connection settings to add a new connection."); }
        RefreshPickers(); RenderMessages(); UpdateControls();
    }
    public async Task OpenWorkspaceAsync(string next)
    {
        if (workspace == next && thread?.Workspace == next) return;
        await StopAsync();
        await stateGate.WaitAsync();
        try
        {
            // Concurrent reloads may have opened this scope while this call waited.
            if (workspace == next && thread?.Workspace == next) return;
            loadingWorkspace = true; UpdateControls();
            workspace = next; ++workspaceVersion; thread = null; proposalResults.Clear(); reviewContexts.Clear(); Prompt.Text = "";
            RenderMessages();
            ClearAttachment();
            var history = await store.ListAsync(workspace);
            thread = history.FirstOrDefault() ?? NewThread(); RenderMessages(); UpdateControls();
        }
        finally { loadingWorkspace = false; try { UpdateControls(); RenderMessages(); } finally { stateGate.Release(); } }
    }
    public void Stop() { ++stopVersion; cancellation?.Cancel(); settingsCancellation?.Cancel(); activeDialog?.Hide(); }
    public async Task StopAsync()
    {
        Stop(); var reply = generation; var edit = applying; var catalog = settingsRequest; var history = historyOperation; var settingsDialog = settingsOperation;
        if (reply is not null) await reply;
        if (edit is not null) await edit;
        if (catalog is not null) await catalog;
        if (history is not null) await history;
        if (settingsDialog is not null) await settingsDialog;
        await chatGptRefresh.WaitAsync();
        chatGptRefresh.Release();
        await SaveThreadAsync();
    }
    private ChatThread NewThread() => new(Guid.NewGuid().ToString("D"), workspace, LabelExtension.Get("New conversation"), DateTimeOffset.UtcNow, []);
    private async Task SaveThreadAsync()
    {
        var snapshot = thread; if (snapshot is null || snapshot.Messages.Length == 0 || store is null) return;
        await stateGate.WaitAsync();
        try { await store.SaveAsync(snapshot); }
        finally { stateGate.Release(); }
    }
    private void Problem(string title, string message) { ChatProblem.Title = LabelExtension.Get(title); ChatProblem.Message = LabelExtension.Get(message); ChatProblem.IsOpen = true; }
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { Problem(LabelExtension.Get("Chat action could not finish"), error is ReviewFailure ? error.Message : "Your conversation was kept. Check the connection or local storage and try again."); }
    }
    private void UpdateControls()
    {
        bool busy = IsBusy;
        NewChatButton.IsEnabled = HistoryButton.IsEnabled = ConnectButton.IsEnabled = !busy;
        ModelPicker.IsEnabled = DocumentContext.IsEnabled = FolderContext.IsEnabled = !busy;
        RefreshContextButtons();
        Prompt.IsReadOnly = busy;
        bool sending = generation is { IsCompleted: false };
        SendIcon.Glyph = sending ? "\uE71A" : "\uE724";
        string sendLabel = LabelExtension.Get(sending ? "Stop" : "Send");
        ToolTipService.SetToolTip(SendButton, sendLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SendButton, sendLabel);
        SendButton.IsEnabled = sending || ModelPicker.SelectedItem is ModelChoice && !busy && !string.IsNullOrWhiteSpace(Prompt.Text);
        ConversationTitle.Text = thread?.Title ?? LabelExtension.Get("New conversation");
    }
    private sealed record ModelChoice(SavedChatConnection Provider, string Model)
    {
        public string Key => Provider.Id + "/" + Model;
        public override string ToString() => Model + " · " + Provider.DisplayName;
    }
    private ModelChoice[] AllChoices() => settings.Connections
        .SelectMany(provider => provider.Models.Where(m => provider.Capability(m).Chat).Select(model => new ModelChoice(provider, model))).ToArray();

    public event EventHandler? CloseRequested;
    private void CloseChat_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    public event EventHandler? AssistantSettingsRequested;
    private void Connect_Click(object sender, RoutedEventArgs e) => AssistantSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void PopulateModels(ComboBox picker)
    {
        var hidden = settings.HiddenModels.ToHashSet(StringComparer.Ordinal);
        var visible = AllChoices().Where(m => !hidden.Contains(m.Key)).ToArray();
        picker.ItemsSource = visible;
        picker.SelectedItem = visible.FirstOrDefault(m => m.Provider.Id == settings.SelectedConnection && m.Model == settings.SelectedModel)
            ?? visible.FirstOrDefault();
    }
    internal void RefreshLanguage()
    {
        RefreshPickers();
        UpdateControls();
        RenderMessages();
    }

    private void RefreshPickers()
    {
        refreshingPickers = true;
        try
        {
            PopulateModels(ModelPicker);
            bool available = ModelPicker.SelectedItem is ModelChoice;
            var controls = available ? Visibility.Visible : Visibility.Collapsed;
            ChatIdentity.Visibility = controls;
            Composer.Visibility = ContextControls.Visibility = ModelPicker.Visibility = controls;
            ConversationTitle.Visibility = ConversationScroll.Visibility = NewChatButton.Visibility = HistoryButton.Visibility = controls;
            ConnectionNotice.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            ConnectionDescription.Text = LabelExtension.Get(settings.Connections.Length == 0
                ? "Connect an AI provider to start a conversation." : "Choose a chat model in Settings to start a conversation.");
        }
        finally { refreshingPickers = false; }
    }
    private void Model_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingPickers || directory.Length == 0 || ((ComboBox)sender).SelectedItem is not ModelChoice choice) return;
        var next = settings with { SelectedConnection = choice.Provider.Id, SelectedModel = choice.Model };
        try { next.Save(directory); }
        catch (Exception) { Problem("Settings", "Could not save the selected models."); RefreshPickers(); return; }
        settings = next;
        RefreshPickers();
    }
    private ComboBox CreateSpeechPicker(Action changed)
    {
        var current = TranscriptionSettings.Read();
        var picker = CompactPicker("Transcription model", "ActiveTranscriptionModel");
        var options = new List<(string Label, TranscriptionSettings Value)>();
        foreach (var provider in settings.Connections)
        {
            var stored = provider.Models.Select(provider.Capability);
            IEnumerable<CatalogModel> models = modelCatalogs.TryGetValue(provider.Id, out var fetched)
                ? provider.Connection.Provider is "custom" or "litellm" ? fetched.Concat(stored).DistinctBy(m => m.Id) : fetched
                : stored;
            foreach (var model in models)
            {
                if (model.Transcription != true || settings.HiddenModels.Contains(provider.Id + "/" + model.Id)) continue;
                if (ChatClient.TranscriptionEndpoint(provider.Connection, model.Id) is not Uri uri) continue;
                string label = settings.Connections.Length == 1 ? model.Id : model.Id + " · " + provider.DisplayName;
                options.Add((label, new TranscriptionSettings(uri.AbsoluteUri, model.Id, provider.Id)));
            }
            if (current.ConnectionId == provider.Id && options.All(o => o.Value != current) &&
                !modelCatalogs.ContainsKey(provider.Id) && provider.Capability(current.Model).Transcription == true &&
                !settings.HiddenModels.Contains(provider.Id + "/" + current.Model) && ChatClient.TranscriptionEndpoint(provider.Connection, current.Model)?.AbsoluteUri == current.Endpoint)
                options.Add((current.Model + " · " + provider.DisplayName, current));
        }
        picker.ItemsSource = options.Select(o => o.Label).ToArray();
        picker.PlaceholderText = LabelExtension.Get("Choose a model");
        picker.IsEnabled = options.Count > 0 && !IsBusy;
        picker.SelectedIndex = options.FindIndex(o => o.Value == current);
        picker.PlaceholderText = LabelExtension.Get("Choose a model");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            var value = options[picker.SelectedIndex].Value;
            try
            {
                if (value.ConnectionId is string id)
                {
                    var next = settings.WithModelVisibility(id, [value.Model], [], modelCatalogs.GetValueOrDefault(id));
                    next.Save(directory);
                    settings = next;
                    RefreshPickers();
                    UpdateControls();
                }
                value.Save();
            }
            catch (Exception) { Problem("Settings", "Could not save the selected models."); }
            changed();
        };
        return picker;
    }
    internal async Task<bool> ChooseSpeechModelAsync()
    {
        var picker = CreateSpeechPicker(() => { });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = LabelExtension.Get("Choose a transcription model"),
            Content = picker, PrimaryButtonText = LabelExtension.Get("Use model"), SecondaryButtonText = LabelExtension.Get("AI providers"),
            CloseButtonText = LabelExtension.Get("Cancel"), IsPrimaryButtonEnabled = picker.SelectedIndex >= 0 };
        picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary) AssistantSettingsRequested?.Invoke(this, EventArgs.Empty);
        return result == ContentDialogResult.Primary;
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (generation is { IsCompleted: false }) { Stop(); return; }
        if (IsBusy || ModelPicker.SelectedItem is not ModelChoice || string.IsNullOrWhiteSpace(Prompt.Text)) return;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); generation = finished.Task;
        using var stop = new CancellationTokenSource(); cancellation = stop; UpdateControls();
        try { await GenerateAsync(stop.Token); }
        catch (OperationCanceledException) { Problem(LabelExtension.Get("Generation stopped"), "Any partial reply has been saved in this conversation."); }
        catch (Exception error) { Problem(LabelExtension.Get("Reply could not finish"), error is ReviewFailure or InvalidOperationException or InvalidDataException or ArgumentException ? LabelExtension.Get(error.Message) : "Check the endpoint, model and provider access. Your conversation and any partial reply have been kept."); }
        finally { cancellation = null; generation = null; activeDialog = null; try { UpdateControls(); RenderMessages(); } finally { finished.TrySetResult(); } }
    }
    private async Task GenerateAsync(CancellationToken ct)
    {
        string prompt = Prompt.Text.Trim(); if (prompt.Length == 0) return;
        if (ModelPicker.SelectedItem is not ModelChoice choice)
            throw new ReviewFailure(LabelExtension.Get("Connect a provider and select a model before sending a message."));
        string scope = workspace; long version = workspaceVersion;
        var saved = choice.Provider; string model = choice.Model;
        var connection = saved.Connection with { Model = model };
        var folderId = EffectiveFolderId;
        if (folderId is not null && !folders.Any(f => f.Id == folderId))
            throw new ReviewFailure(LabelExtension.Get("The attached item is unavailable. Check your selection."));
        var context = await captureSelection(folderId, attachedKind == "task" ? attachedId : null, attachedKind == "note" ? attachedId : null);
        var material = await readFolder(context);
        ct.ThrowIfCancellationRequested();
        if (scope != workspace || version != workspaceVersion || context.Workspace != scope)
            throw new ReviewFailure(LabelExtension.Get("The library changed. Review the context and send again."));
        thread ??= NewThread();
        if (thread.Workspace != scope) throw new ReviewFailure("Wait for this library’s conversation to finish loading.");
        if (thread.Messages.Length >= 128) throw new ReviewFailure("Start a new conversation to continue. This conversation has reached its 128-message request limit.");
        var before = thread;
        var user = new ChatMessage(Guid.NewGuid().ToString("D"), "user", prompt, DateTimeOffset.UtcNow, [], context);
        thread = thread with { Title = thread.Messages.Length == 0 ? string.Concat(prompt.EnumerateRunes().Take(60).Select(r => r.ToString())).Replace('\n', ' ').Replace('\r', ' ') : thread.Title, Messages = [..thread.Messages, user], UpdatedAt = DateTimeOffset.UtcNow };
        try { await SaveThreadAsync(); }
        catch { thread = before; throw; }
        Prompt.Text = "";
        string assistantId = Guid.NewGuid().ToString("D"), partial = "";
        var requestHistory = thread.Messages;
        thread = thread with { Messages = [..thread.Messages, new ChatMessage(assistantId, "assistant", "", DateTimeOffset.UtcNow, [], context)] };
        RenderMessages(); long request = ++requestVersion; ChatReply? reply = null;
        try
        {
            reply = await client.CompleteWithFolderAsync(connection, await ConnectionKeyAsync(saved, ct), requestHistory, context, material, ct, new InlineProgress<string>(value =>
            {
                Volatile.Write(ref partial, value);
                DispatcherQueue.TryEnqueue(() =>
                {
                if (requestVersion != request || workspace != scope) return;
                bool follow = ConversationScroll.VerticalOffset >= ConversationScroll.ScrollableHeight - 48;
                if (messageTexts.TryGetValue(assistantId, out var text)) text.Text = partial.Length == 0 ? LabelExtension.Get("Thinking…") : partial;
                if (follow) ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight, null, true);
                });
            }));
        }
        finally
        {
            ++requestVersion;
            var message = new ChatMessage(assistantId, "assistant", reply?.Text ?? (partial.Length > 0 ? Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(Volatile.Read(ref partial))) : LabelExtension.Get("Reply stopped before text was received.")), DateTimeOffset.UtcNow, reply?.Proposals ?? [], context);
            thread = thread with { Messages = thread.Messages.Select(m => m.Id == assistantId ? message : m).ToArray(), UpdatedAt = DateTimeOffset.UtcNow };
            await SaveThreadAsync(); RenderMessages();
        }
    }
    private static string ContextPreview(ChatContext context)
    {
        var text = new StringBuilder();
        text.AppendLine($"{LabelExtension.Get("Today")} · {context.Today:d} · {LabelExtension.Get("Time zone")} · {context.TimeZone}");
        if (context.Folder is { } folder) text.AppendLine("\n" + LabelExtension.Get("Folder") + " · " + folder.Name);
        if (context.Task is { } task)
        {
            text.AppendLine("\n" + LabelExtension.Get("Task") + " · " + task.Title).AppendLine(task.Text);
            foreach (var child in task.Checklist) text.AppendLine((child.Completed ? "☑ " : "☐ ") + child.Title);
            if (task.Focused) text.AppendLine("★ " + LabelExtension.Get("Today"));
            if (task.Completed) text.AppendLine("✓ " + LabelExtension.Get("Done"));
            if (task.Deadline is { } deadline)
            {
                var parts = deadline.LocalParts();
                text.AppendLine(LabelExtension.Get("Task deadline") + " · " + parts.Date.ToString("d") + (parts.Time is { } time ? " · " + time.ToString("t") : ""));
            }
        }
        if (context.Note is { } note)
        {
            text.AppendLine("\n" + LabelExtension.Get("Note") + " · " + note.Title).AppendLine(note.Text);
            if (note.Truncated) text.AppendLine(LabelExtension.Get("Only an excerpt of this note is attached."));
        }
        if (context.Folder is null && context.Task is null && context.Note is null) text.AppendLine(LabelExtension.Get("No folder, task or note is attached."));
        return text.ToString();
    }
    private void Prompt_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0) return;
        e.Handled = true;
        if (!IsBusy && !e.KeyStatus.WasKeyDown) Send_Click(SendButton, new RoutedEventArgs());
    }
    private void RenderMessages()
    {
        MessagePanel.Children.Clear(); messageTexts.Clear();
        if (thread is null || thread.Messages.Length == 0) return;
        foreach (var message in thread.Messages)
        {
            var body = new TextBlock { Text = message.Text.Length == 0 ? LabelExtension.Get("Thinking…") : message.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            messageTexts[message.Id] = body;
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = LabelExtension.Get(message.Role == "user" ? "You" : "Assistant"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }); panel.Children.Add(body);
            if (message.Role == "user" && message.Context is { } attached && (attached.Task is not null || attached.Note is not null || attached.Folder is not null))
            {
                var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                panel.Children.Add(links);
                var context = new Button { Content = new FontIcon { Glyph = "\uE723", FontSize = 12 }, Width = 24, Height = 24, Padding = new Thickness(0),
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
                var contextLabel = LabelExtension.Get("View attached context");
                ToolTipService.SetToolTip(context, contextLabel);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(context, contextLabel);
                context.Click += async (_, _) => await Guard(() => ShowContextAsync(attached)); links.Children.Add(context);
                void AddLink(string kind, string id, string label)
                {
                    var link = new HyperlinkButton { Content = LabelExtension.Get(label), FontSize = 12, Padding = new Thickness(4, 0, 4, 0) };
                    link.Click += async (_, _) => await Guard(() => openItem(attached.Workspace, kind, id));
                    links.Children.Add(link);
                }
                if (attached.Task is { } task) AddLink("task", task.Id, "Open task");
                if (attached.Note is { } note) AddLink("note", note.Id, "Open note");
            }
            foreach (var proposal in message.Proposals) panel.Children.Add(ProposalCard(message, proposal));
            var copyIcon = new FontIcon { Glyph = "\uE8C8", FontSize = 12 };
            var copy = new Button { Content = copyIcon, Width = 24, Height = 22, Padding = new Thickness(0),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"], HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = message.Text.Length > 0 };
            ToolTipService.SetToolTip(copy, LabelExtension.Get("Copy full message text"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, LabelExtension.Get("Copy full message text"));
            copy.Click += async (_, _) => await Guard(async () =>
            {
                var data = new DataPackage(); data.SetText(message.Text); Clipboard.SetContent(data); copyIcon.Glyph = "\uE73E";
                await Task.Delay(1400); copyIcon.Glyph = "\uE8C8";
            });
            panel.Children.Add(copy);
            MessagePanel.Children.Add(new Border { Background = (Microsoft.UI.Xaml.Media.Brush)Resources[message.Role == "assistant" ? "ChatReplyFill" : "ChatUserFill"], Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], Child = panel });
        }
        ConversationTitle.Text = thread.Title;
    }
    private Task ShowContextAsync(ChatContext context) => RunHistoryAsync(async (scope, version) =>
    {
        if (context.Workspace != scope || !SameHistoryScope(scope, version)) return;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = LabelExtension.Get("Attached context"), Content = new TextBox { Text = ContextPreview(context), AcceptsReturn = true, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 420 }, CloseButtonText = LabelExtension.Get("Close") };
        activeDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { if (ReferenceEquals(activeDialog, dialog)) activeDialog = null; }
    });
}
