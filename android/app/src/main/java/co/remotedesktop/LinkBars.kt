package co.remotedesktop

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View
import kotlin.math.min

/**
 * Three bars, like a signal meter, for how well the device being viewed is
 * answering ([LinkQuality]). How many are lit and their colour both change,
 * so it does not rely on colour alone: three green, two amber, one red, and
 * none with a stroke through them when there is no link at all. Grey while
 * the first answer is awaited. Drawn on a dark backing ([R.drawable.link_badge])
 * over the picture, whatever the theme. Its words are its content description,
 * for a screen reader. No tooltip: that would take the touches meant for the
 * picture beneath it.
 */
class LinkBars @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) : View(context, attrs) {

    var level = LinkQuality.Level.CHECKING
        private set

    private val paint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val bar = RectF()
    private val density = resources.displayMetrics.density

    init {
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_YES
    }

    /** Shows [level], described as [words]. The description changes only with the words. */
    fun show(level: LinkQuality.Level, words: String) {
        if (level != this.level) {
            this.level = level
            invalidate()
        }
        if (contentDescription?.toString() != words) contentDescription = words
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val want = (SIZE_DP * density).toInt()
        setMeasuredDimension(
            resolveSize(want + paddingLeft + paddingRight, widthMeasureSpec),
            resolveSize(want + paddingTop + paddingBottom, heightMeasureSpec),
        )
    }

    override fun onDraw(canvas: Canvas) {
        val w = (width - paddingLeft - paddingRight).toFloat()
        val h = (height - paddingTop - paddingBottom).toFloat()
        val side = min(w, h)
        if (side <= 0) return
        val left = paddingLeft + (w - side) / 2
        val top = paddingTop + (h - side) / 2
        val gap = side * 0.12f
        val barW = (side - 2 * gap) / 3
        val radius = barW * 0.25f
        val lit = LinkQuality.bars(level)
        val color = when (level) {
            LinkQuality.Level.GOOD -> GOOD
            LinkQuality.Level.SLOW -> SLOW
            LinkQuality.Level.POOR, LinkQuality.Level.NO_REPLY -> POOR
            else -> CHECKING
        }
        paint.style = Paint.Style.FILL
        for (i in 0 until 3) {
            val barH = side * (0.4f + 0.3f * i)
            val x = left + i * (barW + gap)
            bar.set(x, top + side - barH, x + barW, top + side)
            paint.color = if (i < lit) color else UNLIT
            canvas.drawRoundRect(bar, radius, radius, paint)
        }
        if (lit == 0) {
            // No link: a stroke through the bars.
            paint.color = CHECKING
            paint.style = Paint.Style.STROKE
            paint.strokeWidth = 2 * density
            paint.strokeCap = Paint.Cap.ROUND
            canvas.drawLine(left, top + side * 0.15f, left + side, top + side * 0.95f, paint)
        }
    }

    companion object {
        private const val SIZE_DP = 18f

        // For a dark backing: the theme's night colours, as the PC app has them.
        private const val GOOD = 0xFF81C995.toInt()
        private const val SLOW = 0xFFFDD663.toInt()
        private const val POOR = 0xFFF28B82.toInt()
        private const val CHECKING = 0xFF9AA0A6.toInt()
        private const val UNLIT = 0x47FFFFFF
    }
}
