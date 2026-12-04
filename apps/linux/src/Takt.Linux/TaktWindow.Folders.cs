using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private readonly Gtk.Label taskPlacementLabel = Gtk.Label.New("");
    private Gtk.PopoverMenu? folderContextMenu;

    private IEnumerable<Entity> FoldersByName => library.Folders
        .OrderBy(folder => folder.Text("name"), StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(folder => folder.Id, StringComparer.Ordinal);

    private void AppendTaskPlacement(Gtk.Box editor)
    {
        var button = Gtk.Button.New();
        taskPlacementLabel.SetXalign(0);
        taskPlacementLabel.SetEllipsize(Pango.EllipsizeMode.End);
        button.SetChild(taskPlacementLabel);
        button.TooltipText = "Переместить задачу в папку";
        button.OnClicked += (_, _) => PickTaskPlacement();
        editor.Append(button);
    }

    private void UpdateTaskPlacement(Entity? task)
    {
        if (task is null) return;
        string location = library.Location(task);
        string name = Sections.FirstOrDefault(item => item.Id == location).Label ??
            library.Folders.FirstOrDefault(folder => folder.Id == location)?.Text("name") ?? "Папка";
        taskPlacementLabel.Label_ = $"Папка: {name}";
    }

    private void PickTaskPlacement()
    {
        if (!SaveDraft() || CurrentTask is not { } task) return;
        CreateTaskPlacementDialog(task).Dialog.Present();
    }

    private (Adw.MessageDialog Dialog, Gtk.ListBox Choices) CreateTaskPlacementDialog(Entity task)
    {
        string location = library.Location(task);
        var destinations = Sections.Where(item => item.Id is "inbox" or "week" or "month")
            .Concat(FoldersByName.Select(folder => (folder.Id, folder.Text("name") ?? "Папка", "folder-symbolic")))
            .ToList();

        var dialog = Adw.MessageDialog.New(window, "Переместить задачу", "Выберите основную папку задачи.");
        dialog.Modal = true;
        var choices = Gtk.ListBox.New();
        choices.AddCssClass("boxed-list");
        foreach (var (id, name, icon) in destinations)
            choices.Append(TextRow(name, icon, id == location ? "Текущая" : null));
        var scroller = Scroll(choices);
        scroller.SetSizeRequest(-1, 200);
        dialog.ExtraChild = scroller;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("move", "Переместить");
        dialog.SetCloseResponse("cancel");
        dialog.SetDefaultResponse("move");
        dialog.SetResponseAppearance("move", Adw.ResponseAppearance.Suggested);
        dialog.SetResponseEnabled("move", false);

        string destination = location;
        choices.OnRowSelected += (_, e) =>
        {
            destination = e.Row is null ? location : destinations[e.Row.GetIndex()].Id;
            dialog.SetResponseEnabled("move", destination != location);
        };
        choices.SelectRow(choices.GetRowAtIndex(destinations.FindIndex(item => item.Id == location)));
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response == "move" && destination != location) MoveTaskToFolder(task.Id, destination);
        };
        return (dialog, choices);
    }

    private void MoveTaskToFolder(string id, string destination)
    {
        if (CurrentTask?.Id != id || !SaveDraft()) return;
        if (destination is not ("inbox" or "week" or "month") && !library.Folders.Any(folder => folder.Id == destination))
            return;
        try
        {
            Apply(TaskRules.Move(library, [id], destination).ToList());
            if (!library.InSection(section, search.GetText(), LocalDate).Any(task => task.Id == id))
            {
                selectedTask = null;
                editing = false;
            }
            Refresh();
            LoadEditor();
            UpdateVisiblePane();
        }
        catch (Exception error) { ShowError(error); }
    }

    private bool OpenFolderContextMenu(Gtk.ListBoxRow row, Gdk.Rectangle? position = null)
    {
        int index = row.GetIndex();
        if (index < Sections.Length + NoteSections.Length || index >= folderIds.Count) return false;
        string id = folderIds[index];
        CloseFolderContextMenu();

        var entries = Gio.Menu.New();
        entries.Append("Переименовать…", "folder.rename");
        entries.Append("Удалить…", "folder.delete");
        var actions = Gio.SimpleActionGroup.New();
        var rename = Gio.SimpleAction.New("rename", null);
        rename.OnActivate += (_, _) =>
        {
            CloseFolderContextMenu();
            RenameFolder(id);
        };
        actions.AddAction(rename);
        var delete = Gio.SimpleAction.New("delete", null);
        delete.OnActivate += (_, _) =>
        {
            CloseFolderContextMenu();
            ConfirmDeleteFolder(id);
        };
        actions.AddAction(delete);

        var menu = Gtk.PopoverMenu.NewFromModel(entries);
        menu.HasArrow = false;
        menu.InsertActionGroup("folder", actions);
        menu.SetParent(row);
        if (position is { } anchor) menu.SetPointingTo(anchor);
        menu.OnClosed += (_, _) =>
        {
            if (folderContextMenu != menu) return;
            folderContextMenu = null;
            // GTK can close a menu before it dispatches the selected action.
            GLib.Functions.IdleAdd(0, () =>
            {
                if (menu.GetParent() is not null) menu.Unparent();
                return false;
            });
        };
        folderContextMenu = menu;
        menu.Popup();
        return true;
    }

    private void CloseFolderContextMenu()
    {
        if (folderContextMenu is not { } menu) return;
        folderContextMenu = null;
        menu.Popdown();
        menu.Unparent();
    }

    private void RenameFolder(string id)
    {
        if (library.Folders.FirstOrDefault(folder => folder.Id == id) is not { } folder) return;
        string name = folder.Text("name") ?? "";
        var dialog = Adw.MessageDialog.New(window, "Переименовать папку", "Введите новое название папки.");
        dialog.Modal = true;
        var entry = Gtk.Entry.New();
        entry.PlaceholderText = "Название";
        entry.MaxLength = 80;
        entry.ActivatesDefault = true;
        entry.SetText(name);
        dialog.ExtraChild = entry;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("save", "Сохранить");
        dialog.SetCloseResponse("cancel");
        dialog.SetDefaultResponse("save");
        dialog.SetResponseAppearance("save", Adw.ResponseAppearance.Suggested);
        dialog.SetResponseEnabled("save", false);
        entry.OnChanged += (_, _) =>
        {
            string value = entry.GetText().Trim();
            dialog.SetResponseEnabled("save", value.Length > 0 && value != name);
        };
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response == "save") SaveFolderName(folder, entry.GetText());
        };
        dialog.Present();
        entry.GrabFocus();
        entry.SelectRegion(0, -1);
    }

    private void SaveFolderName(Entity folder, string name)
    {
        if (!SaveDraft()) return;
        try
        {
            var renamed = TaskRules.CreateFolder(name, folder.Number("sortOrder"));
            Apply([TaskRules.Update(folder, "name", renamed.Fields!["name"])]);
            Refresh();
            UpdateTaskPlacement(CurrentTask);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ConfirmDeleteFolder(string id)
    {
        if (library.Folders.FirstOrDefault(folder => folder.Id == id) is not { } folder) return;
        string name = folder.Text("name") ?? "Папка";
        var dialog = Adw.MessageDialog.New(window, $"Удалить папку «{name}»?",
            "Задачи переместятся во «Входящие», а заметки останутся в разделе «Все заметки».");
        dialog.Modal = true;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("delete", "Удалить папку");
        dialog.SetCloseResponse("cancel");
        dialog.SetDefaultResponse("cancel");
        dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dialog.OnResponse += (_, e) =>
        {
            if (e.Response == "delete") DeleteFolder(folder);
        };
        dialog.Present();
    }

    private void DeleteFolder(Entity folder)
    {
        if (!SaveDraft()) return;
        try
        {
            Apply(TaskRules.DeleteFolder(library, folder));
            RehomeFolderNotes(folder.Id);
            if (section == folder.Id) OpenSection("inbox");
            else Refresh();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void CheckFolderManagement()
    {
        var empty = folders.GetRowAtIndex(Sections.Length + NoteSections.Length);
        if (folders.GetRowAtIndex(0)?.GetHeader() is not Gtk.Label { Label_: "Задачи" } ||
            empty?.GetHeader() is not Gtk.Label { Label_: "Мои папки" } || empty.GetSelectable())
            throw new InvalidOperationException("The sidebar groups or the empty folder hint are missing.");
        var source = TaskRules.CreateFolder("Исходная папка", 1);
        var destination = TaskRules.CreateFolder("Папка назначения", 0);
        var task = TaskRules.CreateTask("Проверка переноса", source.Id);
        task.Fields!["focusDay"] = Wire.Value("9999-12-31");
        Apply([source, destination, task]);

        Refresh();
        var firstFolder = folders.GetRowAtIndex(Sections.Length + NoteSections.Length);
        if (firstFolder?.GetHeader() is not Gtk.Label { Label_: "Мои папки" } || !firstFolder.GetSelectable())
            throw new InvalidOperationException("The custom folder group does not start at the expected row.");
        ActivateFolderRow(firstFolder);
        if (section != source.Id)
            throw new InvalidOperationException("The sidebar used the stored order instead of sorting folders by name.");
        if (OpenFolderContextMenu(folders.GetRowAtIndex(0)!))
            throw new InvalidOperationException("A system section has a custom-folder context menu.");
        OpenTask(task.Id);
        const string draft = "Черновик перед переносом";
        description.GetBuffer().SetText(draft, -1);
        var picker = CreateTaskPlacementDialog(CurrentTask ?? throw new InvalidOperationException("The task did not open."));
        if (picker.Dialog.GetResponseEnabled("move"))
            throw new InvalidOperationException("The picker lets users move the task to its current folder.");
        picker.Choices.SelectRow(picker.Choices.GetRowAtIndex(4));
        if (!picker.Dialog.GetResponseEnabled("move"))
            throw new InvalidOperationException("The picker did not accept another folder.");
        picker.Dialog.Response("move");
        picker.Dialog.Close();
        var moved = library.Tasks.Single(item => item.Id == task.Id);
        if (selectedTask is not null || library.Location(moved) != destination.Id ||
            moved.Text("description") != draft || !moved.Focused(LocalDate))
            throw new InvalidOperationException("Moving the task did not preserve its draft and focus.");

        var target = folders.GetRowAtIndex(folderIds.IndexOf(destination.Id))!;
        if (!OpenFolderContextMenu(target, new Gdk.Rectangle { X = 16, Y = 12, Width = 1, Height = 1 }) ||
            folderContextMenu is not { } menu || menu.GetMenuModel()?.GetNItems() != 2 || !menu.ActivateAction("folder.rename", null))
            throw new InvalidOperationException("The folder context menu did not offer only rename and delete.");
        var rename = FolderDialog("Переименовать папку");
        ((Gtk.Entry)rename.ExtraChild!).SetText("  Архив  ");
        rename.Response("save");
        rename.Close();
        var folder = library.Folders.Single(item => item.Id == destination.Id);
        if (folderIds[Sections.Length + NoteSections.Length] != folder.Id || folder.Text("name") != "Архив" ||
            library.Folders.Single(item => item.Id == source.Id).Number("sortOrder") != 1 ||
            folder.Number("sortOrder") != 0 || section != source.Id)
            throw new InvalidOperationException("Renaming via the context menu did not sort the correct row independently of stored order.");

        OpenSection(folder.Id);
        if (!OpenFolderContextMenu(folders.GetSelectedRow()!) || folderContextMenu is not { } deleteMenu ||
            !deleteMenu.ActivateAction("folder.delete", null))
            throw new InvalidOperationException("The context menu could not open the delete confirmation.");
        var confirmation = FolderDialog("Удалить папку «Архив»?");
        confirmation.Response("delete");
        confirmation.Close();
        var recovered = library.Tasks.Single(item => item.Id == task.Id);
        if (section != "inbox" || library.Folders.Any(item => item.Id == folder.Id) ||
            library.Location(recovered) != "inbox" || recovered.Text("description") != draft || !recovered.Focused(LocalDate))
            throw new InvalidOperationException("Deleting the folder did not return its task to Inbox.");

        Apply(TaskRules.DeleteTask(library, recovered));
        DeleteFolder(library.Folders.Single(item => item.Id == source.Id));
        Console.WriteLine("GTK workspace checked alphabetical folders, row context actions, and task placement.");

        static Adw.MessageDialog FolderDialog(string heading)
        {
            var windows = Gtk.Window.GetToplevels();
            for (uint index = 0; index < windows.GetNItems(); index++)
                if (windows.GetObject(index) is Adw.MessageDialog dialog && dialog.Heading == heading) return dialog;
            throw new InvalidOperationException("The folder action did not open its dialog.");
        }
    }
}
