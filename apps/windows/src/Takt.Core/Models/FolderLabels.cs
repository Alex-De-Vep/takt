using System.Globalization;

namespace Takt.Core.Models;

public sealed record FolderLabel(string Id, string FolderId, string Name, int Rgb);
public readonly record struct FolderLabelTarget(string Kind, string Id);

public sealed class FolderLabelArchive
{
    private readonly Dictionary<string, FolderLabel> labels;
    private readonly Dictionary<FolderLabelTarget, HashSet<string>> assignments;

    private FolderLabelArchive(Dictionary<string, FolderLabel> labels,
        Dictionary<FolderLabelTarget, HashSet<string>> assignments)
    {
        this.labels = labels;
        this.assignments = assignments;
    }

    public static FolderLabelArchive Empty { get; } = new([], []);
    public bool IsEmpty => labels.Count == 0;
    public bool Contains(string id) => labels.ContainsKey(id);
    public bool HasLabel(FolderLabelTarget target, string id) => assignments.TryGetValue(target, out var ids) && ids.Contains(id);

    public FolderLabel[] Options(string? folderId, IEnumerable<FolderLabelTarget> targets)
    {
        HashSet<string> ids = folderId is null ? [] : labels.Values.Where(label => label.FolderId == folderId).Select(label => label.Id).ToHashSet();
        foreach (var target in targets)
            if (assignments.TryGetValue(target, out var assigned)) ids.UnionWith(assigned);
        return ids.Select(id => labels[id])
            .OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(label => label.Id, StringComparer.Ordinal).ToArray();
    }

    public FolderLabelArchive Save(string folderId, FolderLabel? original, string name, int rgb, FolderLabelTarget? target = null)
    {
        if (!ValidId(folderId)) throw new ArgumentException("Папка ярлыка недоступна.");
        if (name != original?.Name)
        {
            name = name.Trim();
            if (name.Length == 0 || name.EnumerateRunes().Count() > 60 || name.Contains('\0'))
                throw new ArgumentException("Введите название ярлыка длиной до 60 символов.");
        }
        if (rgb is < 0 or > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(rgb));

        var label = new FolderLabel(original?.Id ?? Wire.Id(), folderId, name, rgb);
        if (original is not null)
        {
            if (!labels.TryGetValue(original.Id, out var current) || current.FolderId != folderId)
                throw new InvalidOperationException("Этот ярлык больше недоступен.");
            label = label with
            {
                Name = name == original.Name ? current.Name : name,
                Rgb = rgb == original.Rgb ? current.Rgb : rgb
            };
        }
        if (label.Name != labels.GetValueOrDefault(label.Id)?.Name && labels.Values.Any(other =>
            other.Id != label.Id && other.FolderId == folderId &&
            CultureInfo.InvariantCulture.CompareInfo.Compare(other.Name, label.Name,
                CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0))
            throw new ArgumentException("В этой папке уже есть ярлык с таким названием.");

        var updated = new FolderLabelArchive(new(labels) { [label.Id] = label }, assignments);
        return target is { } card && !updated.HasLabel(card, label.Id) ? updated.Toggle(label.Id, card, folderId) : updated;
    }

    public FolderLabelArchive Toggle(string id, FolderLabelTarget target, string? folderId)
    {
        if (target.Kind is not ("note" or "task") || !ValidId(target.Id))
            throw new ArgumentException("Карточка для ярлыка недоступна.");
        if (!labels.TryGetValue(id, out var label) || !HasLabel(target, id) && label.FolderId != folderId)
            throw new InvalidOperationException("Этот ярлык недоступен в текущей папке.");
        var ids = new HashSet<string>(assignments.GetValueOrDefault(target) ?? []);
        if (!ids.Remove(id)) ids.Add(id);
        var updated = new Dictionary<FolderLabelTarget, HashSet<string>>(assignments);
        if (ids.Count == 0) updated.Remove(target);
        else updated[target] = ids;
        return new(labels, updated);
    }

    public FolderLabelArchive Delete(string id)
    {
        var updated = new Dictionary<string, FolderLabel>(labels);
        updated.Remove(id);
        return new(updated, assignments.Select(pair => (pair.Key, Ids: pair.Value.Where(label => label != id).ToHashSet()))
            .Where(pair => pair.Ids.Count != 0).ToDictionary(pair => pair.Key, pair => pair.Ids));
    }

    public bool SameContent(FolderLabelArchive other) =>
        labels.Count == other.labels.Count && labels.All(pair => other.labels.GetValueOrDefault(pair.Key) == pair.Value) &&
        assignments.Count == other.assignments.Count && assignments.All(pair =>
            other.assignments.TryGetValue(pair.Key, out var ids) && pair.Value.SetEquals(ids));

    internal static FolderLabelArchive Merge(FolderLabelArchive baseline, FolderLabelArchive local, FolderLabelArchive remote)
    {
        // Match macOS and Android: deletions win, while names, colors and individual assignments merge independently.
        var merged = new Dictionary<string, FolderLabel>(remote.labels);
        foreach (string deleted in baseline.labels.Keys.Except(local.labels.Keys)) merged.Remove(deleted);
        foreach (var (id, label) in local.labels)
        {
            if (!baseline.labels.TryGetValue(id, out var original)) merged[id] = label;
            else if (merged.TryGetValue(id, out var incoming))
                merged[id] = incoming with
                {
                    Name = label.Name == original.Name ? incoming.Name : label.Name,
                    Rgb = label.Rgb == original.Rgb ? incoming.Rgb : label.Rgb
                };
        }

        var links = new Dictionary<FolderLabelTarget, HashSet<string>>();
        foreach (var target in local.assignments.Keys.Union(remote.assignments.Keys))
        {
            var original = baseline.assignments.GetValueOrDefault(target) ?? [];
            var edited = local.assignments.GetValueOrDefault(target) ?? [];
            var ids = new HashSet<string>(remote.assignments.GetValueOrDefault(target) ?? []);
            ids.UnionWith(edited.Except(original));
            ids.ExceptWith(original.Except(edited));
            ids.IntersectWith(merged.Keys);
            if (ids.Count > 0) links.Add(target, ids);
        }
        return new(merged, links);
    }

    internal FolderLabelWire ToWire() => new(
        labels.Values.OrderBy(label => label.Id, StringComparer.Ordinal).ToArray(),
        assignments.OrderBy(pair => pair.Key.Kind, StringComparer.Ordinal).ThenBy(pair => pair.Key.Id, StringComparer.Ordinal)
            .Select(pair => new FolderLabelAssignment(pair.Key.Kind, pair.Key.Id, pair.Value.Order(StringComparer.Ordinal).ToArray())).ToArray());

    internal static FolderLabelArchive FromWire(FolderLabelWire? state)
    {
        var labels = new Dictionary<string, FolderLabel>();
        var assignments = new Dictionary<FolderLabelTarget, HashSet<string>>();
        if (state?.Labels is null || state.Assignments is null) throw new InvalidDataException("Incomplete folder label snapshot.");
        foreach (var label in state.Labels)
            if (label is null || !ValidId(label.Id) || !ValidId(label.FolderId) || string.IsNullOrWhiteSpace(label.Name) ||
                label.Name.Length > 8192 || label.Name.Contains('\0') || label.Rgb is < 0 or > 0xFFFFFF || !labels.TryAdd(label.Id, label))
                throw new InvalidDataException("Invalid folder label.");
        foreach (var assignment in state.Assignments)
        {
            if (assignment is null || assignment.Kind is not ("note" or "task") || !ValidId(assignment.TargetId) ||
                assignment.LabelIds is not { Length: > 0 } ids || ids.Any(id => id is null || !labels.ContainsKey(id)) ||
                ids.Distinct().Count() != ids.Length || !assignments.TryAdd(new(assignment.Kind, assignment.TargetId), ids.ToHashSet()))
                throw new InvalidDataException("Invalid folder label assignment.");
        }
        return new(labels, assignments);
    }

    private static bool ValidId(string? id) => Guid.TryParseExact(id, "D", out var value) && value.ToString("D") == id;
}

internal sealed record FolderLabelAssignment(string Kind, string TargetId, string[] LabelIds);
internal sealed record FolderLabelWire(FolderLabel[] Labels, FolderLabelAssignment[] Assignments);
