using System.Net;
using System.Text;
using System.Text.Json;
using Takt.Core.Assistant;
using Xunit;

namespace Takt.Core.Tests;

public sealed class TranscriptionModelTests
{
    private static ChatConnection Profile(string provider) => new(provider, ChatProvider.Find(provider).Addresses.FirstOrDefault() ?? "https://proxy.example/v1/", "",
        Provider: provider, ProviderOption: provider == "giga" ? "GIGACHAT_API_PERS" : null);
    private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => send(req, ct);
    }

    [Theory]
    [InlineData("giga", "GigaChat", """{"input_modalities":["text"]}""", true, false)]
    [InlineData("giga", "new-giga", """{"architecture":{"input_modalities":["audio","text"]}}""", true, true)]
    [InlineData("giga", "GigaChat-2-Pro", "{}", true, true)]
    [InlineData("giga", "unlisted-variant", "{}", true, null)]
    [InlineData("mistral", "arbitrary-name", """{"capabilities":{"audio_transcription":true,"completion_chat":false}}""", false, true)]
    [InlineData("openai", "whisper-1", "{}", false, true)]
    [InlineData("custom", "generic", """{"input_modalities":["audio","text"]}""", true, null)]
    [InlineData("litellm", "alias", """{"model_info":{"mode":"audio_transcription"}}""", false, true)]
    [InlineData("claude", "text", "{}", true, false)]
    public void DiscoverySeparatesChatAndTranscription(string provider, string id, string json, bool chat, bool? speech)
    {
        using var meta = JsonDocument.Parse(json);
        Assert.Equal(new CatalogModel(id, chat, speech), CatalogModel.Describe(Profile(provider), id, meta.RootElement));
    }

    [Fact]
    public async Task RouterMergesItsSeparateTranscriptionCatalog()
    {
        using var http = new HttpClient(new Handler((req, ct) => Task.FromResult(req.RequestUri!.Query == "?output_modalities=transcription"
            ? Reply(new { data = new[] { new { id = "speech" } } }) : Reply(new { data = new[] { new { id = "chat" } } }))));
        Assert.Equal([new("chat", true, false), new("speech", false, true)], await new ChatClient(http).ModelCatalogAsync(Profile("openrouter"), "fixture", default));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GigaUsesFileAttachmentAndCleansUpAfterRecognition(bool recognitionFails, bool cleanupFails)
    {
        var routes = new List<string>();
        using var http = new HttpClient(new Handler(async (req, ct) =>
        {
            if (req.RequestUri == GigaChatHandler.TokenUri) return Reply(new { access_token = "fixture-token", expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds() });
            Assert.Equal("Bearer fixture-token", req.Headers.Authorization?.ToString());
            routes.Add(req.RequestUri!.AbsolutePath);
            switch (routes.Last())
            {
                case "/v1/files":
                    var fields = Assert.IsType<MultipartFormDataContent>(req.Content);
                    Assert.Contains(fields, f => f.Headers.ContentType?.MediaType == "audio/wav");
                    return Reply(new { id = "created-file" });
                case "/v1/chat/completions":
                    using (var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct)))
                        Assert.Equal("created-file", json.RootElement.GetProperty("messages")[0].GetProperty("attachments")[0].GetString());
                    return recognitionFails ? new(HttpStatusCode.BadRequest) : Reply(new { choices = new[] { new { finish_reason = "stop", message = new { content = "Тест речи" } } } });
                case "/v1/files/created-file/delete":
                    Assert.False(ct.IsCancellationRequested);
                    return new(cleanupFails ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                default: throw new InvalidOperationException();
            }
        }));
        var work = new ChatClient(http).TranscribeWavAsync(Profile("giga"), "fixture", "GigaChat", [1, 2, 3], default);
        if (recognitionFails) await Assert.ThrowsAsync<InvalidOperationException>(async () => await work);
        else Assert.Equal(new AudioTranscriptionResult("Тест речи", cleanupFails), await work);
        Assert.Equal(["/v1/files", "/v1/chat/completions", "/v1/files/created-file/delete"], routes);
    }

    [Theory]
    [InlineData("gemini", "gemini-2.5-flash", "/v1beta/models/gemini-2.5-flash:generateContent")]
    [InlineData("openai", "gpt-4o-transcribe-diarize", "/v1/audio/transcriptions")]
    [InlineData("grok", "grok-voice-transcribe-2.0", "/v1/stt")]
    public async Task SelectedProviderDeterminesTheAudioRequest(string provider, string model, string path)
    {
        using var http = new HttpClient(new Handler(async (req, ct) =>
        {
            Assert.Equal(path, req.RequestUri!.AbsolutePath);
            if (provider == "gemini")
            {
                Assert.Equal("fixture", Assert.Single(req.Headers.GetValues("x-goog-api-key")));
                using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                Assert.Equal("audio/wav", json.RootElement.GetProperty("contents")[0].GetProperty("parts")[1].GetProperty("inlineData").GetProperty("mimeType").GetString());
                return Reply(new { candidates = new[] { new { finishReason = "STOP", content = new { parts = new[] { new { text = "test" } } } } } });
            }
            Assert.Contains(model, await req.Content!.ReadAsStringAsync(ct));
            if (provider == "openai") Assert.Contains("chunking_strategy", await req.Content.ReadAsStringAsync(ct));
            return Reply(new { text = "test" });
        }));
        Assert.Equal("test", (await new ChatClient(http).TranscribeWavAsync(Profile(provider), "fixture", model, [1, 2], default)).Text);
    }
}
