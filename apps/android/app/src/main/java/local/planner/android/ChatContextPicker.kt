package local.planner.android

import androidx.annotation.DrawableRes
import androidx.annotation.StringRes
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

internal enum class ChatContextKind(
    @param:StringRes val title: Int,
    @param:DrawableRes val icon: Int,
) {
    Folder(R.string.manage_folders, R.drawable.ic_folder),
    Task(R.string.tasks, R.drawable.ic_list),
    Note(R.string.notes, R.drawable.ic_note);

    @Composable
    fun tint(): Color {
        val dark = isSystemInDarkTheme()
        return Color(when (this) {
            Folder -> if (dark) 0xFF92BCFFL else EventPrimary
            Task -> if (dark) TaskPrimaryDark else TaskPrimaryLight
            Note -> if (dark) NotePrimaryDark else NotePrimaryLight
        })
    }

}

private data class ContextChoice(val id: String, val title: String, val folder: String? = null)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun ChatContextPicker(
    library: Library, notes: List<NoteSummary>,
    dismiss: () -> Unit, select: (ChatContextKind, String) -> Unit,
) {
    var kind by rememberSaveable { mutableStateOf(ChatContextKind.Folder) }
    var query by rememberSaveable { mutableStateOf("") }
    val untitledTask = stringResource(R.string.untitled)
    val untitledNote = stringResource(R.string.untitled_note)
    val choices = remember(library, notes, kind, query, untitledTask, untitledNote) {
        val entries = when (kind) {
            ChatContextKind.Folder -> library.folders.filterNot(Entity::deleted).map {
                ContextChoice(it.id, it.text("name").orEmpty())
            }
            ChatContextKind.Task -> library.tasks.filter { !it.deleted && !it.completed }.map {
                ContextChoice(it.id, it.text("title").orEmpty().ifBlank { untitledTask }, library.location(it))
            }
            ChatContextKind.Note -> notes.filter { it.deletedAt == null && !it.purged }.sortedByDescending(NoteSummary::updatedAt).map {
                ContextChoice(it.id, it.title.ifBlank { untitledNote }, it.folderId)
            }
        }
        entries.filter { it.title.contains(query.trim(), ignoreCase = true) }
    }
    val tint = kind.tint()
    ModalBottomSheet(onDismissRequest = dismiss, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
        Column(
            Modifier.fillMaxWidth().padding(start = 16.dp, end = 16.dp, bottom = 16.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(stringResource(R.string.chat_context_control), style = MaterialTheme.typography.titleLarge)
            Row(
                Modifier.horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                ChatContextKind.entries.forEach { option ->
                    val optionTint = option.tint()
                    FilterChip(
                        selected = kind == option,
                        onClick = {
                            if (kind != option) {
                                kind = option
                                query = ""
                            }
                        },
                        label = { Text(stringResource(option.title)) },
                        leadingIcon = { Glyph(option.icon, tint = optionTint, size = 18.dp) },
                        colors = FilterChipDefaults.filterChipColors(
                            labelColor = optionTint,
                            selectedLabelColor = optionTint,
                            selectedContainerColor = optionTint.copy(alpha = 0.15f),
                        ),
                    )
                }
            }
            PlannerTextField(query, { query = it }, Modifier.fillMaxWidth(), placeholder = R.string.search, singleLine = true)
            if (choices.isEmpty()) {
                Text(stringResource(R.string.no_results), Modifier.padding(vertical = 12.dp))
            } else {
                LazyColumn(Modifier.heightIn(max = 320.dp)) {
                    items(choices, key = ContextChoice::id) { choice ->
                        Row(
                            Modifier.fillMaxWidth()
                                .clickable(role = Role.Button) { select(kind, choice.id) }
                                .heightIn(min = 48.dp).padding(horizontal = 8.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            Glyph(kind.icon, tint = tint, size = 20.dp)
                            Column(Modifier.weight(1f)) {
                                Text(choice.title, maxLines = 2, overflow = TextOverflow.Ellipsis)
                                choice.folder?.let {
                                    Text(sectionName(it, library), style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
internal fun AttachedChatContext(
    title: String, @StringRes removeLabel: Int, enabled: Boolean, remove: () -> Unit,
) {
    val tint = MaterialTheme.colorScheme.onSurfaceVariant
    Row(Modifier.padding(start = 12.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(
            title, Modifier.weight(1f, fill = false),
            color = tint, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.labelMedium,
        )
        IconButton(onClick = remove, enabled = enabled, colors = IconButtonDefaults.iconButtonColors(contentColor = tint)) {
            Glyph(R.drawable.ic_close, stringResource(removeLabel), tint = LocalContentColor.current, size = 16.dp)
        }
    }
}
