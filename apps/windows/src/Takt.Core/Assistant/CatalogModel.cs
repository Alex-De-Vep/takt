using System.Text.Json;

namespace Takt.Core.Assistant;

public sealed record CatalogModel(string Id, bool Chat, bool? Transcription)
{
    public static CatalogModel Describe(ChatConnection connection, string id, JsonElement row = default)
    {
        string name = id.ToLowerInvariant();
        bool dedicated = name == "whisper-1" || name.StartsWith("gpt-4o-transcribe") || name.StartsWith("gpt-4o-mini-transcribe") || name == "gpt-transcribe";
        var caps = Field(row, "capabilities");
        var architecture = Field(row, "architecture");
        bool? audio = Contains(Field(row, "input_modalities"), "audio") ?? Contains(Field(architecture, "input_modalities"), "audio");
        bool? announced = Boolean(Field(caps, "audio_transcription")) ?? Boolean(Field(row, "supports_transcription"));
        bool? chat = Boolean(Field(caps, "completion_chat"));
        var mode = Field(Field(row, "model_info"), "mode");
        if (mode.ValueKind != JsonValueKind.String) mode = Field(row, "mode");
        string? kind = mode.ValueKind == JsonValueKind.String ? mode.GetString() : null;
        bool? speech = connection.Provider switch
        {
            "giga" => audio ?? (name.StartsWith("embeddings") ? false : name is "gigachat" or "gigachat-pro" or "gigachat-max" or "gigachat-2" or "gigachat-2-lite" or "gigachat-2-pro" or "gigachat-2-max" or "gigachat-3-ultra" ? true : null),
            "gemini" => audio ?? (name is "gemini-2.5-flash" or "gemini-2.5-flash-lite" or "gemini-2.5-pro" or "gemini-3-flash-preview" or "gemini-3.1-flash-lite" or "gemini-3.5-flash" or "gemini-3.5-flash-lite" or "gemini-3.8-flash" or "gemini-3.5-transcribe" ? true : null),
            "openai" => announced ?? dedicated,
            "mistral" => Contains(Field(Field(row, "audio_transcription_capabilities"), "modes"), "offline") ?? announced ?? name.Contains("transcribe"),
            "grok" => name == "grok-voice-transcribe-2.0",
            "openrouter" => Contains(Field(architecture, "output_modalities"), "transcription"),
            "litellm" or "custom" when connection.Protocol == "openai" => kind is not null ? kind == "audio_transcription" : announced ??
                (dedicated || name.StartsWith("whisper-large-v3") ? true : null),
            _ => false
        };
        bool onlySpeech = dedicated || kind == "audio_transcription" || name == "gemini-3.5-transcribe" ||
            speech == true && connection.Provider is not ("giga" or "gemini");
        bool otherEndpoint = name.StartsWith("embeddings") || name.StartsWith("text-embedding-") ||
            connection.Provider == "openai" && (name.StartsWith("tts-") || name.Contains("-tts") || name.StartsWith("dall-e-") ||
                name.StartsWith("gpt-image-") || name.StartsWith("sora-") || name.Contains("realtime") || name.Contains("moderation"));
        bool supportsChat = chat ?? (kind is null ? !onlySpeech && !otherEndpoint : kind == "chat");
        return new(id, supportsChat, speech);
    }

    internal static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
    private static bool? Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    private static bool? Contains(JsonElement array, string value) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && string.Equals(v.GetString(), value, StringComparison.OrdinalIgnoreCase)) : null;
}
