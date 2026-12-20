using System.Globalization;

namespace RemoteDesktopWin;

/// <summary>How the link to a viewed device is, worst last but for the two with no link at all.</summary>
internal enum LinkLevel { Offline, Away, Checking, Good, Slow, Poor, NoReply }

/// <summary>
/// What the link is like now. <paramref name="RoundTripMs"/> is the lower
/// median of the last answers, null before the first; <paramref name="WaitingMs"/>
/// how long the oldest ping still unanswered has been out, 0 if none is;
/// <paramref name="QuietMs"/> how long since anything at all arrived from the
/// relay, null if not known.
/// </summary>
internal readonly record struct LinkLook(LinkLevel Level, long? RoundTripMs, long WaitingMs, long? QuietMs);

/// <summary>
/// How well the device being viewed is answering, for the bars in a viewer's
/// title bar or toolbar.
///
/// <para>The socket's own keepalive takes 20-40 s to notice a dead link, and a
/// picture that stops proves nothing: a still screen sends none. So a viewer
/// sends the device a <c>diagnostic-ping</c> every <see cref="PingEveryMs"/>
/// for as long as it views it, and this judges the link by how long the
/// answers take, and by answers that don't come: Good within
/// <see cref="GoodMs"/>; Slow within <see cref="SlowMs"/>, or with one
/// waited for <see cref="LateMs"/>; Poor beyond that; NoReply with nothing
/// back for <see cref="NoReplyMs"/> or more.</para>
///
/// <para>"Replies take" is the lower median of the last <see cref="MedianOf"/>
/// round trips, so one slow answer does not make the bars flicker. Until the
/// first answer comes the level is Checking, never red: a device on an app too
/// old to answer, or one that has not approved this viewer yet, says nothing.
/// Being off the relay, or the device having gone, is for the caller to say;
/// the device is then asked afresh, and <see cref="Reset"/> starts this over.</para>
///
/// Times are on a steady clock the caller passes in. Thread-safe: an answer
/// is best timed on the thread that reads the socket.
///
/// Kept in step with LinkQuality.kt on Android: same thresholds, same words.
/// No WPF here: RemoteDesktopWin.PhoneViewTests compiles this file in.
/// </summary>
internal sealed class LinkQuality
{
    public const long PingEveryMs = 2000;
    public const long GoodMs = 250;
    public const long SlowMs = 800;
    public const long LateMs = 1000;
    public const long NoReplyMs = 3000;
    public const int MedianOf = 3;
    /// <summary>Something arrived this recently: this device's own link is still bringing data in.</summary>
    public const long ReceivingMs = 2000;
    private const long ForgetMs = 60_000;

    private readonly object _gate = new();
    private readonly Dictionary<long, long> _out = new();   // nonce -> when it was sent
    private readonly Queue<long> _trips = new();
    // When the newest ping that has been answered was sent: older ones still
    // unanswered are overtaken, since a later one got there and back.
    private long _answeredSentAt = long.MinValue;
    private long? _lastSentAt;
    private long _nonce;

    /// <summary>A ping with this nonce is going to the device now.</summary>
    public void Sent(long nonce, long nowMs)
    {
        lock (_gate)
        {
            _lastSentAt = nowMs;
            _out[nonce] = nowMs;
            // One that was never answered is forgotten in the end.
            foreach (var old in _out.Where(p => nowMs - p.Value > ForgetMs).Select(p => p.Key).ToList()) _out.Remove(old);
        }
    }

    /// <summary>The nonce for a ping going now, for a caller with none of its own.</summary>
    public long Ping(long nowMs)
    {
        long nonce;
        lock (_gate) nonce = ++_nonce;
        Sent(nonce, nowMs);
        return nonce;
    }

    /// <summary>How long until the next ping is due; 0 when one is.</summary>
    public long PingDueIn(long nowMs)
    {
        lock (_gate) return _lastSentAt is { } at ? Math.Max(0, at + PingEveryMs - nowMs) : 0;
    }

    /// <summary>The device answered the ping with this nonce.</summary>
    /// <returns>The round trip, or null for an answer to no ping of ours.</returns>
    public long? Answered(long nonce, long nowMs)
    {
        lock (_gate)
        {
            if (!_out.Remove(nonce, out long sentAt)) return null;
            long trip = Math.Max(0, nowMs - sentAt);
            _trips.Enqueue(trip);
            while (_trips.Count > MedianOf) _trips.Dequeue();
            if (sentAt > _answeredSentAt) _answeredSentAt = sentAt;
            return trip;
        }
    }

    /// <summary>The device is to be asked afresh: nothing measured so far counts.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _out.Clear();
            _trips.Clear();
            _answeredSentAt = long.MinValue;
            _lastSentAt = null;
        }
    }

    /// <summary>The last round trip measured, null before the first.</summary>
    public long? LastRoundTrip
    {
        get { lock (_gate) return _trips.Count > 0 ? _trips.Last() : null; }
    }

    /// <summary>The link as it stands.</summary>
    /// <param name="online">This device is on the relay.</param>
    /// <param name="deviceHere">The device being viewed is in the session and
    /// answering as a viewed device does.</param>
    /// <param name="quietMs">How long since anything arrived.</param>
    public LinkLook Look(long nowMs, bool online, bool deviceHere, long? quietMs)
    {
        lock (_gate)
        {
            long? oldest = null;
            foreach (long at in _out.Values)
                if (at > _answeredSentAt && (oldest == null || at < oldest)) oldest = at;
            long waiting = oldest is { } o ? Math.Max(0, nowMs - o) : 0;
            long? median = null;
            if (_trips.Count > 0)
            {
                var sorted = _trips.Order().ToList();
                median = sorted[(sorted.Count - 1) / 2];
            }
            var level =
                !online ? LinkLevel.Offline
                : !deviceHere ? LinkLevel.Away
                : median == null ? LinkLevel.Checking
                : waiting >= NoReplyMs ? LinkLevel.NoReply
                : median > SlowMs ? LinkLevel.Poor
                : median > GoodMs || waiting >= LateMs ? LinkLevel.Slow
                : LinkLevel.Good;
            return new LinkLook(level, median, waiting, quietMs);
        }
    }

    /// <summary>How many bars of three are lit: 0 for no link at all.</summary>
    public static int Bars(LinkLevel level) => level switch
    {
        LinkLevel.Offline or LinkLevel.Away => 0,
        LinkLevel.Good or LinkLevel.Checking => 3,
        LinkLevel.Slow => 2,
        _ => 1,
    };

    /// <summary>Whether the bars are shown over the picture: only while the
    /// link is not good. Not while it is still being checked either, so a
    /// device that never answers pings (an old app) shows nothing.</summary>
    public static bool Shown(LinkLevel level) => level is not (LinkLevel.Good or LinkLevel.Checking);

    /// <summary>"85 ms", "1.2 s".</summary>
    public static string Duration(long ms) =>
        ms < 1000 ? $"{ms} ms" : (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    /// <summary>Whole seconds, for a wait counted as it goes: "7 s".</summary>
    private static string Seconds(long ms) => $"{ms / 1000} s";

    /// <summary>One line for a tooltip or a screen reader.</summary>
    /// <param name="name">The device viewed.</param>
    /// <param name="self">This device as a sentence starts it: "This PC".</param>
    public static string Describe(LinkLook look, string name, string self) => look.Level switch
    {
        LinkLevel.Offline => $"Disconnected. {self} is reconnecting to the relay.",
        LinkLevel.Away => $"Disconnected. Waiting for {name} to come back.",
        LinkLevel.Checking => $"Checking the connection to {name}…",
        LinkLevel.Good => $"Good connection to {name} · replies in {Duration(look.RoundTripMs ?? 0)}",
        LinkLevel.Slow => (look.RoundTripMs ?? 0) > GoodMs
            ? $"Slow connection to {name} · replies take {Duration(look.RoundTripMs ?? 0)}"
            : $"Slow connection to {name} · waiting {Duration(look.WaitingMs)} for a reply",
        LinkLevel.Poor => $"Poor connection to {name} · replies take {Duration(look.RoundTripMs ?? 0)}",
        _ => $"No reply from {name} for {Seconds(look.WaitingMs)}. " +
             (look.QuietMs is { } quiet && quiet < ReceivingMs
                 ? $"{self} is still receiving other data."
                 : $"Nothing has arrived for {Seconds(look.QuietMs ?? look.WaitingMs)}."),
    };
}

/// <summary>
/// Spells of trouble on a viewer's link, for the logs: a stretch of slow,
/// poor or missing replies, from when it began until the link has been good
/// again for <see cref="CalmMs"/>, or until it dropped. Only a spell worth
/// reading about is handed back: one that got as bad as Poor, or lasted
/// <see cref="LongMs"/>. Not thread-safe: one caller, on one thread.
/// </summary>
internal sealed class LinkTrouble
{
    public const long CalmMs = 5000;
    public const long LongMs = 10_000;

    /// <param name="SlowestMs">The slowest median round trip seen in it; 0 if none was slow.</param>
    /// <param name="LongestWaitMs">The longest wait for a reply in it.</param>
    /// <param name="Dropped">It ended with the link gone, not with replies coming back quickly.</param>
    public readonly record struct Spell(long StartMs, long EndMs, LinkLevel Worst, long SlowestMs, long LongestWaitMs, bool Dropped)
    {
        public long DurationMs => EndMs - StartMs;

        /// <summary>"Poor connection to Office PC for 12.0 s: replies took up to 1.4 s, no reply for up to 6.0 s."</summary>
        public string Text(string name)
        {
            string what = Worst switch
            {
                LinkLevel.Slow => "Slow connection to",
                LinkLevel.Poor => "Poor connection to",
                _ => "No replies from",
            };
            var parts = new List<string>();
            if (SlowestMs > LinkQuality.GoodMs) parts.Add($"replies took up to {LinkQuality.Duration(SlowestMs)}");
            if (LongestWaitMs >= LinkQuality.LateMs) parts.Add($"no reply for up to {LinkQuality.Duration(LongestWaitMs)}");
            if (Dropped) parts.Add("then the connection dropped");
            string head = $"{what} {name} for {LinkQuality.Duration(DurationMs)}";
            return parts.Count == 0 ? head + "." : $"{head}: {string.Join(", ", parts)}.";
        }
    }

    private long? _start;
    private LinkLevel _worst = LinkLevel.Good;
    private long _slowest;
    private long _longestWait;
    private long? _goodSince;

    /// <summary>The link looked like this at <paramref name="nowMs"/>.</summary>
    /// <returns>A spell that has just ended and is worth logging.</returns>
    public Spell? Observe(LinkLook look, long nowMs)
    {
        if (look.Level is LinkLevel.Slow or LinkLevel.Poor or LinkLevel.NoReply)
        {
            _start ??= nowMs;
            if (look.Level > _worst) _worst = look.Level;
            if (look.Level != LinkLevel.NoReply && look.RoundTripMs is { } trip && trip > _slowest) _slowest = trip;
            if (look.WaitingMs > _longestWait) _longestWait = look.WaitingMs;
            _goodSince = null;
            return null;
        }
        if (_start == null) return null;
        if (look.Level == LinkLevel.Good)
        {
            _goodSince ??= nowMs;
            return nowMs - _goodSince.Value >= CalmMs ? End(_goodSince.Value, dropped: false) : null;
        }
        // Gone, or being asked afresh: the spell ends here.
        return End(_goodSince ?? nowMs, dropped: look.Level is LinkLevel.Offline or LinkLevel.Away);
    }

    /// <summary>The viewer is closing: a spell still under way ends now.</summary>
    public Spell? Finish(long nowMs) => _start == null ? null : End(_goodSince ?? nowMs, dropped: false);

    private Spell? End(long endMs, bool dropped)
    {
        var spell = new Spell(_start!.Value, endMs, _worst, _slowest, _longestWait, dropped);
        _start = null;
        _worst = LinkLevel.Good;
        _slowest = 0;
        _longestWait = 0;
        _goodSince = null;
        return spell.Worst >= LinkLevel.Poor || spell.DurationMs >= LongMs ? spell : null;
    }
}
