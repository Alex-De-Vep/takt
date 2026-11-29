package local.planner.android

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
