internal sealed partial class TaktWindow
{
    private static readonly (string Icon, string Color, string Title, string Example)[] WelcomeFeatures =
    [
        ("view-list-symbolic", "tasks", "Задачи и напоминания",
            "Поставьте задаче «Отправить отчёт» срок на 17:00 и получите напоминание."),
        ("document-edit-symbolic", "notes", "Заметки",
            "Откройте свою папку и выберите «Заметки», чтобы сохранить идеи и списки."),
        ("x-office-calendar-symbolic", "calendar", "События календаря",
            "Добавьте «Встречу с командой» на завтра с 11:00 до 11:30."),
        ("mail-message-new-symbolic", "assistant", "ИИ-помощник",
            "Попросите помощника сократить описание задачи и проверьте правку перед сохранением.")
    ];

    private readonly string welcomePath;
    private readonly Gtk.Stack pages = Gtk.Stack.New();
    private readonly Gtk.Stack welcomeCards = Gtk.Stack.New();
    private readonly Gtk.Box welcomeActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
    private readonly Gtk.Button welcomeLocal = Gtk.Button.NewWithLabel("Продолжить на этом компьютере");
    private readonly Gtk.Button welcomeSync = Gtk.Button.NewWithLabel("Подключить синхронизацию");
    private readonly Gtk.Label welcomeStorageTitle = Gtk.Label.New("Где хранить задачи");
    private readonly Gtk.Label welcomeStorageDetail = Gtk.Label.New("Синхронизацию можно включить позже в настройках.");

    private Gtk.Widget CreateWelcomePage()
    {
        pages.Hhomogeneous = pages.Vhomogeneous = false;
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddCssClass("takt-welcome");
        var header = Adw.HeaderBar.New();
        header.AddCssClass("flat");
        toolbar.AddTopBar(header);

        var content = Column(24, 26);
        var intro = Column(7, 0);
        intro.Append(WelcomeLabel("Добро пожаловать в Takt", "welcome-title", centered: true));
        intro.Append(WelcomeLabel("Планируйте день в своём ритме", "dim-label", centered: true));
        content.Append(intro);

        welcomeCards.Hhomogeneous = welcomeCards.Vhomogeneous = false;
        welcomeCards.AddNamed(CreateWelcomeCards(columns: 2), "columns");
        welcomeCards.AddNamed(CreateWelcomeCards(columns: 1), "compact");
        content.Append(welcomeCards);
        content.Append(Gtk.Separator.New(Gtk.Orientation.Horizontal));

        welcomeStorageTitle.AddCssClass("heading");
        welcomeStorageDetail.AddCssClass("dim-label");
        welcomeStorageDetail.Wrap = true;
        welcomeStorageDetail.WrapMode = Pango.WrapMode.WordChar;
        welcomeStorageDetail.Justify = Gtk.Justification.Center;
        var storage = Column(10, 0);
        storage.Append(welcomeStorageTitle);
        storage.Append(welcomeStorageDetail);
        welcomeActions.Halign = Gtk.Align.Center;
        welcomeLocal.AddCssClass("suggested-action");
        welcomeLocal.AddCssClass("takt-primary");
        welcomeLocal.OnClicked += (_, _) => FinishWelcome();
        welcomeSync.OnClicked += (_, _) => OpenSignIn(null);
        welcomeActions.Append(welcomeLocal);
        welcomeActions.Append(welcomeSync);
        storage.Append(welcomeActions);
        content.Append(storage);

        var clamp = Adw.Clamp.New();
        clamp.MaximumSize = 820;
        clamp.Valign = Gtk.Align.Center;
        clamp.SetChild(content);
        toolbar.SetContent(Scroll(clamp));
        return toolbar;
    }

    private static Gtk.Grid CreateWelcomeCards(int columns)
    {
        var grid = Gtk.Grid.New();
        grid.ColumnHomogeneous = true;
        grid.ColumnSpacing = grid.RowSpacing = 14;
        for (int index = 0; index < WelcomeFeatures.Length; index++)
        {
            var feature = WelcomeFeatures[index];
            var surface = Column(8, 0);
            surface.AddCssClass("welcome-card");
            var tile = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
            tile.Halign = Gtk.Align.Start;
            tile.AddCssClass("welcome-feature-icon");
            tile.AddCssClass(feature.Color);
            var icon = Gtk.Image.NewFromIconName(feature.Icon);
            icon.SetPixelSize(23);
            icon.Hexpand = true;
            icon.Halign = Gtk.Align.Center;
            icon.Valign = Gtk.Align.Center;
            tile.Append(icon);
            surface.Append(tile);
            surface.Append(WelcomeLabel(feature.Title, "heading"));
            surface.Append(WelcomeLabel(feature.Example, "dim-label"));
            grid.Attach(surface, index % columns, index / columns, 1, 1);
        }
        return grid;
    }

    private static Gtk.Label WelcomeLabel(string text, string style, bool centered = false)
    {
        var label = Gtk.Label.New(text);
        label.Wrap = true;
        label.SetXalign(centered ? 0.5f : 0);
        if (centered) label.Justify = Gtk.Justification.Center;
        label.AddCssClass(style);
        return label;
    }

    private void ShowWelcome()
    {
        UpdateWelcomeActions();
        pages.VisibleChildName = "welcome";
        window.SetDefaultWidget(welcomeLocal);
        welcomeLocal.GrabFocus();
    }

    private void UpdateWelcomeActions()
    {
        bool connected = library.Profile is not null;
        welcomeStorageTitle.Label_ = connected ? "Синхронизация подключена" : "Где хранить задачи";
        welcomeStorageDetail.Label_ = library.Profile?.Email ?? "Синхронизацию можно включить позже в настройках.";
        welcomeLocal.Label = connected ? "Продолжить" : "Продолжить на этом компьютере";
        welcomeSync.Visible = !connected;
    }

    private void FinishWelcome()
    {
        try { File.WriteAllText(welcomePath, ""); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(error.Message);
            ShowTaskBackupMessage("Не удалось сохранить выбор", "При следующем запуске Takt снова покажет приветствие.");
        }
        window.SetDefaultWidget(null);
        pages.VisibleChildName = "workspace";
    }

    private async Task CheckWelcomeAsync()
    {
        if (pages.VisibleChildName != "welcome" || File.Exists(welcomePath))
            throw new InvalidOperationException("The welcome page did not open on first launch.");
        await CheckResizeAsync(420, Layout.Narrow, height: 480);
        if (welcomeCards.VisibleChildName != "compact" || welcomeActions.GetOrientation() != Gtk.Orientation.Vertical)
            throw new InvalidOperationException("The welcome page did not adapt to the narrow window.");
        await CheckResizeAsync(1100, Layout.Wide);
        if (welcomeCards.VisibleChildName != "columns")
            throw new InvalidOperationException("The welcome page did not restore its two-column layout.");
        OpenSignIn(null);
        await Task.Delay(180);
        if (window.GetVisibleDialog() is not { } account || !account.Close())
            throw new InvalidOperationException("The welcome account dialog did not open and close.");
        await Task.Delay(180);
        if (accountDialogOpen || pages.VisibleChildName != "welcome")
            throw new InvalidOperationException("Closing sign-in did not return to the welcome page.");
        FinishWelcome();
        if (pages.VisibleChildName != "workspace" || !File.Exists(welcomePath))
            throw new InvalidOperationException("Continuing locally did not open the workspace and save the choice.");
        Console.WriteLine("GTK welcome, account dialog, cancellation and local continuation checked.");
    }
}
