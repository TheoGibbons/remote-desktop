package co.remotedesktop

import android.content.Context
import android.util.AttributeSet
import android.view.View
import android.widget.LinearLayout
import androidx.core.view.isGone
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * A row of buttons that, on a screen too narrow for all of them, takes the
 * room from the space round their icons rather than push the last ones off
 * the end: the viewer's toolbar once the phone is turned upright. Only the
 * children of a fixed width give way, each keeping its icon whole and at
 * least [KEEP_DP] either side of it, and each giving as much as the others.
 * With room enough the row is as it was inflated.
 */
class SqueezeRow @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) : LinearLayout(context, attrs) {

    /** For each child of a fixed width: its width and the padding either side
     *  of it as inflated, and what it gives at the moment. Kept from when it is
     *  added, so that measuring allocates nothing. */
    private val natural = HashMap<View, IntArray>()

    override fun onViewAdded(child: View?) {
        super.onViewAdded(child)
        val width = child?.layoutParams?.width ?: 0
        if (width > 0) natural[child!!] = intArrayOf(width, child.paddingStart, child.paddingEnd, 0)
    }

    override fun onViewRemoved(child: View?) {
        super.onViewRemoved(child)
        natural.remove(child)
    }

    private fun sizes(child: View): IntArray? = if (child.isGone) null else natural[child]

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        // First as inflated, to see how far over it is. Only the widths go
        // back for that: a width is a field, and setting one asks for nothing
        // more, where padding set again would ask for another layout each time.
        for (i in 0 until childCount) {
            val child = getChildAt(i)
            val n = sizes(child) ?: continue
            child.layoutParams.width = n[WIDTH]
            n[GIVES] = 0
        }
        super.onMeasure(widthMeasureSpec, heightMeasureSpec)
        var left = 0
        if (orientation == HORIZONTAL && MeasureSpec.getMode(widthMeasureSpec) != MeasureSpec.UNSPECIFIED) {
            left = paddingLeft + paddingRight - MeasureSpec.getSize(widthMeasureSpec)
            for (i in 0 until childCount) {
                val child = getChildAt(i)
                if (child.isGone) continue
                val lp = child.layoutParams as LayoutParams
                left += child.measuredWidth + lp.leftMargin + lp.rightMargin
            }
        }

        // What each gives: the same from each, but no more than it can.
        val keep = (KEEP_DP * resources.displayMetrics.density).roundToInt()
        while (left > 0) {
            var able = 0
            for (i in 0 until childCount) {
                val n = sizes(getChildAt(i)) ?: continue
                if (n[GIVES] < spare(n, keep)) able++
            }
            if (able == 0) break
            // An even share, and what does not divide a pixel each from the first.
            val share = left / able
            var odd = left % able
            for (i in 0 until childCount) {
                val n = sizes(getChildAt(i)) ?: continue
                if (n[GIVES] >= spare(n, keep)) continue
                val give = min(share + if (odd-- > 0) 1 else 0, spare(n, keep) - n[GIVES])
                n[GIVES] += give
                left -= give
            }
        }

        var squeezed = false
        for (i in 0 until childCount) {
            val child = getChildAt(i)
            val n = sizes(child) ?: continue
            val gives = n[GIVES]
            child.layoutParams.width = n[WIDTH] - gives
            val start = n[START] - gives / 2
            val end = n[END] - (gives - gives / 2)
            // Only a change asks for another layout, and the next one comes to the same.
            if (child.paddingStart != start || child.paddingEnd != end) {
                child.setPaddingRelative(start, child.paddingTop, end, child.paddingBottom)
            }
            if (gives > 0) squeezed = true
        }
        if (squeezed) super.onMeasure(widthMeasureSpec, heightMeasureSpec)
    }

    /** How much of its width a child can give: its padding, less [KEEP_DP] at each side. */
    private fun spare(n: IntArray, keep: Int): Int = maxOf(0, n[START] - keep) + maxOf(0, n[END] - keep)

    companion object {
        /** The least space left either side of an icon. */
        const val KEEP_DP = 2
        private const val WIDTH = 0
        private const val START = 1
        private const val END = 2
        private const val GIVES = 3
    }
}
