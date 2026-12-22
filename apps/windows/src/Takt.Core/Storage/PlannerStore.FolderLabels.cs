using Takt.Core.Models;

namespace Takt.Core.Storage;

internal sealed record FolderLabelStorage(FolderLabelArchive Archive, FolderLabelArchive LastSynced);

public sealed partial class PlannerStore
{
    private sealed record StoredFolderLabels(FolderLabelWire Archive, FolderLabelWire LastSynced);

    public Task<FolderLabelArchive> ReadFolderLabelsAsync(string workspace) =>
        Locked(async () => (await ReadFolderLabelStorage(workspace)).Archive);

    public Task<FolderLabelArchive> EditFolderLabelsAsync(string workspace, Func<FolderLabelArchive, FolderLabelArchive> edit) =>
        Locked(async () =>
        {
            await CheckFolderLabelWorkspace(workspace);
            var before = await ReadFolderLabelStorage(workspace);
            var archive = edit(before.Archive);
            if (!archive.SameContent(before.Archive))
                await WriteFolderLabelStorage(workspace, archive, before.LastSynced);
            return archive;
        });

    internal Task<FolderLabelStorage> ReadFolderLabelStorageAsync(string workspace) => Locked(() => ReadFolderLabelStorage(workspace));

    internal Task<bool> AcknowledgeFolderLabelsAsync(string workspace, FolderLabelArchive before, FolderLabelArchive remote) =>
        Locked(async () =>
        {
            await CheckFolderLabelWorkspace(workspace);
            var current = await ReadFolderLabelStorage(workspace);
            var next = FolderLabelArchive.Merge(before, current.Archive, remote);
            if (!next.SameContent(current.Archive) || !remote.SameContent(current.LastSynced))
                await WriteFolderLabelStorage(workspace, next, remote);
            return !next.SameContent(remote);
        });

    private async Task CheckFolderLabelWorkspace(string workspace)
    {
        if ((await Setting("active") ?? "local") != workspace)
            throw new InvalidOperationException("Открытая библиотека изменилась.");
    }

    private async Task<FolderLabelStorage> ReadFolderLabelStorage(string workspace)
    {
        var stored = Deserialize<StoredFolderLabels>(await Setting("folder-labels:" + workspace));
        return stored is null ? new(FolderLabelArchive.Empty, FolderLabelArchive.Empty) :
            new(FolderLabelArchive.FromWire(stored.Archive), FolderLabelArchive.FromWire(stored.LastSynced));
    }

    private Task WriteFolderLabelStorage(string workspace, FolderLabelArchive archive, FolderLabelArchive lastSynced) =>
        Set("folder-labels:" + workspace, Serialize(new StoredFolderLabels(archive.ToWire(), lastSynced.ToWire())));
}
