using Takt.Core.Models;

internal sealed partial class TaktWindow
{
    private void OpenSettings()
    {
        if (window.GetVisibleDialog() is not null || accountDialogOpen || accountBusy || taskBackupInProgress || !SaveDraft()) return;

        var dialog = Adw.PreferencesDialog.New();
        dialog.Title = "Настройки";
        dialog.ContentWidth = 540;
        var page = Adw.PreferencesPage.New();
        var account = Adw.PreferencesGroup.New();
        account.Title = "Аккаунт";
        var backup = Adw.PreferencesGroup.New();
        backup.Title = "Резервная копия";
        Func<Task>? afterClose = null;

        void AddAction(Adw.PreferencesGroup group, string title, string buttonText, Func<Task> action,
            string? subtitle = null, bool enabled = true, bool destructive = false)
        {
            var row = Adw.ActionRow.New();
            row.Title = title;
            if (subtitle is not null) row.Subtitle = subtitle;
            var button = Gtk.Button.NewWithLabel(buttonText);
            button.Valign = Gtk.Align.Center;
            button.Sensitive = enabled;
            if (destructive) button.AddCssClass("destructive-action");
            button.OnClicked += (_, _) =>
            {
                afterClose = action;
                if (!dialog.Close()) afterClose = null;
            };
            row.AddSuffix(button);
            row.SetActivatableWidget(button);
            group.Add(row);
        }

        var profile = library.Profile;
        AddAction(account, profile is null ? "Локальная библиотека" : "Облачная библиотека",
            profile is null ? "Войти…" : "Войти повторно…", () =>
            {
                OpenSignIn(profile);
                return Task.CompletedTask;
            }, profile?.Email);
        if (profile is not null)
            AddAction(account, "Завершить сеанс", "Выйти…", () =>
            {
                ConfirmSignOut(profile);
                return Task.CompletedTask;
            }, destructive: true);
        AddAction(account, "Приветствие", "Показать", () =>
        {
            ShowWelcome();
            return Task.CompletedTask;
        });

        AddAction(backup, "Экспорт задач", "Сохранить…", () => RunBackupAsync(importing: false), "Сохранить задачи, папки и подзадачи в файл JSON.");
        AddAction(backup, "Импорт задач", "Открыть…", () => RunBackupAsync(importing: true),
            profile is null ? "Добавить задачи из резервной копии Takt." : "Для импорта откройте локальную библиотеку.",
            enabled: profile is null);
        AddAction(backup, "Экспорт заметок", "Сохранить…", () => RunBackupAsync(importing: false, forNotes: true),
            "Сохранить заметки с форматированием и изображениями в файл JSON.", enabled: notesAvailable);
        AddAction(backup, "Импорт заметок", "Открыть…", () => RunBackupAsync(importing: true, forNotes: true),
            profile is null ? "Добавить копии заметок из файла Takt." : "Для импорта откройте локальную библиотеку.",
            enabled: notesAvailable && profile is null);

        page.Add(account);
        page.Add(backup);
        dialog.Add(page);
        dialog.OnClosed += async (_, _) =>
        {
            if (afterClose is not null) await afterClose();
        };
        dialog.Present(window);
    }

    private void ConfirmSignOut(Profile profile)
    {
        accountDialogOpen = true;
        var dialog = Adw.MessageDialog.New(window, "Выйти из аккаунта?", "После выхода откроется локальная библиотека.");
        dialog.Modal = true;
        dialog.AddResponse("cancel", "Отмена");
        dialog.AddResponse("logout", "Выйти");
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseAppearance("logout", Adw.ResponseAppearance.Destructive);
        dialog.OnResponse += async (_, response) =>
        {
            accountDialogOpen = false;
            if (response.Response == "logout") await SignOutAsync(profile);
        };
        dialog.Present();
    }

    private async Task CheckSettingsAsync()
    {
        await Task.Delay(150);
        if (sidebarActions.GetLastChild() is not Gtk.Button { IconName: "emblem-system-symbolic" } gear ||
            gear.GetPrevSibling() != folderLabelManager ||
            folderLabelManager.GetPrevSibling() is not Gtk.Button { IconName: "folder-new-symbolic" } ||
            !gear.TranslateCoordinates(sidebarHeader, gear.GetWidth(), 0, out double right, out _) ||
            Math.Abs(sidebarHeader.GetWidth() - right) > 24 || !gear.Activate())
            throw new InvalidOperationException("The sidebar actions should be New Folder, Labels and Settings, aligned right.");
        await Task.Delay(350);
        if (window.GetVisibleDialog() is not Adw.PreferencesDialog { Title: "Настройки" } settings || !settings.Close())
            throw new InvalidOperationException("The settings dialog did not open and close.");
        await Task.Delay(180);
        if (window.GetVisibleDialog() is not null || syncStatus.Label_ != "Локальная библиотека")
            throw new InvalidOperationException("Closing settings did not restore the workspace and its sidebar status.");
        Console.WriteLine("GTK settings and the sidebar status checked.");
    }
}
