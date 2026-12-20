package co.remotedesktop

import java.util.Locale

/**
 * How well the device being viewed is answering, for the bars in a viewer's
 * toolbar.
 *
 * The socket's own keepalive takes 20-40 s to notice a dead link, and a
 * picture that stops proves nothing: a still screen sends none. So a viewer
 * sends the device a `diagnostic-ping` every [PING_EVERY_MS] for as long as
 * it views it, and this judges the link by how long the answers take, and by
 * answers that don't come:
 *
 * - [Level.GOOD]: replies within [GOOD_MS];
 * - [Level.SLOW]: replies within [SLOW_MS], or one has been waited for [LATE_MS];
 * - [Level.POOR]: replies take longer than that;
 * - [Level.NO_REPLY]: nothing back for [NO_REPLY_MS] or more.
 *
 * "Replies take" is the lower median of the last [MEDIAN_OF] round trips, so
 * one slow answer does not make the bars flicker. Until the first answer
 * comes the level is [Level.CHECKING], never red: a device on an app too
 * old to answer, or one that has not approved this viewer yet, says nothing.
 * Being off the relay, or the device having gone, is for the caller to say
 * ([Level.OFFLINE], [Level.AWAY]); the device is then asked afresh, and
 * [reset] starts this over.
 *
 * Times are on a steady clock the caller passes in. Thread-safe: an answer
 * is best timed on the thread that reads the socket.
 *
 * Kept in step with LinkQuality.cs on Windows: same thresholds, same words.
 */
class LinkQuality {

    enum class Level { OFFLINE, AWAY, CHECKING, GOOD, SLOW, POOR, NO_REPLY }

    /**
     * What the link is like now. [roundTripMs] is the lower median of the
     * last answers, null before the first; [waitingMs] how long the oldest
     * ping still unanswered has been out, 0 if none is; [quietMs] how long
     * since anything at all arrived from the relay, null if not known.
     */
    data class Look(val level: Level, val roundTripMs: Long?, val waitingMs: Long, val quietMs: Long?)

    // nonce -> when it was sent, oldest first.
    private val out = LinkedHashMap<Long, Long>()
    private val trips = ArrayDeque<Long>()
    // When the newest ping that has been answered was sent: older ones still
    // unanswered are overtaken, since a later one got there and back.
    private var answeredSentAt = Long.MIN_VALUE
    private var lastSentAt: Long? = null

    /** A ping with this nonce is going to the device now. */
    @Synchronized
    fun sent(nonce: Long, nowMs: Long) {
        lastSentAt = nowMs
        out[nonce] = nowMs
        // One that was never answered is forgotten in the end.
        val it = out.entries.iterator()
        while (it.hasNext()) if (nowMs - it.next().value > FORGET_MS) it.remove()
    }

    /** How long until the next ping is due; 0 when one is. */
    @Synchronized
    fun pingDueIn(nowMs: Long): Long = lastSentAt?.let { maxOf(0L, it + PING_EVERY_MS - nowMs) } ?: 0L

    /** The device answered the ping with this nonce. Returns the round trip, or null for an answer to no ping of ours. */
    @Synchronized
    fun answered(nonce: Long, nowMs: Long): Long? {
        val sentAt = out.remove(nonce) ?: return null
        val trip = maxOf(0L, nowMs - sentAt)
        trips.addLast(trip)
        while (trips.size > MEDIAN_OF) trips.removeFirst()
        if (sentAt > answeredSentAt) answeredSentAt = sentAt
        return trip
    }

    /** The device is to be asked afresh: nothing measured so far counts. */
    @Synchronized
    fun reset() {
        out.clear()
        trips.clear()
        answeredSentAt = Long.MIN_VALUE
        lastSentAt = null
    }

    /** The last round trip measured, null before the first. */
    @Synchronized
    fun lastRoundTrip(): Long? = trips.lastOrNull()

    /**
     * The link as it stands. [online]: this device is on the relay.
     * [deviceHere]: the device being viewed is in the session and answering
     * as a viewed device does. [quietMs]: how long since anything arrived.
     */
    @Synchronized
    fun look(nowMs: Long, online: Boolean, deviceHere: Boolean, quietMs: Long?): Look {
        val oldest = out.values.filter { it > answeredSentAt }.minOrNull()
        val waiting = if (oldest == null) 0L else maxOf(0L, nowMs - oldest)
        val median = trips.sorted().let { if (it.isEmpty()) null else it[(it.size - 1) / 2] }
        val level = when {
            !online -> Level.OFFLINE
            !deviceHere -> Level.AWAY
            median == null -> Level.CHECKING
            waiting >= NO_REPLY_MS -> Level.NO_REPLY
            median > SLOW_MS -> Level.POOR
            median > GOOD_MS || waiting >= LATE_MS -> Level.SLOW
            else -> Level.GOOD
        }
        return Look(level, median, waiting, quietMs)
    }

    companion object {
        const val PING_EVERY_MS = 2_000L
        const val GOOD_MS = 250L
        const val SLOW_MS = 800L
        const val LATE_MS = 1_000L
        const val NO_REPLY_MS = 3_000L
        const val MEDIAN_OF = 3
        /** Something arrived this recently: this device's own link is still bringing data in. */
        const val RECEIVING_MS = 2_000L
        private const val FORGET_MS = 60_000L

        /** How many bars of three are lit: 0 for no link at all. */
        fun bars(level: Level): Int = when (level) {
            Level.OFFLINE, Level.AWAY -> 0
            Level.GOOD, Level.CHECKING -> 3
            Level.SLOW -> 2
            Level.POOR, Level.NO_REPLY -> 1
        }

        /** Whether the bars are shown over the picture: only while the link is
         *  not good. Not while it is still being checked either, so a device
         *  that never answers pings (an old app) shows nothing. */
        fun shown(level: Level): Boolean = level != Level.GOOD && level != Level.CHECKING

        /** "85 ms", "1.2 s". */
        fun duration(ms: Long): String =
            if (ms < 1000) "$ms ms" else String.format(Locale.US, "%.1f s", ms / 1000.0)

        /** Whole seconds, for a wait counted as it goes: "7 s". */
        private fun seconds(ms: Long): String = "${ms / 1000} s"

        /**
         * One line for a tooltip or a screen reader. [name] is the device
         * viewed, [self] this device as a sentence starts it: "This phone".
         */
        fun describe(look: Look, name: String, self: String): String = when (look.level) {
            Level.OFFLINE -> "Disconnected. $self is reconnecting to the relay."
            Level.AWAY -> "Disconnected. Waiting for $name to come back."
            Level.CHECKING -> "Checking the connection to $name…"
            Level.GOOD -> "Good connection to $name · replies in ${duration(look.roundTripMs ?: 0)}"
            Level.SLOW ->
                if ((look.roundTripMs ?: 0) > GOOD_MS) "Slow connection to $name · replies take ${duration(look.roundTripMs ?: 0)}"
                else "Slow connection to $name · waiting ${duration(look.waitingMs)} for a reply"
            Level.POOR -> "Poor connection to $name · replies take ${duration(look.roundTripMs ?: 0)}"
            Level.NO_REPLY -> {
                val quiet = look.quietMs
                "No reply from $name for ${seconds(look.waitingMs)}. " +
                    if (quiet != null && quiet < RECEIVING_MS) "$self is still receiving other data."
                    else "Nothing has arrived for ${seconds(quiet ?: look.waitingMs)}."
            }
        }
    }
}

/**
 * Spells of trouble on a viewer's link, for the logs: a stretch of slow,
 * poor or missing replies, from when it began until the link has been good
 * again for [CALM_MS], or until it dropped. Only a spell worth reading about
 * is handed back: one that got as bad as [LinkQuality.Level.POOR], or lasted
 * [LONG_MS]. Not thread-safe: one caller, on one thread.
 */
class LinkTrouble {

    data class Spell(
        val startMs: Long,
        val endMs: Long,
        val worst: LinkQuality.Level,
        /** The slowest median round trip seen in it; 0 if none was slow. */
        val slowestMs: Long,
        /** The longest wait for a reply in it. */
        val longestWaitMs: Long,
        /** It ended with the link gone, not with replies coming back quickly. */
        val dropped: Boolean,
    ) {
        val durationMs get() = endMs - startMs

        /** "Poor connection to Office PC for 12 s: replies took up to 1.4 s, no reply for up to 6 s." */
        fun text(name: String): String {
            val what = when (worst) {
                LinkQuality.Level.SLOW -> "Slow connection to"
                LinkQuality.Level.POOR -> "Poor connection to"
                else -> "No replies from"
            }
            val parts = listOfNotNull(
                if (slowestMs > LinkQuality.GOOD_MS) "replies took up to ${LinkQuality.duration(slowestMs)}" else null,
                if (longestWaitMs >= LinkQuality.LATE_MS) "no reply for up to ${LinkQuality.duration(longestWaitMs)}" else null,
                if (dropped) "then the connection dropped" else null,
            )
            val head = "$what $name for ${LinkQuality.duration(durationMs)}"
            return if (parts.isEmpty()) "$head." else "$head: ${parts.joinToString(", ")}."
        }
    }

    private var start: Long? = null
    private var worst = LinkQuality.Level.GOOD
    private var slowest = 0L
    private var longestWait = 0L
    private var goodSince: Long? = null

    /** The link looked like this at [nowMs]. Returns a spell that has just ended and is worth logging. */
    fun observe(look: LinkQuality.Look, nowMs: Long): Spell? {
        val bad = look.level == LinkQuality.Level.SLOW || look.level == LinkQuality.Level.POOR ||
            look.level == LinkQuality.Level.NO_REPLY
        if (bad) {
            if (start == null) start = nowMs
            if (look.level > worst) worst = look.level
            if (look.level != LinkQuality.Level.NO_REPLY) look.roundTripMs?.let { if (it > slowest) slowest = it }
            if (look.waitingMs > longestWait) longestWait = look.waitingMs
            goodSince = null
            return null
        }
        if (start == null) return null
        return when (look.level) {
            LinkQuality.Level.GOOD -> {
                val since = goodSince ?: nowMs.also { goodSince = it }
                if (nowMs - since >= CALM_MS) end(since, dropped = false) else null
            }
            // Gone, or being asked afresh: the spell ends here.
            else -> end(goodSince ?: nowMs, dropped = look.level == LinkQuality.Level.OFFLINE || look.level == LinkQuality.Level.AWAY)
        }
    }

    /** The viewer is closing: a spell still under way ends now. */
    fun finish(nowMs: Long): Spell? = if (start == null) null else end(goodSince ?: nowMs, dropped = false)

    private fun end(endMs: Long, dropped: Boolean): Spell? {
        val spell = Spell(start!!, endMs, worst, slowest, longestWait, dropped)
        start = null
        worst = LinkQuality.Level.GOOD
        slowest = 0L
        longestWait = 0L
        goodSince = null
        return spell.takeIf { it.worst >= LinkQuality.Level.POOR || it.durationMs >= LONG_MS }
    }

    companion object {
        const val CALM_MS = 5_000L
        const val LONG_MS = 10_000L
    }
}
