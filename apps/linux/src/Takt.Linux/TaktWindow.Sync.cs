using Takt.Core.Models;
using Takt.Core.Sync;

internal sealed partial class TaktWindow
{
    private static readonly HttpClient SyncHttp = ApiClient.CreateHttpClient();
    private readonly CloudSync cloud;
    private readonly LinuxCredentialVault credentialVault;
    private readonly Gtk.Image syncStatusIcon = Gtk.Image.New();
    private readonly Gtk.Label syncStatus = Gtk.Label.New("");
    private readonly Gtk.Button syncStatusButton = Gtk.Button.New();
    private Adw.AlertDialog? syncDetailsDialog;
    private Gtk.Label? syncDetailsLabel;
    private Gtk.Button? retrySyncButton;
    private CancellationTokenSource? activeSync;
    private uint scheduledSync;
    private uint periodicSync;
    private bool accountDialogOpen;
    private bool accountBusy;
    private bool closeAfterSync;
    private bool needsSignIn;
    private bool synchronized;
    private string? syncMessage;

    private (CloudSync, LinuxCredentialVault) CreateCloudSync(Adw.Application app)
    {
        var vault = new LinuxCredentialVault(store.DeviceIdAsync().GetAwaiter().GetResult(), app.GetApplicationId()!);
        return (new CloudSync(store, new ApiClient(SyncHttp), vault, notesAvailable ? noteStore : null,
            deviceName: Environment.MachineName + " (Linux)") { FolderLabelsEnabled = true }, vault);
    }

    private Gtk.Widget CreateSyncStatus()
    {
        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 7);
        footer.AddCssClass("sidebar-status");
        syncStatusIcon.SetPixelSize(14);
        syncStatus.SetXalign(0);
        syncStatus.SetEllipsize(Pango.EllipsizeMode.End);
        syncStatus.Hexpand = true;
        footer.Append(syncStatusIcon);
        footer.Append(syncStatus);
        syncStatusButton.AddCssClass("flat");
        syncStatusButton.AddCssClass("sidebar-sync-button");
        syncStatusButton.SetChild(footer);
        syncStatusButton.OnClicked += (_, _) => OpenSyncDetails();
        return syncStatusButton;
    }

    private void UpdateSyncStatus()
    {
        int rejected = library.Queue.Count(edit => edit.Error is not null);
        (string label, string icon) status;
        if (library.Profile is null) status = ("Локальная библиотека", "computer-symbolic");
        else if (activeSync is not null) status = ("Синхронизация…", "emblem-synchronizing-symbolic");
        else if (needsSignIn) status = ("Требуется вход", "dialog-warning-symbolic");
        else if (syncMessage is not null) status = ("Ошибка синхронизации", "dialog-warning-symbolic");
        else if (notesState.Error is not null) status = ("Ошибка синхронизации заметок", "dialog-warning-symbolic");
        else if (rejected > 0) status = ($"Отклонено изменений: {rejected}", "dialog-warning-symbolic");
        else if (library.Queue.Count + notesState.Pending > 0) status = ($"Ожидают отправки: {library.Queue.Count + notesState.Pending}", "emblem-synchronizing-symbolic");
        else if (synchronized) status = ("Синхронизировано", "emblem-ok-symbolic");
        else status = ("Ожидание синхронизации", "emblem-synchronizing-symbolic");
        var (label, icon) = status;
        syncStatus.Label_ = label;
        syncStatusButton.TooltipText = "Показать состояние синхронизации";
        syncStatusIcon.SetFromIconName(icon);
        UpdateSyncDetails(label, rejected);
    }

    private void OpenSyncDetails()
    {
        if (syncDetailsDialog is not null || window.GetVisibleDialog() is not null || accountDialogOpen || accountBusy) return;
        var dialog = Adw.AlertDialog.New("Синхронизация", null);
        dialog.AddResponse("close", "Закрыть");
        dialog.SetDefaultResponse("close");
        dialog.SetCloseResponse("close");
        var content = Column(12, 0);
        var details = Gtk.Label.New("");
        details.SetWrap(true);
        details.SetXalign(0);
        details.SetSelectable(true);
        content.Append(details);
        var retry = Gtk.Button.NewWithLabel("Повторить синхронизацию");
        retry.AddCssClass("suggested-action");
        retry.Halign = Gtk.Align.Center;
        retry.OnClicked += async (_, _) => await RunSyncStatusActionAsync(dialog);
        content.Append(retry);
        dialog.ExtraChild = content;
        syncDetailsDialog = dialog;
        syncDetailsLabel = details;
        retrySyncButton = retry;
        dialog.OnClosed += (_, _) =>
        {
            syncDetailsDialog = null;
            syncDetailsLabel = null;
            retrySyncButton = null;
        };
        UpdateSyncStatus();
        dialog.Present(window);
    }

    private void UpdateSyncDetails(string status, int rejected)
    {
        if (syncDetailsDialog is not { } dialog || syncDetailsLabel is not { } details || retrySyncButton is not { } retry)
            return;
        dialog.Body = status;
        details.Label_ = library.Profile is null ? "Данные хранятся на этом устройстве." :
            activeSync is not null ? "Проверяем изменения задач и заметок." :
            syncMessage ?? (notesState.Error is { } error
                ? $"Причина: {error}\n\nЛокальные заметки сохранены."
                : $"Ожидают отправки: задачи — {library.Queue.Count - rejected}, заметки — {notesState.Pending}." +
                  (rejected == 0 ? "" : $"\nОтклонено изменений: {rejected}."));
        retry.Visible = library.Profile is not null;
        retry.Sensitive = activeSync is null && !accountBusy && !taskBackupInProgress;
        retry.Label = needsSignIn ? "Войти повторно…" : "Повторить синхронизацию";
    }

    private async Task RunSyncStatusActionAsync(Adw.AlertDialog dialog)
    {
        if (library.Profile is not { } profile || activeSync is not null) return;
        if (needsSignIn)
        {
            if (dialog.Close()) OpenSignIn(profile);
            return;
        }
        CancelScheduledSync();
        await SynchronizeCloudAsync();
    }

    private async Task CheckSyncDetailsAsync()
    {
        var savedLibrary = library;
        var savedNotes = notesState;
        const string failure = "One note could not be read: The downloaded note failed its SHA-256 check.";
        try
        {
            library = library with { Profile = new Profile("https://example.test", "fixture@example.test", Wire.Id()) };
            notesState = notesState with { Error = failure };
            UpdateSyncStatus();
            syncStatusButton.Activate();
            for (int attempt = 0; syncDetailsDialog is null && attempt < 20; attempt++) await Task.Delay(50);
            if (syncDetailsDialog is not { } dialog || window.GetVisibleDialog() != dialog ||
                syncDetailsLabel?.Label_?.Contains(failure, StringComparison.Ordinal) != true ||
                retrySyncButton is not { Visible: true, Sensitive: true } retry)
                throw new InvalidOperationException("The sync status did not show the note failure and retry action.");

            for (int attempt = 0; !retry.GetMapped() && attempt < 20; attempt++) await Task.Delay(50);
            scheduledSync = GLib.Functions.TimeoutAdd(0, 10000, () => false);
            if (!retry.GrabFocus() || !retry.Activate())
                throw new InvalidOperationException("The retry action could not be activated.");
            for (int attempt = 0; (scheduledSync != 0 || library.Profile is not null) && attempt < 20; attempt++) await Task.Delay(50);
            // This probe has no stored connection, so retry returns to the actual local library without a network request.
            if (scheduledSync != 0 || library.Profile is not null || window.GetVisibleDialog() != dialog)
                throw new InvalidOperationException($"Retry did not update the open dialog (scheduled={scheduledSync != 0}, profile={library.Profile is not null}, dialog={window.GetVisibleDialog() == dialog}).");
        }
        finally
        {
            CancelScheduledSync();
            syncDetailsDialog?.Close();
            library = savedLibrary;
            notesState = savedNotes;
            UpdateSyncStatus();
        }
        await Task.Delay(200);
        Console.WriteLine("GTK sync status checked note error details, immediate retry, and dialog lifecycle.");
    }

    private void StartCloudSync()
    {
        QueueCloudSync();
        periodicSync = GLib.Functions.TimeoutAdd(0, 45000, () =>
        {
            _ = SynchronizeCloudAsync();
            return true;
        });
    }

    private void QueueCloudSync()
    {
        UpdateSyncStatus();
        if (library.Profile is null || needsSignIn || scheduledSync != 0) return;
        scheduledSync = GLib.Functions.TimeoutAdd(0, 1200, () =>
        {
            scheduledSync = 0;
            _ = SynchronizeCloudAsync();
            return false;
        });
    }

    private async Task SynchronizeCloudAsync()
    {
        if (library.Profile is null || needsSignIn || activeSync is not null || accountDialogOpen || accountBusy || taskBackupInProgress || !SaveDraft()) return;
        using var cancellation = new CancellationTokenSource();
        activeSync = cancellation;
        syncMessage = null;
        UpdateSyncStatus();
        try
        {
            await Task.Run(() => cloud.SynchronizeAsync(cancellation.Token));
            synchronized = true;
            if (!closeAfterSync && SaveDraft())
            {
                ReloadNotes();
                ReloadFolderLabels();
                Refresh();
                LoadEditor();
                UpdateVisiblePane();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            needsSignIn = error is ApiException { Status: 401 };
            syncMessage = SyncError(error);
        }
        finally
        {
            activeSync = null;
            if (closeAfterSync) window.Close();
            else UpdateSyncStatus();
        }
    }

    private bool CloseAccountAndSync()
    {
        if (accountDialogOpen || accountBusy || !SaveDraft()) return false;
        if (activeSync is not null)
        {
            closeAfterSync = true;
            activeSync.Cancel();
            return false;
        }
        CancelScheduledSync();
        if (periodicSync != 0) GLib.Functions.SourceRemove(periodicSync);
        return true;
    }

    private void CancelScheduledSync()
    {
        if (scheduledSync == 0) return;
        GLib.Functions.SourceRemove(scheduledSync);
        scheduledSync = 0;
    }

    private void OpenSignIn(Profile? profile)
    {
        if (accountDialogOpen || accountBusy || taskBackupInProgress || !SaveDraft()) return;
        accountDialogOpen = true;
        UpdateSyncStatus();
        bool canCopyLocal = library.Workspace == "local" && library.Live.Any(entity => entity.Type is "task" or "folder");
        var account = new TaktAccountDialog(cloud, profile, canCopyLocal, connected =>
        {
            accountDialogOpen = false;
            if (connected)
            {
                ResetAfterAccountChange();
                if (pages.VisibleChildName == "welcome") FinishWelcome();
                QueueCloudSync();
            }
            else UpdateSyncStatus();
        });
        account.Present(window);
    }

    private async Task SignOutAsync(Profile profile)
    {
        accountBusy = true;
        window.Sensitive = false;
        try
        {
            await Task.Run(async () =>
            {
                try { await cloud.LogoutAsync(); }
                finally { credentialVault.Forget(profile.Workspace); }
            });
        }
        catch (Exception error) { ShowTaskBackupMessage("Завершение сеанса", SyncError(error)); }
        finally
        {
            accountBusy = false;
            window.Sensitive = true;
            ResetAfterAccountChange();
        }
    }

    private void ResetAfterAccountChange()
    {
        needsSignIn = false;
        synchronized = false;
        syncMessage = null;
        section = "inbox";
        selectedTask = null;
        selectedNote = null;
        labelFilter = null;
        SetNotesMode(false);
        editing = false;
        ResetCompletedPanel();
        UpdateVisiblePane();
        notesLoaded = false;
        Refresh();
        LoadEditor();
    }

    internal static string SyncError(Exception error) => error switch
    {
        ApiException { Code: "invalid_credentials" } => "Проверьте почту и пароль.",
        ApiException { Code: "email_not_verified" } => "Подтвердите адрес почты перед входом.",
        ApiException { Code: "invalid_code" } => "Код неверный или устарел. Проверьте его или запросите новый.",
        ApiException { Code: "invalid_password" } => "Пароль должен содержать от 12 до 128 символов.",
        ApiException { Code: "registration_closed" } => "Сервер пока не принимает регистрацию для этой почты.",
        ApiException { Code: "library_not_initialized" } => "У аккаунта ещё нет облачной библиотеки. Включите её создание при входе.",
        ApiException { Code: "incompatible_protocol" } => "Версия сервера несовместима с этим клиентом.",
        ApiException { Status: 401 } => "Войдите снова, чтобы возобновить синхронизацию.",
        ApiException { RetryAfter: > 0 } retry => $"Сервер просит повторить через {retry.RetryAfter} с.",
        ApiException response => $"Сервер вернул ошибку HTTP {response.Status}.",
        HttpRequestException or OperationCanceledException => "Сервер недоступен. Изменения сохранены на устройстве.",
        ArgumentException => "Укажите HTTPS-адрес сервера без пути.",
        InvalidOperationException => error.Message,
        _ => "Не удалось синхронизировать данные с сервером."
    };
}
