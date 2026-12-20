package co.remotedesktop

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.Drawable
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.graphics.Typeface
import android.view.ContextThemeWrapper
import android.view.Gravity
import android.view.LayoutInflater
import android.view.PixelCopy
import android.view.Surface
import android.view.TextureView
import android.view.View
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.PopupMenu
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import org.json.JSONObject
import java.util.Locale
import java.util.UUID

/**
 * Full-screen viewer for controlling the paired Windows desktop. Renders the
 * stitched multi-monitor stream and turns touch + the on-screen keyboard into
 * remote input.
 */
class ViewerActivity : AppCompatActivity() {

    private lateinit var screen: RemoteScreenView
    // Over the empty screen while the PC hasn't approved this phone.
    private lateinit var approvalNotice: TextView
    // Over the frozen picture while this phone is off the relay.
    private lateinit var reconnectNotice: View
    private lateinit var reconnectReason: TextView
    private lateinit var keyboard: KeyboardPanel
    private lateinit var imeCatcher: EditText
    private lateinit var root: FrameLayout
    private lateinit var diagnosticsPanel: LinearLayout
    private lateinit var diagnosticsScroll: ScrollView
    private lateinit var diagnosticsText: TextView
    private var winId: String? = null
    private lateinit var privacyButton: Button
    private var privacyButtonDefaultTint: ColorStateList? = null
    private lateinit var privacyButtonDefaultBackground: Drawable
    private lateinit var privacyButtonActiveBackground: Drawable
    private lateinit var privacyButtonDefaultTextColors: ColorStateList
    private var privacyEnabled = false
    private var privacyAllowed = false
    private var autoPrivacyPending = false
    private val privacyHandler = Handler(Looper.getMainLooper())
    private val privacyTimeout = Runnable {
        // A missing acknowledgement must not imply the host changed state.
        privacyButton.isEnabled = privacyAllowed
        send(JSONObject().put("type", "get-privacy-state"))
        Toast.makeText(this, R.string.privacy_no_reply, Toast.LENGTH_SHORT).show()
    }
    private val stateListener: (String) -> Unit = { state ->
        note("This phone's connection to the relay: $state")
        if (state != "connected") {
            // The PC is asked afresh once this phone is back: what was measured is over.
            link.reset()
            showLink()
            resetPrivacy()
            // The answer can no longer arrive; say so now rather than at the timeout.
            if (pendingCopyReq != null || pendingPasteReq != null) {
                endClipboardRequest()
                Toast.makeText(this, R.string.clip_connection_lost, Toast.LENGTH_LONG).show()
            }
        }
        updateReconnectNotice()
    }
    private lateinit var copyButton: Button
    private lateinit var pasteButton: Button
    // The Copy or Paste request awaiting the PC's reply. There is only ever one,
    // so the PC never handles both at once, and a reply to any other id is stale.
    private var pendingCopyReq: String? = null
    private var pendingPasteReq: String? = null
    private val clipboardHandler = Handler(Looper.getMainLooper())
    private val clipboardTimeout = Runnable {
        endClipboardRequest()
        Toast.makeText(this, R.string.clip_no_reply, Toast.LENGTH_LONG).show()
    }
    private var imePrev = ""
    private var imeGuard = false
    private var imeVisible = false
    private val streamStats = ViewerStreamStats()
    private val diagnosticsHandler = Handler(Looper.getMainLooper())
    // The bars over the picture: the PC is pinged every two seconds for as long
    // as it is viewed, and its answers say how the link is (LinkQuality).
    private val link = LinkQuality()
    private val linkTrouble = LinkTrouble()
    private var nextPingNonce = 0L
    private lateinit var linkBars: LinkBars
    private val linkTicker = object : Runnable {
        override fun run() {
            pingIfDue()
            showLink()
            diagnosticsHandler.postDelayed(this, LINK_TICK_MS)
        }
    }
    // Times the PC's answer as it arrives, on the network thread, not when
    // this phone's main thread gets round to it.
    private val pongTimer: (JSONObject) -> Unit = { msg ->
        if (msg.optString("type") == "diagnostic-pong" && msg.optString("from") == winId)
            link.answered(msg.optLong("nonce", -1L), SystemClock.elapsedRealtime())
    }
    private var hostQueueBytes: Long? = null
    private var hostTargetFps: Int? = null
    private var hostJpegQuality: Int? = null
    private var hostMaxWidth: Int? = null
    private var diagnosticsUpdater: Runnable? = null
    private val diagnosticsBackCallback = object : OnBackPressedCallback(false) {
        override fun handleOnBackPressed() {
            hideDiagnostics()
        }
    }

    // Dirty-rect compositing state (see PROTOCOL.md, binary frame type 3).
    // Touched only on the network thread that delivers binary frames.
    private var compose: Bitmap? = null
    private var composeCanvas: android.graphics.Canvas? = null
    private var composeRegion: Rect? = null
    // Whether what `compose` shows of composeRegion has gone to the stale
    // backdrop yet; a region change can take several frames to complete.
    private var composeKeptStale = false
    private var lastSeq = -1L
    private var haveKeyframe = false
    @Volatile private var lastKeyframeRequestAt = 0L
    // Last viewport reported to the host, so an unchanged one is not re-sent —
    // every region change costs the host a keyframe.
    private var lastSentRegion: String? = null

    // H.264 path. The decoder renders onto videoView's surface; nothing here
    // ever holds a decoded frame.
    private lateinit var videoView: TextureView
    @Volatile private var videoSurface: Surface? = null
    private var retainedVideoTexture: SurfaceTexture? = null
    private var viewerDestroyed = false
    private var decoder: H264Decoder? = null
    private var videoRecovering = false
    private var videoRecoveryFailures = 0
    private var h264Enabled = true
    private val videoRecoveryRetry = object : Runnable {
        override fun run() {
            synchronized(videoLock) {
                if (!viewerResumed || !videoRecovering) return
                requestKeyframe()
                videoHandler.postDelayed(this, VIDEO_RECOVERY_RETRY_MS)
            }
        }
    }
    private val videoLock = Any()
    private val videoHandler = Handler(Looper.getMainLooper())
    private var videoOutputProgressAtMs = 0L
    @Volatile private var viewerResumed = false
    // A zero-timeout dequeue immediately after input often finds nothing.
    // Keep checking pending output even when the host sends no more frames.
    private val videoOutputDrainer = object : Runnable {
        override fun run() {
            synchronized(videoLock) {
                val dec = decoder ?: return
                if (pendingRegions.isEmpty()) return
                try {
                    placeDecodedFrame(dec.drain(), dec.width, dec.height)
                    if (pendingRegions.isNotEmpty() &&
                        SystemClock.elapsedRealtime() - videoOutputProgressAtMs >= VIDEO_OUTPUT_TIMEOUT_MS
                    ) {
                        recoverVideo()
                        return
                    }
                } catch (_: Exception) {
                    recoverVideo()
                    return
                }
                if (pendingRegions.isNotEmpty()) {
                    videoHandler.postDelayed(this, VIDEO_DRAIN_INTERVAL_MS)
                }
            }
        }
    }
    private var videoPtsUs = 0L
    // Which desktop rect each queued access unit covers, keyed by its
    // timestamp. A decoder hands frames back later than they went in, and the
    // region has to travel with the frame rather than with the call.
    private val pendingRegions = LinkedHashMap<Long, Rect>()
    // Handed to the surface but not yet shown. The TextureView latches frames
    // on its own schedule, so the placement has to wait for the latch: setting
    // it when the decoder returns draws the *previous* frame at the new
    // position until the new one appears.
    @Volatile private var latchedFrameW = 0
    @Volatile private var latchedFrameH = 0
    @Volatile private var latchedRegion: Rect? = null
    private var hostCodec: String? = null
    // The PC's own word on its H.264 encoder: which one, or why it gave up.
    private var hostH264Note: String? = null
    // What Export shares besides the panel as it reads now: its figures over
    // the last minutes, and what happened (see ViewerStatsLog).
    private val statsLog = ViewerStatsLog()
    private var statsSampler: Runnable? = null
    private var everResumed = false
    // When the PC was last asked for its screen, while no picture has come
    // since (elapsed realtime); 0 once one has.
    @Volatile private var askedForScreenAtMs = 0L
    // How the last picture came, by its frame type: 3 JPEG pieces, 4 H.264. 0 before the first.
    @Volatile private var lastFrameKind = 0
    private lateinit var exportButton: Button
    // Export has asked the PC for its own account and is waiting for it.
    private var pendingReportReq: String? = null
    private val reportTimeout = Runnable { finishExport(null) }

    private val binaryListener: (ByteArray) -> Unit = { data ->
        // No type 1: only phones send full-frame JPEGs, and this views a
        // desktop. With another phone in the session sharing its screen, an
        // older relay broadcasts that stream here too, and drawing it showed
        // the two screens alternating frame by frame.
        if (viewerResumed && data.isNotEmpty()) when (data[0].toInt()) {
            3 -> { releaseVideo(); handlePatch(data) }
            4 -> handleH264(data)
        }
    }

    /**
     * [seq u32][flags u8: bit0 keyframe][surfW u16][surfH u16]
     * [regionX u16][regionY u16][regionW u16][regionH u16][Annex B access unit]
     */
    private fun handleH264(data: ByteArray) = synchronized(videoLock) {
        if (!viewerResumed) return
        val started = SystemClock.elapsedRealtimeNanos()
        try {
            val buf = java.nio.ByteBuffer.wrap(data, 1, data.size - 1)
            val seq = buf.int.toLong() and 0xFFFFFFFFL
            val keyframe = (buf.get().toInt() and 1) != 0
            val w = buf.short.toInt() and 0xFFFF
            val h = buf.short.toInt() and 0xFFFF
            val rx = buf.short.toInt() and 0xFFFF
            val ry = buf.short.toInt() and 0xFFFF
            val rw = buf.short.toInt() and 0xFFFF
            val rh = buf.short.toInt() and 0xFFFF
            val region = Rect(rx, ry, rx + rw, ry + rh)
            if (w <= 0 || h <= 0 || buf.remaining() <= 0) return

            val surface = videoSurface ?: return
            var dec = decoder
            if (dec == null || dec.width != w || dec.height != h) {
                // A zoom changed the frame size; encoders cannot change
                // resolution mid-stream and neither can decoders.
                dec?.release()
                videoHandler.removeCallbacks(videoOutputDrainer)
                pendingRegions.clear()
                haveKeyframe = false
                if (!keyframe) { requestKeyframe(); decoder = null; return }
                dec = H264Decoder(surface, w, h)
                decoder = dec
            }

            val hadSequenceGap = haveKeyframe && !keyframe &&
                seq != ((lastSeq + 1L) and 0xFFFFFFFFL)
            if (keyframe) haveKeyframe = true
            else if (!haveKeyframe || hadSequenceGap) {
                recoverVideo()
                return
            }
            lastSeq = seq
            if (!haveKeyframe) return // nothing to decode from yet

            val au = ByteArray(buf.remaining())
            buf.get(au)
            videoPtsUs += 1_000_000L / 30
            if (pendingRegions.isEmpty()) videoOutputProgressAtMs = SystemClock.elapsedRealtime()
            pendingRegions[videoPtsUs] = region
            while (pendingRegions.size > MAX_PENDING_REGIONS) {
                pendingRegions.remove(pendingRegions.keys.first())
            }

            val renderedPts = dec.decode(au, videoPtsUs, keyframe)
            placeDecodedFrame(renderedPts, w, h)
            videoHandler.removeCallbacks(videoOutputDrainer)
            if (pendingRegions.isNotEmpty()) {
                videoHandler.postDelayed(videoOutputDrainer, VIDEO_DRAIN_INTERVAL_MS)
            }

            streamStats.recordFrame(
                bytes = data.size,
                rectCount = 1,
                changedPixels = w.toLong() * h,
                decodeTimeNanos = SystemClock.elapsedRealtimeNanos() - started,
                isKeyframe = keyframe,
                hadSequenceGap = hadSequenceGap,
                width = w,
                height = h,
            )
            pictureArrived(4)
        } catch (e: Exception) {
            recoverVideo()
        }
    }

    private fun placeDecodedFrame(renderedPts: Long, w: Int, h: Int) {
        if (renderedPts < 0) return
        val shown = pendingRegions[renderedPts] ?: return
        pendingRegions.keys.filter { it <= renderedPts }.forEach { pendingRegions.remove(it) }
        latchedFrameW = w
        latchedFrameH = h
        latchedRegion = shown
        videoOutputProgressAtMs = SystemClock.elapsedRealtime()
    }

    /**
     * Copy the picture on the video surface, for the screen's stale backdrop.
     *
     * Not TextureView.getBitmap: since Android 13 that returns the decoder's
     * whole buffer, padding rows and all, squeezed into the size asked for.
     * Decoders pad to whole 16-pixel macroblocks, so unless the frame size
     * happened to be a multiple of 16 the copy came out a few percent short and
     * sat visibly askew against the live picture beside it. PixelCopy applies
     * the buffer's crop, as drawing it on screen does.
     *
     * It copies the frame most recently handed to the surface, which can be
     * ahead of the one on screen, so the copy only counts if that frame was of
     * [region] both before and after.
     */
    private fun readVideoFrame(w: Int, h: Int, region: Rect, done: (Bitmap?) -> Unit) {
        val surface = synchronized(videoLock) { videoSurface?.takeIf { latchedRegion == region } }
        val frame = surface?.let {
            try {
                Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
            } catch (_: OutOfMemoryError) {
                null
            }
        }
        if (surface == null || frame == null) {
            done(null)
            return
        }
        try {
            PixelCopy.request(surface, frame, { result ->
                val stillThere = synchronized(videoLock) { latchedRegion == region }
                if (result == PixelCopy.SUCCESS && stillThere) {
                    done(frame)
                } else {
                    frame.recycle()
                    done(null)
                }
            }, videoHandler)
        } catch (_: RuntimeException) {
            // The surface went away between the check and the request.
            frame.recycle()
            done(null)
        }
    }

    private fun recoverVideo() {
        streamStats.recordDecodeError()
        releaseVideo(clearDisplay = false)
        haveKeyframe = false
        videoRecovering = true
        videoRecoveryFailures++
        if (videoRecoveryFailures >= 2 && h264Enabled) {
            // Some hardware decoders never produce output for sparse desktop
            // frames. Switch this session to JPEG rather than reset forever.
            h264Enabled = false
            note("The video decoder failed twice: asking the PC for JPEG instead")
            runOnUiThread { screen.resendViewport() }
        } else note("The video decoder failed: starting it again")
        requestKeyframe()
        videoHandler.postDelayed(videoRecoveryRetry, VIDEO_RECOVERY_RETRY_MS)
    }

    /**
     * [seq u32][flags u8: bit0 keyframe][surfW u16][surfH u16][rectCount u16]
     * then per rect [x u16][y u16][w u16][h u16][jpegLen u32][JPEG bytes].
     * Tiles are absolute pixel content, so a lost patch only leaves regions
     * stale — keep painting and ask the host for a keyframe to catch up.
     */
    private fun handlePatch(data: ByteArray) {
        val started = SystemClock.elapsedRealtimeNanos()
        try {
            val buf = java.nio.ByteBuffer.wrap(data, 1, data.size - 1)
            val seq = buf.int.toLong() and 0xFFFFFFFFL
            val flags = buf.get().toInt()
            val keyframe = (flags and 1) != 0
            val w = buf.short.toInt() and 0xFFFF
            val h = buf.short.toInt() and 0xFFFF
            val rectCount = buf.short.toInt() and 0xFFFF

            // Bit 1: this frame covers only part of the desktop, and the header
            // says which part. Only sent to viewers that asked for a region.
            val region = if ((flags and 2) != 0) {
                val rx = buf.short.toInt() and 0xFFFF
                val ry = buf.short.toInt() and 0xFFFF
                val rw = buf.short.toInt() and 0xFFFF
                val rh = buf.short.toInt() and 0xFFFF
                Rect(rx, ry, rx + rw, ry + rh)
            } else {
                screen.fullDesktopRect(w, h)
            }

            // Bit 2: the host moved the crop and expects the overlapping
            // pixels to be carried across, so only the newly exposed edge is
            // in this patch. Without it a pan costs a full repaint.
            val scrolled = (flags and 4) != 0

            var bmp = compose
            var retired: Bitmap? = null
            val prevRegion = composeRegion
            if (region != prevRegion) {
                // The canvas is about to describe somewhere else; what it shows
                // now becomes the dimmed backdrop for the place it is leaving.
                if (!composeKeptStale && prevRegion != null && bmp != null && haveKeyframe) {
                    composeKeptStale = true
                    screen.keepStale(bmp, prevRegion)
                }
                if (scrolled && haveKeyframe && prevRegion != null && bmp != null &&
                    bmp.width == w && bmp.height == h && canCarry(prevRegion, region, w, h)
                ) {
                    val kx = region.width() / w
                    val ky = region.height() / h
                    val overlap = Rect(prevRegion)
                    overlap.intersect(region)
                    val moved = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
                    val movedCanvas = android.graphics.Canvas(moved)
                    movedCanvas.drawBitmap(
                        bmp,
                        Rect(
                            (overlap.left - prevRegion.left) / kx, (overlap.top - prevRegion.top) / ky,
                            (overlap.right - prevRegion.left) / kx, (overlap.bottom - prevRegion.top) / ky,
                        ),
                        Rect(
                            (overlap.left - region.left) / kx, (overlap.top - region.top) / ky,
                            (overlap.right - region.left) / kx, (overlap.bottom - region.top) / ky,
                        ),
                        null,
                    )
                    retired = bmp
                    bmp = moved
                    compose = moved
                    composeCanvas = movedCanvas
                    // The canvas still describes the desktop correctly, so this
                    // is not a gap and needs no keyframe.
                } else if (!keyframe) {
                    // A new region we cannot carry into: the pixels we hold now
                    // mean somewhere else.
                    requestKeyframe()
                    return
                } else {
                    haveKeyframe = false
                }
                composeRegion = region
                composeKeptStale = false
            }
            if (bmp == null || bmp.width != w || bmp.height != h) {
                if (!keyframe) { requestKeyframe(); return } // can't composite yet
                // The host adapts its output resolution while streaming, so this
                // now happens mid-session rather than once. A stitched desktop
                // canvas is tens of MB, so hand the old one back explicitly
                // instead of leaving several for the collector to notice.
                retired = bmp
                bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
                compose = bmp
                composeCanvas = android.graphics.Canvas(bmp)
                haveKeyframe = false
            }
            val hadSequenceGap = !keyframe && haveKeyframe &&
                seq != ((lastSeq + 1L) and 0xFFFFFFFFL)
            if (keyframe) haveKeyframe = true
            else if (!haveKeyframe || hadSequenceGap) requestKeyframe()
            lastSeq = seq

            val canvas = composeCanvas!!
            // The view works in desktop coordinates, so map tile rects out of
            // image space through the region this frame covers.
            val toDeskX = region.width().toDouble() / w
            val toDeskY = region.height().toDouble() / h
            val dirtyRects = ArrayList<Rect>(rectCount)
            var changedPixels = 0L
            repeat(rectCount) {
                val x = buf.short.toInt() and 0xFFFF
                val y = buf.short.toInt() and 0xFFFF
                val tileW = buf.short.toInt() and 0xFFFF
                val tileH = buf.short.toInt() and 0xFFFF
                val len = buf.int
                if (len < 0 || len > buf.remaining()) throw IllegalArgumentException("Invalid patch length")
                val pos = buf.position()
                buf.position(pos + len)
                val tile = BitmapFactory.decodeByteArray(data, pos, len)
                    ?: throw IllegalArgumentException("Invalid JPEG tile")
                canvas.drawBitmap(tile, x.toFloat(), y.toFloat(), null)
                tile.recycle()
                val right = (x + tileW).coerceAtMost(w)
                val bottom = (y + tileH).coerceAtMost(h)
                if (x < right && y < bottom) {
                    dirtyRects.add(Rect(
                        region.left + (x * toDeskX).toInt(),
                        region.top + (y * toDeskY).toInt(),
                        region.left + Math.ceil(right * toDeskX).toInt(),
                        region.top + Math.ceil(bottom * toDeskY).toInt(),
                    ))
                    changedPixels += (right - x).toLong() * (bottom - y)
                }
            }
            screen.setFrame(bmp, region, dirtyRects)
            // setFrame has already swapped the view onto the new bitmap, and
            // recycling on the view's own thread cannot race a draw in progress.
            retired?.let { old -> screen.post { old.recycle() } }
            streamStats.recordFrame(
                bytes = data.size,
                rectCount = dirtyRects.size,
                changedPixels = changedPixels,
                decodeTimeNanos = SystemClock.elapsedRealtimeNanos() - started,
                isKeyframe = keyframe,
                hadSequenceGap = hadSequenceGap,
                width = w,
                height = h,
            )
            pictureArrived(3)
        } catch (e: Exception) {
            streamStats.recordDecodeError()
            note("A picture could not be read")
            requestKeyframe()
        }
    }

    /**
     * Whether the pixels held for [prev] can be shifted to describe [now].
     * Requires the same crop size, an exact whole number of desktop pixels per
     * image pixel, a move that lands on whole image pixels, and something left
     * to carry. The host snaps its crop to that grid precisely so this holds
     * for a pan; anything else falls back to a keyframe.
     */
    private fun canCarry(prev: Rect, now: Rect, w: Int, h: Int): Boolean {
        if (w <= 0 || h <= 0) return false
        if (prev.width() != now.width() || prev.height() != now.height()) return false
        if (now.width() % w != 0 || now.height() % h != 0) return false
        val kx = now.width() / w
        val ky = now.height() / h
        if ((now.left - prev.left) % kx != 0 || (now.top - prev.top) % ky != 0) return false
        return Rect.intersects(prev, now)
    }

    private fun releaseVideo(clearDisplay: Boolean = true) = synchronized(videoLock) {
        videoHandler.removeCallbacks(videoRecoveryRetry)
        videoRecovering = false
        videoHandler.removeCallbacks(videoOutputDrainer)
        val dec = decoder
        decoder = null
        pendingRegions.clear()
        latchedRegion = null
        dec?.release()
        runOnUiThread {
            synchronized(videoLock) {
                if (clearDisplay && decoder == null && ::screen.isInitialized) screen.clearVideo()
            }
        }
    }

    private fun requestKeyframe() {
        val now = System.currentTimeMillis()
        if (now - lastKeyframeRequestAt < 2000) return
        lastKeyframeRequestAt = now
        winId?.let {
            ConnectionManager.sendJson(JSONObject().put("type", "request-keyframe").put("to", it))
            note("Asked the PC for a whole picture")
        }
    }

    /** Writes down, for Export, that something happened. Any thread. */
    private fun note(what: String, key: String? = null) = statsLog.event(System.currentTimeMillis(), what, key)

    /**
     * A picture has come, as frame type [kind]. Any thread, and for every
     * picture, so it does nothing but compare two numbers unless this is the
     * first since the PC was asked, or the first of its kind.
     */
    private fun pictureArrived(kind: Int) {
        val asked = askedForScreenAtMs
        if (asked != 0L) {
            askedForScreenAtMs = 0L
            note(String.format(Locale.US, "First picture, %.1f s after asking", (SystemClock.elapsedRealtime() - asked) / 1000.0))
        }
        if (kind != lastFrameKind) {
            lastFrameKind = kind
            note(if (kind == 4) "Pictures now come as H.264 video" else "Pictures now come as JPEG pieces")
        }
    }

    private val jsonListener: (JSONObject) -> Unit = { msg ->
        if (msg.optString("type") == "peer-left" && msg.optString("id") == winId) {
            note("The PC left the session")
            desktopGone()
        }
        if (msg.optString("type") == "auth-result" && msg.optString("from") == winId) {
            note("The PC says this phone is " + msg.optString("status"))
            updateApprovalNotice()
            when (msg.optString("status")) {
                // Approved: re-request the stream — the start-view sent while we
                // were still unapproved was dropped by the desktop.
                "trusted" ->
                    winId?.let {
                        startViewer()
                        send(JSONObject().put("type", "get-privacy-state"))
                    }
                "denied", "revoked", "disconnected" -> finish()
            }
        }
        if (msg.optString("type") == "privacy-state" && msg.optString("from") == winId) {
            privacyHandler.removeCallbacks(privacyTimeout)
            privacyEnabled = msg.optBoolean("enabled", false)
            privacyAllowed = msg.optBoolean("supported", false) && msg.optBoolean("allowed", false)
            privacyButton.isEnabled = privacyAllowed
            privacyButton.setText(if (privacyEnabled) R.string.privacy_show_pc else R.string.privacy)
            updatePrivacyButtonColors()
            privacyButton.contentDescription = getString(
                if (privacyEnabled) R.string.privacy_disable else R.string.privacy_enable)
            privacyButton.tooltipText = privacyButton.contentDescription
            msg.optString("error").takeIf { it.isNotEmpty() && it != "null" }?.let {
                Toast.makeText(this, it, Toast.LENGTH_LONG).show()
            }
            // Apply once per viewing connection, after the host confirms support
            // and permission. Later local unlocks must stay unlocked.
            if (autoPrivacyPending && privacyAllowed) {
                autoPrivacyPending = false
                startingPrivacy()?.let { if (it != privacyEnabled) requestPrivacy(it) }
            }
        }
        if (msg.optString("type") == "screen-info" && msg.optString("from") == winId) {
            // desktopWidth/Height are the coordinate space region patches and
            // input are expressed in. Older hosts send only the streamed size,
            // which for them is the whole desktop anyway.
            val dw = msg.optInt("desktopWidth", msg.optInt("width", 0))
            val dh = msg.optInt("desktopHeight", msg.optInt("height", 0))
            if (dw > 0 && dh > 0) screen.setDesktopSize(dw, dh)
        }
        // Its round trip was timed as it arrived (pongTimer); here is what it says.
        if (msg.optString("type") == "diagnostic-pong" && msg.optString("from") == winId) {
            hostQueueBytes = msg.optLong("hostQueueBytes", -1L).takeIf { it >= 0 }
            hostTargetFps = msg.optInt("targetFps", -1).takeIf { it > 0 }
            hostJpegQuality = msg.optInt("jpegQuality", -1).takeIf { it > 0 }
            hostMaxWidth = msg.optInt("maxWidth", -1).takeIf { it >= 0 }
            hostCodec = msg.optString("codec").takeIf { it.isNotEmpty() }
            hostH264Note = msg.optString("h264Note").takeIf { it.isNotEmpty() && !msg.isNull("h264Note") }
            showLink()
        }
        if (msg.optString("type") == "diagnostic-report" && msg.optString("from") == winId &&
            pendingReportReq != null && msg.optString("reqId") == pendingReportReq
        ) {
            finishExport(msg.optString("report").takeIf { it.isNotEmpty() && !msg.isNull("report") })
        }
        if (msg.optString("type") == "clip-get-result" && msg.optString("from") == winId &&
            pendingCopyReq != null && msg.optString("reqId") == pendingCopyReq
        ) {
            onCopyResult(msg)
        }
        if (msg.optString("type") == "clip-set-result" && msg.optString("from") == winId &&
            pendingPasteReq != null && msg.optString("reqId") == pendingPasteReq
        ) {
            endClipboardRequest()
            PcClipboard.errorOf(msg)?.let { Toast.makeText(this, it, Toast.LENGTH_LONG).show() }
        }
    }

    @SuppressLint("SetTextI18n")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestedOrientation = savedInstanceState?.getInt(STATE_ORIENTATION, ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE)
            ?: ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        ConnectionManager.init(this)
        winId = ConnectionManager.desktop(intent.getStringExtra(ConnectionManager.EXTRA_PEER_ID))?.id
        if (winId == null) {
            Toast.makeText(this, "No desktop is online in this session", Toast.LENGTH_LONG).show()
            finish()
            return
        }

        root = FrameLayout(this)
        root.setBackgroundColor(Color.BLACK)

        // Bottom of the stack: the desktop as last seen, dimmed, showing
        // wherever the video does not cover (see StaleBackdrop).
        val backdropLayer = StaleBackdropLayer(this)
        root.addView(backdropLayer, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT,
            FrameLayout.LayoutParams.MATCH_PARENT,
        ))

        // The decoder renders here. It sits under the overlay and is
        // positioned entirely by RemoteScreenView's transform, so pan and zoom
        // apply to video and to the pointer through the same matrix.
        videoView = TextureView(this)
        videoView.isOpaque = false
        videoView.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) {
                synchronized(videoLock) {
                    val retained = retainedVideoTexture
                    if (retained != null) {
                        // setSurfaceTexture releases the newly created empty texture.
                        videoView.setSurfaceTexture(retained)
                        retainedVideoTexture = null
                    }
                    videoSurface = Surface(retained ?: st)
                }
                // The host only sends H.264 to viewers that said they could
                // decode it, and until now this one could not.
                screen.refreshVideoTransform()
                screen.resendViewport(immediate = true)
            }

            override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) {
                screen.refreshVideoTransform()
            }

            override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                synchronized(videoLock) {
                    releaseVideo(clearDisplay = false)
                    videoSurface?.release()
                    videoSurface = null
                    if (!isFinishing && !viewerDestroyed) {
                        // Keep the last GPU frame while Android removes the layer
                        // in the background. We own its release until reattached.
                        retainedVideoTexture = st
                        return false
                    }
                }
                return true
            }

            override fun onSurfaceTextureUpdated(st: SurfaceTexture) {
                // The surface is now showing the frame the decoder handed it,
                // so this is the moment its placement becomes true.
                synchronized(videoLock) {
                    val region = latchedRegion ?: return
                    screen.setVideoFrame(latchedFrameW, latchedFrameH, region)
                    videoRecovering = false
                    videoRecoveryFailures = 0
                    videoHandler.removeCallbacks(videoRecoveryRetry)
                }
            }
        }
        root.addView(videoView, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT,
            FrameLayout.LayoutParams.MATCH_PARENT,
        ))

        screen = RemoteScreenView(this)
        screen.restoreViewportState(savedInstanceState?.getBundle(STATE_VIEWPORT))
        screen.attachVideo(videoView)
        screen.videoFrameReader = ::readVideoFrame
        screen.attachBackdropLayer(backdropLayer)
        val debugPrefs = getSharedPreferences(DEBUG_PREFS, Context.MODE_PRIVATE)
        screen.setDirtyRectHighlightsEnabled(debugPrefs.getBoolean(PREF_HIGHLIGHT_DIRTY, false))
        root.addView(screen, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))

        wireGestures()

        // Not clickable, so gestures still reach the screen beneath.
        approvalNotice = TextView(this).apply {
            visibility = View.GONE
            gravity = Gravity.CENTER
            setTextColor(Color.WHITE)
            textSize = 16f
            val pad = (16 * resources.displayMetrics.density).toInt()
            setPadding(pad, pad, pad, pad)
        }
        root.addView(approvalNotice, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.CENTER))

        // Also not clickable: the toolbar above it keeps working, so Close does.
        reconnectNotice = buildReconnectNotice()
        root.addView(reconnectNotice, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))

        // Keyboard panel (hidden until toggled).
        keyboard = KeyboardPanel(this).apply {
            visibility = View.GONE
            onKey = { code, action -> send(JSONObject().put("type", "key").put("code", code).put("action", action)) }
            onText = { text -> send(JSONObject().put("type", "text").put("text", text)) }
            onOpenIme = { toggleIme() }
        }
        root.addView(keyboard, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM))

        // The link's bars, top left over the picture: under the toolbar (see
        // below), and under Stats, which says the same at more length.
        linkBars = LayoutInflater.from(this).inflate(R.layout.viewer_link, root, false) as LinkBars
        root.addView(linkBars)
        showLink()

        diagnosticsPanel = buildDiagnosticsPanel()
        onBackPressedDispatcher.addCallback(this, diagnosticsBackCallback)
        val panelMargin = (8 * resources.displayMetrics.density).toInt()
        root.addView(diagnosticsPanel, FrameLayout.LayoutParams(
            diagnosticsPanelWidth(), FrameLayout.LayoutParams.MATCH_PARENT, Gravity.TOP or Gravity.START
        ).apply {
            leftMargin = panelMargin
            rightMargin = panelMargin
            topMargin = panelMargin
            bottomMargin = panelMargin
        })

        val toolbar = buildToolbar()
        root.addView(toolbar, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.TOP))
        toolbar.addOnLayoutChangeListener { view, _, _, _, _, _, _, _, _ ->
            val screenLocation = IntArray(2)
            val toolbarLocation = IntArray(2)
            screen.getLocationOnScreen(screenLocation)
            view.getLocationOnScreen(toolbarLocation)
            screen.setTopOcclusion(
                (toolbarLocation[1] + view.height - screenLocation[1]).coerceAtLeast(0)
            )
            // The bars sit just below it, where the picture starts.
            linkBars.translationY = view.height.toFloat()
        }

        imeCatcher = buildImeCatcher()
        root.addView(imeCatcher, FrameLayout.LayoutParams(1, 1))

        setContentView(root)
        installVisibleAreaTracking()
    }

    private fun buildToolbar(): View {
        // The viewer keeps AppCompat's theme; the bar's Material buttons need Material's.
        val bar = LayoutInflater.from(ContextThemeWrapper(this, R.style.ThemeOverlay_RemoteDesktop_ViewerBar))
            .inflate(R.layout.viewer_toolbar, root, false)
        fun button(id: Int, onClick: () -> Unit) = bar.findViewById<Button>(id).apply {
            tooltipText = contentDescription
            setOnClickListener { onClick() }
        }
        button(R.id.viewerClose) { finish() }
        bar.findViewById<TextView>(R.id.viewerTitle).apply {
            text = ConnectionManager.peers.firstOrNull { it.id == winId }?.name
            // A narrow phone leaves the name room for little more than "…": show nothing then.
            val minWidth = (48 * resources.displayMetrics.density).toInt()
            addOnLayoutChangeListener { view, left, _, right, _, _, _, _, _ ->
                view.visibility = if (right - left < minWidth) View.INVISIBLE else View.VISIBLE
            }
        }
        button(R.id.viewerKeyboard) {
            keyboard.visibility = if (keyboard.visibility == View.VISIBLE) {
                keyboard.releaseAll(); View.GONE
            } else View.VISIBLE
            keyboard.post { updateBottomOcclusion() }
        }
        copyButton = button(R.id.viewerCopy) { copyFromPc() }.apply {
            // Held down: the PC's clipboard as it is, for something already
            // copied there, such as with Copy link address.
            setOnLongClickListener { copyFromPc(press = false); true }
        }
        pasteButton = button(R.id.viewerPaste) { pasteToPc() }
        button(R.id.viewerRotate) { Ui.rotateScreen(this@ViewerActivity) }
        privacyButton = button(R.id.viewerPrivacy) {
            val enabled = !privacyEnabled
            val prefs = Prefs(this@ViewerActivity)
            if (prefs.rememberPrivacy) pcFingerprint()?.let { prefs.setLastPrivacy(it, enabled) }
            requestPrivacy(enabled)
        }.apply {
            privacyButtonDefaultTint = backgroundTintList
            privacyButtonDefaultBackground = background
            privacyButtonActiveBackground = background.constantState
                ?.newDrawable(resources, theme)?.mutate()?.apply {
                    setTint(Color.rgb(179, 38, 30))
                } ?: ColorDrawable(Color.rgb(179, 38, 30))
            privacyButtonDefaultTextColors = textColors
            isEnabled = false // wait for the host's supported/allowed state
            contentDescription = getString(R.string.privacy_enable)
            tooltipText = contentDescription
        }
        button(R.id.viewerMore) { showMoreMenu(bar.findViewById(R.id.viewerMore)) }
        return bar
    }

    /** Stats and help, which don't need a button each on the bar. */
    private fun showMoreMenu(anchor: View) {
        PopupMenu(anchor.context, anchor).apply {
            menu.add(R.string.viewer_stats).setOnMenuItemClickListener { showDiagnostics(); true }
            menu.add(R.string.viewer_help).setOnMenuItemClickListener { showGestureHelp(); true }
            show()
        }
    }

    private fun wireGestures() {
        screen.onMouseMove = { x, y ->
            send(JSONObject().put("type", "mouse").put("action", "move").put("x", x).put("y", y))
        }
        screen.onMouseButton = { button, action, x, y ->
            send(JSONObject().put("type", "mouse").put("action", action).put("button", button).put("x", x).put("y", y))
        }
        screen.onWheel = { dx, dy -> send(JSONObject().put("type", "scroll").put("dx", dx).put("dy", dy)) }
        screen.onViewportChanged = viewport@ { x, y, w, h, outW, outH ->
            // Round before comparing so sub-pixel drift from a settling gesture
            // does not cost the host a keyframe for a region it is already on.
            if (!viewerResumed) return@viewport
            val supportsH264 = videoSurface != null && h264Enabled
            val key = "%.3f,%.3f,%.3f,%.3f,%d,%d,%b".format(Locale.US, x, y, w, h, outW, outH, supportsH264)
            if (key != lastSentRegion) {
                lastSentRegion = key
                send(JSONObject().put("type", "view-region")
                    .put("x", x).put("y", y).put("w", w).put("h", h)
                    .put("outW", outW).put("outH", outH)
                    // Only once there is somewhere to decode onto, or the host
                    // would stream frames we cannot show.
                    .put("h264", supportsH264))
                // One line however far it is dragged: where it ended up.
                note("Told the PC which part is on show, to be sent at ${outW}x$outH, " +
                    (if (supportsH264) "as video if the PC can" else "as JPEG"), key = "viewport")
            }
        }
    }

    private fun showGestureHelp() {
        AlertDialog.Builder(this)
            .setTitle("Gestures and buttons")
            .setMessage(
                """
                Move pointer — drag with one finger
                Left-click — tap with one finger
                Left-click drag — press and hold, then drag
                Drag scrolling — hold near an edge while selecting
                Right-click — tap with two fingers
                Pan — drag with two fingers
                Zoom — pinch with two fingers
                Mouse wheel — drag up or down with three fingers

                Along the top: Close, Keyboard, Copy, Paste, Rotate, Privacy, and More for stats and this help.

                Copy — copies what's selected on the PC to this phone
                Copy, held down — takes the PC's clipboard as it is
                Paste — pastes this phone's clipboard on the PC
                """.trimIndent()
            )
            .setPositiveButton("OK", null)
            .show()
    }

    /** Hidden field that funnels the phone's native IME into remote text/keys. */
    private fun buildImeCatcher(): EditText {
        return EditText(this).apply {
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or
                    InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            alpha = 0f
            addTextChangedListener(object : TextWatcher {
                override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                override fun afterTextChanged(s: Editable?) {
                    if (imeGuard) return
                    val cur = s?.toString() ?: ""
                    diffAndSend(imePrev, cur)
                    imePrev = cur
                    if (cur.length > 512) { // keep the buffer from growing unbounded
                        imeGuard = true; text?.clear(); imePrev = ""; imeGuard = false
                    }
                }
            })
        }
    }

    private fun diffAndSend(prev: String, cur: String) = TypingDiff.messages(prev, cur).forEach(::send)

    private fun toggleIme() {
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        if (imeVisible) {
            imm.hideSoftInputFromWindow(imeCatcher.windowToken, 0)
            imeCatcher.clearFocus()
        } else {
            imeCatcher.requestFocus()
            imm.showSoftInput(imeCatcher, InputMethodManager.SHOW_IMPLICIT)
        }
    }

    /** Keep the virtual cursor above whichever keyboard actually covers pixels. */
    private fun installVisibleAreaTracking() {
        Ui.applySystemBarInsets(root, includeIme = false) { insets ->
            imeVisible = insets.isVisible(WindowInsetsCompat.Type.ime())
            root.post { updateBottomOcclusion() }
        }
        root.viewTreeObserver.addOnGlobalLayoutListener {
            ViewCompat.getRootWindowInsets(root)?.let {
                imeVisible = it.isVisible(WindowInsetsCompat.Type.ime())
            }
            updateBottomOcclusion()
        }
        ViewCompat.requestApplyInsets(root)
    }

    private fun updateBottomOcclusion() {
        if (!::screen.isInitialized || screen.height == 0) return
        val screenLocation = IntArray(2)
        screen.getLocationOnScreen(screenLocation)
        val screenBottom = screenLocation[1] + screen.height
        var covered = 0

        if (::keyboard.isInitialized && keyboard.visibility == View.VISIBLE && keyboard.height > 0) {
            val keyboardLocation = IntArray(2)
            keyboard.getLocationOnScreen(keyboardLocation)
            covered = (screenBottom - keyboardLocation[1]).coerceAtLeast(0)
        }

        // This is zero when adjustResize already shortened the viewer, and is
        // the actual overlap when the IME floats over the viewer.
        val visibleWindow = Rect()
        screen.getWindowVisibleDisplayFrame(visibleWindow)
        covered = maxOf(covered, (screenBottom - visibleWindow.bottom).coerceAtLeast(0))
        screen.setBottomOcclusion(covered)
    }

    private fun showDiagnostics() {
        if (diagnosticsPanel.visibility == View.VISIBLE) {
            hideDiagnostics()
            return
        }
        diagnosticsPanel.visibility = View.VISIBLE
        diagnosticsBackCallback.isEnabled = true
        diagnosticsPanel.bringToFront()
        diagnosticsUpdater?.let { diagnosticsHandler.removeCallbacks(it) }

        var previousStream = streamStats.snapshot()
        var previousConnection = ConnectionManager.debugStats()
        val updater = object : Runnable {
            override fun run() {
                val stream = streamStats.snapshot()
                val connection = ConnectionManager.debugStats()
                val scrollY = diagnosticsScroll.scrollY
                diagnosticsText.text = formatDiagnostics(previousStream, stream, previousConnection, connection)
                diagnosticsScroll.post {
                    val maxScrollY = (diagnosticsText.height - diagnosticsScroll.height).coerceAtLeast(0)
                    diagnosticsScroll.scrollTo(0, scrollY.coerceAtMost(maxScrollY))
                }
                previousStream = stream
                previousConnection = connection
                diagnosticsHandler.postDelayed(this, STATS_REFRESH_MS)
            }
        }
        diagnosticsUpdater = updater
        updater.run()
    }

    private fun diagnosticsPanelWidth(): Int = minOf(
        (resources.displayMetrics.widthPixels * 0.72f).toInt(),
        (460 * resources.displayMetrics.density).toInt(),
    )

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        // Rotation keeps this activity, so a width sized for landscape would
        // push the stats panel's Close button off a portrait screen.
        if (::diagnosticsPanel.isInitialized) {
            diagnosticsPanel.layoutParams = diagnosticsPanel.layoutParams.apply {
                width = diagnosticsPanelWidth()
            }
        }
    }

    private fun hideDiagnostics() {
        diagnosticsBackCallback.isEnabled = false
        if (::diagnosticsPanel.isInitialized) diagnosticsPanel.visibility = View.GONE
        diagnosticsUpdater?.let { diagnosticsHandler.removeCallbacks(it) }
        diagnosticsUpdater = null
        cancelExport()
    }

    /**
     * Notes the panel's figures every couple of seconds while the viewer is
     * in front, whether or not the panel is open, for Export (see
     * ViewerStatsLog): counters the viewer keeps anyway, read on this thread,
     * with nothing sent to the PC.
     */
    private fun startStatsSampler() {
        statsSampler?.let { diagnosticsHandler.removeCallbacks(it) }
        var previousStream = streamStats.snapshot()
        var previousConnection = ConnectionManager.debugStats()
        val sampler = object : Runnable {
            override fun run() {
                val stream = streamStats.snapshot()
                val connection = ConnectionManager.debugStats()
                val seconds = ((stream.sampledAtMs - previousStream.sampledAtMs) / 1000.0).coerceAtLeast(0.001)
                statsLog.sample(ViewerStatsLog.Sample(
                    atMs = System.currentTimeMillis(),
                    state = connection.state,
                    fps = (stream.frames - previousStream.frames) / seconds,
                    screenMbps = (stream.streamBytes - previousStream.streamBytes) * 8.0 / seconds / 1_000_000.0,
                    wireMbps = (connection.receivedWireBytes - previousConnection.receivedWireBytes) * 8.0 /
                        seconds / 1_000_000.0,
                    frames = stream.frames,
                    keyframes = stream.keyframes,
                    sequenceGaps = stream.sequenceGaps,
                    decodeErrors = stream.decodeErrors,
                    lastFrameAgoMs = stream.lastFrameAgoMs,
                    lastPacketAgoMs = connection.lastReceiveAgoMs,
                    // None while the PC is not answering: the last figure would mislead.
                    rttMs = link.lastRoundTrip().takeIf { lookAtLink().level != LinkQuality.Level.NO_REPLY },
                    kind = when (lastFrameKind) { 4 -> "H.264"; 3 -> "JPEG"; else -> null },
                ))
                previousStream = stream
                previousConnection = connection
                diagnosticsHandler.postDelayed(this, ViewerStatsLog.SAMPLE_EVERY_MS)
            }
        }
        statsSampler = sampler
        diagnosticsHandler.postDelayed(sampler, ViewerStatsLog.SAMPLE_EVERY_MS)
    }

    /**
     * Shares the Stats panel together with what it does not show: its
     * figures over the last minutes, what happened, this phone's connection
     * history, and the PC's own account of itself. The PC is asked for that
     * first and given a moment; a PC that says nothing is part of what is
     * shared.
     */
    private fun exportStats() {
        if (pendingReportReq != null) return
        if (ConnectionManager.state != "connected" || winId == null) {
            shareStats(null, getString(R.string.stats_export_not_connected))
            return
        }
        val reqId = UUID.randomUUID().toString()
        pendingReportReq = reqId
        exportButton.isEnabled = false
        send(JSONObject().put("type", "diagnostic-report-get").put("reqId", reqId))
        diagnosticsHandler.postDelayed(reportTimeout, REPORT_TIMEOUT_MS)
    }

    /** The PC has answered Export with [report], or, with null, has not answered in time. */
    private fun finishExport(report: String?) {
        if (pendingReportReq == null) return
        cancelExport()
        val version = ConnectionManager.peers.firstOrNull { it.id == winId }?.version
            ?: getString(R.string.stats_export_version_unknown)
        shareStats(report,
            if (report != null) null else getString(R.string.stats_export_no_reply, REPORT_TIMEOUT_MS / 1000, version))
    }

    private fun cancelExport() {
        pendingReportReq = null
        diagnosticsHandler.removeCallbacks(reportTimeout)
        if (::exportButton.isInitialized) exportButton.isEnabled = true
    }

    private fun shareStats(pcReport: String?, noPcReport: String?) {
        val pc = ConnectionManager.peers.firstOrNull { it.id == winId }
        val version = try { packageManager.getPackageInfo(packageName, 0).versionName } catch (e: Exception) { null }
        val text = ViewerStatsLog.export(
            ViewerStatsLog.Heading(
                exportedAtMs = System.currentTimeMillis(),
                phoneName = Prefs(this).deviceName,
                appVersion = version ?: "?",
                android = Build.VERSION.RELEASE,
                model = "${Build.MANUFACTURER} ${Build.MODEL}",
                pcName = pc?.name ?: "a PC that has left the session",
                pcVersion = pc?.version,
            ),
            now = diagnosticsText.text.toString(),
            samples = statsLog.samples(),
            events = statsLog.events(),
            connectionHistory = ConnectionLog.toText(ConnectionLog.entries().take(EXPORTED_HISTORY)),
            pcReport = pcReport,
            noPcReport = noPcReport,
        )
        note("Exported these stats")
        try {
            startActivity(Intent.createChooser(
                Intent(Intent.ACTION_SEND).setType("text/plain")
                    .putExtra(Intent.EXTRA_SUBJECT, getString(R.string.stats_export_subject))
                    .putExtra(Intent.EXTRA_TEXT, text),
                getString(R.string.stats_export_subject)))
        } catch (e: Exception) {
            Toast.makeText(this, getString(R.string.stats_export_failed, e.message ?: e.javaClass.simpleName),
                Toast.LENGTH_LONG).show()
        }
    }

    private fun buildDiagnosticsPanel(): LinearLayout {
        val density = resources.displayMetrics.density
        val pad = (12 * density).toInt()
        val prefs = getSharedPreferences(DEBUG_PREFS, Context.MODE_PRIVATE)
        diagnosticsText = TextView(this).apply {
            typeface = Typeface.MONOSPACE
            textSize = 12f
            setTextColor(Color.WHITE)
            setTextIsSelectable(true)
        }
        diagnosticsScroll = ScrollView(this).apply {
            isFillViewport = true
            addView(diagnosticsText, FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT,
                FrameLayout.LayoutParams.WRAP_CONTENT,
            ))
        }
        val header = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(TextView(this@ViewerActivity).apply {
                text = getString(R.string.stats)
                textSize = 16f
                setTextColor(Color.WHITE)
                setTypeface(typeface, Typeface.BOLD)
            }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
            exportButton = Button(this@ViewerActivity).apply {
                setText(R.string.stats_export)
                isAllCaps = false
                setOnClickListener { exportStats() }
            }
            addView(exportButton)
            addView(Button(this@ViewerActivity).apply {
                setText(R.string.close)
                isAllCaps = false
                setOnClickListener { hideDiagnostics() }
            })
        }
        val highlight = CheckBox(this).apply {
            setText(R.string.highlight_dirty_rectangles)
            setTextColor(Color.WHITE)
            isChecked = prefs.getBoolean(PREF_HIGHLIGHT_DIRTY, false)
            setOnCheckedChangeListener { _, checked ->
                prefs.edit().putBoolean(PREF_HIGHLIGHT_DIRTY, checked).apply()
                screen.setDirtyRectHighlightsEnabled(checked)
            }
        }
        return LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            visibility = View.GONE
            elevation = 8 * density
            setBackgroundColor(Color.parseColor("#E619202C"))
            setPadding(pad, pad, pad, (4 * density).toInt())
            addView(header)
            addView(diagnosticsScroll, LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                0,
                1f,
            ))
            addView(highlight)
        }
    }

    /** Pings the PC when it is due, while this phone is on the relay. Main thread. */
    private fun pingIfDue() {
        val pc = winId ?: return
        val now = SystemClock.elapsedRealtime()
        if (ConnectionManager.state != "connected" || link.pingDueIn(now) > 0) return
        val nonce = ++nextPingNonce
        // Noted before it goes, so an answer that comes back at once finds it.
        link.sent(nonce, now)
        ConnectionManager.sendJson(JSONObject().put("type", "diagnostic-ping").put("nonce", nonce).put("to", pc))
    }

    private fun lookAtLink(): LinkQuality.Look = link.look(
        SystemClock.elapsedRealtime(),
        online = ConnectionManager.state == "connected",
        deviceHere = ConnectionManager.peers.any { it.id == winId },
        quietMs = ConnectionManager.lastReceiveAgoMs(),
    )

    /** Shows how the link is in the bars, and logs a spell of trouble once it is over. Main thread. */
    private fun showLink() {
        if (!::linkBars.isInitialized) return
        val look = lookAtLink()
        linkBars.show(look.level, LinkQuality.describe(look, pcName(), "This phone"))
        // Only while the link is not good: otherwise there is nothing to say.
        linkBars.visibility = if (LinkQuality.shown(look.level)) View.VISIBLE else View.GONE
        linkTrouble.observe(look, SystemClock.elapsedRealtime())?.let(::logTrouble)
    }

    /** A spell of slow or missing replies, in the connection history and in what Export shares. */
    private fun logTrouble(spell: LinkTrouble.Spell) {
        val text = spell.text(pcName())
        note(text)
        val startedAt = System.currentTimeMillis() - (SystemClock.elapsedRealtime() - spell.startMs)
        ConnectionLog.add(ConnectionLog.Entry(ConnectionLog.Kind.LINK, startedAt, text, durationMs = spell.durationMs))
    }

    private fun formatDiagnostics(
        previousStream: ViewerStreamStats.Snapshot,
        stream: ViewerStreamStats.Snapshot,
        previousConnection: ConnectionManager.DebugStats,
        connection: ConnectionManager.DebugStats,
    ): String {
        val elapsedSeconds = ((stream.sampledAtMs - previousStream.sampledAtMs) / 1000.0)
            .coerceAtLeast(0.001)
        val frames = stream.frames - previousStream.frames
        val fps = frames / elapsedSeconds
        val streamMbps = (stream.streamBytes - previousStream.streamBytes) * 8.0 /
            elapsedSeconds / 1_000_000.0
        val wireMbps = (connection.receivedWireBytes - previousConnection.receivedWireBytes) * 8.0 /
            elapsedSeconds / 1_000_000.0
        val decodeMs = if (frames > 0) {
            (stream.decodeNanos - previousStream.decodeNanos) / frames / 1_000_000.0
        } else 0.0
        val rectsPerFrame = if (frames > 0) {
            (stream.rects - previousStream.rects).toDouble() / frames
        } else 0.0
        val dirtyPercentPerSecond = if (stream.surfacePixels > 0) {
            (stream.dirtyPixels - previousStream.dirtyPixels) * 100.0 /
                stream.surfacePixels / elapsedSeconds
        } else 0.0
        val look = lookAtLink()
        val rtt = when {
            look.level == LinkQuality.Level.NO_REPLY -> "no reply for ${formatAge(look.waitingMs)}"
            else -> link.lastRoundTrip()?.let { "$it ms" } ?: "measuring…"
        }
        val lastFrame = stream.lastFrameAgoMs?.let { formatAge(it) } ?: "never"
        val lastPacket = connection.lastReceiveAgoMs?.let { formatAge(it) } ?: "never"
        val size = hostMaxWidth?.takeIf { it > 0 }?.let { "max ${it}px" } ?: "native width"
        val hostConfig = when {
            hostTargetFps == null -> "unavailable"
            // JPEG quality means nothing on the codec path, so do not print it.
            hostCodec == "h264" -> "${hostTargetFps} FPS • H.264 • $size"
            else -> "${hostTargetFps} FPS • JPEG ${hostJpegQuality ?: "?"} • $size"
        } + (hostH264Note?.let { "\nH.264       $it" } ?: "")

        return String.format(
            Locale.US,
            "Connection  %s (%s)\n" +
                "Round trip  %s\n" +
                "Receive     %.2f Mbps wire / %.2f Mbps screen\n" +
                "Last packet %s ago • %d messages\n" +
                "Queues      phone %s • desktop %s\n" +
                "Reconnects  %d attempts • %d failures\n\n" +
                "Host config %s\n" +
                "Surface     %d × %d\n" +
                "Changed FPS %.1f\n" +
                "Decode      %.2f ms/frame\n" +
                "Dirty areas %.1f rects/frame • %.1f%% screen/sec\n" +
                "Frames      %d total • %d keyframes\n" +
                "Integrity   %d sequence gaps • %d decode errors\n" +
                "Last frame  %s ago\n\n" +
                "FPS falls to zero when the desktop is idle.",
            connection.state,
            formatAge(connection.connectedForMs),
            rtt,
            wireMbps,
            streamMbps,
            lastPacket,
            connection.receivedMessages,
            formatBytes(connection.outgoingQueueBytes),
            hostQueueBytes?.let { formatBytes(it) } ?: "unavailable",
            connection.connectionAttempts,
            connection.failures,
            hostConfig,
            stream.surfaceWidth,
            stream.surfaceHeight,
            fps,
            decodeMs,
            rectsPerFrame,
            dirtyPercentPerSecond,
            stream.frames,
            stream.keyframes,
            stream.sequenceGaps,
            stream.decodeErrors,
            lastFrame,
        )
    }

    private fun formatAge(ms: Long): String = when {
        ms < 1_000 -> "${ms} ms"
        ms < 60_000 -> String.format(Locale.US, "%.1f s", ms / 1000.0)
        else -> "%d:%02d".format(Locale.US, ms / 60_000, (ms / 1_000) % 60)
    }

    private fun formatBytes(bytes: Long): String = when {
        bytes < 1024 -> "$bytes B"
        bytes < 1024 * 1024 -> String.format(Locale.US, "%.1f KiB", bytes / 1024.0)
        else -> String.format(Locale.US, "%.1f MiB", bytes / (1024.0 * 1024.0))
    }

    private fun send(obj: JSONObject) {
        winId?.let { ConnectionManager.sendJson(obj.put("to", it)) }
    }

    private fun resetPrivacy() {
        autoPrivacyPending = false
        privacyHandler.removeCallbacks(privacyTimeout)
        privacyEnabled = false
        privacyAllowed = false
        if (::privacyButton.isInitialized) {
            privacyButton.isEnabled = false
            privacyButton.setText(R.string.privacy)
            updatePrivacyButtonColors()
            privacyButton.contentDescription = getString(R.string.privacy_enable)
            privacyButton.tooltipText = privacyButton.contentDescription
        }
    }

    /** The privacy screen this PC should get when viewing starts, or null to
     *  leave it as it is. */
    private fun startingPrivacy(): Boolean? {
        val prefs = Prefs(this)
        return if (prefs.rememberPrivacy) pcFingerprint()?.let(prefs::lastPrivacy)
            else true.takeIf { prefs.autoPrivacy }
    }

    /** The PC's device identity, which outlives its per-connection peer id. */
    private fun pcFingerprint(): String? = winId?.let(PeerAuth::fingerprintOfPeer)

    private fun requestPrivacy(enabled: Boolean) {
        privacyButton.isEnabled = false
        send(JSONObject().put("type", "privacy-mode").put("enabled", enabled))
        privacyHandler.removeCallbacks(privacyTimeout)
        privacyHandler.postDelayed(privacyTimeout, 5_000)
    }

    private fun updatePrivacyButtonColors() {
        if (privacyButtonDefaultTint != null) {
            privacyButton.backgroundTintList = if (privacyEnabled) {
                ColorStateList.valueOf(Color.rgb(179, 38, 30))
            } else privacyButtonDefaultTint
        } else {
            // A null View tint can still have a themed tint inside the drawable.
            // Clearing View.backgroundTintList would erase that original tint.
            val left = privacyButton.paddingLeft
            val top = privacyButton.paddingTop
            val right = privacyButton.paddingRight
            val bottom = privacyButton.paddingBottom
            privacyButton.background = if (privacyEnabled) {
                privacyButtonActiveBackground
            } else privacyButtonDefaultBackground
            privacyButton.setPadding(left, top, right, bottom)
        }
        privacyButton.setTextColor(if (privacyEnabled) {
            ColorStateList.valueOf(Color.WHITE)
        } else privacyButtonDefaultTextColors)
    }

    /**
     * Clipboard requests go only to a PC both ends have approved. The PC drops
     * anything else without a reply, and this phone must not hand its
     * clipboard to a device it hasn't approved.
     */
    private fun clipboardReady(): Boolean {
        // One request at a time, even if a disabled button is clicked programmatically.
        if (pendingCopyReq != null || pendingPasteReq != null) return false
        val pc = winId
        val problem = when {
            pc == null || ConnectionManager.state != "connected" -> R.string.clip_not_connected
            !PeerAuth.isTrusted(pc) -> R.string.clip_pc_not_approved
            !PeerAuth.trustedBy(pc) -> R.string.clip_awaiting_approval
            else -> return true
        }
        Toast.makeText(this, problem, Toast.LENGTH_LONG).show()
        return false
    }

    /** Sends Copy's or Paste's request. Both buttons wait for its answer. */
    private fun sendClipboardRequest(msg: JSONObject, copy: Boolean) {
        val reqId = UUID.randomUUID().toString()
        if (copy) pendingCopyReq = reqId else pendingPasteReq = reqId
        copyButton.isEnabled = false
        pasteButton.isEnabled = false
        send(msg.put("reqId", reqId))
        clipboardHandler.removeCallbacks(clipboardTimeout)
        clipboardHandler.postDelayed(clipboardTimeout, PcClipboard.REPLY_TIMEOUT_MS)
    }

    /** Asks the PC to copy its selection, or with [press] false to send its
     *  clipboard as it is. The reply goes on this phone's clipboard. */
    private fun copyFromPc(press: Boolean = true) {
        if (!clipboardReady()) return
        // A latched Ctrl, Alt or Win is held down on the PC and would turn its
        // copy shortcut into a different one.
        keyboard.releaseAll()
        val msg = JSONObject().put("type", "clip-get")
        if (!press) msg.put("press", false)
        sendClipboardRequest(msg, copy = true)
    }

    /** Sends this phone's clipboard to the PC, which pastes it where its focus is. */
    private fun pasteToPc() {
        if (!clipboardReady()) return
        val clip = PcClipboard.read(this) ?: run {
            Toast.makeText(this, R.string.clip_nothing_to_paste, Toast.LENGTH_SHORT).show()
            return
        }
        val (fitText, fitHtml) = PcClipboard.fit(clip.text, clip.html) ?: run {
            Toast.makeText(this, getString(R.string.clip_too_large, clip.text.length, PcClipboard.MAX_CHARS),
                Toast.LENGTH_LONG).show()
            return
        }
        keyboard.releaseAll() // Ctrl+V needs to arrive as Ctrl+V, as with Copy.
        val msg = JSONObject().put("type", "clip-set").put("text", fitText).put("html", fitHtml).put("paste", true)
        // A password copied here stays out of Windows' clipboard history and cloud sync.
        if (clip.sensitive) msg.put("sensitive", true)
        sendClipboardRequest(msg, copy = false)
    }

    private fun onCopyResult(msg: JSONObject) {
        endClipboardRequest()
        PcClipboard.errorOf(msg)?.let {
            Toast.makeText(this, it, Toast.LENGTH_LONG).show()
            return
        }
        val files = msg.optJSONArray("files")?.let { paths ->
            (0 until paths.length()).mapNotNull { paths.optString(it).takeIf(String::isNotEmpty) }
        }.orEmpty()
        if (files.isNotEmpty()) {
            offerClipboardFiles(files, msg.optInt("folders"))
            return
        }
        val text = PcClipboard.stringOf(msg, "text")
        if (text == null) {
            Toast.makeText(this, if (msg.optInt("folders") > 0) R.string.clip_only_folders else R.string.clip_no_text,
                Toast.LENGTH_LONG).show()
            return
        }
        val (fitText, fitHtml) = PcClipboard.fit(text, PcClipboard.stringOf(msg, "html")) ?: run {
            Toast.makeText(this, getString(R.string.clip_too_large, text.length, PcClipboard.MAX_CHARS),
                Toast.LENGTH_LONG).show()
            return
        }
        val sensitive = msg.optBoolean("sensitive")
        if (msg.optBoolean("fresh", true)) putFromPc(fitText, fitHtml, sensitive)
        else confirmExistingClipboard(fitText, fitHtml, sensitive)
    }

    private fun putFromPc(text: String, html: String?, sensitive: Boolean) {
        if (!PcClipboard.put(this, text, html, sensitive)) {
            Toast.makeText(this, R.string.clip_put_failed, Toast.LENGTH_LONG).show()
            return
        }
        // Android 13 confirms a copy itself, so only an older phone needs telling that it worked.
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.S_V2) {
            Toast.makeText(this, getString(R.string.clip_copied_from_pc, pcName()), Toast.LENGTH_SHORT).show()
        }
    }

    /** The PC's clipboard didn't change, so what it sent was there before —
     *  possibly something copied long ago, or an app took longer than the PC
     *  waited. Show it before it replaces this phone's clipboard. */
    private fun confirmExistingClipboard(text: String, html: String?, sensitive: Boolean) {
        val shown = if (sensitive) getString(R.string.clip_existing_hidden) else PcClipboard.preview(text)
        AlertDialog.Builder(this)
            .setTitle(R.string.clip_existing_title)
            .setMessage(getString(R.string.clip_existing_message) + "\n\n" + shown)
            .setPositiveButton(R.string.clip_use_it) { _, _ -> putFromPc(text, html, sensitive) }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    /** Files can't go on Android's clipboard, but their paths are enough to
     *  download them the way the file browser does. */
    private fun offerClipboardFiles(paths: List<String>, folders: Int) {
        val names = paths.map { it.substringAfterLast('\\').substringAfterLast('/') }
        val message = buildString {
            append(resources.getQuantityString(R.plurals.clip_files_offer, paths.size, paths.size))
            append("\n\n").append(names.take(MAX_LISTED_FILES).joinToString("\n"))
            if (names.size > MAX_LISTED_FILES) append("\n…")
            if (folders > 0) append("\n\n").append(getString(R.string.clip_folders_skipped))
        }
        AlertDialog.Builder(this)
            .setTitle(R.string.clip_files_title)
            .setMessage(message)
            .setPositiveButton(R.string.clip_files_save) { _, _ -> downloadClipboardFiles(paths, names) }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    /** One at a time, like the share sheet's uploads: the next file is asked for
     *  once the previous one has saved. The first failure stops the rest, which
     *  would mostly fail the same way (file access off, connection gone). */
    private fun downloadClipboardFiles(paths: List<String>, names: List<String>) {
        val pc = winId ?: return
        val app = applicationContext
        val main = Handler(Looper.getMainLooper())
        var saved = 0
        fun summarize(failure: String?) {
            val summary = failure?.let { app.getString(R.string.clip_files_partly_saved, saved, paths.size, it) }
                ?: app.resources.getQuantityString(R.plurals.clip_files_saved, saved, saved)
            Toast.makeText(app, summary, Toast.LENGTH_LONG).show()
        }
        fun next(index: Int) {
            if (index == paths.size) {
                summarize(null)
                return
            }
            val xferId = ConnectionManager.fs.nextXferId()
            // FsHandler calls back on the network thread.
            ConnectionManager.fs.expectDownload(xferId,
                { main.post { saved++; next(index + 1) } },
                { error -> main.post { summarize("${names[index]}: $error") } },
                from = pc)
            ConnectionManager.sendJson(JSONObject().put("type", "fs-get").put("to", pc)
                .put("path", paths[index]).put("xferId", xferId))
        }
        Toast.makeText(app, app.resources.getQuantityString(R.plurals.clip_files_saving, paths.size, paths.size),
            Toast.LENGTH_SHORT).show()
        next(0)
    }

    private fun pcName(): String = ConnectionManager.peers.firstOrNull { it.id == winId }?.name ?: "the PC"

    private fun endClipboardRequest() {
        pendingCopyReq = null
        pendingPasteReq = null
        clipboardHandler.removeCallbacks(clipboardTimeout)
        if (::copyButton.isInitialized) copyButton.isEnabled = true
        if (::pasteButton.isInitialized) pasteButton.isEnabled = true
    }

    override fun onResume() {
        super.onResume()
        viewerResumed = true
        // Before any frame arrives; also picks up a change made in Settings.
        if (::screen.isInitialized) screen.setStaleBackdropEnabled(Prefs(this).showLastSeenAreas)
        ConnectionManager.binaryListeners.add(binaryListener)
        ConnectionManager.networkJsonListeners.add(pongTimer)
        ConnectionManager.jsonListeners.add(jsonListener)
        ConnectionManager.stateListeners.add(stateListener)
        updateApprovalNotice()
        updateReconnectNotice()
        note(if (everResumed) "Came back to the viewer"
            else "Opened on " + (ConnectionManager.peers.firstOrNull { it.id == winId }?.name ?: "a PC that has left"))
        everResumed = true
        startStatsSampler()
        startViewer()
        diagnosticsHandler.removeCallbacks(linkTicker)
        linkTicker.run()
        send(JSONObject().put("type", "get-privacy-state"))
    }

    private fun buildReconnectNotice(): View {
        val density = resources.displayMetrics.density
        reconnectReason = TextView(this).apply {
            gravity = Gravity.CENTER
            setTextColor(0xCCFFFFFF.toInt())
            textSize = 14f
            setPadding(0, (6 * density).toInt(), 0, 0)
        }
        return LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            visibility = View.GONE
            setBackgroundColor(0x99000000.toInt())
            val pad = (24 * density).toInt()
            setPadding(pad, pad, pad, pad)
            addView(ProgressBar(this@ViewerActivity).apply {
                indeterminateTintList = ColorStateList.valueOf(Color.WHITE)
            }, LinearLayout.LayoutParams((36 * density).toInt(), (36 * density).toInt()))
            addView(TextView(this@ViewerActivity).apply {
                gravity = Gravity.CENTER
                setText(R.string.viewer_reconnecting)
                setTextColor(Color.WHITE)
                textSize = 16f
                setPadding(0, (12 * density).toInt(), 0, 0)
                accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            })
            addView(reconnectReason)
        }
    }

    /** Shown while this phone is off the relay, instead of a picture that just
     *  stops. The stream resumes by itself: the PC approves the new connection
     *  and its auth-result restarts the viewer. */
    private fun updateReconnectNotice() {
        if (!::reconnectNotice.isInitialized || isFinishing) return
        val connected = ConnectionManager.state == "connected"
        // Back on the relay without the PC: it dropped too, so it will never
        // stream to this viewer again.
        if (connected && ConnectionManager.peers.none { it.id == winId }) {
            desktopGone()
            return
        }
        reconnectNotice.visibility = if (connected) View.GONE else View.VISIBLE
        val reason = if (connected) null else ConnectionLog.currentProblem()?.reason
        reconnectReason.text = reason
        reconnectReason.visibility = if (reason == null) View.GONE else View.VISIBLE
    }

    private fun desktopGone() {
        if (isFinishing) return
        Toast.makeText(this, "Desktop disconnected", Toast.LENGTH_SHORT).show()
        finish()
    }

    /** The PC ignores start-view until it approves this phone, which then
     *  restarts the viewer (see jsonListener). Say why the screen is empty. */
    private fun updateApprovalNotice() {
        if (!::approvalNotice.isInitialized) return
        val waiting = PeerAuth.resultFrom(winId) == "pending"
        if (waiting) {
            val pc = ConnectionManager.peers.firstOrNull { it.id == winId }?.name ?: "the PC"
            approvalNotice.text = getString(R.string.viewer_awaiting_approval, pc,
                PeerAuth.shortCode(PeerAuth.ownFingerprint))
        }
        approvalNotice.visibility = if (waiting) View.VISIBLE else View.GONE
    }

    override fun onPause() {
        super.onPause()
        viewerResumed = false
        releaseVideo(clearDisplay = false)
        haveKeyframe = false
        ConnectionManager.binaryListeners.remove(binaryListener)
        ConnectionManager.networkJsonListeners.remove(pongTimer)
        ConnectionManager.jsonListeners.remove(jsonListener)
        ConnectionManager.stateListeners.remove(stateListener)
        // Stops pinging (the ticker goes with the handler's callbacks below).
        linkTrouble.finish(SystemClock.elapsedRealtime())?.let(::logTrouble)
        resetPrivacy()
        // The reply listener is gone until resume, so nothing would ever answer these.
        endClipboardRequest()
        if (::keyboard.isInitialized) keyboard.releaseAll()
        if (::screen.isInitialized) {
            screen.releaseInput()
            screen.suspendViewportReporting()
        }
        hideDiagnostics()
        diagnosticsHandler.removeCallbacksAndMessages(null)
        statsSampler = null
        note("Left the viewer")
        // Send before stop-view, including to older hosts that do not understand
        // the disconnect policy carried in start-view.
        if (Prefs(this).autoUnprivacy) {
            send(JSONObject().put("type", "privacy-mode").put("enabled", false))
        }
        winId?.let { ConnectionManager.sendJson(JSONObject().put("type", "stop-view").put("to", it)) }
    }

    private fun startViewer() {
        autoPrivacyPending = Prefs(this).run { autoPrivacy || rememberPrivacy }
        // stop-view removes both the host's crop and codec capability. Restore
        // them before restarting capture, even when the local view has not moved.
        lastSentRegion = null
        lastKeyframeRequestAt = 0L
        if (::screen.isInitialized) screen.resendViewport(immediate = true)
        // Asked afresh: the PC answers pings again once it views this phone.
        link.reset()
        winId?.let {
            ConnectionManager.sendJson(JSONObject().put("type", "start-view").put("to", it)
                .put("autoUnprivacy", Prefs(this).autoUnprivacy))
            askedForScreenAtMs = SystemClock.elapsedRealtime()
            note("Asked the PC for its screen")
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putInt(STATE_ORIENTATION, requestedOrientation)
        if (::screen.isInitialized) outState.putBundle(STATE_VIEWPORT, screen.saveViewportState())
    }

    override fun onDestroy() {
        viewerDestroyed = true
        synchronized(videoLock) {
            releaseVideo()
            videoSurface?.release()
            videoSurface = null
            retainedVideoTexture?.release()
            retainedVideoTexture = null
        }
        super.onDestroy()
    }

    private companion object {
        const val STATE_ORIENTATION = "viewer_orientation"
        const val STATE_VIEWPORT = "viewer_viewport"
        const val VIDEO_RECOVERY_RETRY_MS = 2_500L
        const val VIDEO_DRAIN_INTERVAL_MS = 16L
        const val VIDEO_OUTPUT_TIMEOUT_MS = 2_000L
        // Decoder pipeline depth is ~1 in low-latency mode; this is slack.
        const val MAX_PENDING_REGIONS = 8
        const val DEBUG_PREFS = "viewer_debug"
        const val PREF_HIGHLIGHT_DIRTY = "highlight_dirty_rects"
        const val STATS_REFRESH_MS = 1_000L
        // How often the bars are brought up to date, and a ping sent if one is due.
        const val LINK_TICK_MS = 500L
        // How long Export waits for the PC's own account before sharing without it.
        const val REPORT_TIMEOUT_MS = 3_000L
        // How much of this phone's connection history goes into an export.
        const val EXPORTED_HISTORY = 30
        const val MAX_LISTED_FILES = 5
    }
}
