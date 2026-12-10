package local.planner.android

import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.google.gson.JsonPrimitive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

internal data class ChecklistInput(val id: String, val text: String)

internal class TaskChecklist(private val taskId: String, initial: List<Entity>) {
    private var saved by mutableStateOf(initial)
    private var writing by mutableStateOf(emptyMap<String, Edit>())
    private var pending by mutableStateOf(emptyMap<String, Edit>())
    private val writeLock = Mutex()
    var input by mutableStateOf<ChecklistInput?>(null)
        private set
    var writeFailed by mutableStateOf(false)
        private set

    val hasChanges get() = writing.isNotEmpty() || pending.isNotEmpty()
    val isWriting get() = writeLock.isLocked
    val items: List<Entity> by derivedStateOf {
        if (!hasChanges) saved else {
            val rows = saved.associateByTo(linkedMapOf(), Entity::id)
            for (edit in writing.values + pending.values) {
                val row = rows[edit.id]
                when (edit.kind) {
                    "create" -> rows[edit.id] = Entity(edit.id, edit.type, edit.fields)
                    "update" -> if (row != null) rows[edit.id] = row.copy(fields = row.fields + edit.fields)
                    "delete" -> rows.remove(edit.id)
                }
            }
            rows.values.sortedWith(checklistOrder)
        }
    }

    fun receive(items: List<Entity>) {
        val active = input
        if (active != null && saved.any { it.id == active.id } && items.none { it.id == active.id }) {
            input = null
        }
        saved = items
    }

    fun startAdding() {
        val active = input
        if (active != null && items.none { it.id == active.id }) return
        input = ChecklistInput(newId(), "")
    }

    fun startEditing(id: String) {
        val item = items.firstOrNull { it.id == id } ?: return
        input = ChecklistInput(id, item.text("title").orEmpty())
    }

    fun endEditing(id: String) {
        if (input?.id == id) input = null
    }

    fun changeTitle(id: String, text: String) {
        if (input?.id != id) return
        input = ChecklistInput(id, text)
        val title = text.trim()
        if (title.isEmpty()) return
        val item = items.firstOrNull { it.id == id }
        if (item == null) add(title, id)
        else if (item.text("title") != title) queue(Edit(id, "checklistItem", "update", mapOf("title" to value(title))))
    }

    fun add(title: String, id: String = newId()) {
        val rows = items
        // Make room at the end if a synced list already uses the largest wire-format sort order.
        if (rows.lastOrNull()?.sortOrder == MAX_SORT_ORDER) {
            pending = pending.toMutableMap().apply {
                rows.forEachIndexed { index, item ->
                    if (item.sortOrder != index.toLong()) {
                        mergeEdit(Edit(item.id, item.type, "update", mapOf("sortOrder" to JsonPrimitive(index))))
                    }
                }
            }
        }
        queue(Edit(id, "checklistItem", "create", mapOf(
            "taskId" to value(taskId), "title" to value(title), "isCompleted" to JsonPrimitive(false),
            "sortOrder" to JsonPrimitive(nextOrder(items)),
        )))
    }

    fun setCompleted(id: String, completed: Boolean) {
        val item = items.firstOrNull { it.id == id } ?: return
        if (item.flag("isCompleted") == completed) return
        queue(Edit(id, "checklistItem", "update", mapOf("isCompleted" to JsonPrimitive(completed))))
    }

    fun remove(id: String) {
        endEditing(id)
        if (items.none { it.id == id }) return
        queue(Edit(id, "checklistItem", "delete"))
    }

    private fun queue(edit: Edit) {
        pending = pending.toMutableMap().apply { mergeEdit(edit) }
        if (!hasChanges) writeFailed = false
    }

    // Keep an unsaved row's create and later changes in one operation.
    private fun MutableMap<String, Edit>.mergeEdit(edit: Edit) {
        val previous = this[edit.id]
        when {
            previous?.kind == "create" && edit.kind == "delete" -> remove(edit.id)
            previous != null && edit.kind == "update" -> put(edit.id, previous.copy(fields = previous.fields + edit.fields))
            else -> put(edit.id, edit)
        }
    }

    // Parent creation and its draft rows share a transaction. Edits made during a write follow it.
    suspend fun flush(taskEdits: List<Edit>, persist: suspend (List<Edit>) -> List<Entity>) = writeLock.withLock {
        var parent = taskEdits
        while (parent.isNotEmpty() || pending.isNotEmpty()) {
            writing = pending
            pending = emptyMap()
            try {
                receive(persist(parent + writing.values))
                parent = emptyList()
                writeFailed = false
            } catch (failure: Exception) {
                pending = writing.toMutableMap().apply { pending.values.forEach { mergeEdit(it) } }
                writeFailed = pending.isNotEmpty()
                throw failure
            } finally {
                writing = emptyMap()
            }
        }
    }
}
