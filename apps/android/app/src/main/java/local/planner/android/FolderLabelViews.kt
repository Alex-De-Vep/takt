package local.planner.android

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.ProgressBarRangeInfo
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.progressBarRangeInfo
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.setProgress
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import android.graphics.Color as AndroidColor
import java.util.Locale
import kotlin.math.PI
import kotlin.math.atan2
import kotlin.math.cos
import kotlin.math.sin

private fun labelColor(rgb: Int) = Color(0xFF000000.toInt() or rgb)
private fun colorHex(rgb: Int) = String.format(Locale.ROOT, "#%06X", rgb)
private val palette = listOf(0xDB4050, 0xDF7A1D, 0xCB9B06, 0x309B66, 0x26A1BF, 0x3D8FDB, 0x8C60CC)
private val wheelHues = Brush.sweepGradient(List(7) { Color.hsv((it % 6) * 60f, 1f, 1f) })

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun FolderLabelChips(labels: List<FolderLabel>, limit: Int = labels.size) {
    if (labels.isEmpty()) return
    FlowRow(
        horizontalArrangement = Arrangement.spacedBy(4.dp),
        verticalArrangement = Arrangement.spacedBy(4.dp),
        itemVerticalAlignment = Alignment.CenterVertically,
    ) {
        labels.take(limit).forEach { FolderLabelChip(it, compact = limit < labels.size) }
        if (labels.size > limit) Text(stringResource(R.string.folder_label_more, labels.size - limit),
            style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

@Composable
private fun FolderLabelChip(label: FolderLabel, compact: Boolean = false) {
    val color = labelColor(label.rgb)
    Surface(shape = CircleShape, color = color, contentColor = Color.White) {
        Text(label.name, Modifier.widthIn(max = if (compact) 100.dp else 220.dp).padding(horizontal = 8.dp, vertical = 2.dp),
            style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
internal fun FolderLabelFilterChip(label: FolderLabel, clear: () -> Unit) {
    FilterChip(selected = true, onClick = clear, label = { Text(label.name, maxLines = 1, overflow = TextOverflow.Ellipsis) },
        modifier = Modifier.padding(horizontal = 20.dp), leadingIcon = {
            Box(Modifier.size(10.dp).background(labelColor(label.rgb), CircleShape))
        }, trailingIcon = { Glyph(R.drawable.ic_close, stringResource(R.string.close), size = 16.dp) })
}

@Composable
internal fun FolderLabelAction(
    library: Library, archive: FolderLabelArchive, folderId: String?, model: PlannerModel,
    target: LabelTarget? = null, options: List<FolderLabel> = archive.options(folderId, listOfNotNull(target)),
    filterId: String? = null, filter: ((String?) -> Unit)? = null, enabled: Boolean = true,
    showWhenUnavailable: Boolean = filter != null,
    selectedTint: Color = MaterialTheme.colorScheme.primary,
    manageLabels: Boolean = true,
    onSelectionChange: ((String, Boolean) -> Unit)? = null,
) {
    val folder = library.folders.firstOrNull { it.id == folderId }
    val canManageLabels = manageLabels && folder != null
    val available = canManageLabels || options.isNotEmpty()
    if (!available && !showWhenUnavailable) return
    var open by rememberSaveable(folderId, target?.id) { mutableStateOf(false) }
    val assigned = target?.let { archive.assignments[it] }.orEmpty()
    ActionIcon(R.drawable.ic_label, R.string.folder_labels,
        tint = if (filterId != null || assigned.isNotEmpty()) selectedTint else MaterialTheme.colorScheme.onSurface,
        enabled = enabled && available) { open = true }
    if (!open) return
    var editing by rememberSaveable { mutableStateOf<String?>(null) }
    var error by remember { mutableStateOf<Int?>(null) }
    val id = editing
    if (manageLabels && id != null && folder != null) {
        val label = archive.labels[id]
        if (id.isNotEmpty() && label == null) {
            LaunchedEffect(id) { editing = null }
            return
        }
        FolderLabelEditor(
            library.workspace, folder.id, label, target.takeIf { id.isEmpty() && onSelectionChange == null }, model,
            close = { editing = null },
            onCreated = { onSelectionChange?.invoke(it, true) },
        )
        return
    }
    AlertDialog(
        onDismissRequest = { open = false },
        title = { Text(stringResource(R.string.folder_labels)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                folder?.text("name")?.let { Text(it, style = MaterialTheme.typography.labelMedium) }
                error?.let { Text(stringResource(it), color = MaterialTheme.colorScheme.error) }
                LazyColumn(Modifier.heightIn(max = 300.dp)) {
                    if (filter != null) item {
                        LabelChoice(selected = filterId == null, isFilter = true, select = { filter(null); open = false }) {
                            Text(stringResource(R.string.folder_labels_all), Modifier.weight(1f))
                        }
                    }
                    items(options, key = FolderLabel::id) { label ->
                        val select = {
                            if (filter != null) {
                                filter(label.id)
                                open = false
                            } else if (onSelectionChange != null) {
                                onSelectionChange(label.id, label.id !in assigned)
                            } else if (target != null) {
                                model.toggleFolderLabel(library.workspace, label.id, target, folderId) { error = it }
                            }
                        }
                        LabelChoice(
                            selected = if (filter != null) label.id == filterId else label.id in assigned,
                            isFilter = filter != null, select = select,
                        ) {
                            Column(Modifier.weight(1f)) {
                                FolderLabelChip(label)
                                if (filter != null || ((folderId != null || onSelectionChange != null) && label.folderId != folderId)) {
                                    library.folders.firstOrNull { it.id == label.folderId }?.text("name")?.let {
                                        Text(it, style = MaterialTheme.typography.labelSmall)
                                    }
                                }
                            }
                            if (canManageLabels && label.folderId == folder?.id) {
                                ActionIcon(R.drawable.ic_edit, R.string.folder_label_edit) { editing = label.id }
                            }
                        }
                    }
                }
            }
        },
        confirmButton = { TextButton(onClick = { open = false }) { Text(stringResource(R.string.close)) } },
        dismissButton = {
            if (canManageLabels) TextButton(onClick = { editing = "" }) {
                Text(stringResource(R.string.folder_label_new))
            }
        },
    )
}

@Composable
private fun LabelChoice(
    selected: Boolean, isFilter: Boolean, select: () -> Unit, content: @Composable androidx.compose.foundation.layout.RowScope.() -> Unit,
) {
    val interaction = if (isFilter) Modifier.selectable(selected, role = Role.RadioButton, onClick = select)
        else Modifier.toggleable(selected, role = Role.Checkbox) { select() }
    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).then(interaction).padding(horizontal = 6.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        if (isFilter) RadioButton(selected, onClick = null) else Checkbox(selected, onCheckedChange = null)
        content()
    }
}

@Composable
private fun FolderLabelEditor(
    workspace: String, folderId: String, label: FolderLabel?, target: LabelTarget?, model: PlannerModel,
    close: () -> Unit, onCreated: (String) -> Unit,
) {
    val originalName = rememberSaveable(label?.id) { label?.name.orEmpty() }
    val originalRgb = rememberSaveable(label?.id) { label?.rgb ?: 0x3D8FDB }
    val original = label?.copy(name = originalName, rgb = originalRgb)
    var name by rememberSaveable(label?.id) { mutableStateOf(originalName) }
    var rgb by rememberSaveable(label?.id) { mutableIntStateOf(originalRgb) }
    var error by remember { mutableStateOf<Int?>(null) }
    var saving by remember { mutableStateOf(false) }
    var deleting by rememberSaveable { mutableStateOf(false) }
    val title = name.trim()
    if (deleting && label != null) {
        Confirm(R.string.folder_label_delete, R.string.folder_label_delete_hint, R.string.delete,
            dismiss = { deleting = false }, confirm = {
                deleting = false
                saving = true
                model.deleteFolderLabel(workspace, label.id, folderId, close) { error = it; saving = false }
            })
        return
    }
    AlertDialog(
        onDismissRequest = { if (!saving) close() },
        title = { Text(stringResource(if (label == null) R.string.folder_label_new else R.string.folder_label_edit)) },
        text = {
            Column(
                Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                PlannerTextField(name, { name = it; error = null }, Modifier.fillMaxWidth(),
                    placeholder = R.string.folder_label_name, singleLine = true, enabled = !saving,
                    contentPadding = PaddingValues(vertical = 6.dp))
                FolderLabelPalette(rgb, enabled = !saving, onColorChange = { rgb = it })
                error?.let { Text(stringResource(it), color = MaterialTheme.colorScheme.error) }
                if (label != null) TextButton(onClick = { deleting = true }, enabled = !saving) {
                    Text(stringResource(R.string.delete), color = MaterialTheme.colorScheme.error)
                }
            }
        },
        confirmButton = {
            TextButton(
                enabled = !saving && title.isNotEmpty() && title.codePointCount(0, title.length) <= 60,
                onClick = {
                    saving = true
                    model.saveFolderLabel(workspace, folderId, original, title, rgb, target, done = { id ->
                        if (original == null) onCreated(id)
                        close()
                    }) {
                        error = it
                        saving = false
                    }
                },
            ) { Text(stringResource(R.string.save)) }
        },
        dismissButton = { TextButton(onClick = close, enabled = !saving) { Text(stringResource(R.string.cancel)) } },
    )
}

@Composable
private fun FolderLabelPalette(rgb: Int, enabled: Boolean, onColorChange: (Int) -> Unit) {
    var showWheel by rememberSaveable { mutableStateOf(false) }
    val focus = LocalFocusManager.current
    val wheelLabel = stringResource(R.string.folder_label_color_wheel)
    Column(horizontalAlignment = Alignment.CenterHorizontally) {
        Row(Modifier.fillMaxWidth()) {
            palette.forEach { preset ->
                val selected = preset == rgb
                Box(
                    Modifier.weight(1f).height(44.dp)
                        .selectable(selected, enabled, Role.RadioButton) {
                            onColorChange(preset)
                            showWheel = false
                        }.semantics { contentDescription = colorHex(preset) },
                    contentAlignment = Alignment.Center,
                ) {
                    Box(
                        Modifier.size(22.dp).background(labelColor(preset), CircleShape)
                            .border(if (selected) 2.dp else 0.5.dp, MaterialTheme.colorScheme.outline, CircleShape),
                    )
                }
            }
            Box(
                Modifier.weight(1f).height(44.dp)
                    .clickable(enabled = enabled, role = Role.Button) {
                        focus.clearFocus()
                        showWheel = !showWheel
                    }.semantics { contentDescription = wheelLabel },
                contentAlignment = Alignment.Center,
            ) {
                Box(
                    Modifier.size(22.dp).background(wheelHues, CircleShape)
                        .border(if (showWheel) 2.dp else 0.5.dp, MaterialTheme.colorScheme.outline, CircleShape),
                )
            }
        }
        if (showWheel) FolderLabelColorWheel(rgb, enabled, onColorChange)
    }
}

@Composable
private fun FolderLabelColorWheel(rgb: Int, enabled: Boolean, onColorChange: (Int) -> Unit) {
    var hsv by rememberSaveable {
        mutableStateOf(FloatArray(3).also { AndroidColor.colorToHSV(0xFF000000.toInt() or rgb, it) })
    }
    fun choose(hue: Float, saturation: Float, brightness: Float) {
        hsv = floatArrayOf(hue, saturation, brightness)
        onColorChange(AndroidColor.HSVToColor(hsv) and 0xFFFFFF)
    }
    val wheelLabel = stringResource(R.string.folder_label_color_wheel)
    val brightnessLabel = stringResource(R.string.folder_label_brightness)
    val previewLabel = stringResource(R.string.folder_label_color_preview)
    Row(horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
        Canvas(
            Modifier.size(116.dp)
                .pointerInput(enabled) {
                    if (!enabled) return@pointerInput
                    awaitEachGesture {
                        val down = awaitFirstDown()
                        val radius = size.width / 2f
                        val center = Offset(radius, radius)
                        fun select(position: Offset) {
                            val point = position - center
                            val degrees = (atan2(point.y, point.x) * 180 / PI).toFloat()
                            val hue = (degrees + 360f) % 360f
                            val saturation = (point.getDistance() / radius).coerceAtMost(1f)
                            choose(hue, saturation, hsv[2])
                        }
                        down.consume()
                        select(down.position)
                        while (true) {
                            val change = awaitPointerEvent().changes.firstOrNull { it.id == down.id } ?: break
                            if (!change.pressed) break
                            select(change.position)
                            change.consume()
                        }
                    }
                }.semantics {
                    contentDescription = wheelLabel
                    stateDescription = colorHex(rgb)
                    progressBarRangeInfo = ProgressBarRangeInfo(hsv[0], 0f..360f, 23)
                    if (enabled) setProgress { hue ->
                        choose(hue % 360f, hsv[1].takeIf { it > 0f } ?: 1f, hsv[2])
                        true
                    }
                },
        ) {
            drawCircle(wheelHues)
            drawCircle(Brush.radialGradient(listOf(Color.White, Color.White.copy(alpha = 0f))))
            drawCircle(Color.Black.copy(alpha = 1f - hsv[2]))
            val radians = (hsv[0] * PI / 180).toFloat()
            val marker = center + Offset(cos(radians), sin(radians)) * (size.minDimension / 2f * hsv[1])
            drawCircle(Color.Black.copy(alpha = 0.65f), radius = 5.5.dp.toPx(), center = marker, style = Stroke(2.dp.toPx()))
            drawCircle(Color.White, radius = 5.dp.toPx(), center = marker, style = Stroke(1.5.dp.toPx()))
        }
        Box(
            Modifier.size(28.dp)
                .background(labelColor(rgb), CircleShape)
                .border(1.dp, MaterialTheme.colorScheme.outline, CircleShape)
                .semantics {
                    contentDescription = previewLabel
                    stateDescription = colorHex(rgb)
                },
        )
    }
    Slider(
        value = hsv[2], onValueChange = { choose(hsv[0], hsv[1], it) }, enabled = enabled,
        modifier = Modifier.widthIn(max = 138.dp).fillMaxWidth().semantics { contentDescription = brightnessLabel },
    )
}
