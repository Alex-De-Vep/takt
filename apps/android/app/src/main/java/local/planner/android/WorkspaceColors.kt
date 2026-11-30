package local.planner.android

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color

internal const val TaskPrimaryLight = 0xFF7648D9L
internal const val TaskPrimaryDark = 0xFFC0A5FAL
internal const val TaskOnPrimaryDark = 0xFF2D174FL
internal const val NotePrimaryLight = 0xFF238065L
internal const val NotePrimaryDark = 0xFF5FE0B9L
internal const val EventPrimary = 0xFF2977D7L
internal val NoteActionColor = Color(NotePrimaryDark)
internal val OnNoteActionColor = Color.White
private const val AssistantBlue = 0xFF2E58FFL

internal enum class WorkspaceAccent {
    Tasks, Notes, Events, Chat, Settings;

    @Composable
    fun colors(): ColorScheme {
        val base = MaterialTheme.colorScheme
        val dark = isSystemInDarkTheme()
        return remember(this, base, dark) {
            when (this) {
                Tasks -> base
                Notes -> if (dark) {
                    base.withAccent(NotePrimaryDark, 0xFFFFFFFF, 0xFF26483A, 0xFFD2F3E5)
                } else {
                    base.withAccent(NotePrimaryLight, 0xFFFFFFFF, 0xFFDDF2E9, 0xFF173B2C)
                }
                Events -> if (dark) {
                    base.withAccent(EventPrimary, 0xFFFFFFFF, 0xFF284264, 0xFFDBE9FC)
                } else {
                    base.withAccent(EventPrimary, 0xFFFFFFFF, 0xFFDDEAFE, 0xFF152B47)
                }
                Chat -> if (dark) {
                    base.withAccent(AssistantBlue, 0xFFFFFFFF, 0xFF282C37, 0xFFE1E7FA)
                } else {
                    base.withAccent(AssistantBlue, 0xFFFFFFFF, 0xFFEDF1F8, 0xFF162548)
                }
                Settings -> if (dark) {
                    base.withAccent(0xFFA7B1BF, 0xFF202733, 0xFF323740, 0xFFE4E8EF)
                } else {
                    base.withAccent(0xFF59616D, 0xFFFFFFFF, 0xFFE9ECF1, 0xFF252A34)
                }
            }
        }
    }
}

private fun ColorScheme.withAccent(primary: Long, onPrimary: Long, container: Long, onContainer: Long): ColorScheme =
    copy(
        primary = Color(primary), onPrimary = Color(onPrimary),
        primaryContainer = Color(container), onPrimaryContainer = Color(onContainer),
        secondaryContainer = Color(container), onSecondaryContainer = Color(onContainer),
        surfaceTint = Color(primary),
    )

// Match PlannerStyle.assistantGradient on macOS.
private val AssistantGradientStops = arrayOf(
    0.000f to Color(AssistantBlue), 0.083f to Color(0xFF584FFF), 0.167f to Color(0xFF7446FC),
    0.250f to Color(0xFF8C3DF4), 0.333f to Color(0xFFA134E8), 0.417f to Color(0xFFB42BD9),
    0.500f to Color(0xFFC51FC6), 0.583f to Color(0xFFD410B1), 0.667f to Color(0xFFE0009A),
    0.750f to Color(0xFFEA0080), 0.833f to Color(0xFFF20066), 0.917f to Color(0xFFF90046),
    1.000f to Color(0xFFFF0000),
)

internal val AssistantActionGradient = Brush.linearGradient(*AssistantGradientStops)
internal val AssistantNavigationGradient = Brush.horizontalGradient(*AssistantGradientStops)
internal val AssistantReplyGradient = Brush.linearGradient(
    *AssistantGradientStops.map { (position, color) -> position to color.copy(alpha = 0.13f) }.toTypedArray(),
)
