package local.planner.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FolderLabelsTest {
    private val source = newId()
    private val destination = newId()
    private val task = LabelTarget(LabelTargetKind.task, newId())
    private val note = LabelTarget(LabelTargetKind.note, newId())
    private val label = FolderLabel(newId(), source, "Review", 0x123456)
    private val base = FolderLabelArchive(mapOf(label.id to label))

    @Test
    fun remoteRenameWhileColorEditorIsOpenKeepsBothFields() {
        val renamed = label.copy(name = "Ready")
        val archive = FolderLabelArchive(mapOf(label.id to renamed))
        val edited = archive.save(source, label, label.name, 0x01ABEF, null)

        assertEquals(renamed.copy(rgb = 0x01ABEF), edited.labels.getValue(label.id))
    }

    @Test
    fun carriedLabelsAreFilterableAndRemovableAfterMoving() {
        val placed = base.toggle(label.id, task, source).toggle(label.id, note, source)
        val available = placed.save(destination, null, "Destination", 0x309B66, null)

        assertEquals(listOf("Destination", "Review"), available.options(destination, listOf(task, note)).map { it.name })
        val cleared = available.toggle(label.id, task, destination)
        assertTrue(cleared.forTarget(task).isEmpty())
        assertEquals(listOf(label), cleared.forTarget(note))
        assertTrue(available.delete(label.id, source).assignments.isEmpty())
    }

    @Test
    fun movingTaskOffersDestinationLabelsAndKeepsExistingAssignments() {
        val destinationLabel = FolderLabel(newId(), destination, "Follow up", 0x309B66)
        val sourceLabel = FolderLabel(newId(), source, "Another label", 0x123456)
        val archive = base.toggle(label.id, task, source).copy(
            labels = base.labels + (destinationLabel.id to destinationLabel) + (sourceLabel.id to sourceLabel),
        )
        val draft = TaskDraft("workspace", Entity(task.id, "task"), source, false)

        draft.moveTo(destination, archive)
        assertEquals(listOf(destinationLabel, label), archive.options(draft.location, listOf(task)))
        draft.selectLabel(destinationLabel.id, true, archive.assignments.getValue(task))
        val preview = archive.updateAssignments(task, draft.location, draft.labelChanges)
        assertEquals(listOf(destinationLabel, label), preview.forTarget(task))
        assertEquals(listOf(label), archive.forTarget(task))

        draft.moveTo(source, archive)
        assertFalse(draft.dirty)
        assertTrue(draft.labelChanges.isEmpty())
    }

    @Test
    fun systemListsOfferOnlyRemovalAndPreserveConcurrentAssignments() {
        val concurrentLabel = FolderLabel(newId(), destination, "Concurrent", 0x309B66)
        val archive = base.toggle(label.id, task, source).copy(labels = base.labels + (concurrentLabel.id to concurrentLabel))
        val draft = TaskDraft("workspace", Entity(task.id, "task"), source, false)

        for (section in listOf("inbox", "week", "month")) {
            draft.moveTo(section, archive)
            assertEquals(listOf(label), archive.options(null, listOf(task)))
        }
        draft.selectLabel(label.id, false, archive.assignments.getValue(task))
        val preview = archive.updateAssignments(task, null, draft.labelChanges)
        assertTrue(preview.options(null, listOf(task)).isEmpty())
        assertTrue(preview.updateAssignments(task, null, mapOf(label.id to true)).forTarget(task).isEmpty())

        val latest = archive.toggle(concurrentLabel.id, task, destination)
        assertEquals(listOf(concurrentLabel), latest.updateAssignments(task, null, draft.labelChanges).forTarget(task))
    }

    @Test
    fun newTaskLabelsStayInTheDraftAndClearWhenLeavingTheirFolder() {
        val draft = TaskDraft("workspace", null, "inbox", false)
        val target = LabelTarget(LabelTargetKind.task, draft.id)
        assertTrue(base.options(null, listOf(target)).isEmpty())

        draft.moveTo(source, base)
        assertEquals(listOf(label), base.options(draft.location, listOf(target)))
        draft.selectLabel(label.id, true, emptySet())
        assertEquals(listOf(label), base.updateAssignments(target, draft.location, draft.labelChanges).forTarget(target))
        assertTrue(base.forTarget(target).isEmpty())

        draft.moveTo("week", base)
        assertTrue(draft.labelChanges.isEmpty())
        assertTrue(base.options(null, listOf(target)).isEmpty())
    }

    @Test
    fun retryingNewTaskLabelsUsesTheSavedTaskAndKeepsTheSelection() = runBlocking {
        val draft = TaskDraft("workspace", null, source, false)
        val id = draft.id
        draft.title = "Task"
        draft.checklist.add("First step")
        draft.selectLabel(label.id, true, emptySet())

        val saved = Entity(id, "task", mapOf("title" to value("Task"), "placement" to placement(source)))
        draft.checklist.flush(listOf(Edit(id, "task", "create", saved.fields))) { edits ->
            val item = edits.last()
            listOf(Entity(item.id, item.type, item.fields))
        }
        draft.acceptSavedTask(saved, source)

        assertEquals(id, draft.id)
        assertEquals(saved, draft.original)
        assertEquals(null, draft.editingTaskId)
        assertFalse(draft.checklist.hasChanges)
        assertEquals("First step", draft.checklist.items.single().text("title"))
        assertTrue(draft.dirty)
        val target = LabelTarget(LabelTargetKind.task, id)
        assertEquals(listOf(label), base.updateAssignments(target, draft.location, draft.labelChanges).forTarget(target))
    }

    @Test
    fun staleRevisionRetriesAgainstRemoteRenameAndDeletionWins() {
        val assigned = base.toggle(label.id, task, source)
        val local = assigned.save(source, label, label.name, 0x0102FE, null).toggle(label.id, note, source)
        val renamed = label.copy(name = "Ready")
        val remote = assigned.copy(labels = mapOf(label.id to renamed))
        val final = remote.copy(labels = mapOf(label.id to renamed.copy(rgb = 0x0102FE)), assignments = local.assignments)
        val current = FolderLabelDisk(local, assigned)
        var reads = 0
        var acknowledgement: FolderLabelArchive? = null

        syncFolderLabels(100_000, { current }, { sent, accepted ->
            assertEquals(local, sent)
            acknowledgement = accepted
            false
        }, { body ->
            if (body == null) {
                if (++reads == 1) FolderLabelSnapshot("old", FolderLabelWire(assigned))
                else FolderLabelSnapshot("current", FolderLabelWire(remote))
            } else {
                if (body.get("baseRevision").asString == "old") throw ServerFailure(409, "folder_labels_conflict")
                assertEquals("current", body.get("baseRevision").asString)
                assertEquals(final, json.fromJson(body.get("state"), FolderLabelWire::class.java).archive())
                FolderLabelSnapshot("accepted", FolderLabelWire(final))
            }
        })

        assertEquals(2, reads)
        assertEquals(final, acknowledgement)
        val deleted = mergeFolderLabels(assigned, local, assigned.delete(label.id, source))
        assertFalse(label.id in deleted.labels)
        assertTrue(deleted.assignments.isEmpty())
    }
}
