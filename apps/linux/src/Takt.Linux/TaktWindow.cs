using Takt.Core.Models;
using Takt.Core.Notes;
using Takt.Core.Storage;

internal sealed partial class TaktWindow
{
    private const int ListInset = 16;
    private static readonly (string Id, string Label, string Icon)[] Sections =
    [
        ("inbox", "Входящие", "mail-inbox-symbolic"),
        ("today", "Сегодня", "starred-symbolic"),
        ("week", "На неделе", "view-calendar-week-symbolic"),
        ("month", "Месяц", "view-calendar-month-symbolic"),
        ("all", "Все задачи", "view-list-symbolic")
    ];

    private readonly PlannerStore store;
    private readonly Adw.ApplicationWindow window;
    private readonly Gtk.ListBox folders = Gtk.ListBox.New();
    private readonly Gtk.ListBox taskList = Gtk.ListBox.New();
    private readonly Adw.StatusPage emptyState = Adw.StatusPage.New();
    private readonly Gtk.SearchEntry search = Gtk.SearchEntry.New();
    private readonly Gtk.Entry title = Gtk.Entry.New();
    private readonly Gtk.TextView description = Gtk.TextView.New();
    private readonly Gtk.Label sectionTitle = Gtk.Label.New("");
    private readonly Gtk.Label sectionCount = Gtk.Label.New("");
    private readonly Gtk.Box sectionHeading = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Label status = Gtk.Label.New("");
    private readonly Gtk.Stack details = Gtk.Stack.New();
    private readonly Adw.OverlaySplitView navigation = Adw.OverlaySplitView.New();
    private readonly Adw.HeaderBar sidebarHeader = Adw.HeaderBar.New();
    private readonly Adw.HeaderBar workspaceHeader = Adw.HeaderBar.New();
    private readonly Gtk.DrawingArea workspaceDivider = Gtk.DrawingArea.New();
    private readonly Gtk.Box sidebarActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Box compactActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.Box headerSearch = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.Box narrowSearch = Column(0, 0);
    private readonly Gtk.Box listColumn = Column(10, ListInset);
    private readonly Gtk.Paned taskSplit = Gtk.Paned.New(Gtk.Orientation.Horizontal);
    private readonly Gtk.Button showFolders = Gtk.Button.NewFromIconName("sidebar-show-symbolic");
    private readonly Gtk.Button back = Gtk.Button.NewFromIconName("go-previous-symbolic");
    private readonly Gtk.Button complete = Gtk.Button.New();
    private readonly Gtk.Button today = Gtk.Button.New();
    private readonly Adw.ButtonContent completeContent = Adw.ButtonContent.New();
    private readonly Adw.ButtonContent todayContent = Adw.ButtonContent.New();
    private readonly List<string> folderIds = [];
    private readonly List<string> taskIds = [];

    private Library library = Library.Empty;
    private string section = "inbox";
    private string? selectedTask;
    private bool rebuilding;
    private bool editing;
    private bool loadingEditor;
    private uint pendingSave;
    private Layout layout;

    private enum Layout { Wide, Compact, Narrow }

    public TaktWindow(Adw.Application app, PlannerStore store, NoteStore noteStore, string welcomePath)
    {
        this.store = store;
        this.noteStore = noteStore;
        InitializeNotes();
        this.welcomePath = welcomePath;
        (cloud, credentialVault) = CreateCloudSync(app);
        window = Adw.ApplicationWindow.New(app);
        ConfigureNotesColors();
        window.Title = "Takt";
        window.SetDefaultSize(1100, 680);
        window.SetSizeRequest(360, 420);

        ConfigureWorkspaceHeaders();
        pages.AddNamed(Workspace(), "workspace");
        pages.AddNamed(CreateWelcomePage(), "welcome");
        window.SetContent(pages);
        SetLayout(Layout.Wide);
        AddBreakpoint("max-width: 940sp", Layout.Compact);
        AddBreakpoint("max-width: 690sp", Layout.Narrow);
        window.OnCloseRequest += (_, _) =>
        {
            CloseFolderContextMenu();
            return taskBackupInProgress || !CloseAccountAndSync();
        };
        AddShortcut(app, "new-task", "<Control>n", CreateEntry);
        AddShortcut(app, "new-folder", "<Control><Shift>n", CreateFolder);
        AddShortcut(app, "settings", "<Control>comma", OpenSettings);
        AddShortcut(app, "search", "<Control>f", () =>
        {
            if (layout == Layout.Narrow && editing) BackToList();
            if (search.Visible) search.GrabFocus();
        });
        AddShortcut(app, "save", "<Control>s", SaveAndRefresh);
        Refresh();
        LoadEditor();
        if (library.Profile is null && !File.Exists(welcomePath)) ShowWelcome();
        StartCloudSync();
    }

    public void Present() => window.Present();

    private void ConfigureWorkspaceHeaders()
    {
        sidebarHeader.ShowTitle = workspaceHeader.ShowTitle = false;
        sidebarHeader.ShowEndTitleButtons = false;
        workspaceHeader.ShowStartTitleButtons = false;
        workspaceHeader.AddCssClass("takt-list-header");

        sectionHeading.MarginStart = ListInset;
        sectionTitle.AddCssClass("heading");
        sectionCount.AddCssClass("heading");
        sectionTitle.SetXalign(0);
        sectionTitle.SetEllipsize(Pango.EllipsizeMode.End);
        sectionTitle.SetMaxWidthChars(34);
        sectionHeading.Append(sectionTitle);
        sectionHeading.Append(sectionCount);
        showFolders.TooltipText = "Папки";
        showFolders.OnClicked += (_, _) => navigation.ShowSidebar = !navigation.ShowSidebar;
        compactActions.Append(showFolders);
        back.TooltipText = "К списку задач";
        back.OnClicked += (_, _) => BackToList();
        workspaceHeader.PackStart(back);
        workspaceHeader.PackStart(sectionHeading);

        newEntry.OnClicked += (_, _) => CreateEntry();
        sidebarHeader.PackStart(sidebarActions);
        sidebarActions.Append(newEntry);
        var newFolder = Gtk.Button.NewFromIconName("folder-new-symbolic");
        newFolder.TooltipText = "Новая папка…";
        newFolder.OnClicked += (_, _) => CreateFolder();
        sidebarActions.Append(newFolder);
        var settings = Gtk.Button.NewFromIconName("emblem-system-symbolic");
        settings.TooltipText = "Настройки";
        settings.OnClicked += (_, _) => OpenSettings();
        workspaceHeader.PackEnd(settings);
        search.SetSizeRequest(100, -1);
        search.OnSearchChanged += (_, _) =>
        {
            hideCompletedSearchResults = false;
            ShowSearch();
        };
        headerSearch.Append(search);
        workspaceHeader.PackEnd(headerSearch);
        workspaceHeader.PackEnd(compactActions);
        compactActions.Visible = false;
        narrowSearch.MarginStart = narrowSearch.MarginEnd = ListInset;
        narrowSearch.MarginBottom = 4;
        narrowSearch.Visible = false;
    }

    private Gtk.Widget Workspace()
    {
        var sidebar = Column(8, 12);
        sidebar.AddCssClass("takt-sidebar");
        folders.AddCssClass("navigation-sidebar");
        folders.SetHeaderFunc(SetSidebarHeader);
        folders.SetActivateOnSingleClick(true);
        folders.OnRowActivated += (_, e) => ActivateFolderRow(e.Row);
        var folderKeys = Gtk.EventControllerKey.New();
        folderKeys.PropagationPhase = Gtk.PropagationPhase.Capture;
        folderKeys.OnKeyPressed += (_, e) =>
        {
            if (folderContextMenu is not null) return false;
            if (e.Keyval == Gdk.Constants.KEY_Menu ||
                e.Keyval == Gdk.Constants.KEY_F10 && (e.State & Gdk.ModifierType.ShiftMask) != 0)
                return (window.GetFocus() as Gtk.ListBoxRow ?? folders.GetSelectedRow()) is { } focused && OpenFolderContextMenu(focused);

            int current = folderIds.IndexOf(section);
            int next = e.Keyval switch
            {
                Gdk.Constants.KEY_Up => current - 1,
                Gdk.Constants.KEY_Down => current + 1,
                Gdk.Constants.KEY_Home => 0,
                Gdk.Constants.KEY_End => folderIds.Count - 1,
                _ => -1
            };
            if (next < 0 || next >= folderIds.Count || next == current || folders.GetRowAtIndex(next) is not { } row)
                return false;
            ActivateFolderRow(row);
            return true;
        };
        folders.AddController(folderKeys);
        sidebar.Append(Scroll(folders));
        sidebar.Append(Gtk.Separator.New(Gtk.Orientation.Horizontal));
        sidebar.Append(CreateSyncStatus());

        listColumn.Append(CreateFolderModeSwitch());
        ConnectTaskList(taskList, taskIds);
        emptyState.IconName = "view-list-symbolic";
        var tasks = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        tasks.Append(Scroll(taskList));
        tasks.Append(CreateCompletedSection());
        listPages.AddNamed(tasks, "tasks");
        listPages.AddNamed(CreateNoteList(), "notes");
        listPages.TransitionType = Gtk.StackTransitionType.SlideLeftRight;
        listPages.TransitionDuration = 220;
        listPages.Vexpand = true;
        listColumn.Append(listPages);

        details.AddNamed(Editor(), "task");
        details.AddNamed(CreateNoteEditor(), "note");
        details.AddNamed(CreateEmptyNoteEditor(), "note-empty");
        var placeholder = Adw.StatusPage.New();
        placeholder.Title = "Выберите задачу";
        placeholder.Description = "Откройте задачу из списка, чтобы её отредактировать.";
        placeholder.IconName = "document-edit-symbolic";
        details.AddNamed(placeholder, "empty");

        listColumn.SetSizeRequest(240, -1);
        details.SetSizeRequest(290, -1);
        navigation.MinSidebarWidth = 220;
        navigation.MaxSidebarWidth = 240;
        var sidebarToolbar = Adw.ToolbarView.New();
        sidebarToolbar.AddTopBar(sidebarHeader);
        sidebarToolbar.SetContent(sidebar);
        navigation.SetSidebar(sidebarToolbar);
        taskSplit.SetStartChild(listColumn);
        taskSplit.SetEndChild(details);
        taskSplit.SetPosition(300);
        taskSplit.SetResizeStartChild(false);
        taskSplit.SetShrinkStartChild(false);
        taskSplit.SetShrinkEndChild(false);
        var headerOverlay = Gtk.Overlay.New();
        headerOverlay.SetChild(workspaceHeader);
        workspaceDivider.CanTarget = false;
        workspaceDivider.SetDrawFunc((_, context, width, height) =>
        {
            if (layout == Layout.Narrow) return;
            taskSplit.GetColor(out var color);
            context.SetSourceRgba(color.Red, color.Green, color.Blue, color.Alpha * 0.15);
            context.Rectangle(WorkspaceDividerX(width), 0, 1, height);
            context.Fill();
        });
        headerOverlay.AddOverlay(workspaceDivider);
        taskSplit.OnNotify += (_, _) => workspaceDivider.QueueDraw();
        var workspaceToolbar = Adw.ToolbarView.New();
        workspaceToolbar.AddTopBar(headerOverlay);
        workspaceToolbar.AddTopBar(narrowSearch);
        workspaceToolbar.SetContent(taskSplit);
        navigation.SetContent(workspaceToolbar);
        return navigation;
    }

    private void ActivateFolderRow(Gtk.ListBoxRow row)
    {
        int index = row.GetIndex();
        if (!rebuilding && index >= 0 && index < folderIds.Count)
        {
            OpenSection(folderIds[index]);
            if (layout == Layout.Wide) folders.GetRowAtIndex(index)?.GrabFocus();
        }
    }

    private void AddBreakpoint(string condition, Layout activeLayout)
    {
        var breakpoint = Adw.Breakpoint.New(Adw.BreakpointCondition.Parse(condition));
        breakpoint.OnApply += (_, _) => SetLayout(activeLayout);
        breakpoint.OnUnapply += (_, _) => SetLayout(Layout.Wide);
        window.AddBreakpoint(breakpoint);
    }

    private void SetLayout(Layout next)
    {
        bool wasRebuilding = rebuilding;
        rebuilding = true;
        try { ApplyLayout(next); }
        finally { rebuilding = wasRebuilding; }
        if (!rebuilding) SelectLists();
    }

    private void ApplyLayout(Layout next)
    {
        if ((layout == Layout.Wide) != (next == Layout.Wide))
        {
            if (next == Layout.Wide)
            {
                compactActions.Remove(newEntry);
                sidebarActions.Prepend(newEntry);
            }
            else
            {
                sidebarActions.Remove(newEntry);
                compactActions.Append(newEntry);
            }
        }
        bool narrow = next == Layout.Narrow;
        if ((layout == Layout.Narrow) != narrow)
        {
            bool searchHadFocus = window.GetFocus() is { } focus && (focus == search || focus.IsAncestor(search));
            (narrow ? headerSearch : narrowSearch).Remove(search);
            (narrow ? narrowSearch : headerSearch).Append(search);
            search.Hexpand = narrow;
            if (searchHadFocus)
            {
                narrowSearch.Visible = narrow;
                search.GrabFocus();
            }
        }
        layout = next;
        welcomeCards.VisibleChildName = narrow ? "compact" : "columns";
        welcomeActions.SetOrientation(narrow ? Gtk.Orientation.Vertical : Gtk.Orientation.Horizontal);
        search.SetSizeRequest(narrow ? 68 : 100, -1);
        completedScroll.SetMaxContentHeight(narrow ? 128 : 200);
        navigation.Collapsed = next != Layout.Wide;
        navigation.ShowSidebar = next == Layout.Wide;
        compactActions.Visible = next != Layout.Wide;
        sidebarHeader.ShowStartTitleButtons = next == Layout.Wide;
        var decorationLayout = Gtk.Settings.GetDefault()?.GtkDecorationLayout ?? "close";
        workspaceHeader.DecorationLayout = next == Layout.Wide ? null :
            ":" + string.Join(",", decorationLayout.Split([':', ','], StringSplitOptions.RemoveEmptyEntries));
        UpdateVisiblePane();
    }

    private void UpdateVisiblePane()
    {
        bool editorOnly = layout == Layout.Narrow && editing;
        workspaceDivider.QueueDraw();
        listColumn.Visible = !editorOnly;
        sectionHeading.Visible = !editorOnly;
        details.Visible = layout != Layout.Narrow || editing;
        back.Visible = editorOnly;
        showFolders.Visible = layout != Layout.Wide && !editorOnly;
        search.Visible = !editorOnly;
        narrowSearch.Visible = layout == Layout.Narrow && !editorOnly;
    }

    private int WorkspaceDividerX(int width) => taskSplit.GetDirection() == Gtk.TextDirection.Rtl
        ? width - taskSplit.GetPosition() - 1
        : taskSplit.GetPosition();

    private void OpenTask(string id)
    {
        if (id != selectedTask)
        {
            var displayedLibrary = library;
            if (!SaveDraft()) { SelectLists(); return; }
            selectedTask = id;
            if (ReferenceEquals(displayedLibrary, library)) SelectLists();
            else Refresh();
            LoadEditor();
        }
        editing = true;
        UpdateVisiblePane();
    }

    private void ConnectTaskList(Gtk.ListBox list, List<string> ids)
    {
        list.AddCssClass("boxed-list");
        list.OnRowSelected += (_, args) =>
        {
            if (args.Row is { } row) OpenRow(row);
        };
        list.OnRowActivated += (_, args) =>
        {
            if (!editing) OpenRow(args.Row);
        };

        void OpenRow(Gtk.ListBoxRow row)
        {
            int index = row.GetIndex();
            if (!rebuilding && index >= 0 && index < ids.Count) OpenTask(ids[index]);
        }
    }

    private void BackToList()
    {
        if (!SaveDraft()) return;
        editing = false;
        Refresh();
        UpdateVisiblePane();
    }

    private Gtk.Widget Editor()
    {
        var content = Column(12, 24);
        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        completeContent.CanShrink = true;
        todayContent.CanShrink = true;
        complete.SetChild(completeContent);
        today.SetChild(todayContent);
        complete.OnClicked += (_, _) => ToggleCompletion();
        today.OnClicked += (_, _) => ToggleToday();
        actions.Append(complete);
        actions.Append(today);
        content.Append(actions);

        title.PlaceholderText = "Название задачи";
        title.TooltipText = "Название задачи";
        title.AddCssClass("title-3");
        title.OnActivate += (_, _) => description.GrabFocus();
        title.OnChanged += (_, _) => QueueSave();
        content.Append(title);
        AppendTaskPlacement(content);
        content.Append(CreateDeadlineButton());

        var descriptionLabel = Gtk.Label.New("Описание");
        descriptionLabel.SetXalign(0);
        content.Append(descriptionLabel);
        description.WrapMode = Gtk.WrapMode.WordChar;
        description.SetLeftMargin(10);
        description.SetRightMargin(10);
        description.SetTopMargin(8);
        description.SetBottomMargin(8);
        description.GetBuffer().OnChanged += (_, _) => QueueSave();
        var body = Scroll(description);
        body.HasFrame = true;
        body.SetMinContentHeight(90);
        content.Append(body);
        content.Append(CreateChecklist());

        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var delete = Gtk.Button.NewWithLabel("Удалить…");
        delete.OnClicked += (_, _) => ConfirmDelete();
        status.SetXalign(0);
        status.SetWrap(true);
        status.Hexpand = true;
        status.AddCssClass("dim-label");
        footer.Append(status);
        footer.Append(delete);
        content.Append(footer);
        return Scroll(content);
    }

    private void OpenSection(string id)
    {
        if (!SaveDraft()) { SelectLists(); return; }
        section = id;
        selectedTask = null;
        selectedNote = null;
        SetNotesMode(id is AllNotes or DeletedNotes || notesMode && IsCustomFolder(id));
        editing = false;
        ResetCompletedPanel();
        if (layout != Layout.Wide) navigation.ShowSidebar = false;
        Refresh();
        LoadEditor();
        UpdateVisiblePane();
    }

    private void ShowSearch()
    {
        if (!SaveDraft()) return;
        Refresh();
    }

    private void CreateTask()
    {
        if (!SaveDraft()) return;
        var task = TaskRules.CreateTask("Новая задача", section);
        try
        {
            Apply([task]);
            search.SetText("");
            selectedTask = task.Id;
            editing = true;
            Refresh();
            LoadEditor();
            UpdateVisiblePane();
            title.GrabFocus();
            title.SelectRegion(0, -1);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void CreateFolder()
    {
        if (!SaveDraft()) return;
        var dialog = Adw.MessageDialog.New(window, "Новая папка", "Введите название папки.");
        dialog.Modal = true;
        var entry = Gtk.Entry.New();
        entry.PlaceholderText = "Название";
        entry.MaxLength = 80;
        entry.ActivatesDefault = true;
        dialog.ExtraChild = entry;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("create", "Создать");
        dialog.SetDefaultResponse("create");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseEnabled("create", false);
        entry.OnChanged += (_, _) => dialog.SetResponseEnabled("create", !string.IsNullOrWhiteSpace(entry.GetText()));
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response != "create") return;
            try
            {
                int order = library.Folders.Select(f => f.Number("sortOrder")).DefaultIfEmpty(-1).Max() + 1;
                var folder = TaskRules.CreateFolder(entry.GetText(), order);
                Apply([folder]);
                OpenSection(folder.Id);
            }
            catch (Exception error) { ShowError(error); }
        };
        dialog.Present();
        entry.GrabFocus();
    }

    private void ToggleCompletion()
    {
        if (CurrentTask is { } task) ToggleCompletion(task);
    }

    private void ToggleToday()
    {
        if (CurrentTask is { } task) ToggleToday(task);
    }

    private void ToggleCompletion(Entity task) =>
        UpdateTask(task, current => TaskRules.Update(current, "completedAt", current.Completed ? Wire.Null : Wire.Value(Wire.Time())));

    private void ToggleToday(Entity task) =>
        UpdateTask(task, current => TaskRules.Update(current, "focusDay", current.Focused(LocalDate) ? Wire.Null : Wire.Value("9999-12-31")));

    private void UpdateTask(Func<Entity, Edit> edit)
    {
        if (CurrentTask is { } task) UpdateTask(task, edit);
    }

    private void UpdateTask(Entity task, Func<Entity, Edit> edit)
    {
        if (!SaveDraft()) return;
        try
        {
            Apply([edit(task)]);
            Refresh();
            if (selectedTask == task.Id) LoadEditor();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ConfirmDelete()
    {
        if (CurrentTask is not { } task || !SaveDraft()) return;
        var dialog = Adw.MessageDialog.New(window, "Удалить задачу?", task.Text("title"));
        dialog.Modal = true;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("delete", "Удалить");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response != "delete") return;
            try
            {
                Apply(TaskRules.DeleteTask(library, task));
                selectedTask = null;
                editing = false;
                Refresh();
                LoadEditor();
                UpdateVisiblePane();
            }
            catch (Exception error) { ShowError(error); }
        };
        dialog.Present();
    }

    private Entity? CurrentTask => library.Tasks.FirstOrDefault(t => t.Id == selectedTask);
    private static DateOnly LocalDate => DateOnly.FromDateTime(DateTime.Today);

    private void LoadEditor()
    {
        if (notesMode)
        {
            LoadNoteEditor();
            return;
        }
        var task = CurrentTask;
        details.VisibleChildName = task is null ? "empty" : "task";
        UpdateTaskPlacement(task);
        LoadChecklist(task);
        if (task is null) return;
        LoadDeadline(task);
        loadingEditor = true;
        try
        {
            string taskTitle = task.Text("title") ?? "";
            if (title.GetText() != taskTitle) title.SetText(taskTitle);
            var buffer = description.GetBuffer();
            buffer.GetBounds(out var first, out var last);
            string taskDescription = task.Text("description") ?? "";
            if (buffer.GetText(first, last, true) != taskDescription) buffer.SetText(taskDescription, -1);
        }
        finally { loadingEditor = false; }
        bool focused = task.Focused(LocalDate);
        (completeContent.Label, completeContent.IconName) = CompletionAction(task.Completed);
        (todayContent.Label, todayContent.IconName) = TodayAction(focused);
        if (task.Completed) complete.AddCssClass("takt-completed");
        else complete.RemoveCssClass("takt-completed");
        if (focused) today.AddCssClass("takt-today-active");
        else today.RemoveCssClass("takt-today-active");
        status.Label_ = "";
    }

    private static (string Label, string Icon) CompletionAction(bool completed) => completed
        ? ("Вернуть в работу", "emblem-default-symbolic")
        : ("Выполнить", "radio-symbolic");

    private static (string Label, string Icon) TodayAction(bool focused) => focused
        ? ("Убрать из «Сегодня»", "starred-symbolic")
        : ("На сегодня", "non-starred-symbolic");

    private bool SaveDraft()
    {
        if (notesMode) return SaveNoteDraft();
        if (pendingSave != 0)
        {
            GLib.Functions.SourceRemove(pendingSave);
            pendingSave = 0;
        }
        if (CurrentTask is not { } task) return true;
        var buffer = description.GetBuffer();
        buffer.GetBounds(out var first, out var last);
        string body = buffer.GetText(first, last, true);
        string value = title.GetText();
        var changes = new List<Edit>(2);
        if (!string.Equals(task.Text("title") ?? "", value, StringComparison.Ordinal))
            changes.Add(TaskRules.Update(task, "title", Wire.Value(value)));
        if (!string.Equals(task.Text("description") ?? "", body, StringComparison.Ordinal))
            changes.Add(TaskRules.Update(task, "description", Wire.Value(body)));
        if (changes.Count == 0) return true;
        try
        {
            Apply(changes);
            status.Label_ = "Сохранено";
            return true;
        }
        catch (Exception error)
        {
            ShowError(error);
            return false;
        }
    }

    private void SaveAndRefresh()
    {
        if (!SaveDraft()) return;
        try { Refresh(); }
        catch (Exception error) { ShowError(error); }
    }

    private void QueueSave()
    {
        if (loadingEditor) return;
        if (pendingSave != 0) GLib.Functions.SourceRemove(pendingSave);
        pendingSave = GLib.Functions.TimeoutAdd(0, 600, () =>
        {
            pendingSave = 0;
            SaveAndRefresh();
            return false;
        });
    }

    private void AddShortcut(Adw.Application app, string name, string accelerator, Action callback)
    {
        var action = Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) => { if (pages.VisibleChildName == "workspace") callback(); };
        window.AddAction(action);
        app.SetAccelsForAction($"win.{name}", [accelerator]);
    }

    private void Apply(IReadOnlyList<Edit> edits)
    {
        store.EditAsync(library.Workspace, edits, library.Profile is null ? 0 : cloud.ClockOffset).GetAwaiter().GetResult();
        library = store.ReadAsync().GetAwaiter().GetResult();
        QueueCloudSync();
    }

    private void Refresh()
    {
        var focus = window.GetFocus();
        bool restoreTaskFocus = focus is not null && (focus.IsAncestor(taskList) || focus.IsAncestor(completedList));
        library = store.ReadAsync().GetAwaiter().GetResult();
        if (notesAvailable && (!notesLoaded || notesState.Workspace != library.Workspace)) OpenNotesWorkspace();
        UpdateSyncStatus();
        rebuilding = true;
        try
        {
            CloseFolderContextMenu();
            folders.RemoveAll();
            folderIds.Clear();
            foreach (var (id, label, symbol) in Sections)
                AddFolderRow(id, label, symbol);
            foreach (var (id, label, symbol) in NoteSections)
                AddNoteSectionRow(id, label, symbol);
            foreach (var folder in FoldersByName)
                AddFolderRow(folder.Id, folder.Text("name") ?? "Папка", "folder-symbolic", custom: true);
            if (folderIds.Count == Sections.Length + NoteSections.Length) AppendEmptyFoldersRow();
            UpdateNotesNavigation();
            if (notesMode)
            {
                RefreshNoteList();
                SelectRows();
                return;
            }
            string sectionName = Sections.FirstOrDefault(s => s.Id == section).Label ??
                library.Folders.FirstOrDefault(f => f.Id == section)?.Text("name") ?? "Папка";
            string query = search.GetText();
            var matches = library.InSection(section, query, LocalDate).ToList();
            int completedCount = matches.Count(task => task.Completed);
            SetSectionHeading(sectionName, matches.Count - completedCount);
            RefreshTaskLists(matches, completedCount, query.Length > 0);
            SelectRows();
            if (restoreTaskFocus) (completedList.GetSelectedRow() ?? taskList.GetSelectedRow())?.GrabFocus();
        }
        finally { rebuilding = false; }
    }

    private void SetSectionHeading(string name, int count)
    {
        sectionTitle.Label_ = name;
        sectionCount.Label_ = $"({count})";
        sectionHeading.TooltipText = $"{name} ({count})";
    }

    private Gtk.Widget TaskRow(Entity item)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        row.MarginStart = 8;

        string name = item.Text("title") is { Length: > 0 } label ? label : "Без названия";
        var text = Gtk.Label.New(name);
        text.SetXalign(0);
        text.SetWrap(true);
        text.SetWrapMode(Pango.WrapMode.WordChar);
        text.SetLines(2);
        text.SetEllipsize(Pango.EllipsizeMode.End);
        text.Hexpand = true;
        row.Append(text);
        if (item.Deadline is { } deadline)
        {
            var date = Gtk.Label.New(FormatDeadline(deadline));
            date.AddCssClass("dim-label");
            row.Append(date);
        }

        var (completionLabel, completionIcon) = CompletionAction(item.Completed);
        var done = Gtk.Button.NewFromIconName(completionIcon);
        done.TooltipText = completionLabel;
        done.AddCssClass("flat");
        if (item.Completed) done.AddCssClass("takt-completed");
        done.OnClicked += (_, _) => ToggleCompletion(item);
        row.Append(done);

        bool focused = item.Focused(LocalDate);
        var (todayLabel, todayIcon) = TodayAction(focused);
        var focus = Gtk.Button.NewFromIconName(todayIcon);
        focus.TooltipText = todayLabel;
        focus.AddCssClass("flat");
        if (focused) focus.AddCssClass("takt-today-active");
        focus.OnClicked += (_, _) => ToggleToday(item);
        row.Append(focus);
        return row;
    }

    private void AddFolderRow(string id, string label, string symbol, bool custom = false)
    {
        int count = library.InSection(id, "", LocalDate).Count(t => !t.Completed);
        var content = TextRow(label, symbol, count > 0 ? count.ToString() : null, margin: 6);
        var row = Gtk.ListBoxRow.New();
        row.SetChild(content);
        if (custom)
        {
            EnableNoteDrop(content, id);
            var click = Gtk.GestureClick.New();
            click.Button = 3;
            click.OnPressed += (_, e) =>
            {
                var anchor = new Gdk.Rectangle { X = (int)e.X, Y = (int)e.Y, Width = 1, Height = 1 };
                if (OpenFolderContextMenu(row, anchor)) click.SetState(Gtk.EventSequenceState.Claimed);
            };
            row.AddController(click);
        }
        folders.Append(row);
        folderIds.Add(id);
    }

    private static void SetSidebarHeader(Gtk.ListBoxRow row, Gtk.ListBoxRow? before)
    {
        int index = row.GetIndex();
        string? title = before is null ? "Задачи" : index == Sections.Length ? "Заметки" :
            index == Sections.Length + NoteSections.Length ? "Мои папки" : null;
        if (row.GetHeader() is Gtk.Label current && current.Label_ == title) return;
        if (title is null)
        {
            if (row.GetHeader() is not null) row.SetHeader(null);
            return;
        }

        var header = Gtk.Label.New(title);
        header.SetXalign(0);
        header.AddCssClass("sidebar-section-title");
        if (before is null) header.AddCssClass("first");
        row.SetHeader(header);
    }

    private void AppendEmptyFoldersRow()
    {
        var hint = Gtk.Label.New("Создайте свою первую папку");
        hint.Wrap = true;
        hint.SetXalign(0);
        hint.AddCssClass("sidebar-empty-folders");
        var row = Gtk.ListBoxRow.New();
        row.SetSelectable(false);
        row.SetActivatable(false);
        row.Focusable = false;
        row.AddCssClass("sidebar-placeholder");
        row.SetChild(hint);
        folders.Append(row);
    }

    private void SelectLists()
    {
        rebuilding = true;
        try { SelectRows(); }
        finally { rebuilding = false; }
    }

    private void SelectRows()
    {
        folders.SelectRow(folders.GetRowAtIndex(folderIds.IndexOf(section)));
        SelectTaskRow(taskList, taskIds);
        SelectTaskRow(completedList, completedTaskIds);
        SelectNoteRow();
    }

    private void SelectTaskRow(Gtk.ListBox list, List<string> ids)
    {
        int index = selectedTask is null ? -1 : ids.IndexOf(selectedTask);
        list.SelectRow(index < 0 ? null : list.GetRowAtIndex(index));
    }

    private void ShowError(Exception error)
    {
        Console.Error.WriteLine(error.Message);
        var dialog = Adw.MessageDialog.New(window, "Не удалось сохранить изменения", error.Message);
        dialog.AddResponse("close", "Закрыть");
        dialog.SetCloseResponse("close");
        dialog.Present();
    }

    internal async Task CheckAsync()
    {
        Present();
        await CheckWelcomeAsync();
        await CheckSettingsAsync();
        await CheckSyncDetailsAsync();
        CheckFolderManagement();
        await CheckNotesAsync();
        await CheckFolderHeadingAsync();
        CreateTask();
        var created = (await store.ReadAsync()).Tasks.SingleOrDefault(task => task.Id == selectedTask);
        if (created?.Text("title") != "Новая задача")
            throw new InvalidOperationException("Adding a task did not immediately create it in the library.");
        title.SetText("Проверка редактора Linux");
        description.GetBuffer().SetText("Текст после переключения", -1);
        OpenSection("all");
        var persisted = library.Tasks.Single(t => t.Text("title") == "Проверка редактора Linux");
        if (persisted.Text("description") != "Текст после переключения")
            throw new InvalidDataException("The workspace did not save the editor.");

        OpenTask(persisted.Id);
        CheckDeadline();
        await CheckChecklistAndRowActionsAsync(persisted.Id);
        description.GetBuffer().SetText("Черновик после паузы", -1);
        await Task.Delay(800);
        if ((await store.ReadAsync()).Tasks.Single().Text("description") != "Черновик после паузы")
            throw new InvalidOperationException("The typing pause did not save the draft.");
        description.GetBuffer().SetText("Черновик в узком окне", -1);
        checklist.Expanded = true;
        await CheckResizeAsync(900, Layout.Compact);
        await CheckResizeAsync(390, Layout.Narrow, height: 420);
        if (listColumn.Visible || sectionHeading.Visible || !details.Visible || !back.Visible)
            throw new InvalidOperationException("The editor should occupy the narrow window.");
        BackToList();
        if (!listColumn.Visible || details.Visible ||
            library.Tasks.Single().Text("description") != "Черновик в узком окне")
            throw new InvalidOperationException("Returning to the list lost the draft.");
        await CheckResizeAsync(900, Layout.Compact);
        await CheckResizeAsync(1100, Layout.Wide);
        OpenTask(persisted.Id);
        title.SetText("Последняя правка перед закрытием");
        window.Close();
        if (store.ReadAsync().GetAwaiter().GetResult().Tasks.Single().Text("title") != "Последняя правка перед закрытием")
            throw new InvalidOperationException("Closing the window did not save the draft.");
        Console.WriteLine("GTK workspace checked folders, deadlines, checklist, quick actions, resizing and draft saves.");
    }

    private async Task CheckFolderHeadingAsync()
    {
        double wideX = CheckHeadingAlignment();
        int position = taskSplit.GetPosition();
        taskSplit.SetPosition(position + 45);
        await Task.Delay(100);
        CheckHeadingAlignment();
        taskSplit.SetPosition(position);

        await CheckResizeAsync(900, Layout.Compact);
        double compactX = CheckHeadingAlignment();
        if (compactX >= wideX)
            throw new InvalidOperationException("The folder heading did not move with the task list when the sidebar was collapsed.");
        navigation.ShowSidebar = true;
        await Task.Delay(250);
        CheckHeadingAlignment();
        navigation.ShowSidebar = false;
        await CheckResizeAsync(390, Layout.Narrow, height: 420);
        CheckHeadingAlignment();
        SetSectionHeading("Длинное название пользовательской папки для проверки", 123);
        await Task.Delay(100);
        sectionCount.GetLayout().GetPixelSize(out int countWidth, out _);
        if (!sectionTitle.GetLayout().IsEllipsized() || sectionCount.GetWidth() < countWidth)
            throw new InvalidOperationException("The narrow heading did not preserve the counter next to an ellipsized name.");
        Refresh();
        await CheckResizeAsync(1100, Layout.Wide);
        CheckHeadingAlignment();
        Console.WriteLine("The folder heading and column divider line up at all three window widths.");
    }

    private double CheckHeadingAlignment()
    {
        if (!sectionTitle.TranslateCoordinates(window, 0, 0, out double headingX, out double headingY) ||
            !taskList.TranslateCoordinates(window, 0, 0, out double listX, out double listY))
            throw new InvalidOperationException("The folder heading or list is not in the window.");
        if (Math.Abs(headingX - listX) > 1 || headingY >= listY)
            throw new InvalidOperationException($"Folder heading x={headingX} does not align with the list x={listX}.");
        if (layout != Layout.Narrow &&
            (!workspaceDivider.TranslateCoordinates(window, WorkspaceDividerX(workspaceDivider.GetWidth()),
                workspaceDivider.GetHeight(), out double headerDividerX, out double headerDividerBottom) ||
            !taskSplit.TranslateCoordinates(window, WorkspaceDividerX(taskSplit.GetWidth()), 0, out double paneDividerX, out double paneDividerTop) ||
            Math.Abs(headerDividerX - paneDividerX) > 1 || Math.Abs(headerDividerBottom - paneDividerTop) > 1))
            throw new InvalidOperationException("The header divider does not meet the split between the list and editor.");
        return headingX;
    }

    private async Task CheckResizeAsync(int width, Layout expected, int height = 680)
    {
        window.SetDefaultSize(width, height);
        for (int attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(50);
            if (layout == expected && Math.Abs(window.GetWidth() - width) <= 32 && Math.Abs(window.GetHeight() - height) <= 32) return;
        }
        throw new InvalidOperationException($"Window {window.GetWidth()}x{window.GetHeight()} produced {layout}; expected {expected} at {width}x{height}.");
    }

    private async Task CheckChecklistAndRowActionsAsync(string taskId)
    {
        var first = TaskRules.CreateItem(taskId, "Первый пункт", 0);
        var second = TaskRules.CreateItem(taskId, "Второй пункт", 1);
        ApplyChecklistEdits(taskId, [first, second]);
        var firstRow = (Gtk.Box)checklistItems.GetFirstChild()!;
        ((Gtk.CheckButton)firstRow.GetFirstChild()!).Active = true;
        if (checklist.Label != "Подзадачи · 1/2" || !library.Items(taskId).First().Flag("isCompleted"))
            throw new InvalidOperationException("The checklist did not record completion.");

        ReorderChecklist(taskId, library.Items(taskId).ToArray(), 0, 1);
        if (library.Items(taskId).First().Id != second.Id)
            throw new InvalidOperationException("Checklist reordering did not persist.");

        ApplyChecklistEdits(taskId, [new Edit(second.Id, second.Type, "delete")]);
        if (checklist.Label != "Подзадачи · 1/1")
            throw new InvalidOperationException("Checklist deletion did not update progress.");

        var task = CurrentTask!;
        if (completeContent.IconName != "radio-symbolic" || todayContent.IconName != "non-starred-symbolic")
            throw new InvalidOperationException("The initial task action icons are incorrect.");
        var row = (Gtk.Box)taskList.GetRowAtIndex(taskIds.IndexOf(taskId))!.GetChild()!;
        if (row.GetFirstChild() is not Gtk.Label || row.GetLastChild() is not Gtk.Button outline ||
            outline.IconName != "non-starred-symbolic" || outline.GetPrevSibling() is not Gtk.Button)
            throw new InvalidOperationException("Task row actions are not grouped at the right edge.");
        ToggleToday(task);
        row = (Gtk.Box)taskList.GetRowAtIndex(taskIds.IndexOf(taskId))!.GetChild()!;
        if (todayContent.IconName != "starred-symbolic" || !today.HasCssClass("takt-today-active") ||
            row.GetLastChild() is not Gtk.Button star || star.IconName != "starred-symbolic" || !star.HasCssClass("takt-today-active"))
            throw new InvalidOperationException("Marking a task for Today did not fill its star.");
        ToggleToday(CurrentTask!);
        if (todayContent.IconName != "non-starred-symbolic" || today.HasCssClass("takt-today-active"))
            throw new InvalidOperationException("Unmarking a task for Today did not restore its outline star.");
        ToggleCompletion(task);
        if (taskIds.Contains(taskId) || completedTaskIds.Count != 0 || !completedGroup.Visible || completedDisclosure.Label != "Выполнено (1)" ||
            completeContent.IconName != "emblem-default-symbolic" || !complete.HasCssClass("takt-completed"))
            throw new InvalidOperationException("Completing the task did not update its group and icon.");
        const string longTitle = "Открытая задача с длинным названием для проверки переноса строки в списке задач и сохранения полного текста в редакторе";
        var openTask = TaskRules.CreateTask(longTitle, "inbox");
        Apply([openTask]);
        SetCompletedPanel(open: true);
        await Task.Delay(300);
        if (!completedRevealer.ChildRevealed || completedGroup.Visible || taskIds.Contains(taskId) ||
            !completedTaskIds.Contains(taskId) || completedList.GetSelectedRow() is null)
            throw new InvalidOperationException("The completed panel did not reveal the task separately.");
        var openRow = (Gtk.Box)taskList.GetRowAtIndex(taskIds.IndexOf(openTask.Id))!.GetChild()!;
        if (openRow.GetFirstChild() is not Gtk.Label taskName || taskName.Label_ != longTitle ||
            taskName.GetLayout().GetLineCount() != 2 || !taskName.GetLayout().IsEllipsized())
            throw new InvalidOperationException("A long task title did not use two lines while retaining its full text.");
        OpenTask(openTask.Id);
        var completedRow = completedList.GetRowAtIndex(completedTaskIds.IndexOf(taskId))!;
        completedRow.GrabFocus();
        completedList.SelectRow(completedRow);
        await Task.Delay(120);
        if (CurrentTask?.Id != taskId || taskList.GetSelectedRow() is not null || !complete.HasCssClass("takt-completed"))
            throw new InvalidOperationException("Selecting a completed row did not open its card independently of the active list.");
        SetCompletedPanel(open: false);
        if (completedRevealer.RevealChild || !completedGroup.Visible || CurrentTask?.Id != taskId)
            throw new InvalidOperationException("Closing the completed panel changed the open task.");

        search.SetText("Проверка редактора Linux");
        await Task.Delay(300);
        if (!completedRevealer.RevealChild || taskIds.Count != 0 || !completedTaskIds.Contains(taskId))
            throw new InvalidOperationException("Search did not reveal completed matches in their own panel.");
        SetCompletedPanel(open: false);
        if (completedRevealer.RevealChild) throw new InvalidOperationException("The completed panel could not be closed in search.");
        search.SetText("");
        ShowSearch();
        ToggleCompletion(CurrentTask!);
        if (completedSection.Visible || !taskIds.Contains(taskId) || completeContent.IconName != "radio-symbolic" || complete.HasCssClass("takt-completed"))
            throw new InvalidOperationException("Reopening did not restore the task in the active list and reset its icon.");
        Apply(TaskRules.DeleteTask(library, library.Tasks.Single(item => item.Id == openTask.Id)));

        search.SetText("Отсутствующая задача");
        ShowSearch();
        if (taskIds.Count != 0 || emptyState.GetParent() is not Gtk.ListBox ||
            sectionTitle.Label_ != "Все задачи" || sectionCount.Label_ != "(0)")
            throw new InvalidOperationException("Search did not update the empty state and header count.");
        search.SetText("");
        ShowSearch();
    }

    private static Gtk.Widget TextRow(string value, string icon, string? info, int margin = 10)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        SetMargins(row, margin);
        row.Append(Gtk.Image.NewFromIconName(icon));
        var name = Gtk.Label.New(value);
        name.SetXalign(0);
        name.SetEllipsize(Pango.EllipsizeMode.End);
        name.Hexpand = true;
        row.Append(name);
        if (info is not null)
        {
            var metadata = Gtk.Label.New(info);
            metadata.AddCssClass("dim-label");
            row.Append(metadata);
        }
        return row;
    }

    private static Gtk.Box Column(int spacing, int margin)
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, spacing);
        SetMargins(box, margin);
        return box;
    }

    private static void SetMargins(Gtk.Widget widget, int margin)
    {
        widget.MarginStart = widget.MarginEnd = widget.MarginTop = widget.MarginBottom = margin;
    }

    private static Gtk.ScrolledWindow Scroll(Gtk.Widget child)
    {
        var scroller = Gtk.ScrolledWindow.New();
        scroller.Vexpand = true;
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.SetChild(child);
        return scroller;
    }

}
