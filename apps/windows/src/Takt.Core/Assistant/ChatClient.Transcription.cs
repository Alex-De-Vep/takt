using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Takt.Core.Assistant;

public sealed record AudioTranscriptionResult(string Text, bool CleanupFailed = false);

public sealed partial class ChatClient
{
    private const string TranscriptPrompt = "Transcribe the speech in its original language, in order. Return only the transcript. Do not invent unclear words. Return [NO_SPEECH] for silence.";

    public static Uri? TranscriptionEndpoint(ChatConnection connection, string model)
    {
        ChatProvider.Validate(connection, requireModel: false);
        if (connection.Protocol != "openai" || string.IsNullOrWhiteSpace(model)) return null;
        var address = Address(connection.Address);
        return connection.Provider switch
        {
            "giga" => new Uri(address, "chat/completions"),
            "gemini" when model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') =>
                new Uri(address, "../models/" + Uri.EscapeDataString(model) + ":generateContent"),
            "grok" => new Uri(address, "stt"),
            "openai" or "mistral" or "openrouter" or "litellm" or "custom" => new Uri(address, "audio/transcriptions"),
            _ => null
        };
    }

    public async Task<AudioTranscriptionResult> TranscribeWavAsync(ChatConnection connection, string key, string model, byte[] wav, CancellationToken ct)
    {
        ValidateConnection(connection with { Model = model }, key, requireModel: true);
        var endpoint = TranscriptionEndpoint(connection, model) ?? throw new InvalidOperationException("This connection does not support transcription.");
        if (wav.Length is 0 or > 24_000_000 || connection.Provider == "gemini" && wav.Length > 14_000_000)
            throw new InvalidDataException("This audio segment exceeds the transcription limit.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        if (connection.Provider == "giga")
        {
            string token = await ProviderKeyAsync(connection, key, limit.Token).ConfigureAwait(false);
            return await TranscribeGigaAsync(connection, token, model, wav, limit.Token).ConfigureAwait(false);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (connection.Provider == "gemini")
        {
            request.Headers.Add("x-goog-api-key", key);
            var audioPart = new { inlineData = new { mimeType = "audio/wav", data = Convert.ToBase64String(wav) } };
            object[] parts = model == "gemini-3.5-transcribe" ? [audioPart] : [new { text = TranscriptPrompt }, audioPart];
            request.Content = JsonContent.Create(new { contents = new[] { new { parts } } });
            using var json = await SpeechJsonAsync(http, request, limit.Token).ConfigureAwait(false);
            var candidate = FirstResult(json.RootElement, "candidates");
            CheckFinish(candidate, "finishReason", "STOP");
            var result = CatalogModel.Field(CatalogModel.Field(candidate, "content"), "parts");
            if (result.ValueKind != JsonValueKind.Array) throw new InvalidDataException("The provider returned no transcription text.");
            return Transcript(string.Join("\n", result.EnumerateArray().Where(p => CatalogModel.Field(p, "thought").ValueKind != JsonValueKind.True)
                .Select(p => ResponseString(p, "text")).OfType<string>()));
        }
        if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var body = AudioForm(wav);
        request.Content = body;
        body.Add(new StringContent(model), "model");
        if (connection.Provider == "openai" && model == "gpt-4o-transcribe-diarize") body.Add(new StringContent("auto"), "chunking_strategy");
        using var reply = await SpeechJsonAsync(http, request, limit.Token).ConfigureAwait(false);
        return Transcript(ResponseString(reply.RootElement, "text"));
    }

    private async Task<AudioTranscriptionResult> TranscribeGigaAsync(ChatConnection connection, string token, string model, byte[] wav, CancellationToken ct)
    {
        using var upload = Request(connection, token, HttpMethod.Post, "files");
        var body = AudioForm(wav);
        body.Add(new StringContent("general"), "purpose");
        upload.Content = body;
        using var uploaded = await SpeechJsonAsync(gigaHttp, upload, ct).ConfigureAwait(false);
        string? id = ResponseString(uploaded.RootElement, "id");
        if (id is null || id.Length is 0 or > 160 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("GigaChat returned an invalid audio file ID.");
        bool removed = false;
        AudioTranscriptionResult transcript;
        try
        {
            using var request = Request(connection, token, HttpMethod.Post, "chat/completions");
            request.Content = JsonContent.Create(new { model, stream = false, messages = new[] { new { role = "user", content = TranscriptPrompt, attachments = new[] { id } } } });
            using var json = await SpeechJsonAsync(gigaHttp, request, ct).ConfigureAwait(false);
            var choice = FirstResult(json.RootElement, "choices");
            CheckFinish(choice, "finish_reason", "stop");
            transcript = Transcript(ResponseString(CatalogModel.Field(choice, "message"), "content"));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var deletion = Request(connection, token, HttpMethod.Post, "files/" + id + "/delete");
            try
            {
                using var response = await gigaHttp.SendAsync(deletion, HttpCompletionOption.ResponseHeadersRead, cleanup.Token).ConfigureAwait(false);
                removed = response.IsSuccessStatusCode;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        }
        return transcript with { CleanupFailed = !removed };
    }

    private static MultipartFormDataContent AudioForm(byte[] wav)
    {
        var body = new MultipartFormDataContent();
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        body.Add(file, "file", "recording.wav");
        return body;
    }

    private static async Task<JsonDocument> SpeechJsonAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        CheckResponse(response, request.RequestUri!);
        return JsonDocument.Parse(await ReadBoundedAsync(response.Content, ct, 512 * 1024).ConfigureAwait(false));
    }

    private static JsonElement FirstResult(JsonElement root, string field)
    {
        var array = CatalogModel.Field(root, field);
        return array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0 ? array[0] : throw new InvalidDataException("The provider returned no transcription text.");
    }
    private static void CheckFinish(JsonElement value, string key, string success)
    {
        if (ResponseString(value, key) is string finish && !string.Equals(finish, success, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The provider did not finish transcribing this segment.");
    }
    private static AudioTranscriptionResult Transcript(string? text) => text is null
        ? throw new InvalidDataException("The provider returned no transcription text.")
        : new(text.Trim() == "[NO_SPEECH]" ? "" : text.Trim());
}
