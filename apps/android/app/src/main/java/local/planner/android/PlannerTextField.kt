package local.planner.android

import androidx.annotation.StringRes
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsFocusedAsState
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp

internal val sentenceKeyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Sentences)

@Composable
internal fun PlannerTextField(
    value: String,
    onValueChange: (String) -> Unit,
    modifier: Modifier = Modifier,
    @StringRes placeholder: Int,
    enabled: Boolean = true,
    readOnly: Boolean = false,
    singleLine: Boolean = false,
    minLines: Int = 1,
    maxLines: Int = Int.MAX_VALUE,
    keyboardOptions: KeyboardOptions = KeyboardOptions.Default,
    visualTransformation: VisualTransformation = VisualTransformation.None,
    supportingText: @Composable (() -> Unit)? = null,
    textStyle: TextStyle = MaterialTheme.typography.bodyLarge,
    contentPadding: PaddingValues? = null,
) {
    val name = stringResource(placeholder)
    val fieldModifier = modifier.semantics { contentDescription = name }
    val hint: @Composable () -> Unit = { Text(name, Modifier.clearAndSetSemantics {}, style = textStyle) }
    val colors = plannerTextFieldColors()
    if (contentPadding != null) {
        val interaction = remember { MutableInteractionSource() }
        val focused by interaction.collectIsFocusedAsState()
        val textColor = when {
            !enabled -> colors.disabledTextColor
            focused -> colors.focusedTextColor
            else -> colors.unfocusedTextColor
        }
        BasicTextField(
            value = value, onValueChange = onValueChange,
            modifier = fieldModifier.defaultMinSize(minHeight = 48.dp),
            enabled = enabled, readOnly = readOnly, textStyle = textStyle.merge(TextStyle(color = textColor)),
            keyboardOptions = keyboardOptions, singleLine = singleLine, minLines = minLines, maxLines = maxLines,
            visualTransformation = visualTransformation, interactionSource = interaction, cursorBrush = SolidColor(colors.cursorColor),
            decorationBox = { input ->
                TextFieldDefaults.DecorationBox(
                    value, input, enabled, singleLine, visualTransformation, interaction,
                    placeholder = hint, supportingText = supportingText, colors = colors, contentPadding = contentPadding,
                )
            },
        )
        return
    }
    TextField(
        value = value,
        onValueChange = onValueChange,
        modifier = fieldModifier,
        placeholder = hint,
        enabled = enabled,
        readOnly = readOnly,
        singleLine = singleLine,
        minLines = minLines,
        maxLines = maxLines,
        keyboardOptions = keyboardOptions,
        visualTransformation = visualTransformation,
        supportingText = supportingText,
        textStyle = textStyle,
        colors = colors,
    )
}

@Composable
internal fun EditorBodyField(
    value: String,
    onValueChange: (String) -> Unit,
    modifier: Modifier = Modifier,
    @StringRes placeholder: Int,
    enabled: Boolean,
    readOnly: Boolean = false,
    minLines: Int = 1,
    contentPadding: PaddingValues = PaddingValues(16.dp),
    keyboardOptions: KeyboardOptions = KeyboardOptions.Default,
) {
    val name = stringResource(placeholder)
    val interaction = remember { MutableInteractionSource() }
    val focused by interaction.collectIsFocusedAsState()
    val requester = remember { BringIntoViewRequester() }
    var editingValue by remember { mutableStateOf(TextFieldValue(value)) }
    val fieldValue = if (editingValue.text == value) editingValue else editingValue.copy(text = value)
    SideEffect { if (editingValue != fieldValue) editingValue = fieldValue }
    var layout by remember { mutableStateOf<TextLayoutResult?>(null) }
    val cursor = layout?.takeIf { it.layoutInput.text.text == value }?.getCursorRect(fieldValue.selection.end)
    val keyboardHeight = WindowInsets.ime.getBottom(LocalDensity.current)
    val editing = focused && enabled && !readOnly
    LaunchedEffect(editing, cursor, keyboardHeight) {
        if (editing && cursor != null) requester.bringIntoView(cursor)
    }

    val colors = plannerTextFieldColors()
    val style = MaterialTheme.typography.bodyLarge
    BasicTextField(
        value = fieldValue,
        onValueChange = {
            editingValue = it
            if (it.text != value) onValueChange(it.text)
        },
        modifier = modifier.defaultMinSize(minHeight = 48.dp).semantics { contentDescription = name },
        enabled = enabled, readOnly = readOnly, minLines = minLines, onTextLayout = { layout = it },
        keyboardOptions = keyboardOptions,
        textStyle = style.copy(color = if (enabled) colors.unfocusedTextColor else colors.disabledTextColor),
        interactionSource = interaction, cursorBrush = SolidColor(colors.cursorColor),
        decorationBox = { input ->
            TextFieldDefaults.DecorationBox(
                value = value,
                // Cursor coordinates are relative to the inner text, inside the decoration padding.
                innerTextField = { Box(Modifier.bringIntoViewRequester(requester)) { input() } },
                enabled = enabled, singleLine = false, visualTransformation = VisualTransformation.None,
                interactionSource = interaction, colors = colors, contentPadding = contentPadding,
                placeholder = { Text(name, Modifier.clearAndSetSemantics {}, style = style) },
            )
        },
    )
}

@Composable
internal fun OptionalEditorField(
    value: String,
    onValueChange: (String) -> Unit,
    @StringRes placeholder: Int,
    @StringRes addLabel: Int,
    enabled: Boolean,
    readOnly: Boolean = false,
) {
    val initiallyFilled = rememberSaveable { value.isNotEmpty() }
    var added by rememberSaveable { mutableStateOf(false) }
    if (initiallyFilled || added || value.isNotEmpty()) {
        var focused by remember { mutableStateOf(false) }
        PlannerTextField(
            value, onValueChange,
            Modifier.fillMaxWidth().onFocusChanged { focused = it.hasFocus }
                .revealAboveKeyboard(focused).focusOnEntry(added),
            placeholder = placeholder, enabled = enabled, readOnly = readOnly,
            maxLines = if (readOnly) Int.MAX_VALUE else 6,
        )
    } else if (!readOnly) {
        TextButton(onClick = { added = true }, enabled = enabled) {
            Icon(painterResource(R.drawable.ic_add), contentDescription = null)
            Text(stringResource(addLabel), Modifier.padding(start = 8.dp))
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
internal fun Modifier.revealAboveKeyboard(enabled: Boolean = true): Modifier {
    val requester = remember { BringIntoViewRequester() }
    val keyboardInset = WindowInsets.ime.getBottom(LocalDensity.current)
    var height by remember { mutableIntStateOf(0) }
    LaunchedEffect(enabled, height, keyboardInset) {
        if (enabled && height > 0 && keyboardInset > 0) {
            withFrameNanos { }
            requester.bringIntoView()
        }
    }
    return bringIntoViewRequester(requester).onSizeChanged { height = it.height }
}

@Composable
internal fun plannerTextFieldColors() = TextFieldDefaults.colors(
    focusedContainerColor = Color.Transparent,
    unfocusedContainerColor = Color.Transparent,
    disabledContainerColor = Color.Transparent,
    errorContainerColor = Color.Transparent,
    focusedIndicatorColor = Color.Transparent,
    unfocusedIndicatorColor = Color.Transparent,
    disabledIndicatorColor = Color.Transparent,
    errorIndicatorColor = Color.Transparent,
    focusedLabelColor = Color.Transparent,
    unfocusedLabelColor = Color.Transparent,
    disabledLabelColor = Color.Transparent,
    errorLabelColor = Color.Transparent,
)
