using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Takt.Core.Assistant;
using Takt.Windows.Services;
using Takt.Windows.ViewModels;
using static Takt.Windows.Localization.LabelExtension;

namespace Takt.Windows.Controls;

public sealed partial class ChatWorkspace
{
    private readonly Dictionary<string, IReadOnlyList<CatalogModel>> modelCatalogs = new(StringComparer.Ordinal);
    private string? catalogProviderId;

    private static ComboBox CompactPicker(string header, string id)
    {
        var picker = new ComboBox { Header = Get(header), Style = (Style)Application.Current.Resources["CompactAIComboBoxStyle"] };
        AutomationProperties.SetAutomationId(picker, id);
        picker.SelectionChanged += (_, _) => ToolTipService.SetToolTip(picker, (picker.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? picker.SelectedItem?.ToString());
        return picker;
    }

    internal FrameworkElement CreateModelSettings() => new ModelSettingsSection(this);

    private sealed class ModelSettingsSection : StackPanel
    {
        private readonly ChatWorkspace chat;
        private readonly ComboBox providers = CompactPicker("Provider", "CatalogProvider");
        private readonly Flyout catalogFlyout = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        private readonly DropDownButton selector = new() { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 96, MaxWidth = 220, MinHeight = 28, FontSize = 13, Padding = new Thickness(8, 2, 8, 2) };
        private readonly TextBlock selectionLabel = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        private readonly Button refresh = new() { Content = new SymbolIcon(Symbol.Refresh), Width = 32, Height = 30, Padding = new Thickness(0) };
        private readonly TextBox search = new() { PlaceholderText = Get("Search models"), MaxLength = 256 };
        private readonly ListView choices = new() { SelectionMode = ListViewSelectionMode.Multiple, IsMultiSelectCheckBoxEnabled = true, MaxHeight = 176 };
        private readonly TextBlock noMatches = new() { Text = Get("No matching models."), Visibility = Visibility.Collapsed };
        private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        private readonly TextBox manual = new() { Header = Get("Model IDs (one per line)"), AcceptsReturn = true, MaxLength = 52000, MinHeight = 52, MaxHeight = 110 };
        private readonly StackPanel active = new() { Spacing = 6 };
        private CancellationTokenSource? loading;
        private CancellationTokenSource? warming;
        private bool rendering;
        private string providerId;

        internal ModelSettingsSection(ChatWorkspace chat)
        {
            this.chat = chat;
            Spacing = 10;
            selector.IsEnabled = providers.IsEnabled = !chat.IsBusy;
            choices.ItemTemplate = (DataTemplate)chat.Resources["ModelCapabilityTemplate"];
            AutomationProperties.SetAutomationId(this, "ModelSettings");
            AutomationProperties.SetAutomationId(selector, "VisibleModelsPicker");
            AutomationProperties.SetAutomationId(choices, "VisibleModelList");
            AutomationProperties.SetName(choices, Get("Visible models"));
            AutomationProperties.SetAutomationId(search, "ModelSearch");
            AutomationProperties.SetName(search, Get("Search models"));
            AutomationProperties.SetAutomationId(notice, "CatalogStatus");
            AutomationProperties.SetLiveSetting(notice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(refresh, "RefreshModelCatalog");
            AutomationProperties.SetName(refresh, Get("Refresh model list"));
            ToolTipService.SetToolTip(refresh, Get("Refresh model list"));

            Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] });
            Children.Add(new TextBlock { Text = Get("Models"), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            providerId = chat.catalogProviderId ?? chat.settings.SelectedConnection ?? chat.settings.Connections[0].Id;
            foreach (var provider in chat.settings.Connections)
            {
                string label = provider.DisplayName == ChatProvider.Find(provider.Connection.Provider).Name ? Get(provider.DisplayName) : provider.DisplayName;
                providers.Items.Add(new ComboBoxItem { Tag = provider.Id, Content = label });
            }
            providers.SelectedValuePath = "Tag";
            providers.SelectedValue = providerId;
            if (providers.SelectedIndex < 0) providers.SelectedIndex = 0;
            providerId = (string)providers.SelectedValue;
            if (providers.Items.Count > 1) Children.Add(SettingRow("Provider", providers));
            selector.Content = selectionLabel;
            selector.Flyout = catalogFlyout;
            Children.Add(SettingRow("Visible models", selector));
            Children.Add(active);

            var tools = new Grid { ColumnSpacing = 6 };
            tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(refresh, 1);
            tools.Children.Add(search);
            tools.Children.Add(refresh);

            var add = new Button { Content = Get("Add"), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(manual, "ManualModelIds");
            AutomationProperties.SetAutomationId(add, "AddManualModels");
            var fields = new StackPanel { Spacing = 6, Children = { manual, add } };
            var manualSpeech = new CheckBox { Content = Get("These IDs are transcription models") };
            fields.Children.Insert(1, manualSpeech);
            AutomationProperties.SetAutomationId(manualSpeech, "ManualSpeechModels");
            var expander = new Expander { Header = Get("Enter model IDs manually"), Content = fields, IsEnabled = !chat.IsBusy, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(expander, "ManualModels");
            catalogFlyout.Content = new StackPanel { Width = 288, Spacing = 6, Children = { tools, choices, noMatches, notice, expander } };

            providers.SelectionChanged += async (_, _) =>
            {
                if (providers.SelectedValue is not string id) return;
                catalogFlyout.Hide();
                loading?.Cancel();
                chat.catalogProviderId = providerId = id;
                manual.Text = "";
                manualSpeech.IsChecked = false;
                UpdateSelectionLabel();
                if (IsLoaded) await LoadAsync(false);
            };
            catalogFlyout.Opening += async (_, _) =>
            {
                search.Text = "";
                expander.IsExpanded = manual.Text.Length > 0;
                manualSpeech.Visibility = Provider.Connection is { Provider: "custom" or "litellm", Protocol: "openai" } ? Visibility.Visible : Visibility.Collapsed;
                RenderList();
                if (loading is null) await LoadAsync(false);
            };
            search.TextChanged += (_, _) => RenderList();
            refresh.Click += async (_, _) => await LoadAsync(true);
            choices.SelectionChanged += (_, e) =>
            {
                if (!rendering && catalogFlyout.IsOpen && choices.IsLoaded)
                    SaveSelection(e.AddedItems.Cast<CatalogModelRow>().Select(m => m.Id), e.RemovedItems.Cast<CatalogModelRow>().Select(m => m.Id));
            };
            add.Click += (_, _) =>
            {
                var ids = manual.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var speechModels = manualSpeech.Visibility == Visibility.Visible && manualSpeech.IsChecked == true
                    ? ids.Select(id => new CatalogModel(id, false, true)).ToArray() : [];
                if (ids.Length > 0 && SaveSelection(ids, [], speechModels))
                {
                    manual.Text = search.Text = "";
                    manualSpeech.IsChecked = false;
                    RenderList();
                }
            };
            Loaded += async (_, _) =>
            {
                using var lifetime = new CancellationTokenSource();
                warming = lifetime;
                try
                {
                    await LoadAsync(false);
                    foreach (var other in chat.settings.Connections)
                    {
                        if (lifetime.IsCancellationRequested) break;
                        if (other.Id == providerId || chat.modelCatalogs.ContainsKey(other.Id) || ChatClient.TranscriptionEndpoint(other.Connection, "catalog") is null) continue;
                        try
                        {
                            var key = await chat.ConnectionKeyAsync(other, lifetime.Token);
                            var catalog = await chat.client.ModelCatalogAsync(other.Connection, key, lifetime.Token);
                            if (!lifetime.IsCancellationRequested && other.Id != providerId) ApplyCatalog(other.Id, catalog);
                        }
                        catch (Exception e) when (e is not OutOfMemoryException) { /* Opening this provider offers a retry and error details. */ }
                    }
                }
                finally { if (ReferenceEquals(warming, lifetime)) warming = null; }
            };
            Unloaded += (_, _) =>
            {
                if (catalogFlyout.IsOpen) catalogFlyout.Hide();
                loading?.Cancel();
                warming?.Cancel();
            };
            UpdateSelectionLabel();
            RenderActivePickers();
        }

        private SavedChatConnection Provider => chat.settings.Connections.First(p => p.Id == providerId);

        private static Grid SettingRow(string label, FrameworkElement control)
        {
            var title = new TextBlock { Text = Get(label), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            if (control is ComboBox combo) { combo.Header = null; AutomationProperties.SetName(combo, title.Text); }
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(157) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.Children.Add(title);
            grid.Children.Add(control);
            Grid.SetColumn(control, 1);
            grid.SizeChanged += (_, e) =>
            {
                bool narrow = e.NewSize.Width < 340;
                Grid.SetColumnSpan(title, narrow ? 2 : 1);
                Grid.SetColumn(control, narrow ? 0 : 1);
                Grid.SetColumnSpan(control, narrow ? 2 : 1);
                Grid.SetRow(control, narrow ? 1 : 0);
                grid.RowSpacing = narrow ? 4 : 0;
            };
            return grid;
        }

        private IEnumerable<string> SelectedModels() =>
            Provider.Models.Where(m => !chat.settings.HiddenModels.Contains(providerId + "/" + m));

        private void UpdateSelectionLabel()
        {
            var selected = SelectedModels().ToArray();
            selectionLabel.Text = selected.Length switch
            {
                0 => Get("Choose models"),
                1 => selected[0],
                _ => string.Format(Get("{0} models selected"), selected.Length)
            };
            AutomationProperties.SetName(selector, Get("Visible models") + ", " + selectionLabel.Text);
            ToolTipService.SetToolTip(selector, selectionLabel.Text);
        }

        private void SetNotice(string message)
        {
            notice.Text = Get(message);
            notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RenderList()
        {
            var saved = Provider;
            var catalog = chat.modelCatalogs.GetValueOrDefault(providerId) ?? [];
            var known = chat.settings.KnownModels(saved).Select(saved.Capability);
            bool authoritative = chat.modelCatalogs.ContainsKey(saved.Id) && saved.Connection.Provider is not ("custom" or "litellm");
            var all = catalog.Concat(authoritative ? known.Select(m => m with { Transcription = null }) : known).DistinctBy(m => m.Id).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            string query = search.Text.Trim();
            search.Visibility = all.Length > 8 || query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var visible = all.Where(m => m.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(m =>
                new CatalogModelRow(m.Id, Get(m.Transcription switch
                {
                    true => m.Chat ? "Chat and transcription" : "Transcription only",
                    false => m.Chat ? "Chat only" : "No chat or transcription",
                    null => "Transcription support unconfirmed"
                }))).ToArray();
            var included = SelectedModels().ToHashSet(StringComparer.Ordinal);
            rendering = true;
            try
            {
                choices.ItemsSource = visible;
                foreach (var model in visible.Where(m => included.Contains(m.Id))) choices.SelectedItems.Add(model);
                choices.Visibility = visible.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                noMatches.Visibility = visible.Length == 0 && query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { rendering = false; }
        }

        private void RenderActivePickers()
        {
            active.Children.Clear();
            var picker = CompactPicker("Chat model", "ActiveChatModel");
            chat.PopulateModels(picker);
            picker.PlaceholderText = Get("Choose a model");
            picker.IsEnabled = picker.Items.Count > 0 && !chat.IsBusy;
            picker.SelectionChanged += chat.Model_Changed;
            active.Children.Add(SettingRow("Chat model", picker));
            var speech = chat.CreateSpeechPicker(() => { UpdateSelectionLabel(); RenderList(); RenderActivePickers(); });
            active.Children.Add(SettingRow("Transcription model", speech));
            if (speech.Items.Count == 0)
                active.Children.Add(new TextBlock { Text = Get("No available transcription models. Check model support in the dropdown."), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
        }

        private bool SaveSelection(IEnumerable<string> include, IEnumerable<string> exclude, CatalogModel[]? manualSpeech = null)
        {
            try
            {
                var catalog = chat.modelCatalogs.GetValueOrDefault(providerId) ?? [];
                if (manualSpeech is { Length: > 0 })
                    catalog = catalog.Where(m => m.Transcription.HasValue).Concat(manualSpeech).Concat(catalog).DistinctBy(m => m.Id).ToArray();
                var next = chat.settings.WithModelVisibility(providerId, include, exclude, catalog);
                next.Save(chat.directory);
                if (manualSpeech is { Length: > 0 } && chat.modelCatalogs.ContainsKey(providerId)) chat.modelCatalogs[providerId] = catalog;
                chat.settings = next;
                var speech = TranscriptionSettings.Read();
                if (speech.ConnectionId == providerId && next.HiddenModels.Contains(providerId + "/" + speech.Model)) TranscriptionSettings.Clear();
                UpdateSelectionLabel();
                chat.RefreshPickers();
                chat.UpdateControls();
                RenderActivePickers();
                SetNotice("");
                return true;
            }
            catch (Exception error)
            {
                RenderList();
                SetNotice(error is ArgumentException or InvalidDataException ? error.Message : "Could not save the selected models.");
                return false;
            }
        }

        private void ApplyCatalog(string id, IReadOnlyList<CatalogModel> available)
        {
            var latest = chat.settings.Connections.First(p => p.Id == id);
            if (latest.Connection.Provider is "custom" or "litellm")
                available = available.Select(m => m.Transcription is null && latest.ModelCapabilities?.FirstOrDefault(old => old.Id == m.Id && old.Transcription == true) is { } known ? known : m).ToArray();
            chat.modelCatalogs[id] = available;
            var updated = latest.WithModels(latest.Models, available);
            if (!(latest.ModelCapabilities ?? []).SequenceEqual(updated.ModelCapabilities ?? []))
            {
                var next = (chat.settings with { Connections = chat.settings.Connections.Select(p => p.Id == id ? updated : p).ToArray() }).WithAvailableSelection();
                next.Save(chat.directory);
                chat.settings = next;
                chat.RefreshPickers();
                chat.UpdateControls();
            }
            RenderActivePickers();
        }

        private async Task LoadAsync(bool force)
        {
            loading?.Cancel();
            loading = null;
            var saved = Provider;
            bool offersCatalog = !ChatProvider.Find(saved.Connection.Provider).RequiresModelProbe;
            refresh.Visibility = offersCatalog ? Visibility.Visible : Visibility.Collapsed;
            refresh.IsEnabled = true;
            RenderList();
            SetNotice(choices.Items.Count == 0 && search.Text.Length == 0 ? "No models in the list yet." : "");
            if (!offersCatalog || !force && chat.modelCatalogs.ContainsKey(saved.Id)) return;
            using var request = new CancellationTokenSource();
            loading = request;
            chat.settingsCancellation = request;
            refresh.IsEnabled = false;
            SetNotice("Loading catalog…");
            try
            {
                var key = await chat.ConnectionKeyAsync(saved, request.Token);
                var available = await chat.client.ModelCatalogAsync(saved.Connection, key, request.Token);
                request.Token.ThrowIfCancellationRequested();
                ApplyCatalog(saved.Id, available);
                RenderList();
                SetNotice(choices.Items.Count == 0 && search.Text.Length == 0 ? "No models in the list yet." : "");
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!request.IsCancellationRequested) SetNotice("Could not load models. Retry or enter a model ID manually.");
            }
            finally
            {
                if (ReferenceEquals(loading, request)) { loading = null; refresh.IsEnabled = true; }
                if (ReferenceEquals(chat.settingsCancellation, request)) chat.settingsCancellation = null;
            }
        }
    }
}
