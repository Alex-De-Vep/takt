package local.planner.android

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonColors
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDefaults
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.IconToggleButton
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TimePicker
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.material3.rememberTimePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import java.time.Instant
import java.time.LocalDate
import java.time.LocalTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun TaskEditor(
    library: Library, task: Entity?, section: String, labels: FolderLabelArchive, model: PlannerModel, snackbar: SnackbarHostState,
    onCreated: (String) -> Unit, openChat: (String) -> Unit, close: () -> Unit,
) {
    val draft = remember(library.workspace, task?.id) { model.openDraft(library, task, section) }
    val labelTarget = LabelTarget(LabelTargetKind.task, draft.id)
    val deadline = draft.deadline
    val activeLocation = draft.location.takeIf { it in listOf("inbox", "week", "month") ||
        library.folders.any { folder -> folder.id == it } } ?: "inbox"
    val labelFolder = activeLocation.takeIf { key -> library.folders.any { it.id == key } }
    val stageLabels = task == null || draft.location != draft.originalLocation || draft.labelChanges.isNotEmpty()
    val previewLabels = labels.updateAssignments(labelTarget, labelFolder, draft.labelChanges)
    var action by rememberSaveable(draft.id) { mutableStateOf<String?>(null) }
    var folderMenu by remember(draft.id) { mutableStateOf(false) }
    val hasDescription = draft.description.isNotBlank()
    var descriptionExpanded by rememberSaveable(draft.id) { mutableStateOf(hasDescription) }
    val showDescription = hasDescription || descriptionExpanded
    var focusDescription by remember(draft.id) { mutableStateOf(false) }
    val checklist = draft.checklist
    LifecycleEventEffect(Lifecycle.Event.ON_STOP) { model.autosaveChecklist(draft) }

    val finish = {
        model.closeDraft()
        close()
    }
    val finishAfterSave: (String) -> Unit = { id ->
        if (task == null) onCreated(id)
        finish()
    }
    val navigateBack = {
        if (!draft.saving) {
            when {
                !draft.dirty -> finish()
                draft.original == null -> action = "discard"
                else -> model.saveTask(draft, finishAfterSave)
            }
        }
    }
    BackHandler(onBack = navigateBack)

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(if (task == null) R.string.new_task else R.string.task_details)) },
                navigationIcon = { ActionIcon(R.drawable.ic_back, R.string.back, onClick = navigateBack) },
            )
        },
        bottomBar = {
            EditorBottomAction(when {
                task == null -> R.string.save
                task.completed -> R.string.reopen_task
                else -> R.string.task_mark_done
            }, enabled = !draft.saving && (task != null || draft.title.isNotBlank())) {
                model.saveTask(draft, finishAfterSave, completion = task?.let { !it.completed })
            }
        },
        snackbarHost = { SnackbarHost(snackbar) },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            Column(
                Modifier.widthIn(max = 720.dp).fillMaxWidth().verticalScroll(rememberScrollState())
                    .padding(top = 12.dp, bottom = 20.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                Column(Modifier.padding(horizontal = 20.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Box {
                        TextButton(
                            onClick = { folderMenu = true }, enabled = !draft.saving,
                            contentPadding = PaddingValues(end = 12.dp, top = 8.dp, bottom = 8.dp),
                        ) {
                            Glyph(R.drawable.ic_folder, tint = LocalContentColor.current)
                            Text(sectionName(activeLocation, library), Modifier.padding(start = 8.dp))
                        }
                        DropdownMenu(expanded = folderMenu, onDismissRequest = { folderMenu = false }) {
                            (listOf("inbox", "week", "month") + library.folders.map(Entity::id)).forEach { key ->
                                DropdownMenuItem(text = { Text(sectionName(key, library)) }, onClick = {
                                    draft.moveTo(key, labels)
                                    folderMenu = false
                                })
                            }
                        }
                    }
                    PlannerTextField(
                        draft.title, { draft.title = it }, Modifier.fillMaxWidth().focusOnEntry(task == null),
                        placeholder = R.string.task_title, enabled = !draft.saving,
                        textStyle = MaterialTheme.typography.headlineSmall,
                        contentPadding = PaddingValues(vertical = 8.dp),
                        keyboardOptions = sentenceKeyboardOptions,
                    )
                    FolderLabelChips(previewLabels.forTarget(labelTarget))
                }
                val accent = MaterialTheme.colorScheme.primary
                val inactive = MaterialTheme.colorScheme.onSurfaceVariant
                Row(
                    Modifier.padding(horizontal = 8.dp).horizontalScroll(rememberScrollState()),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    val descriptionAction = when {
                        hasDescription -> R.string.description
                        showDescription -> R.string.hide_description
                        else -> R.string.show_description
                    }
                    IconToggleButton(showDescription, { visible ->
                        descriptionExpanded = visible
                        focusDescription = visible
                    }, enabled = !draft.saving && !hasDescription) {
                        Glyph(R.drawable.ic_list, stringResource(descriptionAction), if (showDescription) accent else inactive)
                    }
                    if (checklist.items.isEmpty()) {
                        val input = checklist.input
                        ActionIcon(R.drawable.ic_add_subtask, if (input == null) R.string.add_item else R.string.hide_item_input,
                            inactive, enabled = !draft.saving) {
                            if (input == null) checklist.startAdding() else checklist.endEditing(input.id)
                        }
                    } else {
                        Box(Modifier.size(48.dp), contentAlignment = Alignment.Center) {
                            Glyph(R.drawable.ic_add_subtask, stringResource(R.string.checklist), accent)
                        }
                    }
                    ActionIcon(R.drawable.ic_calendar, R.string.choose_date, if (deadline != null) accent else inactive,
                        enabled = !draft.saving) { action = "date" }
                    IconToggleButton(draft.focused, { draft.focused = it }, enabled = !draft.saving) {
                        Glyph(
                            if (draft.focused) R.drawable.ic_star else R.drawable.ic_star_outline,
                            stringResource(if (draft.focused) R.string.unstar else R.string.star),
                            if (draft.focused) taskFocusColor() else inactive,
                        )
                    }
                    FolderLabelAction(
                        library, previewLabels, labelFolder, model, target = labelTarget, enabled = !draft.saving,
                        manageLabels = task != null, showWhenUnavailable = true,
                        onSelectionChange = if (stageLabels) {
                            { id, selected -> draft.selectLabel(id, selected, labels.assignments[labelTarget].orEmpty()) }
                        } else null,
                    )
                    val savedActionTint = if (task == null) inactive.copy(alpha = 0.38f) else inactive
                    ActionIcon(R.drawable.ic_assistant, R.string.open_context_chat, savedActionTint, enabled = task != null && !draft.saving) {
                        val go = {
                            finish()
                            openChat(draft.id)
                        }
                        if (draft.dirty) model.saveTask(draft, { go() }) else go()
                    }
                    ActionIcon(R.drawable.ic_delete, R.string.delete_task, savedActionTint, enabled = task != null && !draft.saving) {
                        action = "delete"
                    }
                }
                Column(Modifier.padding(horizontal = 20.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
                    if (showDescription) {
                        EditorBodyField(
                            draft.description, { draft.description = it },
                            Modifier.fillMaxWidth().focusOnEntry(focusDescription),
                            placeholder = R.string.description, enabled = !draft.saving,
                            contentPadding = PaddingValues(vertical = 8.dp),
                            keyboardOptions = sentenceKeyboardOptions,
                        )
                    }
                    if (deadline != null) {
                        val date = deadline.agendaDate()
                        val time = deadline.instant?.atZone(ZoneId.systemDefault())?.toLocalTime()
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            DeadlineChip(
                                R.drawable.ic_calendar, dateLabel(date), R.string.choose_date, !draft.saving,
                                edit = { action = "date" }, clearLabel = R.string.remove_deadline,
                                clear = { draft.deadline = null },
                            )
                            DeadlineChip(
                                R.drawable.ic_clock, time?.let { timeLabel(it) } ?: stringResource(R.string.add_time),
                                if (time == null) R.string.add_time else R.string.change_time, !draft.saving,
                                edit = { action = "time" }, clearLabel = R.string.remove_time.takeIf { time != null },
                                clear = { draft.deadline = Deadline(date, null, ZoneId.systemDefault()) },
                            )
                        }
                    }
                    TaskChecklistSection(draft, model)
                }
            }
        }
    }

    val dismiss = { action = null }
    when (action) {
        "discard" -> Confirm(R.string.discard_title, R.string.discard_hint, R.string.discard, dismiss, finish)
        "delete" -> if (task != null) {
            Confirm(R.string.delete_task, R.string.delete_task_hint, R.string.delete, dismiss) { model.deleteTask(draft, finish) }
        }
        "date" -> PickDate(deadline?.agendaDate(), dismiss) { date ->
            val zone = ZoneId.systemDefault()
            val time = deadline?.instant?.atZone(zone)?.toLocalTime()
            draft.deadline = Deadline(date, time?.atDate(date)?.atZone(zone)?.toInstant(), zone)
            dismiss()
        }
        "time" -> if (deadline != null) PickTime(
            deadline.instant?.atZone(ZoneId.systemDefault())?.toLocalTime() ?: LocalTime.of(9, 0), dismiss,
        ) { time ->
            val zone = ZoneId.systemDefault()
            val day = deadline.agendaDate()
            draft.deadline = Deadline(day, day.atTime(time).atZone(zone).toInstant(), zone)
            dismiss()
        }
    }
}

@Composable
private fun TaskChecklistSection(draft: TaskDraft, model: PlannerModel) {
    val checklist = draft.checklist
    val items = checklist.items
    val input = checklist.input
    val keyboard = LocalSoftwareKeyboardController.current
    val rows = if (input != null && items.none { it.id == input.id }) {
        items + Entity(input.id, "checklistItem")
    } else items
    if (rows.isEmpty() && !checklist.writeFailed) return
    Text(stringResource(R.string.checklist), style = MaterialTheme.typography.titleMedium)
    Column {
        rows.forEach { item ->
            key(item.id) {
                val title = item.text("title")
                val enabled = !draft.saving
                Row(verticalAlignment = Alignment.Top) {
                    Checkbox(item.flag("isCompleted"), { checked ->
                        model.editChecklist(draft) { setCompleted(item.id, checked) }
                    }, Modifier.semantics { contentDescription = title.orEmpty() }, enabled = enabled && title != null)
                    if (input?.id == item.id) {
                        var hadFocus by remember { mutableStateOf(false) }
                        EditorBodyField(input.text, { model.changeChecklistTitle(draft, item.id, it) },
                            Modifier.weight(1f).onFocusChanged {
                                if (hadFocus && !it.isFocused) checklist.endEditing(item.id)
                                hadFocus = it.isFocused
                            }.focusOnEntry(true),
                            placeholder = R.string.item_title, enabled = enabled, contentPadding = PaddingValues(vertical = 8.dp),
                            keyboardOptions = sentenceKeyboardOptions,
                        )
                    } else {
                        Text(title.orEmpty(), Modifier.weight(1f)
                            .clickable(enabled = enabled) { checklist.startEditing(item.id) }
                            .padding(vertical = 12.dp))
                    }
                    ActionIcon(R.drawable.ic_delete, R.string.delete_item, enabled = enabled && title != null) {
                        model.editChecklist(draft) { remove(item.id) }
                    }
                }
            }
        }
        if (items.isNotEmpty()) {
            ActionIcon(R.drawable.ic_add, R.string.add_item, enabled = !draft.saving) {
                checklist.startAdding()
                keyboard?.show()
            }
        }
        if (checklist.writeFailed && draft.original != null) {
            TextButton(onClick = { model.autosaveChecklist(draft) }, enabled = !draft.saving) {
                Text(stringResource(R.string.retry))
            }
        }
    }
}

@Composable
internal fun Modifier.focusOnEntry(enabled: Boolean): Modifier {
    if (!enabled) return this
    val requester = remember { FocusRequester() }
    val keyboard = LocalSoftwareKeyboardController.current
    var requested by rememberSaveable { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        if (!requested && requester.requestFocus()) {
            keyboard?.show()
            requested = true
        }
    }
    return focusRequester(requester)
}

@Composable
private fun DeadlineChip(
    icon: Int, text: String, editLabel: Int, enabled: Boolean, edit: () -> Unit, clearLabel: Int?, clear: () -> Unit,
) {
    val label = stringResource(editLabel)
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        Glyph(icon, tint = MaterialTheme.colorScheme.onSurfaceVariant)
        Surface(shape = MaterialTheme.shapes.small, border = BorderStroke(1.dp, MaterialTheme.colorScheme.outline)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                TextButton(
                    onClick = edit, enabled = enabled,
                    modifier = Modifier.weight(1f, fill = false).semantics { contentDescription = label },
                ) { Text(text) }
                if (clearLabel != null) ActionIcon(R.drawable.ic_close, clearLabel, enabled = enabled, onClick = clear)
            }
        }
    }
}

@Composable
internal fun EditorBottomAction(
    label: Int, enabled: Boolean, colors: ButtonColors = ButtonDefaults.buttonColors(), onClick: () -> Unit,
) {
    Box(Modifier.fillMaxWidth().navigationBarsPadding().imePadding(), contentAlignment = Alignment.Center) {
        Button(
            onClick = onClick, enabled = enabled,
            colors = colors,
            modifier = Modifier.widthIn(max = 720.dp).fillMaxWidth().padding(horizontal = 20.dp, vertical = 12.dp),
        ) { Text(stringResource(label)) }
    }
}

@Composable
internal fun dateLabel(date: LocalDate, style: FormatStyle = FormatStyle.MEDIUM): String = date.format(
    DateTimeFormatter.ofLocalizedDate(style).withLocale(LocalConfiguration.current.locales[0]),
)

@Composable
internal fun timeLabel(time: LocalTime): String {
    val pattern = if (android.text.format.DateFormat.is24HourFormat(LocalContext.current)) "HH:mm" else "h:mm a"
    return time.format(DateTimeFormatter.ofPattern(pattern, LocalConfiguration.current.locales[0]))
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun PickDate(initial: LocalDate?, dismiss: () -> Unit, choose: (LocalDate) -> Unit) {
    val date = initial ?: LocalDate.now()
    val millis = date.atStartOfDay(ZoneOffset.UTC).toInstant().toEpochMilli()
    val state = rememberDatePickerState(
        initialSelectedDateMillis = millis,
        yearRange = minOf(1900, date.year)..maxOf(2100, date.year),
    )
    DatePickerDialog(
        onDismissRequest = dismiss,
        confirmButton = {
            TextButton(onClick = {
                state.selectedDateMillis?.let { choose(Instant.ofEpochMilli(it).atZone(ZoneOffset.UTC).toLocalDate()) }
            }, enabled = state.selectedDateMillis != null) { Text(stringResource(R.string.ok)) }
        },
        dismissButton = { TextButton(onClick = dismiss) { Text(stringResource(R.string.cancel)) } },
    ) { DatePicker(state, title = null, headline = null, colors = DatePickerDefaults.colors(dateTextFieldColors = plannerTextFieldColors())) }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun PickTime(time: LocalTime, dismiss: () -> Unit, choose: (LocalTime) -> Unit) {
    val state = rememberTimePickerState(initialHour = time.hour, initialMinute = time.minute,
        is24Hour = android.text.format.DateFormat.is24HourFormat(LocalContext.current))
    AlertDialog(
        onDismissRequest = dismiss, title = { Text(stringResource(R.string.choose_time)) },
        text = { Box(Modifier.fillMaxWidth(), contentAlignment = Alignment.Center) { TimePicker(state) } },
        confirmButton = { TextButton(onClick = { choose(LocalTime.of(state.hour, state.minute)) }) { Text(stringResource(R.string.ok)) } },
        dismissButton = { TextButton(onClick = dismiss) { Text(stringResource(R.string.cancel)) } },
    )
}

@Composable
internal fun MissingTask(snackbar: SnackbarHostState, close: () -> Unit) {
    BackHandler(onBack = close)
    Scaffold(snackbarHost = { SnackbarHost(snackbar) }) { padding ->
        Column(Modifier.padding(padding).padding(20.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            EmptyPanel(R.drawable.ic_list, R.string.task_missing, R.string.task_missing_hint)
            TextButton(onClick = close) { Text(stringResource(R.string.back)) }
        }
    }
}

@Composable
internal fun Confirm(title: Int, hint: Int, label: Int, dismiss: () -> Unit, confirm: () -> Unit) {
    AlertDialog(
        onDismissRequest = dismiss, title = { Text(stringResource(title)) }, text = { Text(stringResource(hint)) },
        confirmButton = { TextButton(onClick = confirm) { Text(stringResource(label)) } },
        dismissButton = { TextButton(onClick = dismiss) { Text(stringResource(R.string.cancel)) } },
    )
}

@Composable
internal fun NameDialog(title: Int, label: Int, initial: String, dismiss: () -> Unit, submit: (String) -> Unit) {
    var text by rememberSaveable(initial) { mutableStateOf(initial) }
    AlertDialog(
        onDismissRequest = dismiss, title = { Text(stringResource(title)) },
        text = { PlannerTextField(text, { text = it }, placeholder = label, singleLine = true) },
        confirmButton = { TextButton(onClick = { submit(text) }, enabled = text.isNotBlank()) { Text(stringResource(R.string.save)) } },
        dismissButton = { TextButton(onClick = dismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
