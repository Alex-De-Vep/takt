using System.Text.Json;
using Takt.Core.Models;
using Takt.Core.Storage;
using Takt.Core.Sync;
using Xunit;

namespace Takt.Core.Tests;

public sealed class StorageAndSyncTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "takt-windows-test-" + Guid.NewGuid());
    private PlannerStore store = null!;
    public async Task InitializeAsync() { store = new(Path.Combine(directory, "tasks.sqlite")); await store.InitializeAsync(); }
    public Task DisposeAsync() { store.Dispose(); Directory.Delete(directory, true); return Task.CompletedTask; }
    private Task Connect() => store.ActivateAsync(new(TaskRulesTests.Profile, "sealed-fixture-refresh"), new(1, TaskRulesTests.LibraryId, "0", true, []));
    [Fact] public async Task LocalTaskSurvivesReopeningWithoutEnteringTheCloudQueue()
    {
        var edit = TaskRules.CreateTask("Local only", "today"); await store.EditAsync("local", [edit], 0);
        store.Dispose(); store = new(Path.Combine(directory, "tasks.sqlite")); await store.InitializeAsync();
        var library = await store.ReadAsync(); Assert.Single(library.Tasks); Assert.Empty(library.Queue); Assert.Null(library.Profile);
    }
    [Fact] public async Task FailedMultiEditTransactionLeavesNeitherTaskNorQueueEntry()
    {
        await Connect();
        var invalid = new Edit(Wire.Id(), "checklistItem", "create", new() { ["title"] = Wire.Value("Missing parent") });
        await Assert.ThrowsAsync<ArgumentException>(() => store.EditAsync(TaskRulesTests.Profile.Workspace, [TaskRules.CreateTask("Should roll back", "inbox"), invalid], 0));
        var library = await store.ReadAsync(); Assert.Empty(library.Tasks); Assert.Empty(library.Queue);
    }
    [Fact] public async Task SnapshotReplacementPreservesPendingChangesAndAcknowledgementIsAtomic()
    {
        await Connect(); var edit = TaskRules.CreateTask("Offline edit", "week");
        await store.EditAsync(TaskRulesTests.Profile.Workspace, [edit], 0);
        var queued = (await store.BatchAsync(TaskRulesTests.Profile.Workspace)).Single();
        await store.SnapshotAsync(TaskRulesTests.Profile.Workspace, new(1, TaskRulesTests.LibraryId, "0", true, []));
        Assert.Equal(queued.OperationId, (await store.BatchAsync(TaskRulesTests.Profile.Workspace)).Single().OperationId);
        var confirmed = queued.Overlay(null)! with { Revision = "1" };
        await store.AcceptAsync(TaskRulesTests.Profile.Workspace, [new(queued.OperationId, "applied", confirmed, null)]);
        var library = await store.ReadAsync(); Assert.Single(library.Tasks); Assert.Empty(library.Queue);
    }
    [Fact] public async Task RejectedEditsAreRetainedForExplicitReview()
    {
        await Connect(); await store.EditAsync(TaskRulesTests.Profile.Workspace, [TaskRules.CreateTask("Keep my text", "inbox")], 0);
        var queued = (await store.BatchAsync(TaskRulesTests.Profile.Workspace)).Single();
        await store.AcceptAsync(TaskRulesTests.Profile.Workspace, [new(queued.OperationId, "rejected", null, new("clock_skew"))]);
        Assert.Empty(await store.BatchAsync(TaskRulesTests.Profile.Workspace));
        var library = await store.ReadAsync(); Assert.Single(library.Tasks); Assert.Equal("clock_skew", library.Queue.Single().Error);
    }
    [Fact] public async Task SigningOutPreservesBothLocalAndAccountWorkspaces()
    {
        await store.EditAsync("local", [TaskRules.CreateTask("Personal local task", "inbox")], 0); await Connect();
        await store.EditAsync(TaskRulesTests.Profile.Workspace, [TaskRules.CreateTask("Account task", "inbox")], 0);
        await store.UseLocalAsync(); Assert.Equal("Personal local task", (await store.ReadAsync()).Tasks.Single().Text("title"));
        await Connect(); Assert.Equal("Account task", (await store.ReadAsync()).Tasks.Single().Text("title"));
    }
    [Fact] public async Task LoginCopiesLocalTasksOnceWithoutReplacingCloudRecords()
    {
        var existing = TaskRules.CreateTask("Local version", "inbox");
        var folder = TaskRules.CreateFolder("Personal", 0);
        var task = TaskRules.CreateTask("Copy me", folder.Id);
        var item = TaskRules.CreateItem(task.Id, "Check me", 0);
        await store.EditAsync("local", [existing, folder, task, item], 0);
        var remoteFields = new Dictionary<string, JsonElement>(existing.Fields!) { ["title"] = Wire.Value("Cloud version") };
        var remote = new Entity(existing.Id, "task", remoteFields, [], Revision: "1");
        var api = new FakeApi { LoginSnapshot = new(1, TaskRulesTests.LibraryId, "1", true, [remote]) };
        var sync = new CloudSync(store, api, new FixtureVault());

        await sync.LoginAsync(TaskRulesTests.Profile.Origin, TaskRulesTests.Profile.Email, "fixture-password", true, copyLocalTasks: true);
        var cloud = await store.ReadAsync();
        Assert.Equal("Cloud version", cloud.Tasks.Single(entry => entry.Id == existing.Id).Text("title"));
        Assert.Equal(folder.Id, cloud.Location(cloud.Tasks.Single(entry => entry.Id == task.Id)));
        Assert.Equal(item.Id, Assert.Single(cloud.Items(task.Id)).Id);
        Assert.Equal(new[] { folder.Id, task.Id, item.Id }, cloud.Queue.Select(entry => entry.Mutation.EntityId));

        await store.UseLocalAsync();
        Assert.Equal("Local version", (await store.ReadAsync()).Tasks.Single(entry => entry.Id == existing.Id).Text("title"));
        await sync.LoginAsync(TaskRulesTests.Profile.Origin, TaskRulesTests.Profile.Email, "fixture-password", true, copyLocalTasks: true);
        Assert.Equal(3, (await store.ReadAsync()).Queue.Count);
    }
    [Fact] public async Task FailedCopyLeavesTheLocalLibraryActiveAndTheOutboxEmpty()
    {
        var local = TaskRules.CreateTask("Keep locally", "inbox");
        await store.EditAsync("local", [local], 0);
        var invalid = new Edit(Wire.Id(), "task", "create", []);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ActivateAsync(new(TaskRulesTests.Profile, "sealed-test"),
            new(1, TaskRulesTests.LibraryId, "0", true, []), [local, invalid]));
        var library = await store.ReadAsync();
        Assert.Null(library.Profile);
        Assert.Equal(local.Id, Assert.Single(library.Tasks).Id);
        Assert.Empty(await store.BatchAsync(TaskRulesTests.Profile.Workspace));
    }
    [Fact] public async Task RecoverableRefreshReplaysThePersistedOperationAfterALostResponse()
    {
        await Connect(); var api = new FakeApi { FailRefreshOnce = true };
        var first = new CloudSync(store, api, new FixtureVault());
        await Assert.ThrowsAsync<IOException>(() => first.SynchronizeAsync());
        string operation = (await store.ConnectionAsync())!.RefreshOperationId!; Assert.NotEmpty(operation);
        // New engine simulates process restart with no cached access token.
        await new CloudSync(store, api, new FixtureVault()).SynchronizeAsync();
        Assert.Equal(2, api.RefreshOperations.Count); Assert.All(api.RefreshOperations, value => Assert.Equal(operation, value));
        Assert.Null((await store.ConnectionAsync())!.RefreshOperationId);
    }
    [Fact] public async Task RevokedSessionKeepsPendingEditsAndCachedTasks()
    {
        await Connect(); await store.EditAsync(TaskRulesTests.Profile.Workspace, [TaskRules.CreateTask("Unsent task", "inbox")], 0);
        var api = new FakeApi { Revoke = true };
        var error = await Assert.ThrowsAsync<ApiException>(() => new CloudSync(store, api, new FixtureVault()).SynchronizeAsync());
        Assert.Equal(401, error.Status); Assert.Null((await store.ConnectionAsync())!.Credential);
        var library = await store.ReadAsync(); Assert.Single(library.Tasks); Assert.Single(library.Queue); Assert.NotNull(library.Profile);
    }
    [Fact] public async Task LegacyRefreshDoesNotReplayAnUncertainCredential()
    {
        await Connect(); var api = new FakeApi { Recoverable = false, FailRefreshOnce = true };
        await Assert.ThrowsAsync<IOException>(() => new CloudSync(store, api, new FixtureVault()).SynchronizeAsync());
        var error = await Assert.ThrowsAsync<ApiException>(() => new CloudSync(store, api, new FixtureVault()).SynchronizeAsync());
        Assert.Equal("sign_in_required", error.Code); Assert.Single(api.RefreshOperations);
    }

    [Fact]
    public async Task FolderLabelSyncRetriesConflictsAndKeepsAssignmentsEditedDuringTheRequest()
    {
        await Connect();
        string workspace = TaskRulesTests.Profile.Workspace;
        string folder = Wire.Id();
        var task = new FolderLabelTarget("task", Wire.Id());
        var note = new FolderLabelTarget("note", Wire.Id());
        var archive = await store.EditFolderLabelsAsync(workspace, labels => labels.Save(folder, null, "Review", 0x3584E4, task));
        var review = Assert.Single(archive.Options(folder, []));
        var remoteLabel = new FolderLabel(Wire.Id(), folder, "Waiting", 0x009977);
        string? revision = null;
        var state = Wire.Value(new { labels = Array.Empty<FolderLabel>(), assignments = Array.Empty<object>() });
        int writes = 0;
        var api = new FakeApi
        {
            FolderLabels = async body =>
            {
                if (body is null) return new { revision, state };
                var request = Wire.Value(body);
                var baseRevision = request.GetProperty("baseRevision");
                Assert.Equal(revision, baseRevision.GetString());
                if (++writes == 1)
                {
                    Assert.Equal(JsonValueKind.Null, baseRevision.ValueKind);
                    revision = new string('a', 64);
                    state = Wire.Value(new { labels = new[] { remoteLabel }, assignments = Array.Empty<object>() });
                    throw new ApiException(409, "folder_labels_conflict");
                }
                state = request.GetProperty("state");
                revision = new string(writes == 2 ? 'b' : 'c', 64);
                if (writes == 2) await store.EditFolderLabelsAsync(workspace, current => current.Toggle(review.Id, note, folder));
                return new { revision, state };
            }
        };
        var sync = new CloudSync(store, api, new FixtureVault()) { FolderLabelsEnabled = true };
        await sync.SynchronizeAsync();
        Assert.Equal(3, writes);
        Assert.Equal(2, state.GetProperty("labels").GetArrayLength());
        Assert.Equal(2, state.GetProperty("assignments").GetArrayLength());
        await sync.SynchronizeAsync();
        Assert.Equal(3, writes);

        store.Dispose();
        store = new(Path.Combine(directory, "tasks.sqlite"));
        await store.InitializeAsync();
        var persisted = await store.ReadFolderLabelsAsync(workspace);
        Assert.True(persisted.HasLabel(task, review.Id));
        Assert.True(persisted.HasLabel(note, review.Id));
        Assert.True(persisted.Contains(remoteLabel.Id));
        Assert.True((await store.ReadFolderLabelsAsync("local")).IsEmpty);
    }

    private sealed class FixtureVault : ICredentialVault
    {
        public string Seal(string scope, string plaintext) => "sealed-" + plaintext;
        public string Open(string scope, string ciphertext) => ciphertext[7..];
    }
    private sealed class FakeApi : IApiClient
    {
        public bool FailRefreshOnce { get; set; }
        public bool Revoke { get; init; }
        public bool Recoverable { get; init; } = true;
        public Snapshot? LoginSnapshot { get; init; }
        public Func<object?, Task<object>>? FolderLabels { get; init; }
        public List<string?> RefreshOperations { get; } = [];
        public async Task<T> SendAsync<T>(string origin, string path, object? body = null, string? token = null, CancellationToken cancellation = default)
        {
            object response;
            switch (path)
            {
                case "/v1/config": response = new Config(1, DateTimeOffset.UtcNow,
                    new(RefreshOperationVersion: Recoverable ? 1 : null, FolderLabelsVersion: FolderLabels is null ? null : 1)); break;
                case "/v1/auth/login" when LoginSnapshot is not null: response = new Tokens("fixture-access", "fixture-refresh", 900); break;
                case "/v1/me" when LoginSnapshot is not null: response = new Account(TaskRulesTests.Profile.Email, TaskRulesTests.LibraryId); break;
                case "/v1/sync/snapshot" when LoginSnapshot is not null: response = LoginSnapshot; break;
                case "/v1/auth/refresh":
                    var data = Wire.Value(body); RefreshOperations.Add(data.TryGetProperty("operationId", out var op) ? op.GetString() : null);
                    if (FailRefreshOnce) { FailRefreshOnce = false; throw new IOException("Simulated lost response"); }
                    if (Revoke) throw new ApiException(401, "unauthorized");
                    response = new Tokens("fixture-access", "fixture-successor", 900); break;
                case "/v1/sync/changes?cursor=0": response = new ChangePage(TaskRulesTests.LibraryId, [], "0", false); break;
                case "/v1/folder-labels" when FolderLabels is not null: response = await FolderLabels(body); break;
                default: throw new InvalidOperationException("Unexpected test request: " + path);
            }
            return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(response, Wire.Json), Wire.Json)!;
        }
        public Task<T> PutAsync<T>(string origin, string path, object body, string? token = null, CancellationToken cancellation = default) =>
            SendAsync<T>(origin, path, body, token, cancellation);
    }
}
