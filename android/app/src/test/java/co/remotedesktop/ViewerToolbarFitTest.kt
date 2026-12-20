package co.remotedesktop

import android.view.ContextThemeWrapper
import android.view.LayoutInflater
import android.view.View
import android.widget.TextView
import com.google.android.material.button.MaterialButton
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import kotlin.math.abs

/**
 * The viewer's toolbar on a phone turned upright: all of it on the screen,
 * however narrow, and as it was laid out where there is room. Before
 * SqueezeRow, ⋯ went partly off the end of a 320 dp screen.
 */
@RunWith(RobolectricTestRunner::class)
// Native graphics, so that the Privacy button's words are measured as on a phone.
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w800dp-h400dp-mdpi")
class ViewerToolbarFitTest {

    private fun bar(widthDp: Int, privacy: String): SqueezeRow {
        val context = RuntimeEnvironment.getApplication()
        val themed = ContextThemeWrapper(ContextThemeWrapper(context, R.style.Theme_RemoteDesktop), R.style.ThemeOverlay_RemoteDesktop_ViewerBar)
        val bar = LayoutInflater.from(themed).inflate(R.layout.viewer_toolbar, null, false) as SqueezeRow
        bar.findViewById<TextView>(R.id.viewerTitle).text = "THEO-PC"
        bar.findViewById<MaterialButton>(R.id.viewerPrivacy).text = privacy
        lay(bar, widthDp)
        return bar
    }

    private fun lay(bar: View, widthDp: Int) {
        bar.measure(View.MeasureSpec.makeMeasureSpec(widthDp, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED))
        bar.layout(0, 0, widthDp, bar.measuredHeight)
    }

    private val buttons = listOf(R.id.viewerClose, R.id.viewerKeyboard, R.id.viewerCopy,
        R.id.viewerPaste, R.id.viewerRotate, R.id.viewerMore)

    @Test
    fun everyButtonIsOnANarrowScreenWithItsIconWhole() {
        for (width in listOf(320, 360, 384, 412)) for (privacy in listOf("Privacy", "Show PC")) {
            val bar = bar(width, privacy)
            assertTrue("The Privacy button is measured as on a phone", bar.findViewById<View>(R.id.viewerPrivacy).width > 90)
            val more = bar.findViewById<View>(R.id.viewerMore)
            assertTrue("⋯ is on a $width dp screen with $privacy: it ends at ${more.right}", more.right <= width - bar.paddingEnd)
            for (id in buttons) {
                val view = bar.findViewById<MaterialButton>(id)
                val icon = view.iconSize
                assertTrue("${view.resources.getResourceEntryName(id)} keeps its icon whole at $width dp",
                    view.width - view.paddingStart - view.paddingEnd >= icon)
                assertTrue("${view.resources.getResourceEntryName(id)} keeps its icon in the middle at $width dp",
                    abs(view.paddingStart - view.paddingEnd) <= 1)
            }
            val widths = buttons.map { bar.findViewById<View>(it).width }
            assertTrue("They give the same at $width dp: $widths", widths.max() - widths.min() <= 1)
        }
    }

    @Test
    fun withRoomItIsAsLaidOutAndComesBackWhenTurnedAgain() {
        val bar = bar(320, "Show PC")
        assertTrue("Squeezed at first", bar.findViewById<View>(R.id.viewerKeyboard).width < 40)
        lay(bar, 800)
        for (id in buttons) {
            val view = bar.findViewById<View>(id)
            assertEquals("${view.resources.getResourceEntryName(id)} is its own width again", 40, view.width)
        }
        assertEquals(8, bar.findViewById<View>(R.id.viewerKeyboard).paddingStart)
        assertTrue("The name has the room", bar.findViewById<View>(R.id.viewerTitle).width > 300)
    }
}
