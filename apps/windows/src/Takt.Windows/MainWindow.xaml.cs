using CommunityToolkit.WinUI.Notifications;
using Takt.Windows.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Takt.Core.Models;
using Takt.Core.Notes;
using Takt.Core.Calendar;
using Takt.Windows.Controls;
using Takt.Core.Storage;
using Takt.Core.Sync;
using Takt.Windows.Services;
using Takt.Windows.ViewModels;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;
using global::Windows.Storage.Pickers;
using global::Windows.System;
using WinRT.Interop;

namespace Takt.Windows;

public sealed partial class MainWindow : Window
{
    public ObservableCollection<TaskRow> ActiveTasks { get; } = [];
    public ObservableCollection<TaskRow> CompletedTasks { get; } = [];
    public ObservableCollection<ChecklistRow> ChecklistItems { get; } = [];
    private readonly PlannerStore store;
    private readonly NoteStore notes;
    private readonly LocalCalendarProvider calendar;
    private bool calendarVisible;
    private double panelWidth = 400;
    private string? calendarContext;
    private NotesState noteState = NotesState.Empty;
    private bool showingNotes, notesReady;
    private readonly HttpClient http = ApiClient.CreateHttpClient();
    private readonly CloudSync sync;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim reloadGate = new(1, 1);
    private readonly SemaphoreSlim navigationGate = new(1, 1);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly WindowsReminders reminders = new();
    private readonly CalendarReminders calendarReminders = new();
    private Preferences preferences = new();
    private Library library = Library.Empty;
    private Entity? draft;
    private string? draftWorkspace, draftLocation;
    private string? newDraftId;
    private bool draftNeedsRecovery;
    private string section = "inbox";
    private bool rendering, ready, syncing, navigating, editing, closing;
    private double resizeWidth;
    private string folderSignature = "uninitialized";
    private DateOnly currentDay = DateOnly.FromDateTime(DateTime.Now);
    private (string Task, string Scope)? notification;
    private const string DragFormat = "application/x-takt-task";

    public MainWindow()
    {
        InitializeComponent(); InitializeTaskAutosave(); InitializeLiveSync();
        Root.GotFocus += TrackEditFocus;
        EditMenu.GettingFocus += (_, _) =>
        {
            foreach (var item in EditMenu.Items.OfType<MenuFlyoutItem>())
                item.IsEnabled = CanEdit((string)item.Tag);
        };
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Resources", "Takt.ico"));
        ExtendsContentIntoTitleBar = true; SetTitleBar(TitleDragRegion);
        AppWindow.Resize(new global::Windows.Graphics.SizeInt32(1280, 820));
        store = new PlannerStore(Path.Combine(Preferences.DirectoryPath, "tasks.sqlite"));
        notes = new NoteStore(Path.Combine(Preferences.DirectoryPath, "notes.sqlite"));
        NotesView.Initialize(notes, this);
        NotesView.RecordingChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateGlobalRecording);
        NotesView.Changed += (_, _) => { _ = Guard(ReloadAsync); _ = Guard(SynchronizeAsync); };
        NotesView.TasksRequested += (_, _) => { _ = Guard(() => ChangeSectionAsync(section, false)); };
        calendar = new LocalCalendarProvider(Path.Combine(Preferences.DirectoryPath, "calendar.sqlite"));
        CalendarView.Initialize(calendar, this);
        NotesView.SelectionUpdated += (_, _) => RefreshChatSelection();
        NotesView.SelectSpeechModelAsync = ChatView.ChooseSpeechModelAsync;
        ChatView.Initialize(Preferences.DirectoryPath, this, CaptureChatContextAsync, ApplyChatProposalAsync, CaptureSelectedChatContextAsync, ReadFolderMaterialAsync, OpenChatItemAsync);
        ChatView.Changed += (_, _) => { if (!closing) { _ = Guard(ReloadAsync); _ = Guard(SynchronizeAsync); } };
        CalendarView.Changed += (_, _) => { calendarLinkSnapshot = null; _ = Guard(ReloadAsync); };
        CalendarView.TaskRequested += (_, args) => { _ = Guard(() => OpenCalendarTaskAsync(args.Workspace, args.TaskId)); };
        sync = new CloudSync(store, new ApiClient(http), new WindowsVault(), notes);
        ToastNotificationManagerCompat.OnActivated += args =>
        {
            var values = ToastArguments.Parse(args.Argument);
            if (values.TryGetValue("taskId", out var id) && values.TryGetValue("scope", out var scope))
                DispatcherQueue.TryEnqueue(() => { notification = (id, scope); _ = Guard(OpenNotificationAsync); });
            else if (values.TryGetValue("calendarEventId", out var eventId) && values.TryGetValue("calendarScope", out var eventScope))
                DispatcherQueue.TryEnqueue(() => QueueCalendarNotification(eventId, eventScope));
            else if (values.TryGetValue("notificationTest", out var test) && test == "1")
                DispatcherQueue.TryEnqueue(() => Activate());
        };
        Activated += async (_, args) => { if (ready && args.WindowActivationState != WindowActivationState.Deactivated) await Guard(SynchronizeAsync); };
        AppWindow.Closing += async (_, args) =>
        {
            try { NotesView.EnsureCanLeave(); }
            catch (InvalidOperationException error) { args.Cancel = true; ErrorBar.Title = LabelExtension.Get("Note operation in progress"); ErrorBar.Message = LabelExtension.Get(error.Message); ErrorBar.IsOpen = true; return; }
            if (closing || !ready) return;
            if (ChatView.IsBusy)
            {
                args.Cancel = true;
                await Guard(async () => { await ChatView.StopAsync(); await SaveEditorAsync(); if (!Dirty()) { closing = true; Close(); } });
                return;
            }
            if (!Dirty()) return;
            args.Cancel = true;
            await Guard(async () => { await SaveEditorAsync(); if (!Dirty()) { closing = true; Close(); } });
        };
        Closed += async (_, _) =>
        {
            closing = true; lifetime.Cancel(); timer.Stop(); taskAutosave.Stop(); StopChangeFeed();
            CalendarView.ResetSubscriptionScope();
            try { await ChatView.StopAsync(); }
            catch (Exception) { System.Diagnostics.Debug.WriteLine("Takt: chat shutdown cleanup could not complete."); }
            finally
            {
                try { await calendar.DisposeAsync(); }
                catch (Exception) { System.Diagnostics.Debug.WriteLine("Takt: calendar shutdown cleanup could not complete."); }
            }
        };
        timer.Tick += async (_, _) => await Guard(async () => { await RolloverAsync(); await SynchronizeAsync(); });
        Root.KeyboardAccelerators.Add(Accelerator(VirtualKey.N, VirtualKeyModifiers.Control, async () => await CreateTaskAsync()));
        Root.KeyboardAccelerators.Add(Accelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => { if (showingNotes) NotesView.FocusSearch(); else Search.Focus(FocusState.Programmatic); return Task.CompletedTask; }));
        Root.KeyboardAccelerators.Add(Accelerator(VirtualKey.S, VirtualKeyModifiers.Control, SaveEditorAsync));
        Root.KeyboardAccelerators.Add(Accelerator(VirtualKey.Enter, VirtualKeyModifiers.Control, async () =>
        { if (draft is { } task && library.Tasks.FirstOrDefault(t => t.Id == task.Id) is { } current) await ChangeCompletion(task.Id, !current.Completed); }, () => !showingNotes && FocusWithin(WorkspaceGrid)));
        Root.KeyboardAccelerators.Add(Accelerator(VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, NewFolderAsync));
    }
    private KeyboardAccelerator Accelerator(VirtualKey key, VirtualKeyModifiers modifiers, Func<Task> action, Func<bool>? when = null)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += async (_, e) =>
        {
            if (!ready || FocusInDialog() || when is not null && !when()) return;
            e.Handled = true; await Guard(action);
        };
        return accelerator;
    }
    private async void Root_Loaded(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        try { preferences = Preferences.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            preferences = new();
            ErrorBar.Title = LabelExtension.Get("Settings unavailable");
            ErrorBar.Message = LabelExtension.Get("Default settings are in use. Your task and note libraries are stored separately and have been kept.");
            ErrorBar.IsOpen = true;
        }
        Root.Language = AppLanguage.Culture.Name;
        ApplyTheme();
        await store.InitializeAsync();
        try { await notes.InitializeAsync(); notesReady = true; }
        catch (Exception) { sync.NotesEnabled = false; ErrorBar.Title = LabelExtension.Get("Notes unavailable"); ErrorBar.Message = LabelExtension.Get("The notes cache could not be opened. Task storage is separate and remains available."); ErrorBar.IsOpen = true; }
        foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>().Where(i => (i.Tag as string)?.StartsWith("notes:") == true)) item.IsEnabled = notesReady;
        ready = true;
        Navigation.SelectedItem = Navigation.MenuItems[0];
        await ReloadAsync(); timer.Start(); await OpenNotificationAsync(); await OpenCalendarNotificationAsync();
        if (!preferences.WelcomeSeen) await ShowWelcomeAsync();
        await SynchronizeAsync();
    });
    private void ApplyTheme() => Root.RequestedTheme = Enum.TryParse<ElementTheme>(preferences.Theme, out var theme) ? theme : ElementTheme.Default;
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (closing) return;
            ErrorBar.Title = LabelExtension.Get("Could not finish the action"); ErrorBar.Message = Message(error); ErrorBar.IsOpen = true;
        }
    }
    private static string Message(Exception error) => LabelExtension.Get(error switch
    {
        ApiException { Code: "library_not_initialized" } => LabelExtension.Get("This account has no cloud library yet. In Sign in, explicitly choose to create an empty library, or initialize it on another device."),
        ApiException { Code: "support_unavailable" } => "Takt support is currently unavailable on this server. Your request is saved for retry.",
        ApiException { Code: "submission_reused" } => "This request code is already associated with other content. Change the draft before sending a new request.",
        ApiException { Code: "invalid_credentials", RetryAfter: > 0 } login => string.Format(LabelExtension.Get("Check the email and password. Try signing in again in {0} seconds."), login.RetryAfter),
        ApiException { Code: "invalid_credentials" } => "Check the email and password and try again.",
        ApiException { Code: "email_not_verified" } => "Use Verify email to request a code and confirm your address.",
        ApiException { Code: "invalid_code" } => "The code is incorrect, expired, or already used. Check the code or request another one.",
        ApiException { Code: "registration_closed" } => "This server is not accepting registration for this address.",
        ApiException { Code: "invalid_password" } => "Use a password of 12 to 128 characters.",
        ApiException { Status: 401 } => "Sign in again to continue syncing. Your saved tasks and queued changes are kept on this device.",
        ApiException { Code: "library_exists" } => "This account already has a cloud library. Sign in using the existing library; local tasks have been kept separately.",
        ApiException { Code: "clock_skew" } => "Check the computer clock. The rejected change is kept for review.",
        ApiException { RetryAfter: > 0 } e => string.Format(LabelExtension.Get("The server asked us to wait {0} seconds before trying again."), e.RetryAfter),
        ApiException e => string.Format(LabelExtension.Get("The server could not complete the request ({0})."), e.Code),
        HttpRequestException or TaskCanceledException => "The server is unavailable. Saved tasks and pending changes remain on this device.",
        ArgumentException or InvalidOperationException or InvalidDataException => error.Message,
        _ => "The action failed. Your existing library has been kept. Check disk space and permissions, then try again."
    });
    private async Task ReloadAsync()
    {
        await reloadGate.WaitAsync();
        try { await ReloadCoreAsync(); }
        finally { reloadGate.Release(); }
    }
    private async Task ReloadCoreAsync()
    {
        library = await store.ReadAsync();
        if (changeFeedProfile is not null && changeFeedProfile != library.Profile) StopChangeFeed();
        try { await ReconcileCalendarLinksAsync(); }
        catch (Exception) { if (calendarVisible) DisableCalendar(); }
        if (notesReady) noteState = await notes.ReadAsync(library.Workspace);
        if (draft is not null && draft.Id != newDraftId && !editing && !library.Tasks.Any(t => t.Id == draft.Id))
        {
            if (!Dirty()) draft = null;
            else { ErrorBar.Title = LabelExtension.Get("Task deleted on another device"); ErrorBar.Message = LabelExtension.Get("Your draft is still open. Save it to recover it as a new task."); ErrorBar.IsOpen = true; }
        }
        bool validSection = showingNotes ? section is "notes:all" or "notes:unfiled" or "notes:trash" : section is "inbox" or "today" or "week" or "month" or "all";
        bool sectionReset = !validSection && !library.Folders.Any(f => f.Id == section);
        if (sectionReset) section = showingNotes ? "notes:all" : "inbox";
        rendering = true;
        try
        {
            RefreshFolders();
            foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>())
                if (item.Tag is string key)
                {
                    bool notesSection = key.StartsWith("notes:", StringComparison.Ordinal);
                    int count = notesSection ? noteState.InSection(key, "", NoteDocument.Now).Count() : library.InSection(key, "", currentDay).Count(t => !t.Completed);
                    if (item.Content is Grid row && row.Children.Last() is StackPanel counters)
                    {
                        var tasks = (InfoBadge)counters.Children[0];
                        var notes = (InfoBadge)counters.Children[1];
                        tasks.Value = count;
                        notes.Value = notesReady ? noteState.InSection(NoteDocument.FolderKey(key), "", NoteDocument.Now).Count() : 0;
                        notes.Visibility = notes.Value > 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else
                    {
                        var badge = item.InfoBadge ??= CreateCountBadge(notesSection);
                        badge.Value = count;
                        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            var filtered = library.InSection(section, Search.Text.Trim(), currentDay).ToList();
            Reconcile(ActiveTasks, filtered.Where(t => !t.Completed).Select(t => new TaskRow(t, library)).ToList(), r => r.Id,
                (a, b) => a.Title == b.Title && a.Subtitle == b.Subtitle && a.DeadlineLabel == b.DeadlineLabel && a.Focused == b.Focused && a.Completed == b.Completed);
            Reconcile(CompletedTasks, filtered.Where(t => t.Completed).Select(t => new TaskRow(t, library)).ToList(), r => r.Id,
                (a, b) => a.Title == b.Title && a.Completed == b.Completed);
            SectionTitle.Text = SectionName(section); TaskCount.Text = LabelExtension.Get("Tasks") + ": " + filtered.Count;
            EmptyList.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CompletedLabel.Text = LabelExtension.Get("Completed") + " · " + CompletedTasks.Count;
            CompletedToggle.Visibility = CompletedTasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (CompletedTasks.Count == 0) CompletedToggle.IsChecked = false;
            UpdateCompletedList();
            TasksList.SelectedItem = ActiveTasks.FirstOrDefault(t => t.Id == draft?.Id);
            CompletedList.SelectedItem = CompletedTasks.FirstOrDefault(t => t.Id == draft?.Id);
            if (draft is not null && draft.Id != newDraftId && !editing && !Dirty()) FillEditor(library.Tasks.Single(t => t.Id == draft.Id));
            else if (draft is null) FillEditor(null);
            else if (library.Tasks.FirstOrDefault(t => t.Id == draft.Id) is { } current) UpdateTaskStatus(current);
            TaskMode.IsChecked = !showingNotes;
            NoteMode.IsChecked = showingNotes;
            NoteMode.IsEnabled = notesReady;
            Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag as string == section);
            UpdateSyncStatus();
        }
        finally { rendering = false; }
        if (showingNotes && notesReady)
        {
            if (sectionReset) await NotesView.OpenSectionAsync("notes:all", library);
            else await NotesView.RefreshAsync(library);
        }
        if (calendarVisible)
        {
            try { await RefreshCalendarContextAsync(); }
            catch (Exception) { DisableCalendar(); }
        }
        try { await RefreshChatWorkspaceAsync(); }
        catch (Exception) { ErrorBar.Title = LabelExtension.Get("Chat history unavailable"); ErrorBar.Message = LabelExtension.Get("Tasks and notes remain available. The local chat history could not be opened."); ErrorBar.IsOpen = true; }
        AdjustLayout();
        try { reminders.Update(library, preferences); }
        catch (Exception) { ErrorBar.Title = LabelExtension.Get("Reminders unavailable"); ErrorBar.Message = LabelExtension.Get("Tasks are saved. Windows could not update reminders; review notification settings."); ErrorBar.IsOpen = true; }
        await RefreshCalendarRemindersAsync();
        await RefreshScheduledBlocksAsync();
    }
    private void DisableCalendar()
    {
        calendarVisible = false; calendarContext = null; CalendarToggle.IsChecked = false;
        UpdateSidePanelVisibility();
        ErrorBar.Title = LabelExtension.Get("Calendar unavailable");
        ErrorBar.Message = LabelExtension.Get("The local calendar could not be opened. Tasks and notes remain available; calendar events have been kept.");
        ErrorBar.IsOpen = true;
    }
    private static void Reconcile<T>(ObservableCollection<T> target, IReadOnlyList<T> source, Func<T, string> key, Func<T, T, bool> equal)
    {
        var ids = source.Select(key).ToHashSet(StringComparer.Ordinal);
        for (int i = target.Count - 1; i >= 0; --i) if (!ids.Contains(key(target[i]))) target.RemoveAt(i);
        for (int i = 0; i < source.Count; ++i)
        {
            int old = -1;
            for (int j = i; j < target.Count; ++j) if (key(target[j]) == key(source[i])) { old = j; break; }
            if (old < 0) target.Insert(i, source[i]);
            else { if (old != i) target.Move(old, i); if (!equal(target[i], source[i])) target[i] = source[i]; }
        }
    }
    private string SectionName(string key) => key switch
    { "inbox" => LabelExtension.Get("Inbox"), "today" => LabelExtension.Get("Today"), "week" => LabelExtension.Get("This Week"), "month" => LabelExtension.Get("Month"), "all" => LabelExtension.Get("All Tasks"), _ => library.Folders.FirstOrDefault(f => f.Id == key)?.Text("name") ?? LabelExtension.Get("Inbox") };
    private List<FolderChoice> Locations() => new[] { "inbox", "week", "month" }.Select(k => new FolderChoice(k, SectionName(k)))
        .Concat(library.Folders.Select(f => new FolderChoice(f.Id, f.Text("name") ?? LabelExtension.Get("Folder")))).ToList();
    private InfoBadge CreateCountBadge(bool notes)
    {
        var badge = new InfoBadge { Style = (Style)Navigation.Resources[notes ? "NoteBadgeStyle" : "TaskBadgeStyle"] };
        ToolTipService.SetToolTip(badge, LabelExtension.Get(notes ? LabelExtension.Get("Note") : LabelExtension.Get("Tasks")));
        return badge;
    }
    private void RefreshFolders()
    {
        string signature = string.Join("|", library.Folders.Select(f => f.Id + ":" + f.Text("name")));
        if (signature == folderSignature) return;
        folderSignature = signature;
        while (Navigation.MenuItems.Count > 9) Navigation.MenuItems.RemoveAt(9);
        foreach (var folder in library.Folders)
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = folder.Text("name"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var counters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            counters.Children.Add(CreateCountBadge(false));
            counters.Children.Add(CreateCountBadge(true));
            Grid.SetColumn(counters, 1);
            row.Children.Add(counters);
            var item = new NavigationViewItem { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = folder.Id, Icon = new SymbolIcon(Symbol.Folder), AllowDrop = true };
            item.DragOver += Folder_DragOver; item.Drop += Folder_Drop;
            var menu = new MenuFlyout();
            void Command(string title, Func<Task> action)
            { var command = new MenuFlyoutItem { Text = LabelExtension.Get(title) }; command.Click += async (_, _) => await Guard(action); menu.Items.Add(command); }
            Command("Open notes", () => ChangeSectionAsync(folder.Id, true));
            Command("Open tasks", () => ChangeSectionAsync(folder.Id, false));
            Command(LabelExtension.Get("Rename"), () => RenameFolderAsync(folder));
            Command("Move up", () => ReorderFolderAsync(folder.Id, -1));
            Command("Move down", () => ReorderFolderAsync(folder.Id, 1));
            Command("Delete folder", () => DeleteFolderAsync(folder));
            item.ContextFlyout = menu; Navigation.MenuItems.Add(item);
        }
    }
    private bool Dirty() => showingNotes ? NotesView.IsDirty : draft is not null && (draftNeedsRecovery || TaskTitle.Text.Trim() != (draft.Text("title") ?? "") ||
        Description.Text != (draft.Text("description") ?? "") || Location.SelectedValue as string != draftLocation);
    private void FillEditor(Entity? task)
    {
        if (task?.Id != newDraftId) newDraftId = null;
        draft = task; draftNeedsRecovery = false; draftWorkspace = task is null ? null : library.Workspace; draftLocation = task is null ? null : library.Location(task);
        EditorScroll.Visibility = task is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyEditor.Visibility = task is null ? Visibility.Visible : Visibility.Collapsed;
        UpdateTaskActions();
        if (task is null) { ChecklistItems.Clear(); return; }
        TaskTitle.Text = task.Text("title") ?? ""; Description.Text = task.Text("description") ?? "";
        Location.ItemsSource = Locations(); Location.SelectedValue = draftLocation;
        CreatedAt.Text = DateTimeOffset.TryParse(task.Text("createdAt"), out var created)
            ? string.Format(LabelExtension.Get("Created {0:g}"), created.ToLocalTime()) : "";
        UpdateTaskStatus(task);
    }

    private void UpdateTaskActions()
    {
        bool selected = draft is not null && draft.Id != newDraftId && library.Tasks.Any(t => t.Id == draft.Id);
        TaskActions.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        DeadlineButton.IsEnabled = DeleteButton.IsEnabled = selected;
        RefreshChatSelection();
    }

    private void UpdateTaskStatus(Entity task)
    {
        EditorFocus.IsChecked = task.Focused(currentDay);
        EditorStar.Glyph = EditorFocus.IsChecked == true ? "\uE735" : "\uE734";
        UpdateCompletionButton(task.Completed);
        var deadline = task.Deadline;
        DeadlineSummary.Visibility = deadline is null ? Visibility.Collapsed : Visibility.Visible;
        DeadlineSummary.Text = deadline is null ? "" : $"{LabelExtension.Get("Task deadline")} · {TaskRow.FormatDeadline(deadline)}";
        Reconcile(ChecklistItems, library.Items(task.Id).Select(i => new ChecklistRow(i.Id, i.Text("title") ?? "", i.Flag("isCompleted"))).ToList(), i => i.Id, (a, b) => a == b);
        ChecklistHeading.Text = $"{LabelExtension.Get("Subtasks")} · {ChecklistItems.Count(item => item.Completed)}/{ChecklistItems.Count}";
    }
    private async Task ApplyAsync(IEnumerable<Edit> edits)
    {
        await store.EditAsync(library.Workspace, edits.ToList(), library.Profile is null ? 0 : sync.ClockOffset);
        await ReloadAsync(); _ = Guard(SynchronizeAsync);
    }
    private async Task SaveEditorAsync()
    {
        await taskSaveGate.WaitAsync();
        try { await SaveEditorCoreAsync(); }
        finally { taskSaveGate.Release(); }
    }
    private async Task SaveEditorCoreAsync()
    {
        if (showingNotes) { await NotesView.SaveAsync(); return; }
        if (draft is null || !Dirty()) return;
        if (editing) throw new InvalidOperationException("The task is being saved. Try again in a moment.");
        editing = true;
        try
        {
            // Drain input made while SQLite was committing before navigation can discard the editor.
            while (draft is { } original && Dirty())
            {
                string workspace = draftWorkspace ?? library.Workspace;
                if (workspace != library.Workspace) throw new InvalidOperationException("The active account changed. Reopen the task before saving.");
                string title = TaskTitle.Text.Trim(), description = Description.Text;
                string location = Location.SelectedValue as string ?? draftLocation ?? "inbox";
                string selectedLocation = location;
                TaskRules.Text(title, 16384, true); TaskRules.Text(description, 1048576);
                Entity baseline;
                if (original.Id == newDraftId)
                {
                    var create = TaskRules.CreateTask(title, location) with { Id = original.Id };
                    create.Fields!["description"] = Wire.Value(description);
                    create.Fields["focusDay"] = original.Fields["focusDay"];
                    await store.EditAsync(workspace, [create], library.Profile is null ? 0 : sync.ClockOffset);
                    baseline = new(create.Id, "task", create.Fields, []);
                    newDraftId = null;
                }
                else if (!library.Tasks.Any(t => t.Id == original.Id))
                {
                    if (!await ConfirmAsync("Recover deleted task?", "The original was deleted on another device. Save this draft as a new task?", "Save as new task"))
                        throw new InvalidOperationException("The draft is still open. Copy it or save it as a new task before leaving.");
                    var recovered = TaskRules.CreateTask(title, library.Folders.Any(f => f.Id == location) || location is "inbox" or "week" or "month" ? location : "inbox");
                    recovered.Fields!["description"] = Wire.Value(description);
                    if (original.Deadline is { } deadline) recovered.Fields["deadline"] = Wire.Value(deadline);
                    recovered.Fields["focusDay"] = original.Focused(currentDay) ? Wire.Value("9999-12-31") : Wire.Null;
                    var recovery = new List<Edit> { recovered };
                    recovery.AddRange(ChecklistItems.Select((item, n) =>
                    {
                        var edit = TaskRules.CreateItem(recovered.Id, item.Title, n);
                        edit.Fields!["isCompleted"] = Wire.Value(item.Completed); return edit;
                    }));
                    await store.EditAsync(workspace, recovery, library.Profile is null ? 0 : sync.ClockOffset);
                    baseline = new(recovered.Id, "task", recovered.Fields, []);
                    location = baseline.Placement;
                }
                else
                {
                    Dictionary<string, JsonElement> fields = [];
                    if (title != original.Text("title")) fields["title"] = Wire.Value(title);
                    if (description != original.Text("description")) fields["description"] = Wire.Value(description);
                    if (location != draftLocation) fields["placement"] = TaskRules.Placement(location);
                    if (fields.Count == 0) return;
                    await store.EditAsync(workspace, [new(original.Id, "task", "update", fields)], library.Profile is null ? 0 : sync.ClockOffset);
                    var merged = new Dictionary<string, JsonElement>(original.Fields);
                    foreach (var (key, value) in fields) merged[key] = value;
                    baseline = original with { Fields = merged };
                }
                var committed = await store.ReadAsync();
                if (committed.Workspace != workspace) throw new InvalidOperationException("The active account changed. Your draft is still open.");
                library = committed;
                if (!committed.Tasks.Any(t => t.Id == baseline.Id))
                {
                    await ReloadAsync();
                    throw new InvalidOperationException("The task was deleted while saving. Your draft is still open; save again to recover it as a new task.");
                }
                if (location != selectedLocation && (Location.SelectedValue as string ?? draftLocation ?? "inbox") == selectedLocation)
                {
                    Location.ItemsSource = Locations(); Location.SelectedValue = location;
                }
                // Advance only the submitted field baseline. A concurrent remote update is not user input.
                draft = baseline; draftNeedsRecovery = false; draftLocation = location; draftWorkspace = workspace;
                UpdateTaskActions();
                await ReloadAsync();
                if (!library.Tasks.Any(t => t.Id == baseline.Id)) draftNeedsRecovery = true;
            }
        }
        finally { editing = false; }
        if (draft is { } saved && !Dirty() && library.Tasks.FirstOrDefault(t => t.Id == saved.Id) is { } current) FillEditor(current);
        _ = Guard(SynchronizeAsync);
    }
    private async Task SelectTaskAsync(string id)
    {
        await SaveEditorAsync();
        FillEditor(library.Tasks.FirstOrDefault(t => t.Id == id));
        AdjustLayout();
        await RefreshScheduledBlocksAsync();
        if (calendarVisible) await RefreshCalendarContextAsync();
    }
    private async Task SynchronizeAsync()
    {
        if (!ready || syncing || backupBusy || library.Profile is not { } profile || lifetime.IsCancellationRequested) return;
        syncing = true; UpdateSyncStatus();
        try
        {
            await sync.SynchronizeAsync(lifetime.Token);
            lastSyncFailure = null;
            await ReloadAsync();
            if (profile == library.Profile) StartChangeFeed(profile);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ApiException)
        {
            lastSyncFailure = (library.Workspace, Message(e));
            if (e is ApiException { Status: 401 } && profile == library.Profile) StopChangeFeed();
            await ReloadAsync();
        }
        catch (Exception e) { lastSyncFailure = (library.Workspace, Message(e)); }
        finally { syncing = false; UpdateSyncStatus(); }
    }
    private async Task RolloverAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (currentDay != today) { currentDay = today; await ReloadAsync(); }
        else { reminders.Update(library, preferences); await RefreshCalendarRemindersAsync(); }
    }
    private async Task ChangeSectionAsync(string next, bool? noteMode = null)
    {
        await navigationGate.WaitAsync();
        try { await ChangeSectionCoreAsync(next, noteMode); }
        finally { navigationGate.Release(); }
    }
    private async Task ChangeSectionCoreAsync(string next, bool? noteMode)
    {
        await SaveEditorAsync();
        bool mode = noteMode ?? (next.StartsWith("notes:", StringComparison.Ordinal) || Guid.TryParseExact(next, "D", out _) && showingNotes);
        if (mode && !notesReady) throw new InvalidOperationException("The notes cache is unavailable.");
        showingNotes = mode; section = next; draft = null;
        rendering = true; Search.Text = ""; CompletedToggle.IsChecked = false; rendering = false;
        WorkspaceGrid.Visibility = mode ? Visibility.Collapsed : Visibility.Visible; NotesView.Visibility = mode ? Visibility.Visible : Visibility.Collapsed;
        if (mode) await NotesView.OpenSectionAsync(next == "notes:unfiled" ? "inbox" : Guid.TryParseExact(next, "D", out _) ? NoteDocument.FolderKey(next) : next, library);
        await ReloadAsync();
    }
    private async void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!ready || rendering || navigating || args.SelectedItem is not NavigationViewItem { Tag: string next } || next == "account") return;
        navigating = true; await Guard(() => ChangeSectionAsync(next));
        rendering = true; Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == section); rendering = false;
        navigating = false;
    }
    private async void WorkspaceMode_Click(object sender, RoutedEventArgs e)
    {
        bool notes = sender == NoteMode;
        if (ready && !rendering && showingNotes != notes)
        {
            string target = Guid.TryParseExact(section, "D", out _) ? section : notes ? "notes:all" : "all";
            await Guard(() => ChangeSectionAsync(target, notes));
        }
        TaskMode.IsChecked = !showingNotes;
        NoteMode.IsChecked = showingNotes;
    }
    private async void Task_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || navigating || e.AddedItems.FirstOrDefault() is not TaskRow row) return;
        navigating = true; await Guard(() => SelectTaskAsync(row.Id)); navigating = false;
    }
    private async void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    { if (ready && !rendering) await Guard(ReloadAsync); }
    private async Task CreateTaskAsync()
    {
        if (showingNotes) { if (section == "notes:trash") await ChangeSectionAsync("notes:all", true); await NotesView.CreateNoteAsync(); return; }
        await SaveEditorAsync();
        var pending = new Entity(Wire.Id(), "task", new()
        {
            ["placement"] = TaskRules.Placement(section),
            ["focusDay"] = section == "today" ? Wire.Value("9999-12-31") : Wire.Null
        }, []);
        rendering = true;
        try
        {
            Search.Text = "";
            TasksList.SelectedItem = CompletedList.SelectedItem = null;
            newDraftId = pending.Id;
            FillEditor(pending);
            ScheduledBlocks.Children.Clear();
            ScheduledBlocks.Visibility = Visibility.Collapsed;
        }
        finally { rendering = false; }
        AdjustLayout();
        TaskTitle.Focus(FocusState.Programmatic);
    }
    private void CompletedToggle_Click(object sender, RoutedEventArgs e) => UpdateCompletedList();
    private void UpdateCompletedList()
    {
        bool expanded = CompletedToggle.IsChecked == true;
        ActiveArea.Height = expanded && ActiveTasks.Count == 0 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CompletedArea.Height = expanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        CompletedChevron.Glyph = expanded ? "\uE70D" : "\uE70E";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CompletedToggle, CompletedLabel.Text);
        CompletedPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void NewTask_Click(object sender, RoutedEventArgs e) { if (ready) await Guard(CreateTaskAsync); }
    private void CalendarShortcut_Click(object sender, RoutedEventArgs e)
    {
        CalendarToggle.IsChecked = !calendarVisible;
        CalendarToggle_Click(sender, e);
    }
    private void ChatShortcut_Click(object sender, RoutedEventArgs e)
    {
        ChatToggle.IsChecked = !chatVisible;
        ChatToggle_Click(sender, e);
    }
    private void ChatCloseRequested(object? sender, EventArgs e) { chatVisible = false; UpdateSidePanelVisibility(); }
    private void CalendarCloseRequested(object? sender, EventArgs e)
    {
        calendarVisible = false;
        UpdateSidePanelVisibility();
    }
    private async Task ChangeCompletion(string id, bool completed)
    {
        await SaveEditorAsync(); var task = library.Tasks.Single(t => t.Id == id);
        await ApplyAsync([TaskRules.Update(task, "completedAt", completed ? Wire.Value(Wire.Time()) : Wire.Null)]);
    }
    private async void Complete_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    { var button = (ToggleButton)sender; await ChangeCompletion((string)button.Tag, button.IsChecked == true); });
    private void UpdateCompletionButton(bool completed)
    {
        CompletionCaption.Text = LabelExtension.Get(completed ? LabelExtension.Get("Done") : LabelExtension.Get("Mark done"));
        var action = LabelExtension.Get(completed ? LabelExtension.Get("Reopen task") : LabelExtension.Get("Complete task"));
        ToolTipService.SetToolTip(EditorComplete, action);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(EditorComplete, action);
    }
    private async void EditorComplete_Click(object sender, RoutedEventArgs e)
    {
        if (library.Tasks.FirstOrDefault(task => task.Id == draft?.Id) is { } selected)
            await Guard(() => ChangeCompletion(selected.Id, !selected.Completed));
    }
    private async Task ChangeFocus(string id, bool focused)
    {
        await SaveEditorAsync(); var task = library.Tasks.Single(t => t.Id == id);
        await ApplyAsync([TaskRules.Update(task, "focusDay", focused ? Wire.Value("9999-12-31") : Wire.Null)]);
    }
    private async void Focus_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    { var button = (ToggleButton)sender; await ChangeFocus((string)button.Tag, button.IsChecked == true); });
    private async void EditorFocus_Click(object sender, RoutedEventArgs e)
    { if (draft is { } task) await Guard(() => ChangeFocus(task.Id, EditorFocus.IsChecked == true)); }
    private async void DeleteTask_Click(object sender, RoutedEventArgs e) => await Guard(DeleteTaskAsync);
    private async Task DeleteTaskAsync()
    {
        if (draft is not { } task || draftWorkspace is not { } workspace) return;
        await taskSaveGate.WaitAsync();
        try
        {
            if (draft?.Id != task.Id || library.Workspace != workspace) return;
            taskAutosave.Stop();
            await store.EditAsync(workspace, TaskRules.DeleteTask(library, task), sync.ClockOffset);
            if (draft?.Id == task.Id && draftWorkspace == workspace) draft = null;
            await ReloadAsync();
            _ = Guard(SynchronizeAsync);
        }
        finally { taskSaveGate.Release(); QueueTaskAutosave(); }
    }
    private async Task<string?> PromptAsync(string title, string value, bool multiline = false)
    {
        var input = new TextBox { Text = value, PlaceholderText = LabelExtension.Get(title), TextWrapping = TextWrapping.Wrap, AcceptsReturn = multiline, MinHeight = multiline ? 96 : 0 };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = LabelExtension.Get(title), Content = input, PrimaryButtonText = LabelExtension.Get("Save"), CloseButtonText = LabelExtension.Get("Cancel"), DefaultButton = ContentDialogButton.Primary };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? input.Text : null;
    }
    private async Task<bool> ConfirmAsync(string title, string message, string button) => await new ContentDialog
    { XamlRoot = Root.XamlRoot, Title = LabelExtension.Get(title), Content = new TextBlock { Text = LabelExtension.Get(message), TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = LabelExtension.Get(button), CloseButtonText = LabelExtension.Get("Cancel"), DefaultButton = ContentDialogButton.Close }.ShowAsync() == ContentDialogResult.Primary;
    private async Task NewFolderAsync()
    {
        var name = await PromptAsync("New folder", ""); if (name is null) return;
        int order = checked(library.Folders.Select(f => f.Number("sortOrder")).DefaultIfEmpty(-1).Max() + 1);
        await ApplyAsync([TaskRules.CreateFolder(name, order)]);
    }
    private async void NewFolder_Click(object sender, RoutedEventArgs e) { if (ready) await Guard(NewFolderAsync); }
    private async Task RenameFolderAsync(Entity folder)
    {
        var name = await PromptAsync("Rename folder", folder.Text("name") ?? ""); if (name is null) return;
        var valid = TaskRules.CreateFolder(name, folder.Number("sortOrder")); await ApplyAsync([TaskRules.Update(folder, "name", valid.Fields!["name"])]);
    }
    private async Task ReorderFolderAsync(string id, int delta)
    {
        var folders = library.Folders.ToList(); int old = folders.FindIndex(f => f.Id == id), index = old + delta;
        if (old < 0 || index < 0 || index >= folders.Count) return;
        var folder = folders[old]; folders.RemoveAt(old); folders.Insert(index, folder);
        await ApplyAsync(folders.Select((f, n) => TaskRules.Update(f, "sortOrder", Wire.Value(n))));
    }
    private async Task DeleteFolderAsync(Entity folder)
    {
        await SaveEditorAsync();
        if (!await ConfirmAsync("Delete folder?", "Its tasks will move to Inbox. Task contents and deadlines will be kept.", "Delete folder")) return;
        if (notesReady) await notes.RehomeFolderAsync(library.Workspace, NoteDocument.FolderKey(folder.Id));
        if (section == folder.Id) { if (showingNotes) await ChangeSectionAsync("notes:all", true); else section = "inbox"; }
        await ApplyAsync(TaskRules.DeleteFolder(library, folder));
    }
    private async Task CreateItemAsync()
    {
        if (showingNotes || draft is not { } clickedTask || string.IsNullOrWhiteSpace(NewItemTitle.Text)) return;
        string scope = library.Workspace, taskId = clickedTask.Id, text = NewItemTitle.Text;
        if (!await itemCreationGate.WaitAsync(0)) return;
        CreateSubtaskButton.IsEnabled = false;
        try
        {
            await SaveEditorAsync();
            if (showingNotes || library.Workspace != scope || draft?.Id != taskId)
                throw new InvalidOperationException("The selected task changed. Review the subtask text before adding it.");
            var task = library.Tasks.FirstOrDefault(t => t.Id == taskId) ?? throw new InvalidOperationException("The task was deleted. The subtask text has been kept.");
            int order = checked(library.Items(taskId).Select(i => i.Number("sortOrder")).DefaultIfEmpty(-1).Max() + 1);
            await store.EditTaskIfUnchangedAsync(scope, taskId, PlannerStore.TaskFingerprint(task, library.Items(taskId)),
                [TaskRules.CreateItem(taskId, text, order)], library.Profile is null ? 0 : sync.ClockOffset);
            await ReloadAsync(); _ = Guard(SynchronizeAsync);
            if (scope == library.Workspace && draft?.Id == taskId && NewItemTitle.Text == text) NewItemTitle.Text = "";
        }
        finally { itemCreationGate.Release(); CreateSubtaskButton.IsEnabled = draft is not null; }
    }
    private async void CreateItem_Click(object sender, RoutedEventArgs e) => await Guard(CreateItemAsync);
    private async void NewItem_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ShiftPressed() || AltPressed()) return;
        e.Handled = true;
        if (string.IsNullOrWhiteSpace(NewItemTitle.Text)) Description.Focus(FocusState.Programmatic);
        else await Guard(CreateItemAsync);
    }
    private async void ItemComplete_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var button = (CheckBox)sender; var item = library.Live.Single(i => i.Id == (string)button.Tag);
        await ApplyAsync([TaskRules.Update(item, "isCompleted", Wire.Value(button.IsChecked == true))]);
    });
    private async void RenameItem_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var item = library.Live.Single(i => i.Id == (string)((Button)sender).Tag);
        var title = await PromptAsync("Edit subtask", item.Text("title") ?? "", true); if (title is null) return;
        TaskRules.Text(title, 16384, true); await ApplyAsync([TaskRules.Update(item, "title", Wire.Value(title.Trim()))]);
    });
    private async void DeleteItem_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    { var id = (string)((Button)sender).Tag; await ApplyAsync([new Edit(id, "checklistItem", "delete")]); });
    private async void Checklist_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (rendering || args.DropResult != DataPackageOperation.Move) return;
        await Guard(async () => await ApplyAsync(ChecklistItems.Select((row, index) =>
            TaskRules.Update(library.Live.Single(i => i.Id == row.Id), "sortOrder", Wire.Value(index)))));
    }
    private void Deadline_Click(object sender, RoutedEventArgs e)
    {
        if (draft is null) return;
        var parts = draft.Deadline?.LocalParts();
        DeadlineDate.Date = parts is null ? null : new DateTimeOffset(parts.Value.Date.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.Local.GetUtcOffset(parts.Value.Date.ToDateTime(TimeOnly.MinValue)));
        IncludeTime.IsOn = parts?.Time is not null; DeadlineTime.SelectedTime = parts?.Time?.ToTimeSpan();
    }
    private void IncludeTime_Toggled(object sender, RoutedEventArgs e)
    { if (DeadlineTime is not null) DeadlineTime.Visibility = IncludeTime.IsOn ? Visibility.Visible : Visibility.Collapsed; }
    private void DeadlineToday_Click(object sender, RoutedEventArgs e) => DeadlineDate.Date = DateTimeOffset.Now.Date;
    private void DeadlineTomorrow_Click(object sender, RoutedEventArgs e) => DeadlineDate.Date = DateTimeOffset.Now.Date.AddDays(1);
    private async void ClearDeadline_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    { await SaveEditorAsync(); if (draft is { } task) await ApplyAsync([TaskRules.Update(task, "deadline", Wire.Null)]); DeadlineButton.Flyout.Hide(); });
    private async void ApplyDeadline_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        await SaveEditorAsync(); if (draft is not { } task || DeadlineDate.Date is not { } date) throw new ArgumentException("Choose a date.");
        if (IncludeTime.IsOn && DeadlineTime.SelectedTime is null) throw new ArgumentException("Choose a time.");
        // Keep an unchanged synced deadline's original time zone and instant.
        var oldParts = task.Deadline?.LocalParts();
        DateOnly day = DateOnly.FromDateTime(date.DateTime); TimeOnly? time = IncludeTime.IsOn ? TimeOnly.FromTimeSpan(DeadlineTime.SelectedTime!.Value) : null;
        if (oldParts is null || oldParts.Value.Date != day || oldParts.Value.Time != time)
        {
            var zone = task.Deadline is { } existing ? TimeZoneInfo.FindSystemTimeZoneById(existing.TimeZoneId) : TimeZoneInfo.Local;
            await ApplyAsync([TaskRules.Update(task, "deadline", Wire.Value(Deadline.FromLocal(day, time, zone)))]);
        }
        DeadlineButton.Flyout.Hide();
    });
    private void Tasks_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        e.Data.SetData(DragFormat, JsonSerializer.Serialize(new { workspace = library.Workspace, ids = e.Items.Cast<TaskRow>().Select(t => t.Id).ToArray() }));
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }
    private void Folder_DragOver(object sender, DragEventArgs e)
    { if (e.DataView.Contains(DragFormat) || e.DataView.Contains(NotesWorkspace.DragFormat) && Guid.TryParseExact(((NavigationViewItem)sender).Tag as string, "D", out _)) { e.AcceptedOperation = DataPackageOperation.Move; e.Handled = true; } }
    private async void Folder_Drop(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(NotesWorkspace.DragFormat))
        {
            var noteDeferral = e.GetDeferral();
            await Guard(async () =>
            {
                string target = (string)((NavigationViewItem)sender).Tag;
                if (!Guid.TryParseExact(target, "D", out _)) return;
                using var payload = JsonDocument.Parse((string)await e.DataView.GetDataAsync(NotesWorkspace.DragFormat));
                if (payload.RootElement.GetProperty("workspace").GetString() != library.Workspace) throw new InvalidOperationException("Move notes within the active library.");
                foreach (var id in payload.RootElement.GetProperty("ids").EnumerateArray()) await NotesView.MoveAsync(id.GetString()!, NoteDocument.FolderKey(target));
            });
            e.Handled = true; noteDeferral.Complete(); return;
        }
        if (!e.DataView.Contains(DragFormat)) return;
        var deferral = e.GetDeferral();
        await Guard(async () =>
        {
            await SaveEditorAsync(); using var data = JsonDocument.Parse((string)await e.DataView.GetDataAsync(DragFormat));
            if (data.RootElement.GetProperty("workspace").GetString() != library.Workspace) throw new InvalidOperationException("Move tasks within the active library.");
            string destination = (string)((NavigationViewItem)sender).Tag;
            var ids = data.RootElement.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!).ToList();
            await ApplyAsync(TaskRules.Move(library, ids, destination));
        });
        e.Handled = true; deferral.Complete();
    }
    private async void TaskList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Delete && (sender as ListView)?.SelectedItem is TaskRow row && draft?.Id == row.Id)
        { e.Handled = true; await Guard(DeleteTaskAsync); }
    }
    private void Title_KeyDown(object sender, KeyRoutedEventArgs e)
    { if (e.Key == VirtualKey.Enter) { e.Handled = true; Description.Focus(FocusState.Programmatic); } }
    private void Description_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ShiftPressed() || Description.SelectionLength != 0) return;
        int start = Description.SelectionStart; string before = Description.Text[..start];
        string line = before[(before.LastIndexOf('\n') + 1)..].TrimEnd('\r');
        var match = System.Text.RegularExpressions.Regex.Match(line, @"^(\s*)([-*•]|\d+[.)]) (.*)$");
        if (!match.Success) return;
        string marker = match.Groups[2].Value;
        if (int.TryParse(marker[..^1], out int number) && number < int.MaxValue) marker = (number + 1).ToString() + marker[^1];
        string insertion = "\r\n" + match.Groups[1].Value + marker + " ";
        if (match.Groups[3].Value.Length == 0) { Description.Text = Description.Text.Remove(start - line.Length, line.Length); Description.SelectionStart = start - line.Length; }
        else { Description.Text = Description.Text.Insert(start, insertion); Description.SelectionStart = start + insertion.Length; }
        e.Handled = true;
    }
    private async void Sync_Click(object sender, RoutedEventArgs e) => await Guard(SynchronizeAsync);

    private async Task ShowAccountAsync(EmailAccountAction? firstAction = null, bool signOut = false)
    {
        if (!ready || accountDialogOpen) return;
        accountDialogOpen = true;
        try
        {
            NotesView.EnsureCanLeave();
            StopChangeFeed();
            CalendarView.ResetSubscriptionScope();
            await ChatView.StopAsync();
            await proposalGate.WaitAsync();
            try
            {
                var current = await store.ConnectionAsync();
                string origin = current?.Profile.Origin ?? CloudSync.DefaultOrigin;
                string email = current?.Profile.Email ?? "";
                if (signOut)
                {
                    await SaveEditorAsync();
                    try { await sync.LogoutAsync(lifetime.Token); }
                    finally
                    {
                        if ((await store.ReadAsync()).Workspace != draftWorkspace) FillEditor(null);
                        await ReloadAsync();
                    }
                    return;
                }
                if (firstAction is { } initial)
                    (origin, email) = await ShowEmailAccountActionAsync(initial, origin, email);
                while (!lifetime.IsCancellationRequested)
                {
                    var entry = await ShowAccountCoreAsync(origin, email);
                    if (entry.Action is not { } action) break;
                    (origin, email) = await ShowEmailAccountActionAsync(action, entry.Origin, entry.Email);
                }
                if (!closing) { await ReloadAsync(); await SynchronizeAsync(); }
            }
            finally { proposalGate.Release(); }
        }
        finally { accountDialogOpen = false; }
    }
    private async Task<(EmailAccountAction? Action, string Origin, string Email)> ShowAccountCoreAsync(string address, string emailAddress)
    {
        NotesView.EnsureCanLeave(); await SaveEditorAsync();
        var current = await store.ConnectionAsync();
        var email = new TextBox { Header = LabelExtension.Get("Email"), Text = emailAddress, MaxLength = 254,
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.EmailSmtpAddress) } } };
        var password = new PasswordBox { Header = LabelExtension.Get("Password") };
        var initialize = new CheckBox { Visibility = Visibility.Collapsed, Content = LabelExtension.Get("Create a cloud library if this account has none") };
        var upload = new CheckBox { Visibility = Visibility.Collapsed, Content = LabelExtension.Get("Include my local tasks in the new cloud library"), IsEnabled = library.Profile is null && library.Tasks.Any() };
        var localTasks = library.Profile is null ? library.Live.Where(t => t.Type is "task" or "folder" or "checklistItem").ToList() : [];
        var detail = new TextBlock { Visibility = accountNotice is null ? Visibility.Collapsed : Visibility.Visible, TextWrapping = TextWrapping.Wrap };
        if (accountNotice is { } notice) { detail.Text = notice; accountNotice = null; }
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var actions = new StackPanel { Spacing = 4 };
        var content = new StackPanel { Spacing = 12, Children = { detail, email, password, initialize, upload, actions, problem } };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = LabelExtension.Get("Takt account"), Content = new ScrollViewer { Content = content, MaxHeight = 560 }, PrimaryButtonText = LabelExtension.Get("Sign in"), CloseButtonText = LabelExtension.Get("Cancel"), DefaultButton = ContentDialogButton.Primary,
            SecondaryButtonText = current is null ? "" : LabelExtension.Get("Sign out") };
        EmailAccountAction? next = null;
        bool busy = false;
        void AddAction(string label, EmailAccountAction action)
        {
            var link = new HyperlinkButton { Content = label };
            link.Click += (_, _) =>
            {
                if (busy) return;
                next = action;
                dialog.Hide();
            };
            actions.Children.Add(link);
        }
        AddAction(LabelExtension.Get("Create account…"), EmailAccountAction.Register);
        AddAction(LabelExtension.Get("Verify email…"), EmailAccountAction.Verify);
        AddAction(LabelExtension.Get("Forgot password?"), EmailAccountAction.ResetPassword);
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral(); args.Cancel = true; busy = true; dialog.IsPrimaryButtonEnabled = false; dialog.IsSecondaryButtonEnabled = false;
            try
            {
                if (upload.IsChecked == true && initialize.IsChecked != true) throw new ArgumentException("Choose to create a cloud library before including local tasks.");
                await sync.LoginAsync(address, email.Text, password.Password, initialize.IsChecked == true,
                    upload.IsChecked == true ? localTasks : null, lifetime.Token);
                password.Password = ""; draft = null; args.Cancel = false;
            }
            catch (Exception error) { password.Password = ""; problem.Text = Message(error); if (error is ApiException { Code: "library_not_initialized" }) { initialize.Visibility = Visibility.Visible; upload.Visibility = upload.IsEnabled ? Visibility.Visible : Visibility.Collapsed; } }
            finally { busy = false; dialog.IsPrimaryButtonEnabled = true; dialog.IsSecondaryButtonEnabled = true; deferral.Complete(); }
        };
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral(); busy = true; dialog.IsPrimaryButtonEnabled = false;
            try { await sync.LogoutAsync(lifetime.Token); draft = null; }
            catch (Exception error) { problem.Text = Message(error); }
            finally
            {
                // Logout switches to the local library even when revoking the server session fails.
                try { if ((await store.ReadAsync()).Workspace != draftWorkspace) FillEditor(null); }
                finally { busy = false; dialog.IsPrimaryButtonEnabled = true; deferral.Complete(); }
            }
        };
        try { await dialog.ShowAsync(); }
        finally { password.Password = ""; }
        return (next, address, email.Text.Trim());
    }
    private async void Queue_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var rejected = library.Queue.Where(q => q.Error is not null).ToList();
        string text = string.Join("\n", rejected.Select(q => $"{q.Mutation.EntityType} · {q.Mutation.EntityId} · {q.Error}"));
        if (await ConfirmAsync("Changes that could not sync", text + "\n\nDiscard only these rejected edits? Confirmed server data and other pending edits will be kept.", "Discard rejected edits"))
        { await store.DiscardRejectedAsync(library.Workspace); await ReloadAsync(); }
    });
    private async Task ExportAsync()
    {
        var picker = new FileSavePicker { SuggestedFileName = "Takt-tasks-" + DateTime.Today.ToString("yyyy-MM-dd") };
        picker.FileTypeChoices.Add("Takt task backup", new List<string> { ".json" }); InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteTextAsync(file, TaskBackup.Export(library));
    }
    private async Task ImportAsync()
    {
        var picker = new FileOpenPicker(); picker.FileTypeFilter.Add(".json"); InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is not { } file) return;
        if ((await file.GetBasicPropertiesAsync()).Size > 32 * 1024 * 1024) throw new InvalidDataException("Backup is too large.");
        var edits = TaskBackup.Import(await FileIO.ReadTextAsync(file), library); await ApplyAsync(edits);
    }
    private async Task OpenNotificationAsync()
    {
        if (!ready || notification is not { } pending) return;
        notification = null;
        await ReloadAsync();
        if (pending.Scope != WindowsReminders.Scope(library.Workspace))
        { ErrorBar.Title = LabelExtension.Get("Another library"); ErrorBar.Message = LabelExtension.Get("Sign in to the library that owns this reminder."); ErrorBar.IsOpen = true; return; }
        if (pending.Task.StartsWith("review-", StringComparison.Ordinal)) await ChangeSectionAsync("today", false);
        else if (library.Tasks.Any(t => t.Id == pending.Task)) { await ChangeSectionAsync("all", false); await SelectTaskAsync(pending.Task); }
        Activate();
    }
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => AdjustLayout();
    private void AdjustLayout()
    {
        if (WorkspaceGrid is null || DocumentViews is null || DocumentsAndPanel is null) return;
        bool panel = calendarVisible || chatVisible;
        bool panelOnly = panel && DocumentsAndPanel.ActualWidth < 700;
        var paneMode = Root.ActualWidth >= 660 ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
        if (Navigation.PaneDisplayMode != paneMode) { Navigation.PaneDisplayMode = paneMode; Navigation.IsPaneOpen = paneMode == NavigationViewPaneDisplayMode.Left; }
        DocumentViews.Visibility = panelOnly ? Visibility.Collapsed : Visibility.Visible;
        DocumentsColumn.Width = panelOnly ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        PanelResize.Visibility = panel && !panelOnly ? Visibility.Visible : Visibility.Collapsed;
        PanelSplitterColumn.Width = new GridLength(panel && !panelOnly ? 16 : 0);
        RightPanelColumn.Width = panelOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(panel ? panelWidth : 0);
        bool narrow = WorkspaceGrid.ActualWidth < 600;
        ListPane.Visibility = narrow && draft is not null ? Visibility.Collapsed : Visibility.Visible;
        DetailPane.Visibility = narrow && draft is null ? Visibility.Collapsed : Visibility.Visible;
        ResizeHandle.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Visibility = narrow && draft is not null ? Visibility.Visible : Visibility.Collapsed;
        ListColumn.MinWidth = narrow ? 0 : 260; EditorColumn.MinWidth = narrow ? 0 : 300;
        SplitterColumn.Width = new GridLength(narrow ? 0 : 16);
        if (narrow)
        {
            Grid.SetColumn(DetailPane, 0); Grid.SetColumnSpan(DetailPane, 3); Grid.SetColumnSpan(ListPane, 3);
            ListColumn.Width = new GridLength(1, GridUnitType.Star); EditorColumn.Width = new GridLength(0);
        }
        else
        {
            Grid.SetColumn(DetailPane, 2); Grid.SetColumnSpan(DetailPane, 1); Grid.SetColumnSpan(ListPane, 1);
            ListColumn.Width = new GridLength(Math.Clamp(resizeWidth > 0 ? resizeWidth : 350, 260, Math.Max(260, WorkspaceGrid.ActualWidth - 328))); EditorColumn.Width = new GridLength(1, GridUnitType.Star);
        }
    }
    private async void Back_Click(object sender, RoutedEventArgs e) => await Guard(async () => { await SaveEditorAsync(); draft = null; await ReloadAsync(); });
    private void Resize_DragStarted(object sender, DragStartedEventArgs e) => resizeWidth = ListColumn.ActualWidth;
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) => ResizeList(resizeWidth + e.HorizontalChange);
    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) => resizeWidth = ListColumn.ActualWidth;
    private void Resize_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Home)) return;
        ResizeList(e.Key == VirtualKey.Home ? 350 : ListColumn.ActualWidth + (e.Key == VirtualKey.Left ? -16 : 16));
        e.Handled = true;
    }
    private void ResizeList(double width)
    {
        resizeWidth = Math.Clamp(width, 260, Math.Max(260, WorkspaceGrid.ActualWidth - 340));
        ListColumn.Width = new GridLength(resizeWidth);
    }
}
