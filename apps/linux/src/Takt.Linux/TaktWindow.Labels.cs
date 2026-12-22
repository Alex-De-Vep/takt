using Takt.Core.Models;
using Takt.Core.Notes;

internal sealed partial class TaktWindow
{
    private readonly Gtk.Button folderLabelManager = Gtk.Button.New();
    private readonly Gtk.Box listControls = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
    private readonly Gtk.MenuButton folderLabelFilter = Gtk.MenuButton.New();
    private readonly Gtk.Box labelFilterItems = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
    private readonly Gtk.Button taskLabelsButton = Gtk.Button.New();
    private readonly Gtk.Button noteLabelsButton = Gtk.Button.New();
    private readonly Gtk.FlowBox taskLabels = Gtk.FlowBox.New();
    private readonly Gtk.FlowBox noteLabels = Gtk.FlowBox.New();
    private FolderLabelArchive folderLabels = FolderLabelArchive.Empty;
    private string? labelWorkspace;
    private string? labelFilter;
    private Exception? labelStorageError;

    private void ReloadFolderLabels()
    {
        labelWorkspace = library.Workspace;
        try
        {
            folderLabels = store.ReadFolderLabelsAsync(library.Workspace).GetAwaiter().GetResult();
            labelStorageError = null;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            folderLabels = FolderLabelArchive.Empty;
            labelStorageError = error;
        }
    }

    private string? LabelFolder(string? id) => id is not null && IsCustomFolder(id) ? id : null;

    private static string LabelIcon()
    {
        var theme = Gtk.IconTheme.GetForDisplay(Gdk.Display.GetDefault()!);
        return theme.HasIcon("tag-symbolic") ? "tag-symbolic" : "user-bookmarks-symbolic";
    }

    private void ConfigureFolderLabelManager()
    {
        folderLabelManager.IconName = LabelIcon();
        folderLabelManager.TooltipText = "Ярлыки папки";
        folderLabelManager.OnClicked += (_, _) => OpenFolderLabels(section);
        sidebarActions.Append(folderLabelManager);
    }

    private Gtk.Widget CreateListControls()
    {
        listControls.Append(CreateFolderModeSwitch());
        var popover = Gtk.Popover.New();
        popover.SetChild(ScrollLabels(labelFilterItems, 260));
        folderLabelFilter.IconName = LabelIcon();
        folderLabelFilter.SetPopover(popover);
        listControls.Append(folderLabelFilter);
        return listControls;
    }

    private void UpdateLabelFilter(IEnumerable<FolderLabelTarget> targets)
    {
        var options = section == DeletedNotes ? [] : folderLabels.Options(LabelFolder(section), targets);
        if (labelFilter is not null && !options.Any(label => label.Id == labelFilter)) labelFilter = null;
        folderLabelFilter.Visible = options.Length != 0;
        listControls.Visible = folderMode.Visible || folderLabelFilter.Visible;
        var selected = options.FirstOrDefault(label => label.Id == labelFilter);
        folderLabelFilter.TooltipText = selected is null ? "Фильтр по ярлыку" : $"Фильтр по ярлыку — {selected.Name}";
        if (selected is null) folderLabelFilter.RemoveCssClass("suggested-action");
        else folderLabelFilter.AddCssClass("suggested-action");
        ClearLabels(labelFilterItems);
        if (options.Length == 0) return;
        AddOption(null, Gtk.Label.New("Все карточки"));
        foreach (var label in options) AddOption(label.Id, LabelSample(label));

        void AddOption(string? id, Gtk.Widget content)
        {
            var button = Gtk.Button.New();
            button.AddCssClass(id == labelFilter ? "suggested-action" : "flat");
            button.SetChild(content);
            button.OnClicked += (_, _) =>
            {
                if (!SaveDraft()) return;
                folderLabelFilter.Popdown();
                labelFilter = id;
                Refresh();
            };
            labelFilterItems.Append(button);
        }
    }

    private bool MatchesLabel(FolderLabelTarget target) => labelFilter is null || folderLabels.HasLabel(target, labelFilter);

    private void ConfigureLabelButton(Gtk.Button button, Gtk.FlowBox chips, Action open)
    {
        button.IconName = LabelIcon();
        button.TooltipText = "Ярлыки";
        button.OnClicked += (_, _) => open();
        chips.SetSelectionMode(Gtk.SelectionMode.None);
        chips.SetOrientation(Gtk.Orientation.Horizontal);
        chips.SetMinChildrenPerLine(1);
        chips.SetColumnSpacing(6);
        chips.SetRowSpacing(4);
        chips.SetHomogeneous(true);
        chips.Halign = Gtk.Align.Start;
        chips.AddCssClass("takt-card-labels");
    }

    private void OpenTaskLabels()
    {
        if (CurrentTask is { } task) OpenFolderLabels(LabelFolder(library.Location(task)), new("task", task.Id));
    }

    private void OpenNoteLabels()
    {
        if (editingNote is { Document.DeletedAt: null } note)
            OpenFolderLabels(LabelFolder(note.Document.FolderId()), new("note", note.Document.Id));
    }

    private void UpdateCardLabels(Gtk.Button button, Gtk.FlowBox chips, FolderLabelTarget target, string? folderId, bool editable = true)
    {
        var assigned = folderLabels.Options(null, [target]);
        button.Visible = editable && (folderId is not null || assigned.Length > 0);
        while (chips.GetFirstChild() is { } child) chips.Remove(child);
        chips.SetMaxChildrenPerLine((uint)Math.Max(1, assigned.Length));
        foreach (var label in assigned)
        {
            var sample = LabelSample(label);
            sample.Halign = Gtk.Align.Start;
            sample.AddCssClass("takt-label-chip");
            sample.TooltipText = label.Name;
            chips.Append(sample);
        }
        chips.Visible = assigned.Length > 0;
    }

    private Gtk.Widget? RowLabels(FolderLabelTarget target)
    {
        var assigned = folderLabels.Options(null, [target]);
        if (assigned.Length == 0) return null;
        var content = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        content.AddCssClass("caption");
        content.Halign = Gtk.Align.Start;
        content.AddCssClass("takt-row-labels");
        content.TooltipText = string.Join(", ", assigned.Select(label => label.Name));
        foreach (var label in assigned.Take(2))
        {
            var chip = Gtk.Label.New(label.Name);
            chip.SetEllipsize(Pango.EllipsizeMode.End);
            chip.SetMaxWidthChars(12);
            chip.AddCssClass("takt-colored-label");
            using var palette = Gtk.CssProvider.New();
            palette.LoadFromString($".takt-colored-label {{ background-color: #{label.Rgb:x6}; }}");
            chip.GetStyleContext().AddProvider(palette, Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION);
            content.Append(chip);
        }
        if (assigned.Length > 2) content.Append(Gtk.Label.New($"+{assigned.Length - 2}"));
        return content;
    }

    private void OpenFolderLabels(string? folderId, FolderLabelTarget? target = null)
    {
        if (!SaveDraft()) return;
        if (labelStorageError is { } error) { ShowError(error); return; }
        if (folderId is not null && !IsCustomFolder(folderId)) return;
        var dialog = Adw.AlertDialog.New("Ярлыки", null);
        dialog.AddResponse("close", "Закрыть");
        var content = Column(8, 0);
        var rows = Gtk.Box.New(Gtk.Orientation.Vertical, 3);
        content.Append(ScrollLabels(rows, 280));
        if (folderId is not null)
        {
            var add = Gtk.Button.NewWithLabel("Новый ярлык…");
            add.Halign = Gtk.Align.Start;
            add.OnClicked += (_, _) => EditFolderLabel(folderId, null, target, UpdateRows);
            content.Append(add);
        }
        dialog.ExtraChild = content;
        UpdateRows();
        dialog.Present(window);

        void UpdateRows()
        {
            ClearLabels(rows);
            var available = folderLabels.Options(folderId, target is { } card ? [card] : []);
            if (available.Length == 0)
            {
                var empty = Gtk.Label.New("Ярлыков пока нет");
                empty.AddCssClass("dim-label");
                rows.Append(empty);
            }
            foreach (var label in available)
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                var sample = LabelSample(label);
                sample.Hexpand = true;
                if (target is { } cardTarget)
                {
                    var assignment = Gtk.CheckButton.New();
                    assignment.Hexpand = true;
                    assignment.SetChild(sample);
                    assignment.Active = folderLabels.HasLabel(cardTarget, label.Id);
                    assignment.OnToggled += (_, _) =>
                    {
                        ChangeFolderLabels(archive => archive.Toggle(label.Id, cardTarget, folderId));
                        UpdateRows();
                    };
                    row.Append(assignment);
                }
                else
                {
                    row.Append(sample);
                    var edit = Gtk.Button.NewFromIconName("document-edit-symbolic");
                    edit.AddCssClass("flat");
                    edit.TooltipText = "Изменить ярлык";
                    edit.OnClicked += (_, _) => EditFolderLabel(label.FolderId, label, null, UpdateRows);
                    row.Append(edit);
                }
                var delete = Gtk.Button.NewFromIconName("user-trash-symbolic");
                delete.AddCssClass("flat");
                delete.TooltipText = $"Удалить ярлык «{label.Name}»";
                delete.OnClicked += (_, _) => ConfirmDeleteLabel(label, UpdateRows);
                row.Append(delete);
                rows.Append(row);
            }
        }
    }

    private void EditFolderLabel(string folderId, FolderLabel? original, FolderLabelTarget? target, Action refreshDialog)
    {
        var dialog = Adw.AlertDialog.New(original is null ? "Новый ярлык" : "Изменить ярлык", null);
        var form = Column(8, 0);
        var name = Gtk.Entry.New();
        name.MaxLength = Math.Max(60, original?.Name.Length ?? 0);
        name.PlaceholderText = "Название ярлыка";
        name.SetText(original?.Name ?? "");
        form.Append(name);
        var picker = Gtk.ColorDialog.New();
        picker.Title = "Цвет ярлыка";
        picker.WithAlpha = false;
        var color = Gtk.ColorDialogButton.New(picker);
        color.TooltipText = "Цвет ярлыка";
        color.Halign = Gtk.Align.Start;
        int rgb = original?.Rgb ?? 0x3584E4;
        var rgba = new Gdk.RGBA { Red = Channel(rgb, 16), Green = Channel(rgb, 8), Blue = Channel(rgb, 0), Alpha = 1 };
        color.SetRgba(rgba);
        form.Append(color);
        var errorLabel = Gtk.Label.New("");
        errorLabel.SetWrap(true);
        errorLabel.AddCssClass("error");
        errorLabel.Visible = false;
        form.Append(errorLabel);
        dialog.ExtraChild = form;
        dialog.AddResponse("cancel", "Отмена");
        dialog.SetCloseResponse("cancel");
        var save = Gtk.Button.NewWithLabel("Сохранить");
        save.AddCssClass("suggested-action");
        save.Halign = Gtk.Align.End;
        save.Sensitive = name.GetText().Trim().Length > 0;
        name.OnChanged += (_, _) =>
        {
            save.Sensitive = name.GetText().Trim().Length > 0;
            errorLabel.Visible = false;
        };
        name.OnActivate += (_, _) => { if (save.Sensitive) save.Activate(); };
        save.OnClicked += (_, _) =>
        {
            var value = color.GetRgba();
            int chosen = ((int)Math.Round(value.Red * 255) << 16) | ((int)Math.Round(value.Green * 255) << 8) |
                (int)Math.Round(value.Blue * 255);
            if (ChangeFolderLabels(archive => archive.Save(folderId, original, name.GetText(), chosen, target), errorLabel))
            {
                dialog.Close();
                refreshDialog();
            }
        };
        form.Append(save);
        dialog.Present(window);
    }

    private void ConfirmDeleteLabel(FolderLabel label, Action refreshDialog)
    {
        var dialog = Adw.AlertDialog.New($"Удалить ярлык «{label.Name}»?", "Ярлык будет снят со всех задач и заметок.");
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("delete", "Удалить");
        dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dialog.SetCloseResponse("cancel");
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response == "delete" && ChangeFolderLabels(archive => archive.Delete(label.Id))) refreshDialog();
        };
        dialog.Present(window);
    }

    private bool ChangeFolderLabels(Func<FolderLabelArchive, FolderLabelArchive> change, Gtk.Label? validation = null)
    {
        try
        {
            folderLabels = store.EditFolderLabelsAsync(library.Workspace, change).GetAwaiter().GetResult();
            Refresh();
            LoadEditor();
            QueueCloudSync();
            return true;
        }
        catch (ArgumentException error) when (validation is not null)
        {
            validation.Label_ = error.Message;
            validation.Visible = true;
        }
        catch (Exception error) { ShowError(error); }
        return false;
    }

    private static Gtk.Box LabelSample(FolderLabel label, int maxWidth = 24)
    {
        var content = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var dot = Gtk.DrawingArea.New();
        dot.SetContentWidth(9);
        dot.SetContentHeight(9);
        dot.Valign = Gtk.Align.Center;
        dot.SetDrawFunc((_, context, width, height) =>
        {
            context.SetSourceRgb(Channel(label.Rgb, 16), Channel(label.Rgb, 8), Channel(label.Rgb, 0));
            context.Arc(width / 2.0, height / 2.0, 4, 0, Math.Tau);
            context.Fill();
        });
        content.Append(dot);
        var title = Gtk.Label.New(label.Name);
        title.SetXalign(0);
        title.SetEllipsize(Pango.EllipsizeMode.End);
        title.SetMaxWidthChars(maxWidth);
        title.Hexpand = true;
        content.Append(title);
        return content;
    }

    private static float Channel(int rgb, int shift) => ((rgb >> shift) & 255) / 255f;

    private static Gtk.ScrolledWindow ScrollLabels(Gtk.Widget rows, int height)
    {
        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetMaxContentHeight(height);
        scroll.PropagateNaturalHeight = true;
        scroll.SetChild(rows);
        return scroll;
    }

    private static void ClearLabels(Gtk.Box box)
    {
        while (box.GetFirstChild() is { } child) box.Remove(child);
    }

    private async Task CheckFolderLabelsAsync()
    {
        var source = TaskRules.CreateFolder("Ярлыки", 0);
        var destination = TaskRules.CreateFolder("Другая папка", 1);
        var first = TaskRules.CreateTask("С ярлыком", source.Id);
        var second = TaskRules.CreateTask("Без ярлыка", source.Id);
        Apply([source, destination, first, second]);
        OpenSection(source.Id);
        OpenTask(first.Id);
        OpenTaskLabels();
        await Task.Delay(150);
        if (window.GetVisibleDialog() is not Adw.AlertDialog manager || manager.ExtraChild?.GetLastChild() is not Gtk.Button add || !add.Activate())
            throw new InvalidOperationException("The task label dialog did not offer to create a label.");
        await Task.Delay(300);
        if (window.GetVisibleDialog() is not Adw.AlertDialog editor || editor == manager || editor.ExtraChild is not Gtk.Box form ||
            form.GetFirstChild() is not Gtk.Entry name || form.GetLastChild() is not Gtk.Button save)
            throw new InvalidOperationException("The label editor did not open.");
        name.SetText("Проверить");
        save.Activate();
        await Task.Delay(300);
        var label = folderLabels.Options(source.Id, []).Single();
        var task = new FolderLabelTarget("task", first.Id);
        if (!folderLabels.HasLabel(task, label.Id) || !taskLabels.Visible)
            throw new InvalidOperationException("The new label did not appear on the open task.");
        var assignment = CheckPickerRow(manager, selected: true);
        assignment.Active = false;
        if (folderLabels.HasLabel(task, label.Id) || taskLabels.Visible)
            throw new InvalidOperationException("Unchecking a task label did not remove the chip.");
        CheckPickerRow(manager, selected: false).Active = true;
        manager.Close();
        await Task.Delay(180);
        ChangeFolderLabels(archive => archive.Save(source.Id, null, "Важно", 0x407060, task));
        var other = folderLabels.Options(source.Id, []).Single(item => item.Id != label.Id);
        await Task.Delay(100);
        CheckChipRow(taskLabels);

        labelFilter = label.Id;
        Refresh();
        if (!taskIds.SequenceEqual([first.Id]))
            throw new InvalidOperationException("The label filter did not narrow the task list.");
        MoveTaskToFolder(first.Id, destination.Id);
        if (!folderLabels.HasLabel(task, label.Id) || taskIds.Count != 0)
            throw new InvalidOperationException("Moving the task did not preserve its label.");
        OpenSection(destination.Id);
        OpenTask(first.Id);
        if (!taskLabelsButton.Visible || !taskLabels.Visible || !folderLabelFilter.Visible)
            throw new InvalidOperationException("The moved label is unavailable in the destination folder.");

        OpenSection(source.Id);
        SwitchFolderMode(true);
        var saved = SaveNote(null, NoteDocument.Create(NoteDocument.FolderKey(source.Id)) with { Title = "Заметка с ярлыком" });
        var note = new FolderLabelTarget("note", saved.Document.Id);
        OpenNote(note.Id);
        if (!ChangeFolderLabels(archive => archive.Toggle(label.Id, note, source.Id)) || !noteLabels.Visible)
            throw new InvalidOperationException("The shared folder label did not appear on the note.");
        ChangeFolderLabels(archive => archive.Toggle(other.Id, note, source.Id));
        await Task.Delay(100);
        CheckChipRow(noteLabels);
        var dateChip = noteList.GetRowAtIndex(noteIds.IndexOf(note.Id))?.GetChild()?.GetLastChild();
        if (dateChip is not Gtk.Label || !dateChip.HasCssClass("takt-date-chip") ||
            dateChip.GetPrevSibling()?.GetFirstChild() is not Gtk.Label labelChip || !labelChip.HasCssClass("takt-colored-label"))
            throw new InvalidOperationException("The note list did not show date and label chips.");
        labelChip.GetColor(out var ink);
        if (ink.Red < 0.99 || ink.Green < 0.99 || ink.Blue < 0.99)
            throw new InvalidOperationException("The note label chip did not use white text.");
        ChangeFolderLabels(archive => archive.Delete(other.Id));
        labelFilter = label.Id;
        Refresh();
        if (!noteIds.SequenceEqual([note.Id])) throw new InvalidOperationException("The note list did not honor the label filter.");
        if (!MoveNote(note.Id, NoteDocument.FolderKey(destination.Id)) || !folderLabels.HasLabel(note, label.Id))
            throw new InvalidOperationException("Moving the note did not preserve its label.");
        OpenSection(destination.Id);
        OpenNote(note.Id);
        labelFilter = label.Id;
        Refresh();
        OpenNoteLabels();
        await Task.Delay(150);
        var picker = (Adw.AlertDialog)window.GetVisibleDialog()!;
        var check = CheckPickerRow(picker, selected: true);
        ((Gtk.Button)check.GetNextSibling()!).Activate();
        await Task.Delay(300);
        if (window.GetVisibleDialog() is not Adw.AlertDialog confirm || !confirm.HasResponse("delete") ||
            !folderLabels.HasLabel(note, label.Id))
            throw new InvalidOperationException("The trash button did not ask before deleting the shared label.");
        var delete = FindButton(confirm, "Удалить");
        if (delete is null || !delete.Activate())
            throw new InvalidOperationException("The label deletion could not be confirmed.");
        await Task.Delay(300);
        if (!folderLabels.IsEmpty || labelFilter is not null || noteLabels.Visible)
            throw new InvalidOperationException("Deleting a label did not remove its assignments and filter.");
        picker.Close();

        OpenSection("inbox");
        foreach (var id in new[] { first.Id, second.Id }) Apply(TaskRules.DeleteTask(library, library.Tasks.Single(task => task.Id == id)));
        DeleteFolder(library.Folders.Single(folder => folder.Id == source.Id));
        DeleteFolder(library.Folders.Single(folder => folder.Id == destination.Id));
        for (int attempt = 0; listPages.TransitionRunning && attempt < 20; attempt++) await Task.Delay(25);
        if (listPages.TransitionRunning)
            throw new InvalidOperationException("The task list did not finish its transition after the label check.");
        Console.WriteLine("GTK checked label creation, task and note assignments, filtering, moving cards, and deletion.");

        static Gtk.CheckButton CheckPickerRow(Adw.AlertDialog picker, bool selected)
        {
            var scroll = (Gtk.ScrolledWindow)picker.ExtraChild!.GetFirstChild()!;
            var rows = scroll.GetChild() is Gtk.Viewport viewport ? viewport.GetChild() : scroll.GetChild();
            if (rows?.GetFirstChild()?.GetFirstChild() is not Gtk.CheckButton check || check.Active != selected ||
                check.GetNextSibling() is not Gtk.Button { IconName: "user-trash-symbolic" })
                throw new InvalidOperationException("The label row should have selection on the left and deletion on the right.");
            return check;
        }

        static void CheckChipRow(Gtk.FlowBox chips)
        {
            var first = chips.GetFirstChild()!;
            if (first.GetNextSibling() is not { } second ||
                !second.TranslateCoordinates(first, 0, 0, out var x, out var y) || x <= 0 || Math.Abs(y) > 1)
                throw new InvalidOperationException("The selected chips did not appear side by side.");
        }

        static Gtk.Button? FindButton(Gtk.Widget parent, string label)
        {
            for (var child = parent.GetFirstChild(); child is not null; child = child.GetNextSibling())
            {
                if (child is Gtk.Button button && button.Label == label) return button;
                if (FindButton(child, label) is { } nested) return nested;
            }
            return null;
        }
    }
}
