using Takt.Core.Models;
using Takt.Core.Notes;

internal sealed partial class TaktWindow
{
    private const string AllNotes = "notes:all";
    private const string DeletedNotes = "notes:trash";
    private static readonly (string Id, string Label, string Icon)[] NoteSections =
    [
        (AllNotes, "Все заметки", "document-edit-symbolic"),
        (DeletedNotes, "Недавно удалённые", "user-trash-symbolic")
    ];

    private readonly NoteStore noteStore;
    private readonly Gtk.Button newEntry = Gtk.Button.NewFromIconName("list-add-symbolic");
    private readonly Gtk.Stack listPages = Gtk.Stack.New();
    private readonly Gtk.ListBox noteList = Gtk.ListBox.New();
    private readonly Adw.StatusPage emptyNotes = Adw.StatusPage.New();
    private readonly Gtk.Label notesHint = Gtk.Label.New("");
    private readonly Gtk.Box folderMode = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
    private readonly Gtk.ToggleButton folderTasks = Gtk.ToggleButton.NewWithLabel("Задачи");
    private readonly Gtk.ToggleButton folderNotes = Gtk.ToggleButton.NewWithLabel("Заметки");
    private readonly Gtk.Entry noteTitle = Gtk.Entry.New();
    private readonly NoteRichEditor noteBody = new();
    private readonly Gtk.Button noteFolder = Gtk.Button.New();
    private readonly Gtk.Label noteFolderName = Gtk.Label.New("");
    private readonly Gtk.Button notePin = Gtk.Button.NewFromIconName("takt-pushpin-symbolic");
    private readonly Gtk.Button noteTrash = Gtk.Button.NewFromIconName("user-trash-symbolic");
    private readonly Gtk.Button noteRestore = Gtk.Button.NewWithLabel("Восстановить");
    private readonly Gtk.Label noteStatus = Gtk.Label.New("");
    private readonly List<string> noteIds = [];

    private NotesState notesState = NotesState.Empty;
    private StoredNote? editingNote;
    private string? selectedNote;
    private bool notesAvailable;
    private bool notesLoaded;
    private bool notesMode;
    private bool loadingNote;
    private bool noteDirty;
    private string taskSearch = "";
    private string noteSearch = "";
    private uint pendingNoteSave;
    private string? draggingNote;
    private readonly Dictionary<string, DateOnly> notePurgeDays = [];

    private string NoteSection => section is AllNotes or DeletedNotes ? section : NoteDocument.FolderKey(section);

    private bool IsCustomFolder(string id) => library.Folders.Any(folder => folder.Id == id);

    private T UseNotes<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

    private void InitializeNotes()
    {
        try
        {
            Task.Run(noteStore.InitializeAsync).GetAwaiter().GetResult();
            notesAvailable = true;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
    }

    private void ReloadNotes()
    {
        if (!notesAvailable) return;
        string workspace = library.Workspace;
        if (!notePurgeDays.TryGetValue(workspace, out var day) || day != LocalDate)
        {
            var purged = UseNotes(() => noteStore.PurgeExpiredAsync(workspace, NoteDocument.Now));
            notePurgeDays[workspace] = LocalDate;
            if (purged.Count > 0) QueueCloudSync();
        }
        notesState = UseNotes(() => noteStore.ReadAsync(workspace));
        notesLoaded = true;
    }

    private void OpenNotesWorkspace()
    {
        try { ReloadNotes(); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            notesAvailable = false;
            notesLoaded = true;
            notesState = NotesState.Empty with { Workspace = library.Workspace };
            cloud.NotesEnabled = false;
        }
    }

    private void RehomeFolderNotes(string folderId)
    {
        if (!notesAvailable) return;
        try
        {
            string workspace = library.Workspace;
            Task.Run(() => noteStore.RehomeFolderAsync(workspace, NoteDocument.FolderKey(folderId))).GetAwaiter().GetResult();
            ReloadNotes();
            QueueCloudSync();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ConfigureNotesColors()
    {
        var style = Adw.StyleManager.GetDefault();
        void ApplyTheme()
        {
            if (style.Dark) window.AddCssClass("takt-dark");
            else window.RemoveCssClass("takt-dark");
        }
        style.OnNotify += (_, _) => ApplyTheme();
        ApplyTheme();
    }

    private Gtk.Widget CreateFolderModeSwitch()
    {
        folderMode.AddCssClass("linked");
        folderMode.AddCssClass("note-mode-switch");
        folderMode.MarginStart = 8;
        folderMode.Halign = Gtk.Align.Start;
        folderNotes.SetGroup(folderTasks);
        folderTasks.OnToggled += (_, _) => { if (folderTasks.Active) SwitchFolderMode(false); };
        folderNotes.OnToggled += (_, _) => { if (folderNotes.Active) SwitchFolderMode(true); };
        folderMode.Append(folderTasks);
        folderMode.Append(folderNotes);
        return folderMode;
    }

    private void SwitchFolderMode(bool showNotes)
    {
        if (rebuilding || showNotes == notesMode) return;
        if (!SaveDraft())
        {
            rebuilding = true;
            try { UpdateNotesNavigation(); }
            finally { rebuilding = false; }
            return;
        }
        selectedTask = null;
        selectedNote = null;
        editing = false;
        ResetCompletedPanel();
        SetNotesMode(showNotes);
        Refresh();
        LoadEditor();
        UpdateVisiblePane();
    }

    private void SetNotesMode(bool showNotes)
    {
        if (notesMode == showNotes) return;
        if (notesMode) noteSearch = search.GetText();
        else taskSearch = search.GetText();
        notesMode = showNotes;
        labelFilter = null;
        editingNote = null;
        noteDirty = false;
        if (!showNotes) noteBody.SetEditable(false);
        string query = showNotes ? noteSearch : taskSearch;
        search.SetText(query);
        if (query.Length > 0) searchToggle.Active = true;
        if (showNotes) window.AddCssClass("takt-notes");
        else window.RemoveCssClass("takt-notes");
    }

    private void UpdateNotesNavigation()
    {
        newEntry.IconName = notesMode ? "document-new-symbolic" : "list-add-symbolic";
        newEntry.TooltipText = notesMode ? "Новая заметка" : "Новая задача";
        newEntry.Sensitive = !notesMode || notesAvailable && section != DeletedNotes;
        back.TooltipText = notesMode ? "К списку заметок" : "К списку задач";
        folderMode.Visible = IsCustomFolder(section);
        if (notesMode) folderNotes.Active = true;
        else folderTasks.Active = true;
        listPages.VisibleChildName = notesMode ? "notes" : "tasks";
    }

    private Gtk.Widget CreateNoteList()
    {
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        noteList.AddCssClass("takt-note-list");
        noteList.SetHeaderFunc(static (row, before) =>
        {
            if (before is null)
            {
                if (row.GetHeader() is not null) row.SetHeader(null);
            }
            else if (row.GetHeader() is null)
            {
                var separator = Gtk.Separator.New(Gtk.Orientation.Horizontal);
                separator.MarginStart = separator.MarginEnd = 8;
                separator.MarginTop = separator.MarginBottom = 2;
                row.SetHeader(separator);
            }
        });
        noteList.OnRowSelected += (_, e) => { if (e.Row is { } row) OpenNoteRow(row); };
        noteList.OnRowActivated += (_, e) => { if (!editing) OpenNoteRow(e.Row); };
        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, e) =>
        {
            if (e.Keyval != Gdk.Constants.KEY_Delete || section == DeletedNotes || editingNote is null) return false;
            UpdateNote(note => note with { DeletedAt = NoteDocument.Now });
            return true;
        };
        noteList.AddController(keys);
        content.Append(Scroll(noteList));
        notesHint.SetXalign(0);
        notesHint.SetWrap(true);
        notesHint.AddCssClass("dim-label");
        content.Append(notesHint);
        return content;
    }

    private void AddNoteSectionRow(string id, string label, string icon)
    {
        int count = id == AllNotes ? notesState.InSection(AllNotes, "", NoteDocument.Now).Count() : 0;
        folders.Append(TextRow(label, icon, count > 0 ? count.ToString() : null, margin: 6));
        folderIds.Add(id);
    }

    private void RefreshNoteList()
    {
        string heading = NoteSections.FirstOrDefault(x => x.Id == section).Label ??
            library.Folders.FirstOrDefault(x => x.Id == section)?.Text("name") ?? "Заметки";
        bool trash = section == DeletedNotes;
        string query = search.GetText();
        string scope = NoteSection;
        double now = NoteDocument.Now;
        UpdateLabelFilter(folderLabels.IsEmpty ? [] : notesState.InSection(scope, "", now)
            .Select(note => new FolderLabelTarget("note", note.Document.Id)));
        var matches = notesState.InSection(scope, query, now).Where(note => MatchesLabel(new("note", note.Document.Id))).ToArray();
        SetSectionHeading(heading, matches.Length);
        noteList.RemoveAll();
        noteIds.Clear();
        emptyNotes.IconName = trash ? "user-trash-symbolic" : "document-edit-symbolic";
        emptyNotes.Title = !notesAvailable ? "Заметки недоступны" :
            query.Length != 0 || labelFilter is not null ? "Ничего не найдено" : trash ? "Корзина пуста" : "Заметок пока нет";
        emptyNotes.Description = !notesAvailable ? "Не удалось открыть хранилище заметок." :
            labelFilter is not null ? "Сбросьте фильтр по ярлыку или измените запрос поиска." :
            query.Length != 0 ? "Измените запрос поиска." : trash ? "" : "Создайте первую заметку.";
        noteList.SetPlaceholder(emptyNotes);
        foreach (var note in matches)
        {
            noteList.Append(CreateNoteRow(note));
            noteIds.Add(note.Document.Id);
        }
        notesHint.Label_ = trash ? "Заметки удаляются навсегда через 30 дней." :
            library.Profile is null ? "Заметки сохраняются на этом устройстве." : "";
        notesHint.Visible = notesHint.Label_.Length != 0;
    }

    private Gtk.Widget CreateNoteRow(StoredNote note)
    {
        var document = note.Document;
        var content = Column(5, 12);
        var heading = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        if (document.Pinned)
        {
            var icon = Gtk.Image.NewFromIconName("takt-pushpin-symbolic");
            icon.AddCssClass("note-accent");
            heading.Append(icon);
        }
        string titleText = document.Title.Trim();
        var title = NotePreviewLabel(titleText.Length == 0 ? "Новая заметка" : titleText);
        title.AddCssClass("heading");
        heading.Append(title);
        content.Append(heading);
        string preview = document.Text.Length > 160 ? document.Text[..(char.IsHighSurrogate(document.Text[159]) ? 159 : 160)] : document.Text;
        preview = preview.Replace('\uFFFC', ' ').Replace('\n', ' ').Trim();
        content.Append(NotePreviewLabel(preview.Length == 0 ? "Пустая заметка" : preview, dim: true));
        if (RowLabels(new("note", document.Id)) is { } labels) content.Append(labels);
        var date = NoteDocument.Date(document.DeletedAt ?? document.UpdatedAt).ToLocalTime().ToString("dd.MM");
        content.Append(DateChip(note.ConflictOf is null ? date : $"{date} · Копия конфликта"));
        if (document.DeletedAt is null)
        {
            var source = Gtk.DragSource.New();
            source.SetActions(Gdk.DragAction.Move);
            source.OnPrepare += (_, _) =>
            {
                using var value = new GObject.Value(document.Id);
                return Gdk.ContentProvider.NewForValue(value);
            };
            source.OnDragBegin += (_, _) => draggingNote = document.Id;
            source.OnDragEnd += (_, _) => draggingNote = null;
            content.AddController(source);
        }
        return content;
    }

    private void EnableNoteDrop(Gtk.Widget row, string folderId)
    {
        string destination = NoteDocument.FolderKey(folderId);
        var target = Gtk.DropTarget.New(GObject.Type.String, Gdk.DragAction.Move);
        target.OnEnter += (_, _) =>
        {
            if (draggingNote is not { } id || !notesState.Notes.Any(x => x.Document.Id == id && x.Document.Folder != destination))
                return 0;
            row.AddCssClass("note-drop-target");
            return Gdk.DragAction.Move;
        };
        target.OnLeave += (_, _) => row.RemoveCssClass("note-drop-target");
        target.OnDrop += (_, e) =>
        {
            row.RemoveCssClass("note-drop-target");
            return draggingNote is { } id && e.Value.GetString() == id && MoveNote(id, destination);
        };
        row.AddController(target);
    }

    private bool MoveNote(string id, string destination)
    {
        if (!SaveNoteDraft() || notesState.Notes.FirstOrDefault(x => x.Document.Id == id &&
            x.Document.DeletedAt is null && x.Document.Folder != destination) is not { } current) return false;
        if (destination != "inbox" && !library.Folders.Any(folder => NoteDocument.FolderKey(folder.Id) == destination))
            return false;
        try
        {
            var saved = SaveNote(current, current.Document with { Folder = destination, UpdatedAt = NoteDocument.Now });
            if (selectedNote == id) selectedNote = saved.Document.Id;
            Refresh();
            LoadNoteEditor();
            UpdateVisiblePane();
            return true;
        }
        catch (Exception error) { ShowError(error); return false; }
    }

    private static Gtk.Label NotePreviewLabel(string text, bool dim = false)
    {
        var label = Gtk.Label.New(text);
        label.SetXalign(0);
        label.SetEllipsize(Pango.EllipsizeMode.End);
        label.Hexpand = true;
        if (dim) label.AddCssClass("dim-label");
        return label;
    }

    private void SelectNoteRow()
    {
        int index = selectedNote is null ? -1 : noteIds.IndexOf(selectedNote);
        noteList.SelectRow(index < 0 ? null : noteList.GetRowAtIndex(index));
    }

    private void OpenNoteRow(Gtk.ListBoxRow row)
    {
        int index = row.GetIndex();
        if (!rebuilding && index >= 0 && index < noteIds.Count) OpenNote(noteIds[index]);
    }

    private void OpenNote(string id)
    {
        if (id != selectedNote)
        {
            if (!SaveNoteDraft()) { SelectLists(); return; }
            selectedNote = id;
            LoadNoteEditor();
        }
        editing = editingNote is not null;
        UpdateVisiblePane();
    }

    private void CreateEntry()
    {
        if (!notesMode) { CreateTask(); return; }
        if (!notesAvailable || section == DeletedNotes || !SaveNoteDraft()) return;
        try
        {
            string folder = section == AllNotes ? "inbox" : NoteSection;
            var created = SaveNote(null, NoteDocument.Create(folder));
            search.SetText("");
            selectedNote = created.Document.Id;
            editing = true;
            Refresh();
            LoadNoteEditor();
            UpdateVisiblePane();
            noteTitle.GrabFocus();
        }
        catch (Exception error) { ShowError(error); }
    }

    private Gtk.Widget CreateEmptyNoteEditor()
    {
        var placeholder = Adw.StatusPage.New();
        placeholder.Title = "Выберите заметку";
        placeholder.IconName = "document-edit-symbolic";
        return placeholder;
    }

    private Gtk.Widget CreateNoteEditor()
    {
        var content = Column(10, 20);
        content.AddCssClass("takt-note-editor");
        noteTitle.PlaceholderText = "Название";
        noteTitle.TooltipText = "Название заметки";
        noteTitle.AddCssClass("title-3");
        noteTitle.OnChanged += (_, _) => QueueNoteSave();
        noteTitle.OnActivate += (_, _) => noteBody.View.GrabFocus();
        content.Append(noteTitle);

        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        ConfigureFolderButton(noteFolder, noteFolderName, ChooseNoteFolder);
        actions.Append(noteFolder);
        ConfigureLabelButton(noteLabelsButton, noteLabels, OpenNoteLabels);
        actions.Append(noteLabelsButton);
        notePin.OnClicked += (_, _) => UpdateNote(note => note with { Pinned = !note.Pinned });
        actions.Append(notePin);
        noteTrash.TooltipText = "Переместить в корзину";
        noteTrash.OnClicked += (_, _) => UpdateNote(note => note with { DeletedAt = NoteDocument.Now });
        actions.Append(noteTrash);
        content.Append(actions);

        content.Append(noteLabels);
        content.Append(noteBody.CreateToolbar(window));
        noteBody.Changed += QueueNoteSave;
        var body = Scroll(noteBody.View);
        body.AddCssClass("takt-text-field");
        body.SetMinContentHeight(150);
        content.Append(body);
        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        noteStatus.SetXalign(0);
        noteStatus.SetWrap(true);
        noteStatus.Hexpand = true;
        noteStatus.AddCssClass("dim-label");
        footer.Append(noteStatus);
        noteRestore.AddCssClass("note-restore");
        noteRestore.OnClicked += (_, _) => UpdateNote(note => note with { DeletedAt = null });
        footer.Append(noteRestore);
        content.Append(footer);
        return Scroll(content);
    }

    private void LoadNoteEditor()
    {
        var note = notesState.Notes.FirstOrDefault(x => x.Document.Id == selectedNote && !x.Document.IsPurged &&
            !x.Document.Expired(NoteDocument.Now) && (x.Document.DeletedAt is not null) == (section == DeletedNotes) &&
            (section is AllNotes or DeletedNotes || x.Document.Folder == NoteSection));
        details.VisibleChildName = note is null ? "note-empty" : "note";
        if (note is null)
        {
            noteBody.SetEditable(false);
            editingNote = null;
            noteDirty = false;
            selectedNote = null;
            editing = false;
            return;
        }
        var document = note.Document;
        bool trash = document.DeletedAt is not null;
        UpdateCardLabels(noteLabelsButton, noteLabels, new("note", document.Id), LabelFolder(document.FolderId()), editable: !trash);
        if (editingNote?.Digest != note.Digest)
        {
            loadingNote = true;
            try
            {
                noteTitle.SetText(document.Title);
                if (document.IsLegacyRichText) noteBody.Load(document.Text.Replace("\uFFFC", "[Вложение]"), SharedNoteText.Empty);
                else noteBody.Load(document.Text, document.RichText!.ForDisplay());
            }
            finally { loadingNote = false; }
            noteDirty = false;
        }
        editingNote = note;
        noteTitle.SetEditable(!trash && !document.IsBodyReadOnly);
        noteBody.SetEditable(!trash && !document.IsBodyReadOnly);
        notePin.Visible = noteTrash.Visible = !trash;
        noteFolder.Sensitive = !trash;
        noteRestore.Visible = trash;
        notePin.TooltipText = document.Pinned ? "Открепить заметку" : "Закрепить заметку";
        if (document.Pinned) notePin.AddCssClass("note-pin-active");
        else notePin.RemoveCssClass("note-pin-active");
        string folderName = library.Folders.FirstOrDefault(x => x.Id == document.FolderId())?.Text("name") ?? "Без папки";
        noteFolderName.Label_ = folderName;
        noteFolder.TooltipText = trash ? folderName : $"Переместить заметку из «{folderName}»";
        noteStatus.Label_ = document.RichText?.HasUnsupportedHyperlinks == true ? "Неподдерживаемая ссылка · заметка доступна для чтения" :
            trash ? "Заметка в корзине" : document.IsLegacyRichText ? "Старый формат macOS · текст доступен для чтения" :
            note.ConflictOf is not null ? "Копия конфликта" : "";
    }

    private void QueueNoteSave()
    {
        if (loadingNote || editingNote is not { Document: { DeletedAt: null, IsBodyReadOnly: false } } || !notesMode) return;
        noteDirty = true;
        if (pendingNoteSave != 0) GLib.Functions.SourceRemove(pendingNoteSave);
        pendingNoteSave = GLib.Functions.TimeoutAdd(0, 600, () =>
        {
            pendingNoteSave = 0;
            SaveAndRefresh();
            return false;
        });
    }

    private bool SaveNoteDraft()
    {
        if (pendingNoteSave != 0)
        {
            GLib.Functions.SourceRemove(pendingNoteSave);
            pendingNoteSave = 0;
        }
        if (!noteDirty || editingNote is not { Document: { DeletedAt: null, IsBodyReadOnly: false } } current) return true;
        try
        {
            var (text, richText) = noteBody.Read();
            var document = current.Document;
            string title = noteTitle.GetText();
            if (document.Title == title && document.Text == text && document.RichText!.Spans.SequenceEqual(richText.Spans))
            {
                noteDirty = false;
                return true;
            }
            var draft = document with { Title = title, Text = text, RichText = richText, UpdatedAt = NoteDocument.Now };
            try { editingNote = SaveNote(current, draft); }
            catch (InvalidOperationException) when (UseNotes(() => noteStore.FindAsync(library.Workspace, document.Id))?.Document
                is { } latest && (latest.IsPurged || latest.Expired(NoteDocument.Now)))
            {
                editingNote = SaveNote(null, draft.Copy());
            }
            selectedNote = editingNote.Document.Id;
            noteDirty = false;
            noteStatus.Label_ = editingNote.Document.Id == document.Id ? "Сохранено" : "Сохранена копия конфликта";
            return true;
        }
        catch (Exception error)
        {
            noteStatus.Label_ = "Не удалось сохранить заметку";
            ShowError(error);
            return false;
        }
    }

    private StoredNote SaveNote(StoredNote? current, NoteDocument document)
    {
        string workspace = library.Workspace;
        var saved = UseNotes(() => noteStore.SaveAsync(workspace, current?.Digest, document));
        ReloadNotes();
        QueueCloudSync();
        return saved;
    }

    private void UpdateNote(Func<NoteDocument, NoteDocument> change)
    {
        if (!SaveNoteDraft() || editingNote is not { } current) return;
        try
        {
            var document = change(current.Document) with { UpdatedAt = NoteDocument.Now };
            var saved = SaveNote(current, document);
            selectedNote = notesState.InSection(NoteSection, "", NoteDocument.Now)
                .Any(x => x.Document.Id == saved.Document.Id) ? saved.Document.Id : null;
            Refresh();
            LoadNoteEditor();
            UpdateVisiblePane();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ChooseNoteFolder()
    {
        if (!SaveNoteDraft() || editingNote is not { Document.DeletedAt: null } current) return;
        var choices = new List<(string Key, string Name)> { ("inbox", "Без папки") };
        choices.AddRange(library.Folders.Select(folder => (NoteDocument.FolderKey(folder.Id), folder.Text("name") ?? "Папка")));
        var list = Gtk.ListBox.New();
        list.AddCssClass("boxed-list");
        foreach (var choice in choices)
            list.Append(TextRow(choice.Name, "folder-symbolic", choice.Key == current.Document.Folder ? "Текущая" : null));
        var scroll = Scroll(list);
        scroll.SetSizeRequest(-1, 180);
        var dialog = Adw.MessageDialog.New(window, "Переместить заметку", "Выберите папку.");
        dialog.Modal = true;
        dialog.ExtraChild = scroll;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("move", "Переместить");
        dialog.SetDefaultResponse("move");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseEnabled("move", false);
        list.OnRowSelected += (_, e) => dialog.SetResponseEnabled("move",
            e.Row is { } row && choices[row.GetIndex()].Key != current.Document.Folder);
        list.SelectRow(list.GetRowAtIndex(choices.FindIndex(choice => choice.Key == current.Document.Folder)));
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response == "move" && editingNote?.Document.Id == current.Document.Id && list.GetSelectedRow() is { } row)
                MoveNote(current.Document.Id, choices[row.GetIndex()].Key);
        };
        dialog.Present();
    }

    private async Task CheckNotesAsync()
    {
        OpenSection(AllNotes);
        if (!notesMode || !window.HasCssClass("takt-notes") || noteList.GetParent() is null ||
            listPages.TransitionType != Gtk.StackTransitionType.SlideLeftRight ||
            folders.GetRowAtIndex(Sections.Length)?.GetHeader() is not Gtk.Label { Label_: "Заметки" })
            throw new InvalidOperationException("The notes navigation, transition, or list styling was not applied.");
        if (Gtk.Settings.GetDefault()?.GtkEnableAnimations == true && !listPages.TransitionRunning)
            throw new InvalidOperationException("The list transition did not start when opening notes.");
        var style = Adw.StyleManager.GetDefault();
        var previousColor = style.ColorScheme;
        try
        {
            style.ColorScheme = Adw.ColorScheme.ForceDark;
            if (!window.HasCssClass("takt-dark"))
                throw new InvalidOperationException("Dark notes colors did not activate.");
            style.ColorScheme = Adw.ColorScheme.ForceLight;
            if (window.HasCssClass("takt-dark"))
                throw new InvalidOperationException("Light notes colors did not activate.");
        }
        finally { style.ColorScheme = previousColor; }

        CreateEntry();
        string first = selectedNote ?? throw new InvalidOperationException("Creating a note did not select it.");
        const string text = "🙂 Заголовок\nСсылка";
        const string link = "https://example.org";
        var styles = new SharedNoteText(1,
        [
            new(0, text.IndexOf('\n'), Bold: true, Italic: true, Size: 22),
            new(text.IndexOf('\n') + 1, text.Length, Link: link)
        ]);
        noteBody.Load(text, styles);
        noteTitle.SetText("Проверка заметок");
        var buffer = noteBody.View.GetBuffer();
        buffer.GetEndIter(out var end);
        buffer.PlaceCursor(end);
        byte[] image = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "icons", "io.github.alex_de_vep.Takt.png"));
        noteBody.InsertImage(image);
        await Task.Delay(850);
        var saved = (await noteStore.FindAsync("local", first))?.Document;
        if (saved?.Title != "Проверка заметок" || saved.Text != text + "\uFFFC" ||
            saved.RichText?.Spans.Count != 3 || saved.RichText.Spans[0] != styles.Spans[0] ||
            saved.RichText.Spans[1] != styles.Spans[1] || saved.RichText.Spans[2].Image != Convert.ToBase64String(image))
            throw new InvalidOperationException("The note failed to autosave Unicode, rich text, links or its image.");

        CreateEntry();
        string second = selectedNote ?? throw new InvalidOperationException("The second note was not created.");
        if (noteList.GetRowAtIndex(0)?.GetHeader() is not null || noteList.GetRowAtIndex(1)?.GetHeader() is not Gtk.Separator)
            throw new InvalidOperationException("Notes are missing their between-row separator.");
        noteTitle.SetText("Вторая заметка");
        OpenNote(first);
        if ((await noteStore.FindAsync("local", second))?.Document.Title != "Вторая заметка")
            throw new InvalidOperationException("Switching notes lost the outgoing editor.");
        var reopened = noteBody.Read();
        if (reopened.Text != saved.Text || !reopened.Format.Spans.SequenceEqual(saved.RichText.Spans))
            throw new InvalidOperationException("Reopening a note changed rich text.");
        await CheckNoteBackupAsync(saved);
        if (!Gtk.IconTheme.GetForDisplay(Gdk.Display.GetDefault()!).HasIcon(notePin.IconName!) || !notePin.Activate())
            throw new InvalidOperationException("The note pin button or its icon is unavailable.");
        await Task.Delay(300);
        if (noteIds.FirstOrDefault() != first || !notePin.HasCssClass("note-pin-active"))
            throw new InvalidOperationException("Pinning a note did not update its position and pin button.");

        search.SetText("ссылка");
        ShowSearch();
        if (!noteIds.SequenceEqual([first])) throw new InvalidOperationException("Searching the note text did not filter the list.");
        search.SetText("");
        ShowSearch();

        var folder = Takt.Core.Models.TaskRules.CreateFolder("Заметки проверки", 0);
        var anotherFolder = Takt.Core.Models.TaskRules.CreateFolder("Вторая папка", 1);
        Apply([folder, anotherFolder]);
        if (!MoveNote(first, NoteDocument.FolderKey(folder.Id)))
            throw new InvalidOperationException("The selected note did not move to a custom folder.");

        OpenSection("inbox");
        OpenSection(folder.Id);
        if (!folderMode.Visible || notesMode) throw new InvalidOperationException("A custom folder did not open in task mode.");
        folderNotes.Active = true;
        if (!notesMode || !noteIds.SequenceEqual([first])) throw new InvalidOperationException("The folder did not show its notes.");
        OpenNote(first);
        const string folderDraft = "Черновик перед сменой папки";
        noteTitle.SetText(folderDraft);
        OpenSection(anotherFolder.Id);
        if (!notesMode || !folderNotes.Active || noteIds.Count != 0 ||
            (await noteStore.FindAsync("local", first))?.Document.Title != folderDraft)
            throw new InvalidOperationException("Opening a different folder reset notes mode or lost the outgoing draft.");
        OpenSection(folder.Id);
        if (!notesMode || !noteIds.SequenceEqual([first]))
            throw new InvalidOperationException("Returning to a folder did not show its notes.");
        folderTasks.Active = true;
        OpenSection(anotherFolder.Id);
        if (notesMode || !folderTasks.Active)
            throw new InvalidOperationException("Switching to tasks did not carry over to another custom folder.");

        OpenSection(AllNotes);
        OpenSection(folder.Id);
        if (!notesMode || !noteIds.SequenceEqual([first]))
            throw new InvalidOperationException("Opening a custom folder from All Notes reset notes mode.");
        OpenSection("today");
        if (notesMode || folderMode.Visible)
            throw new InvalidOperationException("A system task section did not return to tasks.");
        OpenSection(folder.Id);
        if (notesMode || !folderTasks.Active)
            throw new InvalidOperationException("Returning from a system task section did not keep task mode.");
        folderNotes.Active = true;
        OpenNote(first);
        UpdateNote(note => note with { DeletedAt = NoteDocument.Now });
        if (noteIds.Count != 0 || selectedNote is not null) throw new InvalidOperationException("Deleting did not remove the note from its folder.");
        OpenSection(DeletedNotes);
        OpenNote(first);
        if (noteBody.View.Editable || newEntry.Sensitive || !noteRestore.Visible)
            throw new InvalidOperationException("The trash note is editable or has no restore action.");
        UpdateNote(note => note with { DeletedAt = null });
        OpenSection(folder.Id);
        if (!notesMode || !noteIds.SequenceEqual([first]))
            throw new InvalidOperationException("Returning from trash reset notes mode or lost the restored note's original folder.");
        DeleteFolder(library.Folders.Single(x => x.Id == anotherFolder.Id));
        DeleteFolder(library.Folders.Single(x => x.Id == folder.Id));
        OpenSection(AllNotes);
        if ((await noteStore.FindAsync("local", first))?.Document is not { Folder: "inbox" } || !noteIds.Contains(first))
            throw new InvalidOperationException("Deleting a folder lost its note.");
        OpenNote(first);
        await CheckResizeAsync(390, Layout.Narrow, height: 420);
        if (listColumn.Visible || !details.Visible || !back.Visible)
            throw new InvalidOperationException("The selected note did not fill the narrow workspace.");
        BackToList();
        if (!listColumn.Visible || details.Visible)
            throw new InvalidOperationException("The note list did not return after Back.");
        await CheckResizeAsync(1100, Layout.Wide);

        OpenNote(first);
        noteTitle.SetText("Моя правка");
        var old = editingNote ?? throw new InvalidOperationException("Resizing changed the note workspace.");
        await noteStore.SaveAsync("local", old.Digest, old.Document with { Title = "Параллельная правка" });
        SaveAndRefresh();
        if (editingNote?.Document is not { Title: "Моя правка" } || editingNote.ConflictOf != first ||
            (await noteStore.FindAsync("local", first))?.Document.Title != "Параллельная правка")
            throw new InvalidOperationException("Concurrent note edits did not preserve both versions.");

        var expired = NoteDocument.Create() with { Text = "Удалить", DeletedAt = NoteDocument.Now - 31 * 86400 };
        await noteStore.SaveAsync("local", null, expired);
        notePurgeDays.Remove("local");
        ReloadNotes();
        if ((await noteStore.FindAsync("local", expired.Id))?.Document is not { IsPurged: true, Text.Length: 0 })
            throw new InvalidOperationException("Expired trash retained note content.");

        var legacy = NoteDocument.Create() with { Text = "Текст\uFFFC", Document = "b3BhcXVl", RichText = null };
        var bytes = NoteCodec.Encode(legacy);
        await noteStore.ReceiveAsync("local", legacy.Id, NoteCodec.Digest(bytes), bytes);
        ReloadNotes();
        OpenNote(legacy.Id);
        if (noteBody.View.Editable || noteBody.Read().Text != "Текст[Вложение]" ||
            noteStatus.Label_ != "Старый формат macOS · текст доступен для чтения")
            throw new InvalidOperationException("The legacy macOS note did not open as a read-only text preview.");
        UpdateNote(note => note with { Pinned = true });
        if ((await noteStore.FindAsync("local", legacy.Id))?.Document is not { Pinned: true, IsLegacyRichText: true } pinned ||
            pinned.Document != legacy.Document || pinned.Text != legacy.Text)
            throw new InvalidOperationException("Pinning a legacy note changed or dropped its contents.");

        const string blockedAddress = "file:///private/report.txt";
        var blockedLink = NoteDocument.Create() with
        {
            Text = "Ссылка",
            RichText = new(1, [new(0, 6, Bold: true, Link: blockedAddress)])
        };
        bytes = NoteCodec.Encode(blockedLink);
        await noteStore.ReceiveAsync("local", blockedLink.Id, NoteCodec.Digest(bytes), bytes);
        ReloadNotes();
        OpenNote(blockedLink.Id);
        var preview = noteBody.Read();
        if (noteBody.View.Editable || preview.Text != blockedLink.Text ||
            !preview.Format.Spans.SequenceEqual([new NoteSpan(0, 6, Bold: true)]) ||
            noteStatus.Label_ != "Неподдерживаемая ссылка · заметка доступна для чтения")
            throw new InvalidOperationException("The note did not render safely with its unsupported hyperlink.");
        if ((await noteStore.FindAsync("local", blockedLink.Id))?.Document.RichText?.Spans.Single().Link != blockedAddress)
            throw new InvalidOperationException("The unsupported hyperlink was lost when opening its note.");

        OpenSection("inbox");
        for (int attempt = 0; listPages.TransitionRunning && attempt < 20; attempt++) await Task.Delay(25);
        if (listPages.TransitionRunning)
            throw new InvalidOperationException("The list transition did not finish when returning to tasks.");
        Console.WriteLine("GTK notes checked folder navigation modes, autosave, palette modes, shared and legacy macOS notes, unsupported hyperlinks, search, pinning, trash, restore and 30-day expiry.");
    }

    private async Task CheckNoteBackupAsync(NoteDocument source)
    {
        // A one-pixel BMP exercises conversion to the shared PNG representation.
        byte[] bmp = Convert.FromHexString("424D3A0000000000000036000000280000000100000001000000010018000000000004000000000000000000000000000000000000005BAAC800");
        SharedNoteText.ValidatePng(NoteRichEditor.PrepareImage(bmp));
        var directory = Directory.CreateTempSubdirectory("takt-note-backup-");
        try
        {
            string path = Path.Combine(directory.FullName, "notes.json");
            await WriteBackupAsync(path, NoteBackup.Export(notesState), NoteBackup.MaxBytes);
            var imported = NoteBackup.Import(await ReadBackupTextAsync(path, NoteBackup.MaxBytes), library);
            using var restored = new NoteStore(Path.Combine(directory.FullName, "notes.sqlite3"), pooling: false);
            await restored.InitializeAsync();
            await restored.ImportAsync("local", imported);
            var copy = (await restored.ReadAsync("local")).Notes.Single(note => note.Document.Title == source.Title).Document;
            if (copy.Id == source.Id || copy.Text != source.Text || !copy.RichText!.Spans.SequenceEqual(source.RichText!.Spans))
                throw new InvalidOperationException("A note backup lost formatting or copied an existing identifier.");
        }
        finally { directory.Delete(recursive: true); }
    }
}
