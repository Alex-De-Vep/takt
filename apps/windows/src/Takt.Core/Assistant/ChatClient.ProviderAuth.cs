using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Takt.Core.Assistant;

public sealed partial class ChatClient
{
    private readonly SemaphoreSlim gigaGate = new(1, 1);
    private (string Fingerprint, string Token, DateTimeOffset Expires)? gigaToken;

    public async Task<ChatConnection> VerifyAccessAsync(ChatConnection connection, string key, string? probeModel, CancellationToken cancellation)
        => (await VerifyModelCatalogAsync(connection, key, probeModel, cancellation).ConfigureAwait(false)).Connection;

    public async Task<(ChatConnection Connection, IReadOnlyList<string>? Catalog)> VerifyConnectionAsync(
        ChatConnection connection, string key, string? probeModel, CancellationToken cancellation)
    {
        var result = await VerifyModelCatalogAsync(connection, key, probeModel, cancellation).ConfigureAwait(false);
        return (result.Connection, result.Catalog?.Select(m => m.Id).ToArray());
    }

    public async Task<(ChatConnection Connection, IReadOnlyList<CatalogModel>? Catalog)> VerifyModelCatalogAsync(
        ChatConnection connection, string key, string? probeModel, CancellationToken cancellation)
    {
        bool anthropic = ValidateConnection(connection, key, requireModel: false);
        if (connection.Provider == "copilot")
        {
            string account = await VerifyCopilotAsync(connection with { ProviderOption = null }, key, cancellation).ConfigureAwait(false);
            return (connection with { ProviderOption = account }, null);
        }
        bool probe = ChatProvider.Find(connection.Provider).RequiresModelProbe ||
            (connection.Provider is "custom" or "litellm" && !string.IsNullOrWhiteSpace(probeModel));
        if (!probe && connection.Provider != "openrouter")
        {
            var catalog = await ModelCatalogAsync(connection, key, cancellation).ConfigureAwait(false);
            return (connection, catalog);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = Request(connection, key, probe ? HttpMethod.Post : HttpMethod.Get,
            probe ? anthropic ? "messages" : "chat/completions" : "key");
        if (probe)
        {
            string model = connection.Provider == "yandex" ? $"gpt://{connection.ProviderOption}/yandexgpt/latest" : probeModel?.Trim() ?? "";
            if (model.Length == 0) throw new ArgumentException("Enter a model ID to verify this connection.");
            ChatRules.Text(model, 256, true);
            ChatProvider.Validate(connection with { Model = model }, requireModel: true);
            var body = new Dictionary<string, object>
            {
                ["model"] = model, ["messages"] = new[] { new { role = "user", content = "Reply OK." } },
                ["stream"] = false, ["max_tokens"] = 64
            };
            if (connection.Provider == "qwen") body["enable_thinking"] = false;
            if (connection.Provider == "zai") body["thinking"] = new { type = "disabled" };
            if (connection.Provider is "minimax" or "minimax-plan" && model == "MiniMax-M3.1-Flash")
            {
                body["thinking"] = new { type = "adaptive" };
                body["output_config"] = new { effort = "low" };
            }
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            CheckResponse(response, request.RequestUri!);
            using var json = JsonDocument.Parse(await ReadBoundedAsync(response.Content, timeout.Token, 65536).ConfigureAwait(false));
            string field = probe ? anthropic ? "content" : "choices" : "data";
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty(field, out var result) ||
                (probe ? result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0 : result.ValueKind != JsonValueKind.Object))
                throw new InvalidDataException("The provider did not confirm the connection.");
            return (connection, null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("The provider did not respond in time."); }
    }

    private async Task<string> ProviderKeyAsync(ChatConnection connection, string key, CancellationToken cancellation)
    {
        if (connection.Provider != "giga") return key;
        string scope = connection.ProviderOption!;
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope + ":" + key)));
        await gigaGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (gigaToken is { } existing && existing.Fingerprint == fingerprint && existing.Expires > DateTimeOffset.UtcNow.AddSeconds(30))
                return existing.Token;
            using var request = new HttpRequestMessage(HttpMethod.Post, GigaChatHandler.TokenUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", key);
            request.Headers.Add("RqUID", Guid.NewGuid().ToString("D"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["scope"] = scope });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await gigaHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.BadRequest)
                throw new InvalidOperationException("GigaChat rejected the authorization key or API edition. Use the Authorization Key from your project and select its edition.");
            CheckResponse(response, request.RequestUri!);
            if (response.Content.Headers.ContentLength > 16384) throw new InvalidDataException("Invalid GigaChat authorization reply.");
            using var json = JsonDocument.Parse(await ReadBoundedAsync(response.Content, timeout.Token, 16384).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("access_token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String ||
                tokenElement.GetString() is not { Length: > 0 and <= 8192 } token || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                !root.TryGetProperty("expires_at", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
                !expiry.TryGetInt64(out long milliseconds))
                throw new InvalidDataException("Invalid GigaChat authorization reply.");
            var expires = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            if (expires <= DateTimeOffset.UtcNow || expires > DateTimeOffset.UtcNow.AddHours(2))
                throw new InvalidDataException("Invalid GigaChat token expiry.");
            gigaToken = (fingerprint, token, expires);
            return token;
        }
        finally { gigaGate.Release(); }
    }

    public async Task<string> VerifyCopilotAsync(ChatConnection connection, string code, CancellationToken cancellation)
    {
        if (connection.Provider != "copilot") throw new ArgumentException("Choose the GitHub Copilot connection.");
        ValidateConnection(connection, code, requireModel: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = Request(connection, code, HttpMethod.Get, "models");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        CheckResponse(response, request.RequestUri!);
        using var json = JsonDocument.Parse(await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false));
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("account", out var account) ||
            account.ValueKind != JsonValueKind.String || account.GetString() is not { } identity || !ChatProvider.IsCopilotAccount(identity))
            throw new InvalidDataException("The local Copilot bridge did not return a signed-in account.");
        return identity;
    }
}
