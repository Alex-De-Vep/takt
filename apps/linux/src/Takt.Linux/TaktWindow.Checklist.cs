using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private readonly Gtk.Box checklistItems = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
    private readonly Gtk.Expander checklist = Gtk.Expander.New("Подзадачи");

    private readonly Gtk.Button addChecklistItem = Gtk.Button.NewFromIconName("list-add-symbolic");
    private readonly Dictionary<string, (Gtk.Box Row, Gtk.TextView Title, Gtk.CheckButton Completed)> checklistRows = [];
    private (string Workspace, string? TaskId) checklistOwner;
    private bool loadingChecklist;

    private Gtk.Button CreateChecklistButton()
    {
        var button = Gtk.Button.NewFromIconName("takt-add-subtask-symbolic");
        button.TooltipText = "Добавить подзадачу";
        button.OnClicked += (_, _) => AddChecklistItem();
        return button;
    }

    private Gtk.Widget CreateChecklist()
    {
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        content.Append(checklistItems);
        addChecklistItem.Halign = Gtk.Align.Start;
        addChecklistItem.TooltipText = "Добавить подзадачу";
        addChecklistItem.OnClicked += (_, _) => AddChecklistItem();
        content.Append(addChecklistItem);
        checklist.SetChild(content);
        return checklist;
    }

    private void AddChecklistItem()
    {
        if (CurrentTask is not { } task) return;
        try
        {
            int order = checked(library.Items(task.Id).Select(item => item.Number("sortOrder")).DefaultIfEmpty(-1).Max() + 1);
            var item = TaskRules.CreateItem(task.Id, "Новая подзадача", order);
            if (!ApplyChecklistEdits(task.Id, [item])) return;
            checklist.Expanded = true;
            var editor = checklistRows[item.Id].Title;
            editor.GrabFocus();
            var buffer = editor.GetBuffer();
            buffer.GetBounds(out var start, out var end);
            buffer.SelectRange(end, start);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void LoadChecklist(Entity? task)
    {
        var owner = (library.Workspace, task?.Id);
        var items = task is null ? [] : library.Items(task.Id).ToArray();
        if (checklistOwner != owner)
        {
            foreach (var row in checklistRows.Values) checklistItems.Remove(row.Row);
            checklistRows.Clear();
            checklistOwner = owner;
            checklist.Expanded = items.Length > 0;
        }
        checklist.Visible = items.Length > 0;
        var ids = items.Select(item => item.Id).ToHashSet();
        foreach (var id in checklistRows.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            checklistItems.Remove(checklistRows[id].Row);
            checklistRows.Remove(id);
        }
        checklist.Label = $"Подзадачи · {items.Count(item => item.Flag("isCompleted"))}/{items.Length}";
        loadingChecklist = true;
        try
        {
            Gtk.Widget? previous = null;
            foreach (var item in items)
            {
                if (!checklistRows.TryGetValue(item.Id, out var row))
                {
                    row = CreateChecklistRow(task!.Id, item);
                    checklistRows.Add(item.Id, row);
                    checklistItems.Append(row.Row);
                }
                if (row.Row.GetPrevSibling() != previous) checklistItems.ReorderChildAfter(row.Row, previous);
                previous = row.Row;
                row.Completed.Active = item.Flag("isCompleted");
                var buffer = row.Title.GetBuffer();
                var text = item.Text("title") ?? "";
                if (!buffer.GetModified() && buffer.Text != text)
                {
                    buffer.SetText(text, -1);
                    buffer.SetModified(false);
                }
            }
        }
        finally { loadingChecklist = false; }
    }

    private (Gtk.Box Row, Gtk.TextView Title, Gtk.CheckButton Completed) CreateChecklistRow(string taskId, Entity item)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        var completed = Gtk.CheckButton.New();
        completed.Valign = Gtk.Align.Center;
        completed.TooltipText = "Выполнение подзадачи";
        completed.OnToggled += (_, _) =>
        {
            if (!loadingChecklist)
                ApplyChecklistEdits(taskId, [TaskRules.Update(item, "isCompleted", Wire.Value(completed.Active))]);
        };
        row.Append(completed);

        var editor = Gtk.TextView.New();
        editor.WrapMode = Gtk.WrapMode.WordChar;
        editor.AcceptsTab = false;
        editor.Hexpand = true;
        editor.TooltipText = "Название подзадачи";
        editor.AddCssClass("takt-text-field");
        editor.SetLeftMargin(8);
        editor.SetRightMargin(8);
        editor.SetTopMargin(6);
        editor.SetBottomMargin(6);
        editor.GetBuffer().OnChanged += (_, _) => { if (!loadingChecklist) QueueSave(); };
        row.Append(editor);

        var delete = Gtk.Button.NewFromIconName("user-trash-symbolic");
        delete.Valign = Gtk.Align.Start;
        delete.AddCssClass("flat");
        delete.TooltipText = "Удалить подзадачу";
        delete.OnClicked += (_, _) => ApplyChecklistEdits(taskId, [new Edit(item.Id, item.Type, "delete")]);
        row.Append(delete);
        return (row, editor, completed);
    }

    private bool ApplyChecklistEdits(string taskId, IReadOnlyList<Edit> edits)
    {
        if (CurrentTask?.Id != taskId || !SaveDraft())
        {
            LoadChecklist(CurrentTask);
            return false;
        }
        try
        {
            Apply(edits);
            Refresh();
            LoadChecklist(CurrentTask);
            return true;
        }
        catch (Exception error) { ShowError(error); LoadChecklist(CurrentTask); return false; }
    }
}
