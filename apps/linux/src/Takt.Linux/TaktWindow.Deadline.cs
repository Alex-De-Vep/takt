using System.Globalization;
using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private const string DeadlineTimeFormat = "HH:mm";
    private readonly Gtk.Button deadlineButton = Gtk.Button.New();
    private readonly Gtk.Label deadlineLabel = Gtk.Label.New("");

    private Gtk.Widget CreateDeadlineButton()
    {
        var content = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var calendarIcon = Gtk.Image.NewFromIconName("takt-calendar-symbolic");
        calendarIcon.SetPixelSize(20);
        content.Append(calendarIcon);
        deadlineLabel.SetEllipsize(Pango.EllipsizeMode.End);
        content.Append(deadlineLabel);
        deadlineButton.SetChild(content);
        deadlineButton.Halign = Gtk.Align.Start;
        deadlineButton.OnClicked += (_, _) => OpenDeadline();
        return deadlineButton;
    }

    private void LoadDeadline(Entity task)
    {
        string? date = task.Deadline is { } deadline ? FormatDeadline(deadline) : null;
        deadlineLabel.Label_ = date ?? "";
        deadlineLabel.Visible = date is not null;
        deadlineButton.TooltipText = date is null ? "Назначить срок…" : $"Изменить срок — {date}";
    }

    private static string FormatDeadline(Deadline deadline)
    {
        var (date, time) = deadline.LocalParts();
        var formattedDate = date.ToString("d", CultureInfo.CurrentCulture);
        return time is { } value ? $"{formattedDate} · {value.ToString(DeadlineTimeFormat, CultureInfo.InvariantCulture)}" : formattedDate;
    }

    private void OpenDeadline()
    {
        if (!SaveDraft() || CurrentTask is not { } task) return;
        CreateDeadlineDialog(task).Dialog.Present();
    }

    private (Adw.MessageDialog Dialog, Gtk.Calendar Calendar, Gtk.Entry Time) CreateDeadlineDialog(Entity task)
    {
        var original = task.Deadline;
        var (originalDay, originalTime) = original?.LocalParts() ?? (LocalDate, null);
        var workspace = library.Workspace;
        var zone = original is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(original.TimeZoneId);
        string originalText = originalTime?.ToString(DeadlineTimeFormat, CultureInfo.InvariantCulture) ?? "";

        var dialog = Adw.MessageDialog.New(window, "Срок задачи", $"Время в часовом поясе {zone.Id}.");
        dialog.Modal = true;
        var form = Column(8, 0);
        var calendar = Gtk.Calendar.New();
        SelectDeadlineDay(calendar, originalDay);
        form.Append(calendar);

        var dates = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var todayButton = Gtk.Button.NewWithLabel("Сегодня");
        todayButton.OnClicked += (_, _) => SelectDeadlineDay(calendar, LocalDate);
        dates.Append(todayButton);
        var tomorrowButton = Gtk.Button.NewWithLabel("Завтра");
        tomorrowButton.OnClicked += (_, _) => SelectDeadlineDay(calendar, LocalDate.AddDays(1));
        dates.Append(tomorrowButton);
        form.Append(dates);

        var timeLabel = Gtk.Label.New("Время (необязательно)");
        timeLabel.SetXalign(0);
        form.Append(timeLabel);
        var timeEntry = Gtk.Entry.New();
        timeEntry.PlaceholderText = "ЧЧ:ММ";
        timeEntry.TooltipText = "Время в 24-часовом формате. Пустое поле сохраняет только дату.";
        timeEntry.SetText(originalText);
        form.Append(timeEntry);

        var error = Gtk.Label.New("");
        error.AddCssClass("error");
        error.SetXalign(0);
        error.SetWrap(true);
        form.Append(error);
        dialog.ExtraChild = form;

        dialog.AddResponse("cancel", "Отмена");
        if (original is not null) dialog.AddResponse("clear", "Снять срок");
        dialog.AddResponse("save", "Сохранить");
        dialog.SetDefaultResponse("save");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseAppearance("save", Adw.ResponseAppearance.Suggested);

        Deadline? draft = null;
        void ValidateDeadline()
        {
            using var date = calendar.GetDate();
            date.GetYmd(out int year, out int month, out int dayOfMonth);
            var day = new DateOnly(year, month, dayOfMonth);
            string text = timeEntry.GetText().Trim();
            TimeOnly? time = originalTime;
            string message = "";
            draft = null;

            if (text.Length == 0)
                time = null;
            else if (text != originalText)
            {
                if (TimeOnly.TryParseExact(text, DeadlineTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    time = parsed;
                else
                    message = "Введите время в формате ЧЧ:ММ, например 09:30.";
            }

            if (message.Length == 0)
            {
                try
                {
                    // Re-saving the visible date and time must preserve the original instant and zone.
                    draft = original is not null && day == originalDay && time == originalTime
                        ? original
                        : Deadline.FromLocal(day, time, zone);
                }
                catch (ArgumentException)
                {
                    message = "Выберите другое время. При переводе часов некоторые значения пропускаются или повторяются.";
                }
            }

            error.Label_ = message;
            error.Visible = message.Length > 0;
            dialog.SetResponseEnabled("save", draft is not null);
        }

        calendar.OnDaySelected += (_, _) => ValidateDeadline();
        calendar.OnNextMonth += (_, _) => ValidateDeadline();
        calendar.OnPrevMonth += (_, _) => ValidateDeadline();
        calendar.OnNextYear += (_, _) => ValidateDeadline();
        calendar.OnPrevYear += (_, _) => ValidateDeadline();
        timeEntry.OnChanged += (_, _) => ValidateDeadline();
        ValidateDeadline();

        dialog.OnResponse += (_, e) =>
        {
            if (library.Workspace != workspace || CurrentTask?.Id != task.Id) return;
            if (e.Response == "clear")
                UpdateTask(current => TaskRules.Update(current, "deadline", Wire.Null));
            else if (e.Response == "save" && draft is { } deadline && deadline != original)
                UpdateTask(current => TaskRules.Update(current, "deadline", Wire.Value(deadline)));
        };
        return (dialog, calendar, timeEntry);
    }

    private static void SelectDeadlineDay(Gtk.Calendar calendar, DateOnly day)
    {
        using var date = GLib.DateTime.NewUtc(day.Year, day.Month, day.Day, 12, 0, 0)
            ?? throw new ArgumentException("Не удалось выбрать дату срока.", nameof(day));
        calendar.SelectDay(date);
    }

    private void CheckDeadline()
    {
        var task = CurrentTask ?? throw new InvalidOperationException("The deadline check requires an open task.");
        void CheckListDeadline(string? expected)
        {
            var row = taskList.GetRowAtIndex(taskIds.IndexOf(task.Id));
            if (row?.GetChild()?.GetFirstChild() is not Gtk.Box column || column.GetOrientation() != Gtk.Orientation.Vertical ||
                column.GetFirstChild() is not Gtk.Label name || name.Label_ != task.Text("title") ||
                (name.GetNextSibling() as Gtk.Label)?.Label_ != expected)
                throw new InvalidOperationException("The task list did not show the current deadline below the title.");
        }
        if (deadlineLabel.Visible || deadlineButton.GetChild()?.GetFirstChild() is not Gtk.Image ||
            deadlineButton.TooltipText != "Назначить срок…")
            throw new InvalidOperationException("An unscheduled task did not show an icon-only calendar button.");
        var day = new DateOnly(2028, 2, 29);
        var (dialog, calendar, time) = CreateDeadlineDialog(task);
        SelectDeadlineDay(calendar, day);
        time.SetText("24:00");
        if (dialog.GetResponseEnabled("save"))
            throw new InvalidOperationException("An invalid deadline time could be saved.");
        time.SetText("");
        dialog.Response("save");
        dialog.Close();

        var withDate = CurrentTask ?? throw new InvalidOperationException("Saving a deadline lost the open task.");
        if (withDate.Deadline is not { } dateOnly || dateOnly.LocalParts() != (day, (TimeOnly?)null))
            throw new InvalidDataException("The date-only deadline was not saved.");
        if (!deadlineLabel.Visible || deadlineLabel.Label_ != FormatDeadline(dateOnly))
            throw new InvalidOperationException("The saved deadline did not appear next to the calendar icon.");
        CheckListDeadline(FormatDeadline(dateOnly));

        var timed = CreateDeadlineDialog(withDate);
        timed.Time.SetText("15:20");
        timed.Dialog.Response("save");
        timed.Dialog.Close();
        var withTime = CurrentTask ?? throw new InvalidOperationException("Saving a deadline lost the open task.");
        if (withTime.Deadline is not { } deadline || deadline.LocalParts() != (day, new TimeOnly(15, 20)))
            throw new InvalidDataException("The timed deadline was not saved.");
        if (withTime.Placement != task.Placement || withTime.Text("focusDay") != task.Text("focusDay"))
            throw new InvalidDataException("A deadline changed the task's folder or Today status.");
        CheckListDeadline(FormatDeadline(deadline));

        var clear = CreateDeadlineDialog(withTime).Dialog;
        clear.Response("clear");
        clear.Close();
        if (CurrentTask is not { Deadline: null })
            throw new InvalidDataException("The deadline was not removed.");
        CheckListDeadline(null);
    }
}
