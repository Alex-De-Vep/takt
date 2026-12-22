using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private readonly Gtk.Box completedSection = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.Button completedGroup = Gtk.Button.New();
    private readonly Adw.ButtonContent completedDisclosure = Adw.ButtonContent.New();
    private readonly Gtk.Revealer completedRevealer = Gtk.Revealer.New();
    private readonly Gtk.Label completedTitle = Gtk.Label.New("");
    private readonly Gtk.ScrolledWindow completedScroll = Gtk.ScrolledWindow.New();
    private readonly Gtk.ListBox completedList = Gtk.ListBox.New();
    private readonly List<string> completedTaskIds = [];
    private bool showCompleted;
    private bool hideCompletedSearchResults;

    private Gtk.Widget CreateCompletedSection()
    {
        completedDisclosure.IconName = "pan-up-symbolic";
        completedGroup.SetChild(completedDisclosure);
        completedGroup.AddCssClass("flat");
        completedGroup.TooltipText = "Показать выполненные задачи";
        completedGroup.OnClicked += (_, _) => SetCompletedPanel(open: true);

        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        completedTitle.AddCssClass("heading");
        completedTitle.SetXalign(0);
        completedTitle.Hexpand = true;
        completedTitle.MarginStart = 8;
        var close = Gtk.Button.NewWithLabel("Закрыть");
        close.AddCssClass("flat");
        close.TooltipText = "Свернуть выполненные задачи";
        close.OnClicked += (_, _) => SetCompletedPanel(open: false);
        header.Append(completedTitle);
        header.Append(close);

        ConnectTaskList(completedList, completedTaskIds);
        completedScroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        completedScroll.PropagateNaturalHeight = true;
        completedScroll.SetChild(completedList);
        var panel = Column(4, 0);
        panel.AddCssClass("takt-completed-panel");
        panel.Append(header);
        panel.Append(completedScroll);
        completedRevealer.TransitionType = Gtk.RevealerTransitionType.SlideUp;
        completedRevealer.TransitionDuration = 200;
        completedRevealer.SetChild(panel);

        completedSection.Append(completedGroup);
        completedSection.Append(completedRevealer);
        return completedSection;
    }

    private void SetCompletedPanel(bool open)
    {
        if (!SaveDraft()) return;
        showCompleted = open;
        hideCompletedSearchResults = !open;
        Refresh();
    }

    private void ResetCompletedPanel()
    {
        showCompleted = false;
        hideCompletedSearchResults = false;
    }

    private void RefreshTaskLists(IReadOnlyList<Entity> matches, int completedCount, bool isSearching)
    {
        bool hasCompleted = completedCount > 0;
        bool reveal = hasCompleted && (showCompleted || (isSearching && !hideCompletedSearchResults));
        taskList.RemoveAll();
        taskList.SetPlaceholder(emptyState);
        taskIds.Clear();
        // Keep the existing rows during the closing animation, but do not build hidden rows.
        if (reveal || (!completedRevealer.RevealChild && !completedRevealer.ChildRevealed))
        {
            completedList.RemoveAll();
            completedTaskIds.Clear();
        }
        foreach (var task in matches)
        {
            if (task.Completed)
            {
                if (!reveal) continue;
                completedList.Append(TaskRow(task));
                completedTaskIds.Add(task.Id);
            }
            else
            {
                taskList.Append(TaskRow(task));
                taskIds.Add(task.Id);
            }
        }

        string title = $"Выполнено ({completedCount})";
        completedDisclosure.Label = title;
        completedTitle.Label_ = title;
        completedSection.Visible = hasCompleted;
        completedGroup.Visible = hasCompleted && !reveal;
        completedRevealer.RevealChild = reveal;

        emptyState.Title = hasCompleted ? "Активных задач нет" : "Задач пока нет";
        emptyState.Description = hasCompleted
            ? reveal ? "Создайте новую задачу." : "Откройте выполненные задачи или создайте новую."
            : labelFilter is not null ? "Сбросьте фильтр по ярлыку или измените запрос поиска."
            : "Создайте задачу или измените запрос поиска.";
    }
}
