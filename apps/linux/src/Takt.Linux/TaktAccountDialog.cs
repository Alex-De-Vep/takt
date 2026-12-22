using System.Text;
using Takt.Core.Models;
using Takt.Core.Sync;

internal sealed class TaktAccountDialog
{
    private enum Mode { Login, Register, Verify, Reset, ResetCode, Transfer }

    private readonly CloudSync cloud;
    private readonly Profile? profile;
    private readonly bool canCopyLocal;
    private readonly Adw.Dialog dialog = Adw.Dialog.New();
    private readonly Gtk.Label title = Gtk.Label.New("");
    private readonly Gtk.Entry email = Gtk.Entry.New();
    private readonly Gtk.Entry password = Gtk.Entry.New();
    private readonly Gtk.Entry code = Gtk.Entry.New();
    private readonly Gtk.Entry server = Gtk.Entry.New();
    private readonly Gtk.Expander serverSettings = Gtk.Expander.New("Параметры сервера");
    private readonly Gtk.Label codeInstructions = Gtk.Label.New("Введите восьмизначный код из письма.");
    private readonly Gtk.Label passwordInstructions = Gtk.Label.New("От 12 до 128 символов.");
    private readonly Gtk.Label error = Gtk.Label.New("");
    private readonly Gtk.Label retry = Gtk.Label.New("");
    private readonly Gtk.Button submit = Gtk.Button.New();
    private readonly Gtk.Button resend = Gtk.Button.NewWithLabel("Отправить код снова");
    private readonly Gtk.Button register = Gtk.Button.NewWithLabel("Создать аккаунт");
    private readonly Gtk.Button reset = Gtk.Button.NewWithLabel("Забыли пароль?");
    private readonly Gtk.Button back = Gtk.Button.NewWithLabel("Вернуться ко входу");
    private readonly Gtk.Button cancel = Gtk.Button.NewWithLabel("Отмена");
    private readonly Gtk.Box form = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
    private readonly Gtk.Box transfer = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
    private readonly Gtk.Label transferEmail = Gtk.Label.New("");
    private readonly Gtk.Button noTransfer = Gtk.Button.NewWithLabel("Войти без переноса");
    private readonly Gtk.Button copyTasks = Gtk.Button.NewWithLabel("Перенести задачи и войти");
    private readonly Gtk.Spinner spinner = Gtk.Spinner.New();
    private Mode mode;
    private bool working;
    private bool connected;
    private bool? copyLocal;
    private string? challenge;
    private string? pendingPassword;
    private DateTimeOffset retryUntil;
    private DateTimeOffset resendAfter;
    private int? attemptsRemaining;
    private uint retryTimer;

    public TaktAccountDialog(CloudSync cloud, Profile? profile, bool canCopyLocal, Action<bool> onClosed)
    {
        this.cloud = cloud;
        this.profile = profile;
        this.canCopyLocal = canCopyLocal;

        title.AddCssClass("title-2");
        title.Wrap = true;
        title.SetXalign(0);
        email.PlaceholderText = "Почта";
        email.InputPurpose = Gtk.InputPurpose.Email;
        email.MaxLength = 254;
        email.SetText(profile?.Email ?? "");
        password.PlaceholderText = "Пароль";
        password.InputPurpose = Gtk.InputPurpose.Password;
        password.Visibility = false;
        password.MaxLength = 256;
        code.PlaceholderText = "Код из письма";
        code.InputPurpose = Gtk.InputPurpose.Digits;
        code.MaxLength = 8;
        server.PlaceholderText = "Адрес сервера HTTPS";
        server.InputPurpose = Gtk.InputPurpose.Url;
        server.MaxLength = 2048;
        server.SetText(profile?.Origin ?? CloudSync.DefaultOrigin);
        server.MarginTop = 6;
        serverSettings.SetChild(server);

        foreach (var label in new[] { codeInstructions, passwordInstructions, error, retry, transferEmail })
        {
            label.Wrap = true;
            label.SetXalign(0);
        }
        codeInstructions.AddCssClass("dim-label");
        passwordInstructions.AddCssClass("dim-label");
        transferEmail.AddCssClass("dim-label");
        error.AddCssClass("error");
        retry.AddCssClass("dim-label");
        submit.AddCssClass("suggested-action");
        submit.AddCssClass("takt-primary");
        noTransfer.AddCssClass("suggested-action");
        noTransfer.AddCssClass("takt-primary");
        foreach (var button in new[] { register, reset, back, resend })
        {
            button.AddCssClass("flat");
            button.Halign = Gtk.Align.Start;
        }

        form.Append(email);
        form.Append(codeInstructions);
        form.Append(password);
        form.Append(passwordInstructions);
        form.Append(code);
        form.Append(serverSettings);
        form.Append(submit);
        form.Append(resend);
        var alternatives = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        alternatives.Append(register);
        alternatives.Append(reset);
        form.Append(alternatives);

        var transferPrompt = Gtk.Label.New("Перенести текущие задачи в этот аккаунт?");
        transferPrompt.Wrap = true;
        transferPrompt.SetXalign(0);
        transfer.Append(transferEmail);
        transfer.Append(transferPrompt);
        transfer.Append(noTransfer);
        transfer.Append(copyTasks);

        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        cancel.Halign = Gtk.Align.End;
        cancel.Hexpand = true;
        footer.Append(spinner);
        footer.Append(cancel);
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        content.AddCssClass("takt-account");
        content.MarginStart = content.MarginEnd = 24;
        content.MarginTop = content.MarginBottom = 20;
        content.Append(title);
        content.Append(form);
        content.Append(transfer);
        content.Append(error);
        content.Append(retry);
        content.Append(back);
        content.Append(Gtk.Separator.New(Gtk.Orientation.Horizontal));
        content.Append(footer);
        var scroll = Gtk.ScrolledWindow.New();
        scroll.PropagateNaturalHeight = true;
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetChild(content);
        dialog.Title = "Аккаунт Takt";
        dialog.ContentWidth = 440;
        dialog.FollowsContentSize = true;
        dialog.SetChild(scroll);
        dialog.OnClosed += (_, _) =>
        {
            password.SetText("");
            pendingPassword = null;
            if (retryTimer != 0) GLib.Functions.SourceRemove(retryTimer);
            onClosed(connected);
        };

        foreach (var entry in new[] { email, password, code, server })
        {
            entry.OnChanged += (_, _) => UpdateActions();
            entry.OnActivate += (_, _) => { if (submit.Sensitive) submit.Activate(); };
        }
        // A transfer choice applies only to the account entered when it was made.
        email.OnChanged += (_, _) => ResetAccountChoice();
        server.OnChanged += (_, _) => ResetAccountChoice();
        submit.OnClicked += async (_, _) => await RunAsync(SubmitAsync);
        resend.OnClicked += async (_, _) => await RunAsync(() => SendCodeAsync(resendCode: true));
        register.OnClicked += (_, _) => MoveTo(Mode.Register);
        reset.OnClicked += (_, _) => MoveTo(Mode.Reset);
        back.OnClicked += (_, _) =>
        {
            challenge = pendingPassword = null;
            copyLocal = null;
            MoveTo(Mode.Login);
        };
        cancel.OnClicked += (_, _) => dialog.Close();
        noTransfer.OnClicked += async (_, _) => await RunAsync(() => TransferAsync(false));
        copyTasks.OnClicked += async (_, _) => await RunAsync(() => TransferAsync(true));
        MoveTo(Mode.Login);
    }

    public void Present(Gtk.Widget parent)
    {
        dialog.Present(parent);
        FocusForm();
    }

    private void MoveTo(Mode next, string passwordValue = "")
    {
        mode = next;
        attemptsRemaining = null;
        bool confirmCode = mode is Mode.Verify or Mode.ResetCode;
        title.Label_ = mode switch
        {
            Mode.Register => "Создание аккаунта",
            Mode.Verify => "Подтверждение почты",
            Mode.Reset or Mode.ResetCode => "Восстановление пароля",
            Mode.Transfer => "Подключение синхронизации",
            _ => "Вход в аккаунт"
        };
        submit.Label = mode switch
        {
            Mode.Register or Mode.Reset => "Получить код",
            Mode.Verify => "Подтвердить и войти",
            Mode.ResetCode => "Сохранить пароль",
            _ => "Войти"
        };
        transferEmail.Label_ = email.GetText().Trim();
        form.Visible = mode != Mode.Transfer;
        transfer.Visible = mode == Mode.Transfer;
        email.Editable = profile is null && !confirmCode;
        password.Visible = mode != Mode.Reset;
        password.PlaceholderText = mode == Mode.ResetCode ? "Новый пароль" : "Пароль";
        code.Visible = codeInstructions.Visible = resend.Visible = confirmCode;
        passwordInstructions.Visible = mode is Mode.Register or Mode.ResetCode;
        serverSettings.Visible = profile is null && !confirmCode;
        register.Visible = mode == Mode.Login && profile is null;
        reset.Visible = mode == Mode.Login;
        back.Visible = mode != Mode.Login;
        password.SetText(passwordValue);
        code.SetText("");
        SetMessage("");
        dialog.SetDefaultWidget(mode == Mode.Transfer ? noTransfer : submit);
        UpdateActions();
        if (!working) FocusForm();
    }

    private void FocusForm()
    {
        Gtk.Widget target = mode switch
        {
            Mode.Verify or Mode.ResetCode => code,
            Mode.Transfer => noTransfer,
            Mode.Reset => email.Editable ? email : submit,
            _ => email.Editable && email.GetText().Length == 0 ? email : password
        };
        target.GrabFocus();
    }

    private void ResetAccountChoice()
    {
        copyLocal = null;
        attemptsRemaining = null;
        UpdateActions();
    }

    private bool FormIsValid()
    {
        string secret = password.GetText();
        string address = email.GetText().Trim();
        bool validEmail = address.Contains('@') && !address.Any(char.IsWhiteSpace);
        string digits = code.GetText();
        return mode switch
        {
            Mode.Login => validEmail && secret.Length > 0,
            Mode.Register => validEmail && ValidPassword(secret),
            Mode.Reset => validEmail,
            Mode.Verify or Mode.ResetCode => challenge is not null && digits.Length == 8 && digits.All(char.IsAsciiDigit) && ValidPassword(secret),
            _ => false
        };
    }

    private static bool ValidPassword(string password) => password.EnumerateRunes().Count() is >= 12 and <= 128;

    private async Task SubmitAsync()
    {
        if (!FormIsValid()) return;
        if (mode is Mode.Register or Mode.Reset)
        {
            await SendCodeAsync(resendCode: false);
            return;
        }
        string secret = password.GetText();
        if (mode is Mode.Verify or Mode.ResetCode)
        {
            bool resetPassword = mode == Mode.ResetCode;
            var action = resetPassword ? EmailAccountAction.ResetPassword : EmailAccountAction.Verify;
            string origin = server.GetText(), digits = code.GetText(), id = challenge!;
            await Task.Run(() => cloud.ConfirmEmailCodeAsync(origin, id, digits, secret, action));
            challenge = null;
            MoveTo(Mode.Login, resetPassword ? "" : secret);
            if (resetPassword)
            {
                SetMessage("Пароль сохранён. Войдите с новым паролем.", isError: false);
                return;
            }
        }
        if (canCopyLocal && copyLocal is null)
        {
            ApiClient.NormalizeOrigin(server.GetText());
            pendingPassword = secret;
            MoveTo(Mode.Transfer);
            return;
        }
        await ConnectAsync(secret);
    }

    private async Task TransferAsync(bool copy)
    {
        if (pendingPassword is not { } secret) return;
        copyLocal = copy;
        await ConnectAsync(secret);
    }

    private async Task ConnectAsync(string secret)
    {
        string origin = server.GetText(), address = email.GetText().Trim();
        bool copy = copyLocal == true;
        try
        {
            await Task.Run(() => cloud.LoginAsync(origin, address, secret, initializeEmpty: true, copyLocalTasks: copy));
            connected = true;
        }
        catch (ApiException failure) when (failure.Code == "email_not_verified")
        {
            await SendCodeAsync(resendCode: true, unverifiedPassword: secret);
            pendingPassword = null;
        }
    }

    private async Task SendCodeAsync(bool resendCode, string? unverifiedPassword = null)
    {
        bool resetting = mode is Mode.Reset or Mode.ResetCode;
        var action = resetting ? EmailAccountAction.ResetPassword : resendCode ? EmailAccountAction.Verify : EmailAccountAction.Register;
        string origin = server.GetText(), address = email.GetText().Trim();
        string secret = unverifiedPassword ?? password.GetText();
        challenge = await Task.Run(() => cloud.RequestEmailCodeAsync(origin, address, action,
            action == EmailAccountAction.Register ? secret : null));
        resendAfter = DateTimeOffset.UtcNow.AddSeconds(60);
        MoveTo(resetting ? Mode.ResetCode : Mode.Verify, resetting ? "" : secret);
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (working || retryUntil > DateTimeOffset.UtcNow) return;
        Mode submitted = mode;
        var previousFocus = dialog.GetFocus();
        dialog.SetFocus(null);
        working = true;
        attemptsRemaining = null;
        dialog.CanClose = false;
        SetMessage("");
        UpdateActions();
        try { await operation(); }
        catch (ApiException failure)
        {
            if (failure.RetryAfter is > 0 and var delay) retryUntil = DateTimeOffset.UtcNow.AddSeconds(Math.Min(delay, 86400));
            if (failure.Code == "invalid_credentials") attemptsRemaining = failure.AttemptsRemaining;
            if (failure.Code != "rate_limited") SetMessage(TaktWindow.SyncError(failure));
        }
        catch (Exception failure) { SetMessage(TaktWindow.SyncError(failure)); }
        finally
        {
            working = false;
            dialog.CanClose = true;
            if (connected) dialog.Close();
            else
            {
                UpdateActions();
                if (submitted != mode || previousFocus is null || !previousFocus.GrabFocus()) FocusForm();
            }
        }
    }

    private void UpdateActions()
    {
        var now = DateTimeOffset.UtcNow;
        bool retrying = retryUntil > now;
        bool waitingForCode = mode is (Mode.Verify or Mode.ResetCode) && resendAfter > now;
        bool showAttempts = attemptsRemaining is >= 1 and <= 3;
        form.Sensitive = transfer.Sensitive = back.Sensitive = cancel.Sensitive = !working;
        spinner.Visible = spinner.Spinning = working;
        submit.Sensitive = !retrying && FormIsValid();
        noTransfer.Sensitive = copyTasks.Sensitive = !retrying && pendingPassword is not null;
        resend.Sensitive = !retrying && !waitingForCode;
        retry.Label_ = retrying ? Countdown("Повторить через", retryUntil - now)
            : waitingForCode ? Countdown("Новый код через", resendAfter - now)
            : showAttempts ? $"Осталось попыток входа: {attemptsRemaining}" : "";
        retry.Visible = retrying || waitingForCode || showAttempts;
        if ((retrying || waitingForCode) && retryTimer == 0)
            retryTimer = GLib.Functions.TimeoutAdd(0, 1000, () =>
            {
                UpdateActions();
                var tick = DateTimeOffset.UtcNow;
                if (retryUntil > tick || (mode is (Mode.Verify or Mode.ResetCode) && resendAfter > tick)) return true;
                retryTimer = 0;
                return false;
            });
    }

    private static string Countdown(string prefix, TimeSpan remaining)
    {
        int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        return $"{prefix} {seconds / 60:00}:{seconds % 60:00}";
    }

    private void SetMessage(string text, bool isError = true)
    {
        if (isError) error.AddCssClass("error");
        else error.RemoveCssClass("error");
        error.Label_ = text;
        error.Visible = text.Length > 0;
    }
}
