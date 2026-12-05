package local.planner.android

import com.google.gson.JsonArray
import com.google.gson.JsonNull
import com.google.gson.JsonObject
import com.google.gson.JsonPrimitive

private const val FOLDER_LIST_BYTES = 6_000

internal data class ChatFolderTaskCounts(val name: String, val total: Int, val completed: Int) {
    val open get() = total - completed
}

internal class ChatFolderContext(
    val id: String,
    val taskCounts: ChatFolderTaskCounts,
    val data: JsonObject,
)

internal fun chatFolderContext(
    folder: Entity, library: Library, notes: List<NoteSummary>, labels: FolderLabelArchive,
): ChatFolderContext {
    val tasks = library.tasks.filter { !it.deleted && library.location(it) == folder.id }
        .sortedBy(Entity::completed)
    val folderNotes = notes.filter { it.deletedAt == null && !it.purged && it.folderId == folder.id }

    fun labelNames(kind: LabelTargetKind, id: String) = JsonArray().apply {
        labels.forTarget(LabelTarget(kind, id)).take(8).forEach { add(it.name) }
    }

    val taskRows = tasks.boundedFolderRows { task ->
        payload(
            "title" to value(task.text("title").orEmpty().take(500).trimEnd(Char::isHighSurrogate)),
            "completed" to JsonPrimitive(task.completed),
            "today" to JsonPrimitive(task.focused),
            "deadline" to (task.deadline?.wire() ?: JsonNull.INSTANCE),
            "labels" to labelNames(LabelTargetKind.task, task.id),
        )
    }
    val noteRows = folderNotes.boundedFolderRows { note ->
        payload(
            "title" to value(note.title.trimEnd(Char::isHighSurrogate)),
            "labels" to labelNames(LabelTargetKind.note, note.id),
        )
    }
    val counts = ChatFolderTaskCounts(folder.text("name").orEmpty(), tasks.size, tasks.count(Entity::completed))
    return ChatFolderContext(folder.id, counts, payload(
        "name" to value(counts.name),
        "task_count" to JsonPrimitive(counts.total),
        "completed_task_count" to JsonPrimitive(counts.completed),
        "open_task_count" to JsonPrimitive(counts.open),
        "note_count" to JsonPrimitive(folderNotes.size),
        "tasks" to taskRows,
        "notes" to noteRows,
        "truncated" to JsonPrimitive(taskRows.size() < tasks.size || noteRows.size() < folderNotes.size),
    ))
}

private inline fun <T> List<T>.boundedFolderRows(row: (T) -> JsonObject): JsonArray {
    val result = JsonArray()
    var remaining = FOLDER_LIST_BYTES - 2
    for (item in this) {
        val json = row(item)
        val bytes = json.toString().encodeToByteArray().size + 1
        if (bytes > remaining) break
        result.add(json)
        remaining -= bytes
    }
    return result
}
