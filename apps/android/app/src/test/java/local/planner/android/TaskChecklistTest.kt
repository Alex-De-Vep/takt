package local.planner.android

import com.google.gson.JsonPrimitive
import java.io.IOException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TaskChecklistTest {
    private val taskId = "task"
    private val parent = Edit(taskId, "task", "create", mapOf("title" to value("Task")))
    private val existing = Entity("first", "checklistItem", mapOf("taskId" to value(taskId), "title" to value("First")))

    @Test fun newTaskKeepsOnlyNamedRowsAndSavesThemWithTheirParent() = runBlocking {
        val draft = TaskDraft("workspace", null, "inbox", false, taskId)
        val list = draft.checklist
        val store = RecordingStore()
        list.startAdding()
        val first = list.input!!.id
        list.changeTitle(first, "   ")
        list.startAdding()
        assertEquals(first, list.input!!.id)
        assertTrue(list.items.isEmpty())
        assertFalse(draft.dirty)

        list.changeTitle(first, "C")
        list.changeTitle(first, "Call")
        list.setCompleted(first, true)
        list.startAdding()
        val second = list.input!!.id
        list.changeTitle(second, "Email")
        list.startAdding()
        val empty = list.input!!.id
        list.startAdding()
        assertEquals(empty, list.input!!.id)
        assertEquals(listOf(first, second), list.items.map(Entity::id))
        assertTrue(draft.dirty)

        list.flush(listOf(parent), store::write)
        val edits = store.batches.single()
        assertEquals(listOf(taskId, first, second), edits.map(Edit::id))
        assertTrue(edits.all { it.kind == "create" })
        assertEquals(listOf("Call", "Email"), store.items.map { it.text("title") })
        assertTrue(store.items.first().flag("isCompleted"))
        assertEquals(listOf(0L, 1L), store.items.map(Entity::sortOrder))
        assertTrue(store.items.all { it.text("taskId") == taskId })
        assertFalse(list.hasChanges)
    }

    @Test fun plusAndExitWhileWritingKeepTheLatestTitleAndCreateEachRowOnce() = runBlocking {
        val list = TaskChecklist(taskId, listOf(existing))
        val store = RecordingStore(listOf(existing))
        val release = CompletableDeferred<Unit>()
        list.startAdding()
        val id = list.input!!.id
        list.changeTitle(id, "C")
        val autosave = launch(start = CoroutineStart.UNDISPATCHED) {
            list.flush(emptyList()) { edits ->
                release.await()
                store.write(edits)
            }
        }
        list.changeTitle(id, "Ca")
        list.changeTitle(id, "Call")
        list.setCompleted(id, true)
        list.startAdding()
        val next = list.input!!.id
        list.changeTitle(next, "Email")
        val exit = launch(start = CoroutineStart.UNDISPATCHED) {
            list.flush(emptyList(), store::write)
        }
        assertFalse(exit.isCompleted)
        release.complete(Unit)
        autosave.join()
        exit.join()

        assertEquals(listOf("First", "Call", "Email"), store.items.map { it.text("title") })
        assertEquals(listOf("create", "update"), store.batches.flatten().filter { it.id == id }.map(Edit::kind))
        assertTrue(store.items.single { it.id == id }.flag("isCompleted"))
        assertFalse(list.hasChanges)
    }

    @Test fun failedCreationRetriesWithTheLatestTitleAndSameId() = runBlocking {
        val list = TaskChecklist(taskId, emptyList())
        list.startAdding()
        val id = list.input!!.id
        list.changeTitle(id, "Buy")
        val failure = runCatching {
            list.flush(emptyList()) {
                list.changeTitle(id, "Buy milk")
                throw IOException("disk write failed")
            }
        }.exceptionOrNull()
        assertTrue(failure is IOException)
        assertTrue(list.writeFailed)
        assertEquals("Buy milk", list.input!!.text)
        val store = RecordingStore()
        list.flush(emptyList(), store::write)
        assertEquals(id, store.items.single().id)
        assertEquals("Buy milk", store.items.single().text("title"))
        assertFalse(list.writeFailed)
    }

    @Test fun clearingARowRestoresTheLastTitleAndEditingPreservesOtherFields() = runBlocking {
        val list = TaskChecklist(taskId, listOf(existing))
        list.startEditing(existing.id)
        list.changeTitle(existing.id, "Renamed")
        list.changeTitle(existing.id, " ")
        list.endEditing(existing.id)
        val completed = existing.copy(fields = existing.fields + ("isCompleted" to JsonPrimitive(true)))
        list.receive(listOf(completed))
        assertEquals("Renamed", list.items.single().text("title"))
        assertTrue(list.items.single().flag("isCompleted"))

        val store = RecordingStore(listOf(completed))
        list.flush(emptyList(), store::write)
        assertEquals(setOf("title"), store.batches.single().single().fields.keys)
        list.startEditing(existing.id)
        list.receive(emptyList())
        list.startEditing(existing.id)
        list.setCompleted(existing.id, false)
        list.changeTitle(existing.id, "Stale input")
        assertNull(list.input)
        assertTrue(list.items.isEmpty())
        assertFalse(list.hasChanges)
    }

    @Test fun removingTheLastDraftRowLeavesNothingToSave() = runBlocking {
        val list = TaskChecklist(taskId, emptyList())
        list.startAdding()
        val id = list.input!!.id
        list.changeTitle(id, "Temporary")
        list.remove(id)
        list.remove(id)
        list.flush(emptyList()) { error("An empty draft must not write checklist records") }
        assertTrue(list.items.isEmpty())
        assertNull(list.input)
        assertFalse(list.hasChanges)
    }

    @Test fun additionsFollowImportedRowsEvenAtTheLargestSupportedOrder() = runBlocking {
        val imported = existing.copy(fields = existing.fields + ("sortOrder" to JsonPrimitive(3_000_000_000L)))
        val last = existing.copy(id = "last", fields = existing.fields + ("sortOrder" to JsonPrimitive(MAX_SORT_ORDER)))
        val store = RecordingStore(listOf(imported, last))
        val list = TaskChecklist(taskId, store.items)
        list.add("Another", id = "added")
        list.flush(emptyList(), store::write)
        assertEquals(listOf("first", "last", "added"), store.items.map(Entity::id))
    }

    private class RecordingStore(initial: List<Entity> = emptyList()) {
        private val rows = initial.associateByTo(linkedMapOf(), Entity::id)
        val batches = mutableListOf<List<Edit>>()
        val items get() = rows.values.sortedWith(checklistOrder)

        fun write(edits: List<Edit>): List<Entity> {
            batches.add(edits)
            for (edit in edits.filter { it.type == "checklistItem" }) {
                when (edit.kind) {
                    "create" -> assertNull(rows.put(edit.id, Entity(edit.id, edit.type, edit.fields)))
                    "update" -> {
                        val existing = rows.getValue(edit.id)
                        rows[edit.id] = existing.copy(fields = existing.fields + edit.fields)
                    }
                    "delete" -> assertNotNull(rows.remove(edit.id))
                    else -> error("Unexpected edit ${edit.kind}")
                }
            }
            return items
        }
    }
}
