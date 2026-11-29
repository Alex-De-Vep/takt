package local.planner.android

import android.content.Context
import android.util.AtomicFile
import java.io.File
import java.io.FileNotFoundException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

internal data class FolderLabelDisk(val archive: FolderLabelArchive, val lastSynced: FolderLabelArchive?)
internal data class FolderLabelState(
    val workspace: String = "",
    val archive: FolderLabelArchive = FolderLabelArchive(),
    val pending: Int = 0,
    val error: Int? = null,
)

internal class FolderLabelStore(context: Context) {
    private data class Storage(val archive: FolderLabelWire, val lastSynced: FolderLabelWire?)

    private val directory = File(context.filesDir, "folder-labels")
    private val _state = MutableStateFlow(FolderLabelState())
    val state = _state.asStateFlow()
    private var current = FolderLabelDisk(FolderLabelArchive(), null)

    @Synchronized
    fun open(workspace: String) {
        if (_state.value.workspace == workspace && _state.value.error == null) return
        try {
            current = if (workspace.isEmpty()) FolderLabelDisk(FolderLabelArchive(), null) else read(workspace)
            publish(workspace)
        } catch (_: Exception) {
            current = FolderLabelDisk(FolderLabelArchive(), null)
            _state.value = FolderLabelState(workspace, error = R.string.storage_error)
        }
    }

    @Synchronized
    fun snapshot(workspace: String): FolderLabelDisk {
        check(workspace.isNotEmpty() && _state.value.workspace == workspace && _state.value.error == null)
        return current
    }

    @Synchronized
    fun edit(workspace: String, change: (FolderLabelArchive) -> FolderLabelArchive) {
        val before = snapshot(workspace)
        save(workspace, before.copy(archive = change(before.archive)))
    }

    @Synchronized
    fun acknowledge(workspace: String, sent: FolderLabelArchive, remote: FolderLabelArchive): Boolean {
        val next = mergeFolderLabels(sent, snapshot(workspace).archive, remote)
        save(workspace, FolderLabelDisk(next, remote))
        return next != remote
    }

    private fun file(workspace: String) =
        AtomicFile(File(directory, noteDigest(workspace.toByteArray()) + ".json"))

    private fun read(workspace: String): FolderLabelDisk {
        val stored = try {
            file(workspace).openRead().bufferedReader().use { json.fromJson(it, Storage::class.java) }
        } catch (_: FileNotFoundException) {
            return FolderLabelDisk(FolderLabelArchive(), null)
        }
        return FolderLabelDisk(stored.archive.archive(), stored.lastSynced?.archive())
    }

    private fun save(workspace: String, next: FolderLabelDisk) {
        if (current == next) return
        val stored = Storage(FolderLabelWire(next.archive), next.lastSynced?.let(::FolderLabelWire))
        val file = file(workspace)
        val stream = file.startWrite()
        try {
            stream.write(json.toJson(stored).toByteArray())
            file.finishWrite(stream)
        } catch (failure: Exception) {
            file.failWrite(stream)
            throw failure
        }
        current = next
        publish(workspace)
    }

    private fun publish(workspace: String) {
        val pending = if (current.archive == (current.lastSynced ?: FolderLabelArchive())) 0 else 1
        _state.value = FolderLabelState(workspace, current.archive, pending)
    }
}
