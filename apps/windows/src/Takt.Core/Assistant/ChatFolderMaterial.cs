using System.Text;

namespace Takt.Core.Assistant;

public static class ChatFolderMaterial
{
    public static IEnumerable<string> Entries(Models.Library library, IEnumerable<Notes.NoteDocument> notes, string folderId)
    {
        foreach (var task in library.Tasks.Where(t => t.Placement == folderId))
        {
            var entry = new StringBuilder(task.Completed ? "[Completed task] " : "[Task] ").AppendLine(task.Text("title"));
            entry.AppendLine(task.Text("description"));
            foreach (var item in library.Items(task.Id))
                entry.Append(item.Flag("isCompleted") ? "[x] " : "[ ] ").AppendLine(item.Text("title"));
            yield return entry.ToString();
        }
        foreach (var note in notes.Where(n => n.FolderId() == folderId && n.DeletedAt is null && !n.IsPurged && !n.Expired(Notes.NoteDocument.Now)))
            yield return "[Note] " + note.Title + "\n" + note.Text.Replace("\uFFFC", "");
    }

    internal const int BatchBytes = 12000;

    public static IEnumerable<string> Batches(IEnumerable<string> entries)
    {
        var buffer = new StringBuilder();
        int bytes = 0;
        foreach (var entry in entries)
        {
            foreach (var rune in (entry + "\n").EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > BatchBytes)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                    bytes = 0;
                }
                buffer.Append(rune.ToString());
                bytes += rune.Utf8SequenceLength;
            }
        }
        if (bytes > 0) yield return buffer.ToString();
    }
}

public sealed partial class ChatClient
{
    public async Task<ChatReply> CompleteWithFolderAsync(ChatConnection connection, string key, ChatMessage[] history,
        ChatContext context, IEnumerable<string> entries, CancellationToken ct, IProgress<string>? progress = null)
    {
        using var batches = ChatFolderMaterial.Batches(entries).GetEnumerator();
        if (context.Folder is null) return await CompleteAsync(connection, key, history, context, ct, progress);
        if (!batches.MoveNext()) return await CompleteAsync(connection, key, history, context, ct, progress, "This folder contains no tasks or notes.");
        string first = batches.Current;
        if (!batches.MoveNext())
            return await CompleteAsync(connection, key, history, context, ct, progress, first);

        var question = history.Last(m => m.Role == "user").Text;
        var folderContext = context with { Task = null, Note = null };
        string digest = "";
        async Task IncludeAsync(string batch)
        {
            ct.ThrowIfCancellationRequested();
            string request = "Update short working notes for the final answer to the user's question. Preserve relevant names, counts, exceptions and earlier findings. Return only working notes under 3000 characters.\nQuestion:\n" +
                question + "\nEarlier working notes:\n" + digest;
            var instruction = new ChatMessage(Guid.NewGuid().ToString("D"), "user", request, DateTimeOffset.UtcNow, []);
            var result = await CompleteAsync(connection with { Tools = false }, key, [instruction], folderContext, ct, folderMaterial: batch);
            ChatRules.Text(result.Text, ChatFolderMaterial.BatchBytes * 2, true);
            digest = result.Text;
        }
        await IncludeAsync(first);
        do { await IncludeAsync(batches.Current); } while (batches.MoveNext());
        return await CompleteAsync(connection, key, history, context, ct, progress, digest);
    }
}
