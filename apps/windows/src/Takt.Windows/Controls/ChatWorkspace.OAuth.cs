using Takt.Windows.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Takt.Core.Assistant;
using Takt.Windows.Services;
using global::Windows.System;

namespace Takt.Windows.Controls;

public sealed partial class ChatWorkspace
{
    private async Task ConnectBrowserAsync(long version, bool useChatGpt, SavedChatConnection? previous)
    {
        string providerName = useChatGpt ? "ChatGPT" : "OpenRouter";
        if (previous is null && settings.Connections.Length >= 30) throw new ReviewFailure("Remove an unused connection before adding another account.");
        using var stop = new CancellationTokenSource();
        settingsCancellation = stop;
        var progress = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = string.Format(LabelExtension.Get("Connect {0}"), providerName),
            Content = new StackPanel { Spacing = 12, Children =
            {
                new ProgressRing { IsActive = true, Width = 28, Height = 28 },
                new TextBlock { Text = LabelExtension.Get("Continue in your browser, then return to Takt. Your credentials are protected on this Windows device. No chat message is sent by connecting."), TextWrapping = TextWrapping.Wrap, MaxWidth = 360 }
            } }, CloseButtonText = LabelExtension.Get("Cancel")
        };
        progress.CloseButtonClick += (_, _) => stop.Cancel();
        Task<ContentDialogResult>? shown = null;
        try
        {
            activeDialog = progress;
            shown = ShowDialogResultAsync(progress);
            if (shown.IsCompleted)
            {
                await shown; stop.Cancel(); return;
            }
            ChatGptCredential? chatGptCredential = null;
            string authorization;
            var address = useChatGpt ? "https://api.openai.com/v1/" : "https://openrouter.ai/api/v1/";
            var connection = new ChatConnection(providerName, address, "", Provider: useChatGpt ? "chatgpt" : "openrouter");
            async Task OpenBrowser(Uri uri)
            {
                if (version != stopVersion) throw new OperationCanceledException();
                if (!await Launcher.LaunchUriAsync(uri)) throw new ReviewFailure("Windows could not open the default browser.");
            }
            try
            {
                if (useChatGpt)
                {
                    chatGptCredential = await chatGpt.SignInAsync(ChatGptHostId(), previous?.ChatGpt(), OpenBrowser, stop.Token);
                    connection = connection with { ProviderOption = chatGptCredential.ClientId };
                    authorization = chatGptCredential.AccessToken;
                }
                else authorization = (await new OpenRouterOAuth().ConnectAsync(OpenBrowser, stop.Token)).Key;
                stop.Token.ThrowIfCancellationRequested();
                if (version != stopVersion) throw new OperationCanceledException();
            }
            finally
            {
                progress.Hide(); await shown;
                if (ReferenceEquals(activeDialog, progress)) activeDialog = null;
            }
            stop.Token.ThrowIfCancellationRequested();
            if (version != stopVersion) return;
            string name = previous?.Connection.Name ?? (chatGptCredential?.Email is { } email && email.Length <= 106
                ? providerName + " · " + email : providerName);
            var models = previous?.Models ?? [];
            var configured = connection with { Name = name, Model = previous?.Connection.Model ?? "", Tools = previous?.Connection.Tools ?? true };
            var entry = chatGptCredential is null
                ? SavedChatConnection.Create(previous?.Id, configured, models, authorization)
                : SavedChatConnection.CreateChatGpt(previous?.Id, configured, models, chatGptCredential);
            StoreConnection(entry);
        }
        catch (OperationCanceledException) { ProviderFeedback = LabelExtension.Get("Connection cancelled"); }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException or InvalidDataException or ReviewFailure or System.Net.Http.HttpRequestException)
        { ProviderFeedback = string.Format(LabelExtension.Get("Could not connect {0}. {1}"), providerName, LabelExtension.Get(error is System.Net.Http.HttpRequestException ? "Check your network connection." : error.Message)); }
        finally
        {
            stop.Cancel(); settingsCancellation = null;
            if (ReferenceEquals(activeDialog, progress)) activeDialog = null;
            RefreshPickers();
        }
    }
    private static async Task<ContentDialogResult> ShowDialogResultAsync(ContentDialog dialog) => await dialog.ShowAsync();
}
