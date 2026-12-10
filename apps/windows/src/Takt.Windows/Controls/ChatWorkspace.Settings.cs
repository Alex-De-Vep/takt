using Takt.Windows.Localization;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Takt.Core.Assistant;
using Takt.Windows.Services;
using global::Windows.ApplicationModel.DataTransfer;

namespace Takt.Windows.Controls;

internal enum ProviderSettingsDestination { Assistant, Providers, Close }

public sealed partial class ChatWorkspace
{
    public IEnumerable<SavedChatConnection> ConnectedProviders => settings.Connections;
    public IEnumerable<ChatProvider> AvailableProviders => ChatProvider.All.Where(p => !settings.Connections.Any(c => c.Connection.Provider == p.Id));
    internal string? ProviderFeedback { get; private set; }

    internal async Task<ProviderSettingsDestination> ShowProviderSettingsAsync(ChatProvider provider, SavedChatConnection? existing = null)
    {
        ProviderFeedback = null;
        if (IsBusy) return ProviderSettingsDestination.Assistant;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingsOperation = finished.Task; UpdateControls(); RenderMessages();
        try { return await ShowSettingsCoreAsync(provider, existing); }
        finally
        {
            settingsOperation = null;
            try { UpdateControls(); RenderMessages(); }
            finally { finished.TrySetResult(); }
        }
    }
    private void StoreConnection(SavedChatConnection entry, IReadOnlyList<CatalogModel>? catalog = null)
    {
        var previous = settings.Connections.FirstOrDefault(c => c.Id == entry.Id);
        if (previous?.Connection.Address == entry.Connection.Address && previous.Connection.Protocol == entry.Connection.Protocol && previous.Connection.ProviderOption == entry.Connection.ProviderOption)
            entry = entry with { ModelCapabilities = previous.ModelCapabilities };
        entry = entry.WithModels(entry.Models, catalog);
        var connections = settings.Connections.Any(p => p.Id == entry.Id)
            ? settings.Connections.Select(p => p.Id == entry.Id ? entry : p).ToArray()
            : settings.Connections.Append(entry).ToArray();
        var next = (settings with { Connections = connections }).WithAvailableSelection();
        next.Save(directory);
        settings = next;
        catalogProviderId = entry.Id;
        if (catalog is null) modelCatalogs.Remove(entry.Id);
        else modelCatalogs[entry.Id] = catalog;
    }

    private async Task<ProviderSettingsDestination> ShowSettingsCoreAsync(ChatProvider chosen, SavedChatConnection? selected)
    {
        long version = stopVersion;
        var name = new TextBox { Header = LabelExtension.Get("Connection name"), MaxLength = 120 };
        var address = new TextBox { Header = LabelExtension.Get("API base address"), PlaceholderText = "https://provider.example/v1", MaxLength = 2048 };
        var protocol = CompactPicker("API format", "ProviderProtocol");
        protocol.ItemsSource = new[] { LabelExtension.Get("OpenAI compatible"), "Anthropic" };
        var region = CompactPicker("API region", "ProviderRegion");
        var project = new TextBox { Header = LabelExtension.Get("Yandex Cloud folder ID"), MaxLength = 64, Visibility = Visibility.Collapsed };
        var edition = CompactPicker("GigaChat API edition", "ProviderEdition");
        edition.ItemsSource = new[] { LabelExtension.Get("Personal"), LabelExtension.Get("Business"), LabelExtension.Get("Corporate") };
        var copilot = new Button { Content = LabelExtension.Get("Copy Copilot launch command"), Visibility = Visibility.Collapsed };
        var key = new PasswordBox { Header = LabelExtension.Get("API key (leave empty to keep the saved key)"), MaxLength = 8192 };
        var probeModel = new TextBox { Header = LabelExtension.Get(chosen.RequiresModelProbe ? "Model ID for verification" : "Model ID for a server without a catalog (optional)"), MaxLength = 256,
            Text = chosen.RequiresModelProbe ? selected?.Connection.Model ?? "" : "" };
        var tools = new CheckBox { Content = LabelExtension.Get("Enable proposals for models that support tools"), IsChecked = true };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(error, "ProviderStatus");
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(key, "ProviderApiKey");
        var remove = new Button { Content = LabelExtension.Get("Remove selected connection"), Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible };
        void ConfigureProvider(ChatProvider chosen, ChatConnection? existing)
        {
            address.Visibility = chosen.Addresses.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            protocol.Visibility = chosen.Id == "custom" ? Visibility.Visible : Visibility.Collapsed;
            region.Visibility = chosen.Addresses.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            project.Visibility = chosen.Id == "yandex" ? Visibility.Visible : Visibility.Collapsed;
            edition.Visibility = chosen.Id == "giga" ? Visibility.Visible : Visibility.Collapsed;
            copilot.Visibility = chosen.Id == "copilot" ? Visibility.Visible : Visibility.Collapsed;
            region.ItemsSource = chosen.Addresses;
            region.SelectedItem = existing is not null && chosen.Addresses.Contains(existing.Address) ? existing.Address : chosen.Addresses.FirstOrDefault();
            project.Text = chosen.Id == "yandex" ? existing?.ProviderOption ?? "" : "";
            edition.SelectedIndex = Math.Max(0, Array.IndexOf(ChatProvider.GigaEditions, existing?.ProviderOption));
            address.Text = chosen.Addresses.Length == 0 ? existing?.Address ?? "" : "";
            protocol.SelectedIndex = (existing?.Protocol ?? chosen.Protocol) == "anthropic" ? 1 : 0;
            key.Visibility = chosen.Id == "chatgpt" ? Visibility.Collapsed : Visibility.Visible;
            key.Header = LabelExtension.Get(chosen.Id switch
            {
                "copilot" => "Local connection code",
                "giga" => "GigaChat Authorization Key",
                "minimax-plan" => "M Plan subscription key",
                _ => selected is null ? "API key" : "API key (empty keeps the saved key for this connection)"
            });
        }
        ConfigureProvider(chosen, selected?.Connection);
        name.PlaceholderText = LabelExtension.Get(chosen.Name);
        name.Text = selected is not null && selected.Connection.Name != chosen.Name ? selected.Connection.Name : "";
        tools.IsChecked = selected?.Connection.Tools ?? true;
        copilot.Click += (_, _) =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "CopilotBridge", "start.ps1").Replace("'", "''");
            var content = new DataPackage();
            content.SetText("& '" + path + "'");
            Clipboard.SetContent(content);
            error.Text = LabelExtension.Get("Paste the command in PowerShell. Sign in when prompted, then copy the connection code from the terminal.");
        };
        bool removeRequested = false, openRouterRequested = false, chatGptRequested = false, renewChatGpt = false;
        var openRouter = new Button { Content = LabelExtension.Get("Continue with OpenRouter…") };
        var chatGptSignIn = new Button { Content = LabelExtension.Get("Continue with ChatGPT") };
        var chatGptRenew = new Button { Content = LabelExtension.Get("Renew selected ChatGPT account") };
        var panel = new StackPanel { Spacing = 12 };
        var submit = new Button { Content = LabelExtension.Get(selected is null ? "Verify and connect" : "Save connection"), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(submit, "ProviderSubmit");
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style accent) submit.Style = accent;
        bool showForm = chosen.Id != "chatgpt" || selected is not null;
        if (showForm)
        {
            foreach (var field in new UIElement[] { name, region, address, protocol, project, edition, copilot, key }) panel.Children.Add(field);
            if (chosen.RequiresModelProbe || chosen.Id is "custom" or "litellm")
            {
                if (chosen.Id != "yandex") panel.Children.Add(probeModel);
                panel.Children.Add(new TextBlock { Text = LabelExtension.Get(chosen.RequiresModelProbe
                    ? "Verification sends a short test message to the model. Your provider may charge for it."
                    : "Leave the model empty to check the catalog. Entering a model sends a short test message that your provider may charge for."), TextWrapping = TextWrapping.Wrap });
            }
            if (selected is not null) panel.Children.Add(tools);
        }
        if (chosen.Id == "chatgpt") panel.Children.Add(selected is null ? chatGptSignIn : chatGptRenew);
        if (chosen.Id == "openrouter") panel.Children.Add(openRouter);
        if (showForm) panel.Children.Add(submit);
        panel.Children.Add(error);
        if (selected is not null) panel.Children.Add(remove);
        var destination = ProviderSettingsDestination.Close;
        var dialog = new SettingsDialog(XamlRoot, chosen.Name, () =>
            destination = selected is null ? ProviderSettingsDestination.Providers : ProviderSettingsDestination.Assistant);
        dialog.Body.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        remove.Click += (_, _) => { removeRequested = true; dialog.Hide(); };
        openRouter.Click += (_, _) => { openRouterRequested = true; dialog.Hide(); };
        chatGptSignIn.Click += (_, _) => { chatGptRequested = true; dialog.Hide(); };
        chatGptRenew.Click += (_, _) => { chatGptRequested = renewChatGpt = true; dialog.Hide(); };
        using var verification = new CancellationTokenSource();
        settingsCancellation = verification;
        dialog.Closing += (_, _) => verification.Cancel();
        string CurrentKey(ChatConnection connection)
        {
            if (key.Password.Length > 0)
            {
                if (chosen.Id != "giga") return key.Password;
                var pasted = key.Password.Trim();
                return pasted.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ? pasted[6..].Trim() : pasted;
            }
            if (selected is not { Connection: var previous }) return "";
            bool same = ChatClient.Address(connection.Address) == ChatClient.Address(previous.Address) &&
                connection.Protocol == previous.Protocol && connection.Provider == previous.Provider && connection.ProviderOption == previous.ProviderOption;
            return same ? selected.Key() : "";
        }
        ChatConnection CurrentConnection()
        {
            string api = chosen.Addresses.Length == 0 ? address.Text.Trim() : region.SelectedItem as string ?? chosen.Addresses[0];
            string? option = chosen.Id switch
            {
                "yandex" => project.Text.Trim(),
                "giga" => ChatProvider.GigaEditions[Math.Clamp(edition.SelectedIndex, 0, ChatProvider.GigaEditions.Length - 1)],
                "copilot" => selected?.Connection.ProviderOption,
                "chatgpt" => selected?.Connection.Provider == "chatgpt" ? selected.Connection.ProviderOption : null,
                _ => null
            };
            return new(string.IsNullOrWhiteSpace(name.Text) ? chosen.Name : name.Text.Trim(), ChatClient.Address(api).AbsoluteUri,
                selected?.Connection.Model ?? "",
                tools.IsChecked == true, chosen.Id == "custom" && protocol.SelectedIndex == 1 ? "anthropic" : chosen.Protocol, chosen.Id, option);
        }
        var formControls = new Control[] { submit, remove, openRouter, chatGptSignIn, chatGptRenew, region, name, address, protocol, project, edition, copilot, key, tools, probeModel };
        submit.Click += async (_, _) =>
        {
            if (settingsRequest is { IsCompleted: false }) return;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            settingsRequest = finished.Task;
            foreach (var field in formControls) field.IsEnabled = false;
            try
            {
                if (selected is null && settings.Connections.Length >= 30) throw new ArgumentException("Remove a connection before adding more than 30.");
                var connection = CurrentConnection();
                var previous = selected?.Connection;
                string secret = connection.Provider == "chatgpt" ? "" : CurrentKey(connection);
                bool verify = connection.Provider != "chatgpt" && (previous is null || key.Password.Length > 0 ||
                    previous.Address != connection.Address || previous.Protocol != connection.Protocol || previous.ProviderOption != connection.ProviderOption);
                IReadOnlyList<CatalogModel>? catalog = null;
                if (verify)
                {
                    error.Text = LabelExtension.Get("Checking connection…");
                    (connection, catalog) = await client.VerifyModelCatalogAsync(connection, secret, probeModel.Text, verification.Token);
                    verification.Token.ThrowIfCancellationRequested();
                }
                if (version != stopVersion || verification.IsCancellationRequested) return;
                var modelIds = selected?.Models ?? [];
                if (chosen.Id == "yandex" && (selected is null || previous?.ProviderOption != connection.ProviderOption))
                    modelIds = [$"gpt://{connection.ProviderOption}/yandexgpt/latest"];
                else if (selected is null && !string.IsNullOrWhiteSpace(probeModel.Text))
                    modelIds = [probeModel.Text.Trim()];
                var entry = connection.Provider == "chatgpt"
                    ? SavedChatConnection.CreateChatGpt(selected?.Id, connection, modelIds, selected is { Connection.Provider: "chatgpt" }
                        ? selected.ChatGpt() : throw new ArgumentException("Use Continue with ChatGPT first."))
                    : SavedChatConnection.Create(selected?.Id, connection, modelIds, secret);
                StoreConnection(entry, catalog);
                destination = ProviderSettingsDestination.Assistant;
                dialog.Hide();
            }
            catch (OperationCanceledException) when (verification.IsCancellationRequested) { }
            catch (Exception failure)
            {
                error.Text = LabelExtension.Get(failure switch
                {
                    ArgumentException or InvalidDataException or InvalidOperationException or TimeoutException => failure.Message,
                    HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } when chosen.Id == "giga" => "GigaChat's server certificate could not be verified. Check the system clock and the network connection.",
                    HttpRequestException or OperationCanceledException or System.Text.Json.JsonException => "Could not verify the connection. Check the address, credentials and network.",
                    _ => "The connection could not be saved. Existing settings and protected keys have been kept."
                });
                error.StartBringIntoView();
            }
            finally
            {
                settingsRequest = null;
                foreach (var field in formControls) field.IsEnabled = true;
                finished.TrySetResult();
            }
        };
        try
        {
            activeDialog = dialog; await dialog.ShowAsync(); if (ReferenceEquals(activeDialog, dialog)) activeDialog = null; verification.Cancel();
            if (settingsRequest is { } pending) await pending;
            if (version == stopVersion && chatGptRequested) { key.Password = ""; await ConnectBrowserAsync(version, true, renewChatGpt ? selected : null); return ProviderSettingsDestination.Assistant; }
            if (version == stopVersion && openRouterRequested) { key.Password = ""; await ConnectBrowserAsync(version, false, selected); return ProviderSettingsDestination.Assistant; }
            if (removeRequested) destination = ProviderSettingsDestination.Assistant;
            if (version == stopVersion && removeRequested && selected is not null && await ConfirmAsync("Remove connection?", "Remove this connection and its protected API key from this Windows device? Conversation history will be kept.", "Remove connection") && version == stopVersion)
            {
                var remaining = settings.Connections.Where(c => c.Id != selected.Id).ToArray();
                var next = settings with { Connections = remaining, HiddenModels = settings.HiddenModels.Where(k => !k.StartsWith(selected.Id + "/", StringComparison.Ordinal)).ToArray() };
                next = next.WithAvailableSelection();
                next.Save(directory); settings = next;
                modelCatalogs.Remove(selected.Id);
                if (catalogProviderId == selected.Id) catalogProviderId = null;
            }
        }
        finally { verification.Cancel(); if (settingsRequest is { } pending) await pending; settingsCancellation = null; if (ReferenceEquals(activeDialog, dialog)) activeDialog = null; key.Password = ""; RefreshPickers(); }
        return destination;
    }
}
