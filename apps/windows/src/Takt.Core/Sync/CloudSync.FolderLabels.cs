using System.Text.Json;
using System.Text.Json.Serialization;
using Takt.Core.Models;

namespace Takt.Core.Sync;

public sealed partial class CloudSync
{
    private const string FolderLabelsPath = "/v1/folder-labels";
    private sealed record FolderLabelSnapshot(string? Revision, FolderLabelWire State);
    private sealed record FolderLabelWrite(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BaseRevision,
        FolderLabelWire State);

    private async Task SynchronizeFolderLabelsAsync(Profile profile, int maxBytes, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var snapshot = await Authorized<FolderLabelSnapshot>(profile, FolderLabelsPath, null, ct);
            var remote = FolderLabelArchive.FromWire(snapshot.State);
            if (snapshot.Revision is null && !remote.IsEmpty) throw new InvalidDataException("Missing folder label revision.");
            var local = await store.ReadFolderLabelStorageAsync(profile.Workspace);
            var merged = FolderLabelArchive.Merge(local.LastSynced, local.Archive, remote);
            if (!merged.SameContent(remote))
            {
                var body = new FolderLabelWrite(snapshot.Revision, merged.ToWire());
                if (JsonSerializer.SerializeToUtf8Bytes(body, Wire.Json).Length > maxBytes)
                    throw new InvalidDataException("Ярлыки превышают допустимый размер запроса.");
                FolderLabelSnapshot saved;
                try { saved = await Authorized<FolderLabelSnapshot>(profile, FolderLabelsPath, body, ct, put: true); }
                catch (ApiException error) when (error.Code == "folder_labels_conflict" && attempt < 2) { continue; }
                if (saved.Revision is null || !FolderLabelArchive.FromWire(saved.State).SameContent(merged))
                    throw new InvalidDataException("The server returned a different folder label state.");
            }
            ct.ThrowIfCancellationRequested();
            if (!await store.AcknowledgeFolderLabelsAsync(profile.Workspace, local.Archive, merged)) return;
        }
    }
}
