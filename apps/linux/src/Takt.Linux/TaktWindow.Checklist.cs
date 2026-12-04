using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private readonly Gtk.Box checklistItems = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
    private readonly Gtk.Expander checklist = Gtk.Expander.New("Подзадачи");

    private Gtk.Widget CreateChecklist()
    {
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        var items = Scroll(checklistItems);
        items.SetPropagateNaturalHeight(true);
        items.SetMaxContentHeight(135);
        content.Append(items);
        var add = Gtk.Button.NewWithLabel("Добавить подзадачу…");
        add.OnClicked += (_, _) => EditChecklistItem(null);
        content.Append(add);
        checklist.SetChild(content);
        return checklist;
    }

    private void LoadChecklist(Entity? task)
    {
        for (var child = checklistItems.GetFirstChild(); child is not null; child = checklistItems.GetFirstChild())
            checklistItems.Remove(child);
        if (task is null) return;

        var items = library.Items(task.Id).ToArray();
        checklist.Label = $"Подзадачи · {items.Count(item => item.Flag("isCompleted"))}/{items.Length}";
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index];
            var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
            string name = item.Text("title") ?? "Подзадача";
            var completed = Gtk.CheckButton.New();
            completed.Active = item.Flag("isCompleted");
            completed.TooltipText = name;
            completed.OnToggled += (_, _) =>
                ApplyChecklistEdits(task.Id, [TaskRules.Update(item, "isCompleted", Wire.Value(completed.Active))]);
            row.Append(completed);

            var edit = Gtk.Button.New();
            var label = Gtk.Label.New(name);
            label.SetXalign(0);
            label.SetEllipsize(Pango.EllipsizeMode.End);
            label.SetMaxWidthChars(24);
            edit.SetChild(label);
            edit.Hexpand = true;
            edit.TooltipText = name;
            edit.OnClicked += (_, _) => EditChecklistItem(item);
            row.Append(edit);
            if (index > 0)
                row.Append(ChecklistOrderButton(task.Id, items, index, index - 1, "go-up-symbolic", "Переместить выше"));
            if (index < items.Length - 1)
                row.Append(ChecklistOrderButton(task.Id, items, index, index + 1, "go-down-symbolic", "Переместить ниже"));
            checklistItems.Append(row);
        }
    }

    private Gtk.Button ChecklistOrderButton(string taskId, Entity[] items, int index, int destination, string icon, string tooltip)
    {
        var button = Gtk.Button.NewFromIconName(icon);
        button.TooltipText = tooltip;
        button.OnClicked += (_, _) => ReorderChecklist(taskId, items, index, destination);
        return button;
    }

    private void ReorderChecklist(string taskId, Entity[] items, int index, int destination)
    {
        var ordered = (Entity[])items.Clone();
        (ordered[index], ordered[destination]) = (ordered[destination], ordered[index]);
        ApplyChecklistEdits(taskId, ordered.Select((item, order) => (item, order))
            .Where(pair => pair.item.Number("sortOrder") != pair.order)
            .Select(pair => TaskRules.Update(pair.item, "sortOrder", Wire.Value(pair.order))).ToArray());
    }

    private void EditChecklistItem(Entity? item)
    {
        if (CurrentTask is not { } task || !SaveDraft()) return;
        bool creating = item is null;
        var dialog = Adw.MessageDialog.New(window, creating ? "Добавить подзадачу" : "Изменить подзадачу", "Введите название.");
        dialog.Modal = true;
        var entry = Gtk.Entry.New();
        entry.SetText(item?.Text("title") ?? "");
        entry.ActivatesDefault = true;
        dialog.ExtraChild = entry;
        dialog.AddResponse("cancel", "Отмена");
        if (!creating)
        {
            dialog.AddResponse("delete", "Удалить");
            dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        }
        dialog.AddResponse("save", creating ? "Добавить" : "Сохранить");
        dialog.SetDefaultResponse("save");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseAppearance("save", Adw.ResponseAppearance.Suggested);
        dialog.SetResponseEnabled("save", !string.IsNullOrWhiteSpace(entry.GetText()));
        entry.OnChanged += (_, _) => dialog.SetResponseEnabled("save", !string.IsNullOrWhiteSpace(entry.GetText()));
        dialog.OnResponse += (_, response) =>
        {
            if (response.Response == "delete" && item is not null)
                ApplyChecklistEdits(task.Id, [new Edit(item.Id, item.Type, "delete")]);
            if (response.Response != "save") return;
            try
            {
                string name = entry.GetText().Trim();
                Edit mutation = item is null
                    ? TaskRules.CreateItem(task.Id, name, checked(library.Items(task.Id).Select(current => current.Number("sortOrder")).DefaultIfEmpty(-1).Max() + 1))
                    : TaskRules.Update(item, "title", Wire.Value(name));
                ApplyChecklistEdits(task.Id, [mutation]);
            }
            catch (Exception error) { ShowError(error); }
        };
        checklist.Expanded = true;
        dialog.Present();
        entry.GrabFocus();
    }

    private void ApplyChecklistEdits(string taskId, IReadOnlyList<Edit> edits)
    {
        if (CurrentTask?.Id != taskId || !SaveDraft())
        {
            LoadChecklist(CurrentTask);
            return;
        }
        try
        {
            Apply(edits);
            Refresh();
        }
        catch (Exception error) { ShowError(error); }
        LoadChecklist(CurrentTask);
    }
}
