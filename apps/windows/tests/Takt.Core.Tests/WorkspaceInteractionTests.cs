using System.Text;
using System.Text.Json;
using Takt.Core.Assistant;
using Takt.Core.Models;
using Takt.Core.Notes;
using Xunit;

namespace Takt.Core.Tests;

public sealed class WorkspaceInteractionTests
{
    [Fact]
    public void AttachedFolderContainsOnlyItsLiveTasksChecklistsAndNotes()
    {
        var folder = TaskRules.CreateFolder("Selected", 0);
        var task = TaskRules.CreateTask("Finished task", folder.Id);
        task.Fields!["description"] = Wire.Value("Task body");
        task.Fields["completedAt"] = Wire.Value("2026-01-02T03:04:05Z");
        var child = TaskRules.CreateItem(task.Id, "Read brief", 0);
        var other = TaskRules.CreateTask("Unrelated", "inbox");
        var library = Library.Empty with { Entities = new[] { folder, task, child, other }
            .Select(e => new Entity(e.Id, e.Type, e.Fields!, [])).ToList() };
        var note = NoteDocument.Create(NoteDocument.FolderKey(folder.Id)) with { Title = "Selected note", Text = "Takeaway" };
        var material = string.Join("\n", ChatFolderMaterial.Entries(library, [note, note with { DeletedAt = NoteDocument.Now, Text = "Trash" },
            note with { Folder = "inbox", Text = "Different folder" }], folder.Id));
        foreach (var expected in new[] { "[Completed task]", "Finished task", "Task body", "Read brief", "Selected note", "Takeaway" }) Assert.Contains(expected, material);
        foreach (var excluded in new[] { "Trash", "Unrelated", "Different folder" }) Assert.DoesNotContain(excluded, material);
    }

    [Fact]
    public void LongFolderEntriesKeepEveryUnicodeScalarAndLastEntry()
    {
        string entry = string.Concat(Enumerable.Repeat("ёж😀", 6000));
        var batches = ChatFolderMaterial.Batches([entry, "last"]).ToArray();
        Assert.True(batches.Length > 1);
        Assert.All(batches, part => Assert.InRange(new UTF8Encoding(false, true).GetByteCount(part), 1, 12000));
        Assert.Equal(entry + "\nlast\n", string.Concat(batches));
    }

    [Fact]
    public void OptionalTitleFallsBackToTextThenChecklistAndBlankProposalsFail()
    {
        var task = new ChatProposal(Wire.Id(), "task", Text: "\r\n First line \nDetails", Subtasks: ["One"]);
        ChatRules.Proposal(task, null);
        Assert.Equal("First line", ChatRules.CreationTitle(task));
        ChatRules.Proposal(task with { Text = null }, null);
        Assert.Equal("One", ChatRules.CreationTitle(task with { Text = null }));
        Assert.Throws<InvalidDataException>(() => ChatRules.Proposal(task with { Text = " ", Subtasks = [] }, null));
    }

    [Fact]
    public void FolderPinsAreScopedToTheThreadAndOldThreadsStillOpen()
    {
        var thread = new ChatThread(Wire.Id(), "local", "First", DateTimeOffset.UtcNow, []);
        var legacy = JsonSerializer.SerializeToNode(thread, Wire.Json)!.AsObject();
        legacy.Remove("folderPin");
        Assert.Null(legacy.Deserialize<ChatThread>(Wire.Json)!.FolderPin);
        foreach (string value in new[] { "@current", Wire.Id() })
        {
            var pinned = thread with { FolderPin = value };
            ChatRules.Thread(pinned);
            Assert.Equal(value, JsonSerializer.Deserialize<ChatThread>(JsonSerializer.Serialize(pinned, Wire.Json), Wire.Json)!.FolderPin);
        }
    }

    [Fact]
    public async Task TranscriptInsertionIsAtomicAndSurvivesReopening()
    {
        var directory = Directory.CreateTempSubdirectory("takt-transcript-");
        try
        {
            string path = Path.Combine(directory.FullName, "notes.db"), clip = Wire.Id();
            var doc = NoteDocument.Create("inbox") with { Text = "Existing" };
            using (var store = new NoteStore(path, pooling: false))
            {
                await store.InitializeAsync();
                await store.SaveAsync("local", null, doc);
                await Assert.ThrowsAsync<InvalidDataException>(() => store.AppendTranscriptAsync("local", doc.Id, clip, " "));
                Assert.Empty(await store.InsertedTranscriptsAsync("local", doc.Id));
                await Task.WhenAll(store.AppendTranscriptAsync("local", doc.Id, clip, "One\r\nTwo"), store.AppendTranscriptAsync("local", doc.Id, clip, "One\r\nTwo"));
            }
            using var reopened = new NoteStore(path, pooling: false);
            await reopened.InitializeAsync();
            Assert.Contains(clip, await reopened.InsertedTranscriptsAsync("local", doc.Id));
            Assert.Equal("Existing\n\nOne\nTwo", (await reopened.AppendTranscriptAsync("local", doc.Id, clip, "Repeated")).Document.Text);
        }
        finally { directory.Delete(recursive: true); }
    }
}
