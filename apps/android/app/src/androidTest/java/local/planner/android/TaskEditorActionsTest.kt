package local.planner.android

import androidx.activity.ComponentActivity
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.remember
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.SemanticsMatcher
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsFocused
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.assertIsOn
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.hasSetTextAction
import androidx.compose.ui.test.isToggleable
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextInput
import androidx.compose.ui.test.performTextReplacement
import androidx.lifecycle.ViewModelProvider
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test

class TaskEditorActionsTest {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    @Test fun descriptionCanOnlyBeCollapsedWhenEmpty() {
        openEditor(Entity("task", "task", mapOf("title" to value("Task"), "description" to value("Original"))))
        val field = compose.onNode(hasContentDescription(label(R.string.description)) and hasSetTextAction())
        val indicator = compose.onNode(hasContentDescription(label(R.string.description)) and isToggleable())
        field.assertTextEquals("Original")
        indicator.assertIsOn().assertIsNotEnabled()
        field.performTextReplacement("")
        action(R.string.hide_description).performClick()
        field.assertDoesNotExist()
        action(R.string.show_description).performClick()
        field.assertIsFocused()
        field.performTextReplacement("Updated\nsecond line")
        indicator.assertIsOn().assertIsNotEnabled()
        field.assertTextEquals("Updated\nsecond line")
    }

    @Test fun newTaskHasOneOrderedToolbarAndAddsRowsWithoutConfirmation() {
        openEditor(null)
        val positions = listOf(R.string.show_description, R.string.add_item, R.string.choose_date, R.string.star,
            R.string.folder_labels, R.string.open_context_chat, R.string.delete_task)
            .map { action(it).fetchSemanticsNode().positionInRoot.x }
        assertTrue(positions.zipWithNext().all { (left, right) -> left < right })
        action(R.string.open_context_chat).assertIsNotEnabled()
        action(R.string.delete_task).assertIsNotEnabled()

        val input = hasContentDescription(label(R.string.item_title)) and hasSetTextAction()
        val field = compose.onNode(input)
        action(R.string.add_item).performClick()
        action(R.string.hide_item_input).performClick()
        field.assertDoesNotExist()
        action(R.string.add_item).performClick()
        field.performTextInput("Call")
        action(R.string.checklist).assert(SemanticsMatcher.keyNotDefined(SemanticsActions.OnClick))
        field.assertIsFocused()
        action(R.string.add_item).performClick()
        action(R.string.add_item).performClick()
        compose.onAllNodes(input).assertCountEquals(1)
        field.assertIsFocused().performTextInput("Email")
        compose.onNodeWithText("Call").performClick()
        field.performTextReplacement("Call tomorrow")
        compose.onNodeWithText("Email").performClick()
        compose.onNodeWithText("Call tomorrow").assertExists()
        compose.onNodeWithText(label(R.string.ok)).assertDoesNotExist()
    }

    private fun label(id: Int) = compose.activity.getString(id)
    private fun action(id: Int) = compose.onNodeWithContentDescription(label(id))

    private fun openEditor(task: Entity?) {
        val activity = compose.activity
        val library = Library(entities = listOfNotNull(task))
        compose.setContent {
            TaskEditor(library, task, "inbox", FolderLabelArchive(), ViewModelProvider(activity)[PlannerModel::class.java],
                remember { SnackbarHostState() }, {}, {}, {})
        }
    }
}
