using RemoteDesktopWin;

/// <summary>
/// How a viewer judges its link from the device's answers to pings (the bars
/// on the PC and phone viewers). The same cases as LinkQualityTest.kt on
/// Android, which keeps the same thresholds and words.
/// </summary>
internal static class LinkQualityTests
{
    internal static void Run()
    {
        CheckCheckingUntilTheFirstAnswer();
        CheckLevelsFromRoundTrips();
        CheckWaitingForAnAnswer();
        CheckOvertakenPing();
        CheckStrayAnswers();
        CheckNoLink();
        CheckPingsAreDue();
        CheckWords();
        CheckSpells();
    }

    private static LinkLook At(this LinkQuality link, long now, bool online = true, bool here = true, long? quiet = 0) =>
        link.Look(now, online, here, quiet);

    /// <summary>Pings every two seconds from <paramref name="from"/>, each answered after its trip.</summary>
    private static long Answered(this LinkQuality link, long from, params long[] trips)
    {
        long now = from, nonce = 1000 + from;
        foreach (long trip in trips)
        {
            link.Sent(++nonce, now);
            link.Answered(nonce, now + trip);
            now += LinkQuality.PingEveryMs;
        }
        return now;
    }

    private static LinkQuality With(params long[] trips)
    {
        var link = new LinkQuality();
        link.Answered(0, trips);
        return link;
    }

    private static void CheckCheckingUntilTheFirstAnswer()
    {
        var link = new LinkQuality();
        Check(link.At(0).Level == LinkLevel.Checking, "Before any ping, it is checking");
        link.Sent(1, 0);
        Check(link.At(30_000).Level == LinkLevel.Checking, "A device that never answers is never red: it may be on an old app, or not have approved this PC");
        Check(LinkQuality.Bars(LinkLevel.Checking) == 3, "Checking shows three bars, in grey");
        Console.WriteLine("PASS: until the device first answers, the bars only say that they are checking");
    }

    private static void CheckLevelsFromRoundTrips()
    {
        Check(With(80, 90, 250).At(10_000).Level == LinkLevel.Good, "Quick answers are good");
        Check(With(300, 400, 500).At(10_000) is { Level: LinkLevel.Slow, RoundTripMs: 400 }, "Answers over 250 ms are slow, by the median");
        Check(With(900, 1200, 801).At(10_000).Level == LinkLevel.Poor, "Answers over 800 ms are poor");
        Check(With(80, 2000, 90).At(10_000).Level == LinkLevel.Good, "One slow answer among quick ones changes nothing");
        Check(With(80, 2000).At(10_000).Level == LinkLevel.Good, "With two answers, the quicker one counts");
        var link = With(80, 90, 100);
        link.Answered(10_000, 900, 900, 900);
        Check(link.At(20_000).Level == LinkLevel.Poor, "The newest three count");
        Check(new[] { LinkLevel.Away, LinkLevel.Poor, LinkLevel.NoReply, LinkLevel.Slow, LinkLevel.Good }.Select(LinkQuality.Bars)
            .SequenceEqual([0, 1, 1, 2, 3]), "Bars: none with no link, one red, two amber, three green");
        Check(Enum.GetValues<LinkLevel>().Where(LinkQuality.Shown).SequenceEqual(
            [LinkLevel.Offline, LinkLevel.Away, LinkLevel.Slow, LinkLevel.Poor, LinkLevel.NoReply]),
            "Shown over the picture whenever the link is not good, and not while it is being checked");
        Console.WriteLine("PASS: the bars go by how long the device's answers take");
    }

    private static void CheckWaitingForAnAnswer()
    {
        var link = new LinkQuality();
        long now = link.Answered(0, 50, 50, 50);
        link.Sent(99, now);
        Check(link.At(now + 999).Level == LinkLevel.Good, "A ping out for under a second changes nothing");
        Check(link.At(now + 1000).Level == LinkLevel.Slow, "A ping out for a second is slow");
        link.Sent(100, now + 2000);
        Check(link.At(now + 3000) is { Level: LinkLevel.NoReply, WaitingMs: 3000 }, "Three seconds without an answer, counted from the oldest ping out, is no reply");
        Check(link.Answered(99, now + 3100) == 3100, "The late answer gives its round trip");
        Check(link.At(now + 3100).Level == LinkLevel.Slow, "Then the next ping out is a second late");
        link.Answered(100, now + 3150);
        link.Answered(now + 4000, 60, 60);
        Check(link.At(now + 8000).Level == LinkLevel.Good, "Quick answers again, it is good again");
        Console.WriteLine("PASS: a ping that is not answered turns the bars amber after a second and red after three");
    }

    private static void CheckOvertakenPing()
    {
        var link = With(50);
        link.Sent(7, 2000);
        link.Sent(8, 4000);
        link.Answered(8, 4050);
        Check(link.At(9000) is { Level: LinkLevel.Good, WaitingMs: 0 }, "A ping a later answered one overtook is not waited for");
        Console.WriteLine("PASS: a ping overtaken by one that was answered is not waited for");
    }

    private static void CheckStrayAnswers()
    {
        var link = new LinkQuality();
        Check(link.Answered(5, 100) == null, "An answer to no ping of ours is ignored");
        link.Sent(5, 0);
        Check(link.Answered(5, 100) == 100 && link.Answered(5, 200) == null, "An answer counts once");
        Check(link.Ping(300) == 1 && link.Ping(2300) == 2, "Pings of its own are numbered from one");
        Console.WriteLine("PASS: only answers to its own pings count, once each");
    }

    private static void CheckNoLink()
    {
        var link = With(50, 50, 50);
        Check(link.At(10_000, online: false).Level == LinkLevel.Offline, "Off the relay, there is no link");
        Check(link.At(10_000, here: false).Level == LinkLevel.Away, "With the device gone, there is no link");
        link.Sent(9, 10_000);
        link.Reset();
        Check(link.At(20_000).Level == LinkLevel.Checking && link.PingDueIn(20_000) == 0, "Asked afresh, nothing measured before counts");
        Console.WriteLine("PASS: off the relay or with the device gone the bars are struck through, and start over after");
    }

    private static void CheckPingsAreDue()
    {
        var link = new LinkQuality();
        Check(link.PingDueIn(5000) == 0, "The first ping is due at once");
        link.Sent(1, 5000);
        Check(link.PingDueIn(5000) == 2000 && link.PingDueIn(6999) == 1 && link.PingDueIn(7000) == 0, "Then one every two seconds");
        Console.WriteLine("PASS: a ping is due every two seconds");
    }

    private static void CheckWords()
    {
        static string Words(LinkLevel level, long? trip, long waiting, long? quiet) =>
            LinkQuality.Describe(new LinkLook(level, trip, waiting, quiet), "Pixel", "This PC");
        Check(Words(LinkLevel.Good, 85, 0, 0) == "Good connection to Pixel · replies in 85 ms", "Good");
        Check(Words(LinkLevel.Slow, 420, 0, 0) == "Slow connection to Pixel · replies take 420 ms", "Slow");
        Check(Words(LinkLevel.Slow, 90, 1400, 0) == "Slow connection to Pixel · waiting 1.4 s for a reply", "Slow, waiting");
        Check(Words(LinkLevel.Poor, 1200, 0, 0) == "Poor connection to Pixel · replies take 1.2 s", "Poor");
        Check(Words(LinkLevel.NoReply, 90, 7300, 500) == "No reply from Pixel for 7 s. This PC is still receiving other data.", "No reply, still receiving");
        Check(Words(LinkLevel.NoReply, 90, 7300, 8100) == "No reply from Pixel for 7 s. Nothing has arrived for 8 s.", "No reply, nothing arriving");
        Check(Words(LinkLevel.Checking, null, 0, 0) == "Checking the connection to Pixel…", "Checking");
        Check(Words(LinkLevel.Offline, null, 0, 0) == "Disconnected. This PC is reconnecting to the relay.", "Offline");
        Check(Words(LinkLevel.Away, null, 0, 0) == "Disconnected. Waiting for Pixel to come back.", "Away");
        Console.WriteLine("PASS: the bars' words say how the link is, as Android's do");
    }

    private static LinkLook Look(LinkLevel level, long? trip = 50, long waiting = 0) => new(level, trip, waiting, 0);

    private static void CheckSpells()
    {
        var trouble = new LinkTrouble();
        Check(trouble.Observe(Look(LinkLevel.Good), 0) == null, "Nothing to log while it is good");
        trouble.Observe(Look(LinkLevel.Slow, 400), 1000);
        trouble.Observe(Look(LinkLevel.NoReply, 400, 3500), 4500);
        trouble.Observe(Look(LinkLevel.Poor, 1400), 6000);
        trouble.Observe(Look(LinkLevel.Good), 7000);
        trouble.Observe(Look(LinkLevel.Slow, 300), 9000);
        trouble.Observe(Look(LinkLevel.Good), 10_000);
        Check(trouble.Observe(Look(LinkLevel.Good), 14_999) == null, "Not over until it has been good for five seconds");
        var spell = trouble.Observe(Look(LinkLevel.Good), 15_000);
        Check(spell is { StartMs: 1000, EndMs: 10_000, Worst: LinkLevel.NoReply }, "One spell, from the first bad look to when it turned good: " + spell);
        Check(spell!.Value.Text("Pixel") == "No replies from Pixel for 9.0 s: replies took up to 1.4 s, no reply for up to 3.5 s.", spell.Value.Text("Pixel"));
        Check(trouble.Observe(Look(LinkLevel.Good), 20_000) == null, "Logged once");

        var shortSlow = new LinkTrouble();
        shortSlow.Observe(Look(LinkLevel.Slow, 300), 0);
        shortSlow.Observe(Look(LinkLevel.Good), 3000);
        Check(shortSlow.Observe(Look(LinkLevel.Good), 8000) == null, "A short slow spell is not worth logging");
        shortSlow.Observe(Look(LinkLevel.Slow, 300), 10_000);
        shortSlow.Observe(Look(LinkLevel.Good), 20_000);
        Check(shortSlow.Observe(Look(LinkLevel.Good), 25_000)?.Text("Pixel") == "Slow connection to Pixel for 10.0 s: replies took up to 300 ms.",
            "A slow one of ten seconds is");

        var dropped = new LinkTrouble();
        dropped.Observe(Look(LinkLevel.NoReply, 50, 6000), 0);
        Check(dropped.Observe(Look(LinkLevel.Offline, null), 2000)?.Text("Pixel") ==
            "No replies from Pixel for 2.0 s: no reply for up to 6.0 s, then the connection dropped.", "A spell that ends with the link gone says so");
        dropped.Observe(Look(LinkLevel.Poor, 900), 5000);
        Check(dropped.Finish(6000)?.Worst == LinkLevel.Poor && dropped.Finish(7000) == null, "Closing the window ends a spell under way");
        Console.WriteLine("PASS: spells of slow or missing replies are logged once they are over");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
