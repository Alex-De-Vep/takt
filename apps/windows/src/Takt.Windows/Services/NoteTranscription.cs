using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using NAudio.Wave;
using Takt.Core.Assistant;

namespace Takt.Windows.Services;

public sealed record TranscriptionSettings(string Endpoint = "", string Model = "", string? ConnectionId = null)
{
    private static string PathName => Path.Combine(Preferences.DirectoryPath, "transcription.json");
    public static TranscriptionSettings Read() => File.Exists(PathName) ? JsonSerializer.Deserialize<TranscriptionSettings>(File.ReadAllText(PathName)) ?? new() : new();
    public static void Clear() => File.Delete(PathName);
    public void Save()
    {
        if (ConnectionId is null) throw new ArgumentException("Choose a connected transcription model.");
        _ = Address(Endpoint);
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 512 || Model.Any(char.IsControl)) throw new ArgumentException("Choose a transcription model.");
        Directory.CreateDirectory(Preferences.DirectoryPath);
        File.WriteAllText(PathName + ".tmp", JsonSerializer.Serialize(this)); File.Move(PathName + ".tmp", PathName, true);
    }
    public SavedChatConnection? ConnectedProvider()
    {
        if (ConnectionId is null || string.IsNullOrEmpty(Model)) return null;
        var chat = ChatSettings.Read(Preferences.DirectoryPath);
        var provider = chat.Connections.FirstOrDefault(c => c.Id == ConnectionId);
        return provider is not null && provider.Capability(Model).Transcription == true &&
            provider.Models.Contains(Model) && !chat.HiddenModels.Contains(ConnectionId + "/" + Model) &&
            ChatClient.TranscriptionEndpoint(provider.Connection, Model)?.AbsoluteUri == Endpoint ? provider : null;
    }
    public static Uri Address(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Enter the full HTTPS URL of an OpenAI-compatible audio/transcriptions endpoint.");
        return uri;
    }
}
public sealed record TranscriptionProgress(int Completed, int Total, int Current);
public sealed class TranscriptionSegmentException(int index, int total, Exception inner, bool canSkip = true)
    : Exception($"Segment {index + 1} of {total} could not be transcribed. Completed parts are saved on this device.", inner)
{
    public bool CanSkip { get; } = canSkip;
    public int Index { get; } = index;
    public int Total { get; } = total;
}
public static class NoteTranscription
{
    // A journal is specific to the audio bytes, destination and model. Resuming
    // sends only unfinished parts; neither cancellation nor a failed upload erases
    // a provider response already committed to disk.
    private sealed record Journal(int Version, string AudioHash, string Endpoint, string Model, List<string?> Parts, HashSet<int> Skipped, string? ConnectionId = null);
    private static string JournalPath(NoteAudioClip clip) => clip.Path + ".transcription.json";
    public static string PreviewPath(NoteAudioClip clip) => clip.Path + ".transcript.txt";
    public sealed record ClipState(int Completed, int Total, bool HasSkipped, string? Endpoint, string? Model, string? ConnectionId)
    {
        public bool Ready => Total > 0 && Completed == Total;
    }
    public static ClipState State(NoteAudioClip clip)
    {
        if (!File.Exists(JournalPath(clip))) return new(0, 0, false, null, null, null);
        var saved = ReadCheckpoint(clip);
        return new(saved.Parts.Where((p, i) => p is not null || saved.Skipped.Contains(i)).Count(),
            saved.Parts.Count, saved.Skipped.Count > 0, saved.Endpoint, saved.Model, saved.ConnectionId);
    }
    private static Journal ReadCheckpoint(NoteAudioClip clip)
    {
        if (new FileInfo(JournalPath(clip)).Length > 16 * 1024 * 1024) throw new InvalidDataException("The saved transcription progress is too large.");
        var saved = JsonSerializer.Deserialize<Journal>(File.ReadAllText(JournalPath(clip)));
        if (saved is not { Version: 1, Parts: not null, Skipped: not null } || saved.Skipped.Any(i => i < 0 || i >= saved.Parts.Count))
            throw new InvalidDataException("The saved transcription progress could not be read.");
        return saved;
    }
    public static bool HasPreview(NoteAudioClip clip) => File.Exists(PreviewPath(clip));
    public static string ReadPreview(NoteAudioClip clip)
    {
        var info = new FileInfo(PreviewPath(clip));
        if (File.Exists(JournalPath(clip)) && (!info.Exists || File.GetLastWriteTimeUtc(JournalPath(clip)) > info.LastWriteTimeUtc))
            return Joined(ReadCheckpoint(clip));
        if (info.Length > 4 * 1024 * 1024) throw new InvalidDataException("The saved transcript is too large to review.");
        return File.ReadAllText(info.FullName);
    }
    public static async Task SavePreviewAsync(NoteAudioClip clip, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024) throw new InvalidDataException("The transcript exceeds the 4 MiB local preview limit.");
        string path = PreviewPath(clip), temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, text); File.Move(temporary, path, true);
    }
    private static async Task SaveJournalAsync(NoteAudioClip clip, Journal journal)
    {
        string path = JournalPath(clip), temporary = path + ".tmp";
        // Intentionally independent of the upload cancellation token: finish the
        // local commit even if Cancel is pressed after a successful response.
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(journal)); File.Move(temporary, path, true);
    }
    private static async Task<Journal> ReadJournalAsync(NoteAudioClip clip, TranscriptionSettings settings, int count, CancellationToken ct)
    {
        await using var file = File.OpenRead(clip.Path);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        string endpoint = TranscriptionSettings.Address(settings.Endpoint).AbsoluteUri;
        if (File.Exists(JournalPath(clip)))
        {
            var saved = ReadCheckpoint(clip);
            if (saved.Version == 1 && saved.AudioHash == hash && saved.Endpoint == endpoint && saved.Model == settings.Model && (saved.ConnectionId is null || saved.ConnectionId == settings.ConnectionId) && saved.Parts?.Count == count && saved.Skipped is not null && saved.Skipped.All(i => i >= 0 && i < count)) return saved;
            throw new InvalidOperationException("Saved progress belongs to different audio or transcription settings. Keep those settings to resume, or export the recording and start a separate transcription.");
        }
        return new(1, hash, endpoint, settings.Model, Enumerable.Repeat<string?>(null, count).ToList(), [], settings.ConnectionId);
    }
    private static (int Bytes, int Count) Layout(WaveFileReader reader, TranscriptionSettings settings)
    {
        var format = reader.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.Pcm || format.BitsPerSample != 16 || format.Channels is < 1 or > 2 || format.SampleRate is < 8000 or > 48000 || reader.TotalTime > TimeSpan.FromHours(2))
            throw new InvalidDataException("Transcription requires a mono or stereo PCM16 WAV recording of at most two hours.");
        int bytes = checked(format.AverageBytesPerSecond * 120);
        if (settings.ConnectionId != null && TranscriptionSettings.Address(settings.Endpoint).Host == "generativelanguage.googleapis.com")
            bytes = Math.Min(bytes, 13_999_900 / format.BlockAlign * format.BlockAlign);
        return (bytes, checked((int)((reader.Length + bytes - 1) / bytes)));
    }
    public static async Task SkipSegmentAsync(NoteAudioClip clip, TranscriptionSettings settings, int index, CancellationToken ct)
    {
        using var reader = new WaveFileReader(clip.Path); var layout = Layout(reader, settings);
        var saved = await ReadJournalAsync(clip, settings, layout.Count, ct);
        if (index < 0 || index >= saved.Parts.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (saved.Parts[index] is not null) return;
        saved.Skipped.Add(index); await SaveJournalAsync(clip, saved);
        await SavePreviewAsync(clip, Joined(saved));
    }
    private static string Joined(Journal saved) => string.Join("\n", saved.Parts.Select((p, i) => saved.Skipped.Contains(i) ? $"[Segment {i + 1} skipped]" : p).Where(p => p is not null)).Trim();
    public static async Task<string> TranscribeAsync(NoteAudioClip clip, TranscriptionSettings settings, CancellationToken ct, IProgress<TranscriptionProgress>? progress = null)
    {
        var provider = settings.ConnectedProvider() ?? throw new InvalidOperationException("The transcription connection changed. Choose a model in Settings.");
        string key = provider.Key();
        var client = new ChatClient();
        using var reader = new WaveFileReader(clip.Path); var layout = Layout(reader, settings);
        if (layout.Count == 0) throw new InvalidDataException("This recording has no audio to transcribe.");
        var saved = await ReadJournalAsync(clip, settings, layout.Count, ct);
        for (int index = 0; index < layout.Count; ++index)
        {
            ct.ThrowIfCancellationRequested();
            int completed = saved.Parts.Count(p => p is not null) + saved.Skipped.Count(i => saved.Parts[i] is null);
            progress?.Report(new(completed, layout.Count, index + 1));
            if (saved.Parts[index] is not null || saved.Skipped.Contains(index)) continue;
            try
            {
                reader.Position = (long)index * layout.Bytes;
                using var wav = new MemoryStream();
                using (var writer = new WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(wav), reader.WaveFormat))
                {
                    byte[] block = new byte[8192]; int remaining = layout.Bytes;
                    while (remaining > 0)
                    {
                        int n = reader.Read(block, 0, Math.Min(block.Length, remaining));
                        if (n == 0) break; writer.Write(block, 0, n); remaining -= n;
                    }
                }
                var part = await client.TranscribeWavAsync(provider.Connection, key, settings.Model, wav.ToArray(), ct);
                saved.Parts[index] = part.Text;
                if (Encoding.UTF8.GetByteCount(Joined(saved)) > 4 * 1024 * 1024) { saved.Parts[index] = null; throw new InvalidDataException("The transcript exceeds the 4 MiB preview limit. Completed parts remain saved."); }
                await SaveJournalAsync(clip, saved); await SavePreviewAsync(clip, Joined(saved));
                if (part.CleanupFailed) throw new InvalidOperationException("The transcript was saved, but GigaChat could not remove the uploaded audio file.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or InvalidDataException or JsonException)
            { throw new TranscriptionSegmentException(index, layout.Count, error, saved.Parts[index] is null); }
        }
        ct.ThrowIfCancellationRequested();
        return Joined(saved);
    }

}
