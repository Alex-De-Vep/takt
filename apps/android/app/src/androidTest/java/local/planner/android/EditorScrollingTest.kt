package local.planner.android

import android.view.View
import androidx.activity.ComponentActivity
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.remember
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.SemanticsMatcher
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasAnyDescendant
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasSetTextAction
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performSemanticsAction
import androidx.compose.ui.test.performTextInput
import androidx.compose.ui.test.performTextInputSelection
import androidx.compose.ui.test.performTextReplacement
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.core.graphics.Insets
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.lifecycle.ViewModelProvider
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test

class EditorScrollingTest {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    @Test fun taskDescriptionGrowsAndScrollsWithTheChecklist() {
        val activity = compose.activity
        val task = Entity("task", "task", mapOf("title" to value("Test task"), "description" to value("Short")))
        val item = Entity("item", "checklistItem", mapOf("taskId" to value(task.id), "title" to value("Below description")))
        val library = Library(entities = listOf(task, item))
        compose.setContent {
            TaskEditor(library, task, "inbox", FolderLabelArchive(), ViewModelProvider(activity)[PlannerModel::class.java],
                remember { SnackbarHostState() }, {}, {}, {})
        }
        val description = hasContentDescription(activity.getString(R.string.description)) and hasSetTextAction()
        val field = compose.onNode(description)
        field.performTextReplacement((1..6).joinToString("\n") { "Line $it" })
        val sixLines = field.fetchSemanticsNode().size.height
        field.performTextInput("\nSeventh line")
        assertTrue(field.fetchSemanticsNode().size.height > sixLines)

        field.performTextReplacement("wrapped paragraph ".repeat(100))
        assertCursorInViewport(description, 8.dp)
        compose.onNodeWithText("Below description").performScrollTo().assertIsDisplayed()
        field.performTextReplacement("Short")
        assertTrue(field.fetchSemanticsNode().size.height < sixLines)
    }

    @Test fun movingBackToAnEarlierParagraphRevealsTheNoteCursor() {
        val activity = compose.activity
        val body = (1..80).joinToString("\n") { "Paragraph $it" }
        openSavedNote(body)
        val description = hasContentDescription(activity.getString(R.string.note_text)) and hasSetTextAction()
        val field = compose.onNode(description)
        field.performTextInputSelection(TextRange(body.length))
        field.performTextInput("\nLast line")
        assertCursorInViewport(description, 16.dp)
        field.performTextInputSelection(TextRange(body.indexOf("Paragraph 20")))
        field.performTextInput("Inserted\ntext ")
        assertCursorInViewport(description, 16.dp)
    }

    @Test fun savedFormattedNoteViewportEndsAboveTheKeyboard() {
        openSavedNote("Note paragraph\n".repeat(80), SharedNoteText())
        val activity = compose.activity
        val title = hasContentDescription(activity.getString(R.string.note_title))
        val viewport = compose.onNode(hasScrollAction() and hasAnyDescendant(title))
        val before = viewport.fetchSemanticsNode().boundsInWindow.bottom
        val keyboardTop = compose.runOnIdle {
            val content = activity.findViewById<View>(android.R.id.content)
            val height = content.height / 3
            val insets = WindowInsetsCompat.Builder(requireNotNull(ViewCompat.getRootWindowInsets(content)))
                .setInsets(WindowInsetsCompat.Type.ime(), Insets.of(0, 0, 0, height))
                .setVisible(WindowInsetsCompat.Type.ime(), true)
                .build()
            val position = IntArray(2)
            content.getLocationInWindow(position)
            ViewCompat.dispatchApplyWindowInsets(content, insets)
            position[1] + content.height - height
        }
        assertTrue("The keyboard must cover part of the original viewport", keyboardTop < before)
        assertTrue("The note must scroll above the keyboard", viewport.fetchSemanticsNode().boundsInWindow.bottom <= keyboardTop + 1)
    }

    private fun openSavedNote(text: String, richText: SharedNoteText? = null) {
        val activity = compose.activity
        val note = NoteDocument(newId(), NOTE_WITHOUT_FOLDER, title = "Test note", text = text, richText = richText)
        val draft = NoteDraft("test", StoredNote(note, "test"), null)
        compose.setContent {
            NoteEditor(draft, Library(), writable = true, sharedFormat = richText != null, FolderLabelArchive(),
                ViewModelProvider(activity)[PlannerModel::class.java], remember { SnackbarHostState() }, {})
        }
    }

    private fun assertCursorInViewport(matcher: SemanticsMatcher, textPadding: Dp) {
        val field = compose.onNode(matcher)
        val layouts = mutableListOf<TextLayoutResult>()
        field.performSemanticsAction(SemanticsActions.GetTextLayoutResult) { it(layouts) }
        val node = field.fetchSemanticsNode()
        val cursor = layouts.single().getCursorRect(node.config[SemanticsProperties.TextSelectionRange].end)
        val top = node.positionInWindow.y + with(compose.density) { textPadding.toPx() }
        val viewport = compose.onNode(hasScrollAction() and hasAnyDescendant(matcher)).fetchSemanticsNode().boundsInWindow
        assertTrue("Cursor line must fit in the editor viewport",
            top + cursor.top >= viewport.top - 1f && top + cursor.bottom <= viewport.bottom + 1f)
    }
}
