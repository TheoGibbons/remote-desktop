package co.remotedesktop

import co.remotedesktop.LinkQuality.Level
import org.junit.Assert.*
import org.junit.Test

/** How a viewer judges its link from the device's answers to pings (the toolbar's bars). Plain JVM. */
class LinkQualityTest {

    private fun LinkQuality.at(now: Long, online: Boolean = true, here: Boolean = true, quiet: Long? = 0) =
        look(now, online, here, quiet)

    /** Pings every two seconds from [from], each answered [trip] ms later. */
    private fun LinkQuality.answeredPings(from: Long, vararg trips: Long): Long {
        var now = from
        var nonce = 1000L + from
        for (trip in trips) {
            sent(++nonce, now)
            answered(nonce, now + trip)
            now += LinkQuality.PING_EVERY_MS
        }
        return now
    }

    @Test
    fun untilTheFirstAnswerItIsOnlyChecking() {
        val link = LinkQuality()
        assertEquals(Level.CHECKING, link.at(0).level)
        link.sent(1, 0)
        // A device on an app too old to answer, or one that has not approved
        // this viewer yet: never red for that.
        assertEquals(Level.CHECKING, link.at(30_000).level)
        assertEquals(3, LinkQuality.bars(Level.CHECKING))
    }

    @Test
    fun theBarsAreShownOverThePictureOnlyWhileTheLinkIsNotGood() {
        assertEquals(listOf(Level.OFFLINE, Level.AWAY, Level.SLOW, Level.POOR, Level.NO_REPLY),
            Level.entries.filter(LinkQuality::shown))
    }

    @Test
    fun quickAnswersAreGoodSlowOnesSlowAndVerySlowOnesPoor() {
        assertEquals(Level.GOOD, LinkQuality().apply { answeredPings(0, 80, 90, 250) }.at(10_000).level)
        assertEquals(Level.SLOW, LinkQuality().apply { answeredPings(0, 300, 400, 500) }.at(10_000).level)
        assertEquals(Level.POOR, LinkQuality().apply { answeredPings(0, 900, 1200, 801) }.at(10_000).level)
        val look = LinkQuality().apply { answeredPings(0, 300, 400, 500) }.at(10_000)
        assertEquals(400L, look.roundTripMs)
        assertEquals(listOf(0, 1, 2, 3), listOf(Level.AWAY, Level.POOR, Level.SLOW, Level.GOOD).map(LinkQuality::bars))
    }

    @Test
    fun oneSlowAnswerAmongQuickOnesChangesNothing() {
        val link = LinkQuality()
        link.answeredPings(0, 80, 2_000, 90)
        assertEquals(Level.GOOD, link.at(10_000).level)
        // With two answers, the quicker one counts.
        assertEquals(Level.GOOD, LinkQuality().apply { answeredPings(0, 80, 2_000) }.at(10_000).level)
        // The newest three count: older ones drop out.
        link.answeredPings(10_000, 900, 900, 900)
        assertEquals(Level.POOR, link.at(20_000).level)
    }

    @Test
    fun aPingStillOutForASecondIsSlowAndForThreeIsNoReply() {
        val link = LinkQuality()
        val now = link.answeredPings(0, 50, 50, 50)
        link.sent(99, now)
        assertEquals(Level.GOOD, link.at(now + 999).level)
        assertEquals(Level.SLOW, link.at(now + 1_000).level)
        link.sent(100, now + 2_000)
        assertEquals("Counted from the oldest unanswered ping", Level.NO_REPLY, link.at(now + 3_000).level)
        assertEquals(3_000L, link.at(now + 3_000).waitingMs)
        // The answer comes, late: the link is judged by the answers again.
        assertEquals(3_100L, link.answered(99, now + 3_100))
        assertEquals(Level.SLOW, link.at(now + 3_100).level)
        link.answered(100, now + 3_150)
        link.answeredPings(now + 4_000, 60, 60)
        assertEquals(Level.GOOD, link.at(now + 8_000).level)
    }

    @Test
    fun aPingOvertakenByALaterAnsweredOneIsNotWaitedFor() {
        val link = LinkQuality()
        link.answeredPings(0, 50)
        // Ping 7 is never answered (the device dropped it); ping 8 is.
        link.sent(7, 2_000)
        link.sent(8, 4_000)
        link.answered(8, 4_050)
        assertEquals(0L, link.at(9_000).waitingMs)
        assertEquals(Level.GOOD, link.at(9_000).level)
    }

    @Test
    fun anAnswerToNoPingOfOursIsIgnored() {
        val link = LinkQuality()
        assertNull(link.answered(5, 100))
        link.sent(5, 0)
        assertEquals(100L, link.answered(5, 100))
        assertNull("Not twice", link.answered(5, 200))
    }

    @Test
    fun offTheRelayOrWithTheDeviceGoneThereIsNoLink() {
        val link = LinkQuality()
        link.answeredPings(0, 50, 50, 50)
        assertEquals(Level.OFFLINE, link.at(10_000, online = false).level)
        assertEquals(Level.AWAY, link.at(10_000, here = false).level)
        // Asked afresh, nothing measured before counts.
        link.sent(9, 10_000)
        link.reset()
        assertEquals(Level.CHECKING, link.at(20_000).level)
        assertEquals(0L, link.pingDueIn(20_000))
    }

    @Test
    fun aPingIsDueEveryTwoSeconds() {
        val link = LinkQuality()
        assertEquals(0L, link.pingDueIn(5_000))
        link.sent(1, 5_000)
        assertEquals(2_000L, link.pingDueIn(5_000))
        assertEquals(1L, link.pingDueIn(6_999))
        assertEquals(0L, link.pingDueIn(7_000))
    }

    @Test
    fun theWordsSayHowItIs() {
        fun words(look: LinkQuality.Look) = LinkQuality.describe(look, "Office PC", "This phone")
        assertEquals("Good connection to Office PC · replies in 85 ms",
            words(LinkQuality.Look(Level.GOOD, 85, 0, 0)))
        assertEquals("Slow connection to Office PC · replies take 420 ms",
            words(LinkQuality.Look(Level.SLOW, 420, 0, 0)))
        assertEquals("Slow connection to Office PC · waiting 1.4 s for a reply",
            words(LinkQuality.Look(Level.SLOW, 90, 1_400, 0)))
        assertEquals("Poor connection to Office PC · replies take 1.2 s",
            words(LinkQuality.Look(Level.POOR, 1_200, 0, 0)))
        assertEquals("No reply from Office PC for 7 s. This phone is still receiving other data.",
            words(LinkQuality.Look(Level.NO_REPLY, 90, 7_300, 500)))
        assertEquals("No reply from Office PC for 7 s. Nothing has arrived for 8 s.",
            words(LinkQuality.Look(Level.NO_REPLY, 90, 7_300, 8_100)))
        assertEquals("Checking the connection to Office PC…", words(LinkQuality.Look(Level.CHECKING, null, 0, 0)))
        assertEquals("Disconnected. This phone is reconnecting to the relay.", words(LinkQuality.Look(Level.OFFLINE, null, 0, 0)))
        assertEquals("Disconnected. Waiting for Office PC to come back.", words(LinkQuality.Look(Level.AWAY, null, 0, 0)))
    }

    // ---------------- spells of trouble, for the logs ----------------

    private fun look(level: Level, trip: Long? = 50, waiting: Long = 0) = LinkQuality.Look(level, trip, waiting, 0)

    @Test
    fun aBadSpellIsLoggedOnceTheLinkHasBeenGoodForFiveSeconds() {
        val trouble = LinkTrouble()
        assertNull(trouble.observe(look(Level.GOOD), 0))
        assertNull(trouble.observe(look(Level.SLOW, 400), 1_000))
        assertNull(trouble.observe(look(Level.NO_REPLY, 400, 3_500), 4_500))
        assertNull(trouble.observe(look(Level.POOR, 1_400), 6_000))
        assertNull(trouble.observe(look(Level.GOOD), 7_000))
        // Bad again before five good seconds: the same spell.
        assertNull(trouble.observe(look(Level.SLOW, 300), 9_000))
        assertNull(trouble.observe(look(Level.GOOD), 10_000))
        assertNull(trouble.observe(look(Level.GOOD), 14_999))
        val spell = trouble.observe(look(Level.GOOD), 15_000)!!
        assertEquals(1_000L, spell.startMs)
        assertEquals("It ended when the link turned good", 10_000L, spell.endMs)
        assertEquals(Level.NO_REPLY, spell.worst)
        assertEquals("No replies from Office PC for 9.0 s: replies took up to 1.4 s, no reply for up to 3.5 s.", spell.text("Office PC"))
        assertNull("Logged once", trouble.observe(look(Level.GOOD), 20_000))
    }

    @Test
    fun aShortSlowSpellIsNotWorthLoggingButALongOneIs() {
        val trouble = LinkTrouble()
        trouble.observe(look(Level.SLOW, 300), 0)
        trouble.observe(look(Level.GOOD), 3_000)
        assertNull(trouble.observe(look(Level.GOOD), 8_000))
        trouble.observe(look(Level.SLOW, 300), 10_000)
        trouble.observe(look(Level.GOOD), 20_000)
        assertEquals("Slow connection to Office PC for 10.0 s: replies took up to 300 ms.",
            trouble.observe(look(Level.GOOD), 25_000)!!.text("Office PC"))
    }

    @Test
    fun aSpellThatEndsWithTheLinkGoneSaysSo() {
        val trouble = LinkTrouble()
        trouble.observe(look(Level.NO_REPLY, 50, 6_000), 0)
        val spell = trouble.observe(look(Level.OFFLINE, null), 2_000)!!
        assertTrue(spell.dropped)
        assertEquals("No replies from Office PC for 2.0 s: no reply for up to 6.0 s, then the connection dropped.", spell.text("Office PC"))
        // And closing the viewer ends one under way.
        trouble.observe(look(Level.POOR, 900), 5_000)
        assertEquals(Level.POOR, trouble.finish(6_000)!!.worst)
        assertNull(trouble.finish(7_000))
    }
}
