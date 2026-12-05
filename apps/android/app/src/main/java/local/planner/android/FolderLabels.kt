package local.planner.android

import com.google.gson.JsonObject
import java.io.IOException
import java.text.Normalizer
import java.util.Locale
import java.util.UUID

internal data class FolderLabel(val id: String, val folderId: String, val name: String, val rgb: Int)
internal enum class LabelTargetKind { task, note }
internal data class LabelTarget(val kind: LabelTargetKind, val id: String)

internal data class FolderLabelArchive(
    val labels: Map<String, FolderLabel> = emptyMap(),
    val assignments: Map<LabelTarget, Set<String>> = emptyMap(),
) {
    fun forTarget(target: LabelTarget) = sort(assignments[target].orEmpty().mapNotNull(labels::get))

    fun allLabels(): List<FolderLabel> = sort(labels.values)

    fun options(folderId: String?, targets: Iterable<LabelTarget>): List<FolderLabel> {
        val ids = labels.values.filter { it.folderId == folderId }.mapTo(mutableSetOf(), FolderLabel::id)
        targets.forEach { ids.addAll(assignments[it].orEmpty()) }
        return sort(ids.mapNotNull(labels::get))
    }

    fun save(
        folderId: String, original: FolderLabel?, name: String, rgb: Int, target: LabelTarget?, id: String = newId(),
    ): FolderLabelArchive {
        val title = name.trim()
        require(title.isNotEmpty() && title.codePointCount(0, title.length) <= 60 && '\u0000' !in title)
        require(rgb in 0..0xFFFFFF)
        val label = if (original == null) {
            FolderLabel(id, folderId, title, rgb)
        } else {
            val current = checkNotNull(labels[original.id])
            check(current.folderId == folderId)
            current.copy(
                name = title.takeUnless { it == original.name } ?: current.name,
                rgb = rgb.takeUnless { it == original.rgb } ?: current.rgb,
            )
        }
        if (label.name != labels[label.id]?.name) {
            val key = nameKey(label.name)
            if (labels.values.any { it.folderId == folderId && it.id != label.id && nameKey(it.name) == key }) {
                throw DuplicateFolderLabel()
            }
        }
        val updated = copy(labels = labels + (label.id to label))
        return if (target == null) updated else updated.assign(target, assignments[target].orEmpty() + label.id)
    }

    fun toggle(labelId: String, target: LabelTarget, folderId: String?): FolderLabelArchive {
        val label = checkNotNull(labels[labelId])
        val ids = assignments[target].orEmpty()
        if (labelId in ids) return assign(target, ids - labelId)
        check(label.folderId == folderId)
        return assign(target, ids + labelId)
    }

    fun updateAssignments(target: LabelTarget, folderId: String?, changes: Map<String, Boolean>): FolderLabelArchive {
        if (changes.isEmpty()) return this
        val ids = assignments[target].orEmpty().toMutableSet()
        for ((id, selected) in changes) {
            if (!selected) ids.remove(id)
            else if (folderId != null && labels[id]?.folderId == folderId) ids.add(id)
        }
        return assign(target, ids)
    }

    fun delete(id: String, folderId: String): FolderLabelArchive {
        check(labels[id]?.folderId == folderId)
        return copy(
            labels = labels - id,
            assignments = assignments.mapValues { it.value - id }.filterValues { it.isNotEmpty() },
        )
    }

    private fun assign(target: LabelTarget, ids: Set<String>) =
        copy(assignments = if (ids.isEmpty()) assignments - target else assignments + (target to ids))

    private fun sort(values: Iterable<FolderLabel>) =
        values.sortedWith(compareBy({ it.name.lowercase(Locale.ROOT) }, FolderLabel::id))

    private fun nameKey(name: String): String =
        Normalizer.normalize(name, Normalizer.Form.NFD).replace(Regex("\\p{M}"), "").lowercase(Locale.ROOT)
}

internal class DuplicateFolderLabel : IllegalArgumentException()

/** Same merge rules as macOS. Deletions win, while name, color and each assignment can change independently. */
internal fun mergeFolderLabels(
    base: FolderLabelArchive, local: FolderLabelArchive, remote: FolderLabelArchive,
): FolderLabelArchive {
    val labels = remote.labels.toMutableMap()
    labels.keys.removeAll(base.labels.keys - local.labels.keys)
    for ((id, label) in local.labels) {
        val original = base.labels[id]
        labels[id] = if (original == null) label else {
            val incoming = labels[id] ?: continue
            incoming.copy(
                name = if (label.name != original.name) label.name else incoming.name,
                rgb = if (label.rgb != original.rgb) label.rgb else incoming.rgb,
            )
        }
    }
    val assignments = buildMap {
        for (target in local.assignments.keys + remote.assignments.keys) {
            val original = base.assignments[target].orEmpty()
            val edited = local.assignments[target].orEmpty()
            val incoming = remote.assignments[target].orEmpty()
            val ids = ((incoming + (edited - original)) - (original - edited)).intersect(labels.keys)
            if (ids.isNotEmpty()) put(target, ids)
        }
    }
    return FolderLabelArchive(labels, assignments)
}

internal data class FolderLabelWire(val labels: List<FolderLabel>, val assignments: List<Assignment>) {
    data class Assignment(val kind: LabelTargetKind, val targetId: String, val labelIds: List<String>)

    constructor(archive: FolderLabelArchive) : this(
        archive.labels.values.sortedBy(FolderLabel::id),
        archive.assignments.map { (target, ids) -> Assignment(target.kind, target.id, ids.sorted()) }
            .sortedWith(compareBy({ it.kind.name }, Assignment::targetId)),
    )

    fun archive(): FolderLabelArchive {
        val byId = labels.associateBy(FolderLabel::id)
        check(byId.size == labels.size && labels.all {
            validId(it.id) && validId(it.folderId) && it.name.isNotBlank() && it.rgb in 0..0xFFFFFF
        })
        val links = buildMap {
            for (entry in assignments) {
                val ids = entry.labelIds.toSet()
                val target = LabelTarget(entry.kind, entry.targetId)
                check(validId(entry.targetId) && ids.isNotEmpty() && ids.size == entry.labelIds.size &&
                    ids.all(byId::containsKey) && put(target, ids) == null)
            }
        }
        return FolderLabelArchive(byId, links)
    }

    private fun validId(id: String) = UUID.fromString(id).toString() == id
}

internal data class FolderLabelSnapshot(val revision: String?, val state: FolderLabelWire)
internal data class FolderLabelWrite(val baseRevision: String?, val state: FolderLabelWire)

internal class FolderLabelTooLarge : IOException()

internal fun syncFolderLabels(
    maxBytes: Int,
    local: () -> FolderLabelDisk,
    acknowledge: (sent: FolderLabelArchive, remote: FolderLabelArchive) -> Boolean,
    request: (body: JsonObject?) -> FolderLabelSnapshot,
) {
    repeat(3) { attempt ->
        val snapshot = request(null)
        val remote = snapshot.state.archive()
        check(snapshot.revision != null || remote == FolderLabelArchive())
        val before = local()
        val merged = mergeFolderLabels(before.lastSynced ?: FolderLabelArchive(), before.archive, remote)
        if (merged != remote) {
            val body = json.toJsonTree(FolderLabelWrite(snapshot.revision, FolderLabelWire(merged))).asJsonObject
            if (body.toString().toByteArray().size > maxBytes) throw FolderLabelTooLarge()
            val result = try {
                request(body)
            } catch (failure: ServerFailure) {
                if (failure.code != "folder_labels_conflict" || attempt == 2) throw failure
                return@repeat
            }
            check(result.revision != null && result.state.archive() == merged)
        }
        if (!acknowledge(before.archive, merged)) return
    }
}
