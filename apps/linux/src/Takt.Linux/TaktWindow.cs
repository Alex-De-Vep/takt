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
    private readonly Gtk.TextView title = Gtk.TextView.New();
    private readonly Gtk.TextView description = Gtk.TextView.New();
    private readonly Gtk.Label sectionTitle = Gtk.Label.New("");
    private readonly Gtk.Label sectionCount = Gtk.Label.New("");
    private readonly Gtk.Box sectionHeading = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Overlay listHeader = Gtk.Overlay.New();
    private readonly Gtk.Label status = Gtk.Label.New("");
    private readonly Gtk.Stack details = Gtk.Stack.New();
    private readonly Adw.OverlaySplitView navigation = Adw.OverlaySplitView.New();
    private readonly Adw.HeaderBar sidebarHeader = Adw.HeaderBar.New();
    private readonly Adw.HeaderBar workspaceHeader = Adw.HeaderBar.New();
    private readonly Gtk.DrawingArea workspaceDivider = Gtk.DrawingArea.New();
    private readonly Gtk.Box sidebarActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly Gtk.Box compactActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.ToggleButton searchToggle = Gtk.ToggleButton.New();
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
            if (!listColumn.Visible) return;
            searchToggle.Active = true;
            search.GrabFocus();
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
        sectionHeading.MarginEnd = ListInset;
        sectionTitle.AddCssClass("heading");
        sectionCount.AddCssClass("heading");
        sectionTitle.SetXalign(0);
        sectionTitle.SetEllipsize(Pango.EllipsizeMode.End);
        sectionTitle.SetMaxWidthChars(34);
        sectionCount.Hexpand = true;
        sectionCount.SetXalign(0);
        sectionHeading.Append(sectionTitle);
        sectionHeading.Append(sectionCount);
        newEntry.OnClicked += (_, _) => CreateEntry();
        newEntry.Valign = Gtk.Align.Center;
        newEntry.AddCssClass("takt-new-entry");
        searchToggle.IconName = "system-search-symbolic";
        searchToggle.TooltipText = "Поиск в списке (Ctrl+F)";
        searchToggle.Valign = Gtk.Align.Center;
        search.Visible = false;
        searchToggle.OnToggled += (_, _) =>
        {
            search.Visible = searchToggle.Active;
            if (search.Visible) search.GrabFocus();
            else search.SetText("");
        };
        search.OnStopSearch += (_, _) =>
        {
            searchToggle.Active = false;
            searchToggle.GrabFocus();
        };
        sectionHeading.Append(searchToggle);
        listHeader.AddOverlay(sectionHeading);
        showFolders.TooltipText = "Папки";
        showFolders.OnClicked += (_, _) => navigation.ShowSidebar = !navigation.ShowSidebar;
        compactActions.Append(showFolders);
        back.TooltipText = "К списку задач";
        back.OnClicked += (_, _) => BackToList();
        workspaceHeader.PackStart(back);
        workspaceHeader.PackStart(listHeader);
        workspaceHeader.PackStart(newEntry);
        sidebarHeader.PackEnd(sidebarActions);
        var newFolder = Gtk.Button.NewFromIconName("folder-new-symbolic");
        newFolder.TooltipText = "Новая папка…";
        newFolder.OnClicked += (_, _) => CreateFolder();
        sidebarActions.Append(newFolder);
        ConfigureFolderLabelManager();
        var settings = Gtk.Button.NewFromIconName("emblem-system-symbolic");
        settings.TooltipText = "Настройки";
        settings.OnClicked += (_, _) => OpenSettings();
        sidebarActions.Append(settings);
        search.OnSearchChanged += (_, _) =>
        {
            hideCompletedSearchResults = false;
            ShowSearch();
        };
        workspaceHeader.PackEnd(compactActions);
        compactActions.Visible = false;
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

        listColumn.Append(search);
        listColumn.Append(CreateListControls());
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
        taskSplit.OnNotify += (_, _) => UpdateListHeaderSize();
        var workspaceToolbar = Adw.ToolbarView.New();
        workspaceToolbar.AddTopBar(headerOverlay);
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
                compactActions.Remove(folderLabelManager);
                sidebarActions.InsertChildAfter(folderLabelManager, sidebarActions.GetFirstChild());
            }
            else
            {
                sidebarActions.Remove(folderLabelManager);
                compactActions.Append(folderLabelManager);
            }
        }
        bool narrow = next == Layout.Narrow;
        layout = next;
        newEntry.MarginStart = narrow ? 0 : 6;
        listHeader.SetMeasureOverlay(sectionHeading, narrow);
        UpdateListHeaderSize();
        welcomeCards.VisibleChildName = narrow ? "compact" : "columns";
        welcomeActions.SetOrientation(narrow ? Gtk.Orientation.Vertical : Gtk.Orientation.Horizontal);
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
        listHeader.Visible = !editorOnly;
        details.Visible = layout != Layout.Narrow || editing;
        back.Visible = editorOnly;
        folderLabelManager.Visible = !editorOnly && IsCustomFolder(section);
        showFolders.Visible = layout != Layout.Wide && !editorOnly;
    }

    private void UpdateListHeaderSize()
    {
        listHeader.SetSizeRequest(layout == Layout.Narrow ? -1 : taskSplit.GetPosition(), -1);
        workspaceDivider.QueueDraw();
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

        title.WrapMode = Gtk.WrapMode.WordChar;
        title.AcceptsTab = false;
        title.TooltipText = "Название задачи";
        title.AddCssClass("title-3");
        title.SetLeftMargin(10);
        title.SetRightMargin(10);
        title.SetTopMargin(8);
        title.SetBottomMargin(8);
        var titleField = Gtk.Overlay.New();
        titleField.AddCssClass("takt-text-field");
        titleField.SetChild(title);
        var hint = Gtk.Label.New("Название задачи");
        hint.AddCssClass("title-3");
        hint.AddCssClass("dim-label");
        hint.Halign = Gtk.Align.Start;
        hint.MarginStart = 10;
        hint.CanTarget = false;
        titleField.AddOverlay(hint);
        title.GetBuffer().OnChanged += (_, _) =>
        {
            hint.Visible = title.GetBuffer().GetCharCount() == 0;
            QueueSave();
        };
        var titleKeys = Gtk.EventControllerKey.New();
        titleKeys.PropagationPhase = Gtk.PropagationPhase.Capture;
        titleKeys.OnKeyPressed += (_, e) =>
            (e.Keyval is Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter) && e.State == 0 && description.GrabFocus();
        title.AddController(titleKeys);
        content.Append(titleField);
        var metadata = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        ConfigureFolderButton(taskPlacementButton, taskPlacementLabel, PickTaskPlacement);
        metadata.Append(taskPlacementButton);
        metadata.Append(CreateChecklistButton());
        metadata.Append(CreateDeadlineButton());
        ConfigureLabelButton(taskLabelsButton, taskLabels, OpenTaskLabels);
        metadata.Append(taskLabelsButton);
        var delete = Gtk.Button.NewFromIconName("user-trash-symbolic");
        delete.TooltipText = "Удалить задачу";
        delete.OnClicked += (_, _) => ConfirmDelete();
        metadata.Append(delete);
        content.Append(metadata);
        content.Append(taskLabels);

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
        body.AddCssClass("takt-text-field");
        body.Vexpand = false;
        body.PropagateNaturalHeight = true;
        body.SetMinContentHeight(34);
        body.SetMaxContentHeight(200);
        content.Append(body);
        content.Append(CreateChecklist());

        status.SetXalign(0);
        status.SetWrap(true);
        status.AddCssClass("dim-label");
        content.Append(status);
        return Scroll(content);
    }

    private void OpenSection(string id)
    {
        if (!SaveDraft()) { SelectLists(); return; }
        section = id;
        labelFilter = null;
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
            var buffer = title.GetBuffer();
            buffer.GetBounds(out var start, out var end);
            buffer.SelectRange(end, start);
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
        UpdateCardLabels(taskLabelsButton, taskLabels, new("task", task.Id), LabelFolder(library.Location(task)));
        loadingEditor = true;
        try
        {
            string taskTitle = task.Text("title") ?? "";
            if (title.GetBuffer().Text != taskTitle) title.GetBuffer().SetText(taskTitle, -1);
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
        string value = title.GetBuffer().Text ?? "";
        var changes = new List<Edit>(2);
        if (!string.Equals(task.Text("title") ?? "", value, StringComparison.Ordinal))
            changes.Add(TaskRules.Update(task, "title", Wire.Value(value)));
        if (!string.Equals(task.Text("description") ?? "", body, StringComparison.Ordinal))
            changes.Add(TaskRules.Update(task, "description", Wire.Value(body)));
        if (checklistOwner == (library.Workspace, task.Id))
            foreach (var item in library.Items(task.Id))
                if (checklistRows.TryGetValue(item.Id, out var row) && row.Title.GetBuffer().GetModified())
                    changes.Add(TaskRules.Update(item, "title", Wire.Value(row.Title.GetBuffer().Text)));
        if (changes.Count == 0) return true;
        try
        {
            Apply(changes);
            foreach (var change in changes)
                if (checklistRows.TryGetValue(change.Id, out var row)) row.Title.GetBuffer().SetModified(false);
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
        if (labelWorkspace != library.Workspace) ReloadFolderLabels();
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
            foreach (var folder in library.Folders)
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
            UpdateLabelFilter(folderLabels.IsEmpty ? [] : library.InSection(section, "", LocalDate).Select(task => new FolderLabelTarget("task", task.Id)));
            var matches = library.InSection(section, query, LocalDate)
                .Where(task => MatchesLabel(new("task", task.Id))).ToList();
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

    private static Gtk.Label DateChip(string text)
    {
        var chip = Gtk.Label.New(text);
        chip.Halign = Gtk.Align.Start;
        chip.SetEllipsize(Pango.EllipsizeMode.End);
        chip.AddCssClass("caption");
        chip.AddCssClass("takt-date-chip");
        return chip;
    }

    private Gtk.Widget TaskRow(Entity item)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        row.MarginStart = 10;
        row.MarginEnd = 4;
        row.MarginTop = row.MarginBottom = 4;

        string name = item.Text("title") is { Length: > 0 } label ? label : "Без названия";
        var text = Gtk.Label.New(name);
        text.SetXalign(0);
        text.SetWrap(true);
        text.SetWrapMode(Pango.WrapMode.WordChar);
        text.SetLines(2);
        text.SetEllipsize(Pango.EllipsizeMode.End);
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        content.Hexpand = true;
        content.Valign = Gtk.Align.Center;
        content.Append(text);
        if (item.Deadline is { } deadline)
            content.Append(DateChip(FormatDeadline(deadline)));
        if (RowLabels(new("task", item.Id)) is { } labels) content.Append(labels);
        row.Append(content);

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
        await CheckFolderLabelsAsync();
        await CheckFolderHeadingAsync();
        if (!newEntry.Activate())
            throw new InvalidOperationException("The new task button in the list header could not be activated.");
        await Task.Delay(300);
        var created = (await store.ReadAsync()).Tasks.SingleOrDefault(task => task.Id == selectedTask);
        if (created?.Text("title") != "Новая задача")
            throw new InvalidOperationException("Adding a task did not immediately create it in the library.");
        title.GetBuffer().SetText("Проверка редактора Linux", -1);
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
        await CheckResizeAsync(900, Layout.Compact);
        await CheckResizeAsync(390, Layout.Narrow, height: 420);
        if (listColumn.Visible || listHeader.Visible || !details.Visible || !back.Visible)
            throw new InvalidOperationException("The editor should occupy the narrow window.");
        BackToList();
        if (!listColumn.Visible || details.Visible ||
            library.Tasks.Single().Text("description") != "Черновик в узком окне")
            throw new InvalidOperationException("Returning to the list lost the draft.");
        await CheckResizeAsync(900, Layout.Compact);
        await CheckResizeAsync(1100, Layout.Wide);
        OpenTask(persisted.Id);
        title.GetBuffer().SetText("Последняя правка перед закрытием", -1);
        window.Close();
        if (store.ReadAsync().GetAwaiter().GetResult().Tasks.Single().Text("title") != "Последняя правка перед закрытием")
            throw new InvalidOperationException("Closing the window did not save the draft.");
        Console.WriteLine("GTK workspace checked folders, deadlines, checklist, quick actions, resizing and draft saves.");
    }

    private async Task CheckFolderHeadingAsync()
    {
        double wideX = CheckHeadingAlignment();
        if (search.Visible || !searchToggle.Activate())
            throw new InvalidOperationException("The list search was not collapsed or its button could not open it.");
        await Task.Delay(300);
        if (!search.Visible || search.GetParent() != listColumn ||
            window.GetFocus() is not { } focus || !(focus == search || focus.IsAncestor(search)))
            throw new InvalidOperationException("Opening list search did not focus the field above the list.");
        search.SetText("Проверка поиска");
        searchToggle.Active = false;
        if (search.Visible || search.GetText().Length != 0)
            throw new InvalidOperationException("Closing list search did not clear the field.");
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
        CheckHeadingAlignment();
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
        sectionCount.GetLayout().GetPixelSize(out int countWidth, out _);
        if (newEntry.GetChild() is not Gtk.Image icon ||
            icon.GetWidth() < 28 || newEntry.GetAllocatedWidth() < 44)
            throw new InvalidOperationException("The create button lost its enlarged icon or hit area.");
        if (!sectionCount.TranslateCoordinates(window, countWidth, 0, out double countEnd, out _) ||
            !searchToggle.TranslateCoordinates(window, 0, 0, out double searchX, out _) ||
            !newEntry.TranslateCoordinates(window, 0, 0, out double addX, out double addY) ||
            searchX < countEnd || addX < searchX + searchToggle.GetWidth() || addY >= listY)
            throw new InvalidOperationException("The counter, search and create actions must fit in the header without overlap.");
        if (layout != Layout.Narrow &&
            (!details.TranslateCoordinates(window, 0, 0, out double editorX, out _) ||
             addX < editorX || addX > editorX + 24))
            throw new InvalidOperationException("The create button should align with the left edge of the editor.");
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
        var theme = Gtk.IconTheme.GetForDisplay(Gdk.Display.GetDefault()!);
        if (checklist.Visible || !theme.HasIcon("takt-add-subtask-symbolic") || !theme.HasIcon("takt-calendar-symbolic") ||
            deadlineButton.GetPrevSibling() is not Gtk.Button { IconName: "takt-add-subtask-symbolic" } add || !add.Activate())
            throw new InvalidOperationException("The subtask action or calendar icon is missing.");
        await Task.Delay(300);
        var firstItem = library.Items(taskId).Single();
        var editor = checklistRows[firstItem.Id].Title;
        var buffer = editor.GetBuffer();
        if (!checklist.Visible || !checklist.Expanded || window.GetFocus() != editor || !buffer.HasSelection)
            throw new InvalidOperationException($"New subtask expanded: {checklist.Expanded}, focused: {window.GetFocus()?.GetType().Name}, selected: {buffer.HasSelection}.");
        string longName = string.Concat(Enumerable.Repeat("Длинное название подзадачи ", 12)).TrimEnd();
        buffer.SetText(longName, -1);
        await Task.Delay(850);
        buffer.GetBounds(out var firstChar, out var lastChar);
        editor.GetIterLocation(firstChar, out var subtaskStart);
        editor.GetIterLocation(lastChar, out var subtaskEnd);
        if ((await store.ReadAsync()).Items(taskId).Single().Text("title") != longName ||
            subtaskEnd.Y <= subtaskStart.Y || subtaskEnd.Y + subtaskEnd.Height > editor.GetHeight())
            throw new InvalidOperationException("The inline title did not wrap to its full height and autosave.");
        var checkbox = checklistRows[firstItem.Id].Completed;
        if (!checkbox.TranslateCoordinates(editor, 0, checkbox.GetHeight() / 2.0, out _, out double centerY) ||
            Math.Abs(centerY - editor.GetHeight() / 2.0) > 1)
            throw new InvalidOperationException("The checkbox is not centered beside the wrapped subtask title.");
        buffer.SetText("Первый пункт", -1);
        if (!addChecklistItem.Activate()) throw new InvalidOperationException("The inline plus button is unavailable.");
        await Task.Delay(300);
        var secondItem = library.Items(taskId).Last();
        if (secondItem.Id == firstItem.Id || window.GetFocus() != checklistRows[secondItem.Id].Title ||
            library.Items(taskId).First().Text("title") != "Первый пункт")
            throw new InvalidOperationException("Adding another subtask lost the previous edit or did not focus the new row.");
        ApplyChecklistEdits(taskId, [new Edit(secondItem.Id, secondItem.Type, "delete")]);
        var extraItems = Enumerable.Range(1, 19).Select(i => TaskRules.CreateItem(taskId, $"Пункт {i + 1}", i)).ToArray();
        ApplyChecklistEdits(taskId, extraItems);
        await Task.Delay(200);
        var lastRow = checklistItems.GetLastChild()!;
        if (lastRow.GetHeight() <= 0 ||
            !lastRow.TranslateCoordinates(addChecklistItem, 0, lastRow.GetHeight(), out _, out double bottom) || bottom > 0)
            throw new InvalidOperationException("The full checklist should extend down the task card before the add field.");
        ApplyChecklistEdits(taskId, extraItems.Select(item => new Edit(item.Id, item.Type, "delete")).ToArray());
        var firstRow = (Gtk.Box)checklistItems.GetFirstChild()!;
        ((Gtk.CheckButton)firstRow.GetFirstChild()!).Active = true;
        if (checklist.Label != "Подзадачи · 1/1" || !library.Items(taskId).First().Flag("isCompleted"))
            throw new InvalidOperationException("The checklist did not record completion.");
        var updatedRow = (Gtk.Box)checklistItems.GetFirstChild()!;
        if (updatedRow.GetLastChild() is not Gtk.Button { IconName: "user-trash-symbolic" } delete || !delete.Activate())
            throw new InvalidOperationException("The subtask row did not offer deletion.");
        await Task.Delay(300);
        if (library.Items(taskId).Any() || checklist.Visible)
            throw new InvalidOperationException("Deleting the final subtask did not hide the empty checklist.");

        var task = CurrentTask!;
        if (completeContent.IconName != "radio-symbolic" || todayContent.IconName != "non-starred-symbolic")
            throw new InvalidOperationException("The initial task action icons are incorrect.");
        var row = (Gtk.Box)taskList.GetRowAtIndex(taskIds.IndexOf(taskId))!.GetChild()!;
        if (row.GetFirstChild()?.GetFirstChild() is not Gtk.Label || row.GetLastChild() is not Gtk.Button outline ||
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
        if (openRow.GetFirstChild()?.GetFirstChild() is not Gtk.Label taskName || taskName.Label_ != longTitle ||
            taskName.GetLayout().GetLineCount() != 2 || !taskName.GetLayout().IsEllipsized())
            throw new InvalidOperationException("A long task title did not use two lines while retaining its full text.");
        OpenTask(openTask.Id);
        await Task.Delay(150);
        var titleBuffer = title.GetBuffer();
        titleBuffer.GetBounds(out var start, out var end);
        title.GetIterLocation(start, out var firstLine);
        title.GetIterLocation(end, out var lastLine);
        if (titleBuffer.Text != longTitle || lastLine.Y <= firstLine.Y || lastLine.Y + lastLine.Height > title.GetHeight())
            throw new InvalidOperationException("The task editor did not show all lines of the wrapped title.");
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
