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

// Equally spaced samples from the gradient strip in planner_icon_artwork.png.
private val AssistantGradientColors = listOf(
    Color(0xFF3672F7), Color(0xFF2F67FC), Color(0xFF445CFB), Color(0xFF7551F7),
    Color(0xFF9B47ED), Color(0xFFBE3EDF), Color(0xFFDF35CC), Color(0xFFE730A6),
    Color(0xFFEF2C82), Color(0xFFF6295F), Color(0xFFFB2834), Color(0xFFFD2715), Color(0xFFFD2501),
)

internal val AssistantActionGradient = Brush.linearGradient(AssistantGradientColors)
internal val AssistantNavigationGradient = Brush.horizontalGradient(AssistantGradientColors)
internal val AssistantReplyGradient = Brush.linearGradient(AssistantGradientColors.map { it.copy(alpha = 0.13f) })
