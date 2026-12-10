using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Takt.Core.Assistant;
using Takt.Core.Sync;
using Takt.Windows.Controls;
using Takt.Windows.Localization;
using Takt.Windows.Services;
using static Takt.Windows.Localization.LabelExtension;

namespace Takt.Windows;

public sealed partial class MainWindow
{
    private bool settingsOpen;
    private async void Settings_Click(object sender, RoutedEventArgs e) => await Guard(() => ShowSettingsPageAsync("Account"));
    private async void AssistantSettingsRequested(object? sender, EventArgs e) => await Guard(() => ShowSettingsPageAsync("Assistant"));

    private async Task ShowSettingsPageAsync(string initialPage)
    {
        if (settingsOpen) return;
        settingsOpen = true;
        try
        {
            await SaveEditorAsync();
            string page = initialPage;
            while (!closing)
            {
                var dialog = new SettingsDialog(Root.XamlRoot) { RequestedTheme = Root.RequestedTheme };
                var menu = new ListView { SelectionMode = ListViewSelectionMode.Single };
                AutomationProperties.SetAutomationId(menu, "SettingsMenu");
                var panel = new StackPanel { Spacing = 12 };
                var scroll = new ScrollViewer { Content = panel, Padding = new Thickness(4, 0, 8, 8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
                AutomationProperties.SetAutomationId(scroll, "SettingsScroll");
                var sidebar = new ColumnDefinition();
                dialog.Body.ColumnSpacing = 16;
                dialog.Body.ColumnDefinitions.Add(sidebar);
                dialog.Body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                dialog.Body.SizeChanged += (_, e) => sidebar.Width = new GridLength(e.NewSize.Width < 490 ? 115 : 172);
                Grid.SetColumn(scroll, 1);
                dialog.Body.Children.Add(menu);
                dialog.Body.Children.Add(scroll);
                foreach (var tag in new[] { "Account", "Appearance", "Notifications", "Assistant", "Calendar", "Library", "Help" })
                {
                    var item = new ListViewItem { Tag = tag, Content = Get(tag) };
                    AutomationProperties.SetAutomationId(item, "Settings" + tag);
                    menu.Items.Add(item);
                }
                var connection = await store.ConnectionAsync();
                Func<Task>? follow = null;
                bool closeSettings = false;
                void Open(Func<Task> action)
                {
                    follow = action;
                    dialog.Hide();
                }
                async Task ConfigureProvider(ChatProvider provider, SavedChatConnection? saved = null)
                {
                    var destination = await ChatView.ShowProviderSettingsAsync(provider, saved);
                    closeSettings = destination == ProviderSettingsDestination.Close;
                    page = destination == ProviderSettingsDestination.Providers ? "Providers" : "Assistant";
                }
                void Header(string title) => panel.Children.Add(new TextBlock { Text = Get(title), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                void Text(string value) => panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap });
                Button ActionButton(string caption, Action? action, string? id = null, Panel? group = null)
                {
                    var button = new Button { Content = caption, HorizontalAlignment = HorizontalAlignment.Left };
                    if (id is not null) AutomationProperties.SetAutomationId(button, id);
                    if (action is not null) button.Click += (_, _) => action();
                    (group ?? panel).Children.Add(button);
                    return button;
                }
                void Providers()
                {
                    panel.Children.Clear();
                    scroll.ChangeView(null, 0, null, true);
                    Header("Connect AI provider");
                    ActionButton(Get("Back"), () => Draw("Assistant"));
                    var available = ChatView.AvailableProviders.ToArray();
                    if (available.Length == 0) Text(Get("All providers are connected"));
                    foreach (var provider in available)
                    {
                        var choose = ActionButton(Get(provider.Name), () => Open(() => ConfigureProvider(provider)), "ChooseProvider_" + provider.Id);
                        StyleProviderRow(choose, Get(provider.Name), false);
                    }
                }
                void Draw(string sectionKey)
                {
                    page = sectionKey;
                    panel.Children.Clear();
                    scroll.ChangeView(null, 0, null, true);
                    switch (sectionKey)
                    {
                        case "Account":
                            Header("Account and synchronization");
                            Text(connection?.Profile.Email ?? Get("Local library"));
                            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
                            status.SetBinding(TextBlock.TextProperty, new Binding { Source = SyncStatus, Path = new PropertyPath("Text"), Mode = BindingMode.OneWay });
                            panel.Children.Add(status);
                            if (connection is null)
                            {
                                ActionButton(Get("Sign in"), () => Open(() => ShowAccountAsync()), "AccountSignIn");
                                ActionButton(Get("Create account"), () => Open(() => ShowAccountAsync(EmailAccountAction.Register)));
                                ActionButton(Get("Forgot password?"), () => Open(() => ShowAccountAsync(EmailAccountAction.ResetPassword)));
                            }
                            else
                            {
                                var synchronize = ActionButton(Get("Synchronize now"), null, "AccountSync");
                                synchronize.Click += async (_, _) =>
                                {
                                    synchronize.IsEnabled = false;
                                    try { await Guard(SynchronizeAsync); if (page == "Account" && dialog.IsLoaded) Draw("Account"); }
                                    finally { synchronize.IsEnabled = true; }
                                };
                                if (SyncFailureReason() is { Length: > 0 } reason) Text(reason);
                                ActionButton(Get("Sign out"), () => Open(() => ShowAccountAsync(signOut: true)), "AccountSignOut");
                            }
                            break;
                        case "Appearance":
                            Header("Appearance");
                            var theme = SettingsPicker("Theme", ["Default", "Light", "Dark"], [Get("Use system theme"), Get("Light"), Get("Dark")], preferences.Theme);
                            theme.SelectionChanged += (_, _) =>
                            {
                                if (theme.SelectedValue is not string value || !StorePreference(preferences with { Theme = value })) return;
                                ApplyTheme(); dialog.RequestedTheme = Root.RequestedTheme;
                            };
                            panel.Children.Add(theme);
                            var language = SettingsPicker("Language", ["system", "ru", "en"], [Get("Use system language"), "Русский", "English"], preferences.Language);
                            language.SelectionChanged += async (_, _) =>
                            {
                                if (language.SelectedValue is not string value || !StorePreference(preferences with { Language = value })) return;
                                AppLanguage.Apply(value);
                                Root.Language = AppLanguage.Culture.Name;
                                dialog.ReloadLabels();
                                foreach (var item in menu.Items.Cast<ListViewItem>()) item.Content = Get((string)item.Tag);
                                Draw("Appearance");
                                folderSignature = "language";
                                rendering = true;
                                try { ActiveTasks.Clear(); CompletedTasks.Clear(); } finally { rendering = false; }
                                ChatView.RefreshLanguage();
                                NotesView.RefreshLanguage();
                                await Guard(ReloadAsync);
                                if (calendarVisible) await Guard(CalendarView.RefreshAsync);
                            };
                            panel.Children.Add(language);
                            break;
                        case "Notifications":
                            Header("Notifications");
                            AddNotificationSettings(panel);
                            break;
                        case "Providers": Providers(); break;
                        case "Assistant":
                            var heading = new Grid { ColumnSpacing = 8 };
                            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            heading.Children.Add(new TextBlock { Text = Get("AI providers"), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                            var connect = ActionButton(Get("Connect"), () => Draw("Providers"), "ConnectProvider", heading);
                            AutomationProperties.SetName(connect, Get("Connect AI provider"));
                            Grid.SetColumn(connect, 1);
                            connect.IsEnabled = !ChatView.IsBusy;
                            panel.Children.Add(heading);
                            if (ChatView.ProviderFeedback is { } feedback) Text(feedback);
                            foreach (var saved in ChatView.ConnectedProviders)
                            {
                                var provider = ChatProvider.Find(saved.Connection.Provider);
                                var label = Get(provider.Name);
                                if (saved.DisplayName.StartsWith(provider.Name + " · ", StringComparison.Ordinal)) label += saved.DisplayName[provider.Name.Length..];
                                else if (saved.DisplayName != provider.Name) label += " · " + saved.DisplayName;
                                var connected = ActionButton(label, () => Open(() => ConfigureProvider(provider, saved)), "ConnectedProvider_" + saved.Id);
                                StyleProviderRow(connected, label, true);
                                AutomationProperties.SetName(connected, string.Format(Get("Connected provider: {0}"), label));
                                connected.IsEnabled = !ChatView.IsBusy;
                            }
                            if (ChatView.ConnectedProviders.Any())
                            {
                                panel.Children.Add(ChatView.CreateModelSettings());
                            }
                            else Text(Get("Connect a provider to choose models."));
                            break;
                        case "Calendar":
                            Header("Calendar");
                            ActionButton(Get("Calendar settings…"), () => Open(async () => { await RefreshCalendarContextAsync(); await CalendarView.ShowSettingsAsync(); }));
                            break;
                        case "Library":
                            Header("Library");
                            ActionButton(Get("Library backup…"), () => Open(ShowLibraryBackupAsync));
                            ActionButton(Get("Export task backup"), () => Open(ExportAsync));
                            ActionButton(Get("Import tasks into local library"), () => Open(ImportAsync)).IsEnabled = library.Profile is null;
                            break;
                        case "Help":
                            Header("Help");
                            ActionButton(Get("Contact support…"), () => Open(ShowSupportAsync));
                            break;
                    }
                }
                var requested = page;
                menu.SelectedItem = menu.Items.Cast<ListViewItem>().First(item => (string)item.Tag == (requested == "Providers" ? "Assistant" : requested));
                menu.SelectionChanged += (_, _) => { if (menu.SelectedItem is ListViewItem { Tag: string key }) Draw(key); };
                Draw(requested);
                await dialog.ShowAsync();
                if (follow is null) break;
                await follow();
                if (closeSettings) break;
            }
        }
        finally { settingsOpen = false; }
    }

    private static void StyleProviderRow(Button button, string name, bool connected)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (connected) row.Children.Add(new FontIcon { Glyph = "\uE930", FontSize = 16 });
        var title = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 12 };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(arrow, 2);
        row.Children.Add(title);
        row.Children.Add(arrow);
        button.Content = row;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(button, name);
    }

    private static ComboBox SettingsPicker(string label, string[] keys, string[] captions, string current)
    {
        var picker = new ComboBox { Header = Get(label), SelectedValuePath = "Tag", MinWidth = 160 };
        AutomationProperties.SetAutomationId(picker, "Settings" + label);
        foreach (var pair in keys.Zip(captions))
            picker.Items.Add(new ComboBoxItem { Tag = pair.First, Content = pair.Second });
        picker.SelectedValue = current;
        return picker;
    }

    private bool StorePreference(Preferences next)
    {
        if (preferences == next) return false;
        try { next.Save(); preferences = next; return true; }
        catch (Exception error) { ErrorBar.Title = Get("Settings"); ErrorBar.Message = Message(error); ErrorBar.IsOpen = true; return false; }
    }

    private void AddNotificationSettings(Panel panel)
    {
        void Apply(Preferences next) { if (StorePreference(next)) reminders.Update(library, preferences); }
        var deadlines = new ToggleSwitch { Header = Get("Deadline reminders"), OnContent = Get("On"), OffContent = Get("Off"), IsOn = preferences.DeadlineReminders };
        var hour = new NumberBox { Header = Get("Date-only deadline hour"), Minimum = 0, Maximum = 23, Value = preferences.DateOnlyHour };
        var review = new ToggleSwitch { Header = Get("Time to review your tasks"), OnContent = Get("On"), OffContent = Get("Off"), IsOn = preferences.ReviewReminder };
        var time = new TimePicker { Header = Get("Review reminder time"), SelectedTime = new TimeSpan(preferences.ReviewHour, preferences.ReviewMinute, 0) };
        var weekdays = new CheckBox { Content = Get("Review on weekdays only"), IsChecked = preferences.WeekdaysOnly };
        var test = new Button { Content = Get("Test notification") };
        var result = new InfoBar();
        foreach (var element in new UIElement[] { deadlines, hour, review, time, weekdays, test, result }) panel.Children.Add(element);
        deadlines.Toggled += (_, _) => Apply(preferences with { DeadlineReminders = deadlines.IsOn });
        review.Toggled += (_, _) => Apply(preferences with { ReviewReminder = review.IsOn });
        hour.ValueChanged += (_, args) =>
        {
            if (double.IsFinite(args.NewValue) && args.NewValue >= 0 && args.NewValue <= 23 && args.NewValue % 1 == 0) Apply(preferences with { DateOnlyHour = (int)args.NewValue });
            else hour.Value = preferences.DateOnlyHour;
        };
        time.SelectedTimeChanged += (_, _) => { if (time.SelectedTime is { } t) Apply(preferences with { ReviewHour = t.Hours, ReviewMinute = t.Minutes }); };
        weekdays.Click += (_, _) => Apply(preferences with { WeekdaysOnly = weekdays.IsChecked == true });
        test.Click += (_, _) =>
        {
            try { reminders.ScheduleTest(); result.Severity = InfoBarSeverity.Informational; result.Message = Get("Test scheduled for five seconds from now."); }
            catch (Exception e) { result.Severity = InfoBarSeverity.Error; result.Message = Get(e.Message); }
            result.IsOpen = true;
        };
    }
}
