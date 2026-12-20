using System.Diagnostics;
using System.Text.Json.Nodes;

namespace RemoteDesktopWin;

/// <summary>A picture that arrived for the phone being viewed: a JPEG,
/// <paramref name="Length"/> bytes of <paramref name="Data"/> from
/// <paramref name="Offset"/>. <paramref name="Header"/> is null for a type 1
/// frame, which has none.</summary>
internal readonly record struct PhonePicture(byte[] Data, int Offset, int Length, PhoneFrameHeader? Header, long ArrivedMs);

/// <summary>
/// Takes the frames of the phone being viewed from the socket to the screen.
///
/// The thread that reads the socket hands everything in, in the order it
/// arrived: what the phone's <c>screen-info</c> says about its stream
/// (<see cref="OnScreenInfo"/>), and each frame (<see cref="OnFrame"/>). That
/// order is the point. The window hears of <c>screen-info</c> later, on its
/// own thread, and a stream's first frame is right behind the message that
/// names the stream: had the name gone by way of the window, the frame would
/// have got here first and been thrown away as some other stream's.
///
/// On that thread a frame is only checked and acknowledged, which costs
/// nothing. A thread of the feed's own turns what is waiting into pictures
/// and hands them on to be drawn, so neither the socket nor the window ever
/// waits for a decoder.
///
/// <para><b>JPEG and video.</b> Every JPEG is a whole picture, so only the
/// newest one waiting is decoded. A video frame (H.264) is the difference
/// from the frame before it, so those wait in a queue and every one is
/// decoded, in order, by an <see cref="H264Decoder"/> that lives on the
/// feed's thread; what may be skipped is only a finished picture the window
/// has not drawn yet (<see cref="Video"/>). If the queue grows to a second's
/// worth because the PC cannot keep up, it is emptied and the phone is asked
/// for a keyframe, as it is after a lost frame and after a decoder failure
/// (<see cref="PhoneVideoStream"/> has the rules). A picture can come out of
/// the decoder a little after its frame went in; the feed's thread asks again
/// for it between frames, and that lateness is nobody's failure. Video is
/// given up for a phone when the decoder has failed twice while it was
/// viewed, or when it will not send a keyframe: the phone is told by a
/// <c>start-view</c> that offers JPEG only, the person at the PC is told,
/// and video is offered to that phone again when a window is opened on it
/// ten minutes or more later.</para>
///
/// <para><b>Threads.</b> One lock guards everything here. The socket's thread
/// and the window's thread only ever hold it for a few comparisons. Decoding
/// is done outside it, so viewing can stop, the phone can leave, and its
/// stream can pause or change while a frame is being decoded: when the
/// decoder is done, its picture is shown only if it is still of the current
/// stream, and is dropped otherwise. The decoder is let go when viewing stops
/// (<see cref="H264Decoder.Dispose"/> waits for nobody).</para>
///
/// It also keeps the figures for the Stats readout (<see cref="PhoneStats"/>)
/// and for the bars on the window (<see cref="LinkQuality"/>), since it is
/// where things arrive: while the window watches the link its thread pings
/// the phone every two seconds, and the answer is timed here, on the socket's
/// thread, and not whenever the window gets round to it.
///
/// No WPF here: RemoteDesktopWin.PhoneViewTests compiles this file in.
/// </summary>
internal sealed class PhoneFeed : IDisposable
{
    /// <summary>What this viewer can draw, as <c>codecs</c> in <c>start-view</c> names it.</summary>
    public const string Jpeg = "jpeg", H264 = "h264";

    /// <summary>
    /// The most video that may wait to be decoded: a second's worth of
    /// frames, or this many bytes. Past either the PC is not keeping up, and
    /// showing the phone a second late is worse than starting again from a
    /// keyframe.
    /// </summary>
    public const int MaxWaitingFrames = 30;
    public const int MaxWaitingBytes = 4 * 1024 * 1024;

    /// <summary>
    /// A keyframe that arrives while this many frames still wait lets them
    /// go: it needs none of them, and decoding them would only show the
    /// phone later than it has to be.
    /// </summary>
    public const int SkipToKeyframeAt = 5;

    private readonly object _gate = new();
    private readonly Action<PhonePicture> _draw;
    private readonly Action<PhoneVideoPicture>? _drawVideo;
    private readonly Action<JsonObject> _send;
    // Which connection to the relay this PC is on, and which one the phone
    // was last asked for its screen on. The phone's id means the phone only on
    // that one. The window hears of a drop on its own thread, a moment after
    // it happens; until then this is what keeps an acknowledgement, a request
    // or a ping from going out under the old id on the next connection, where
    // the id may be another device's.
    private readonly Func<int>? _connection;
    private int _viewedOn;
    private readonly Func<long> _nowMs;
    private readonly PhoneVideoStream _stream = new();
    private readonly AckPacer _acks = new();
    private readonly PhoneStats _stats = new();
    // How well the phone answers, for the bars on its window (LinkQuality).
    private readonly LinkQuality _link = new();
    private bool _watched;          // a window watches the link: the phone is pinged

    private string? _phoneId;       // the phone being viewed
    private bool _offered;          // it was offered codecs: this PC has approved it
    private PhonePicture? _waiting; // the newest JPEG not yet decoded
    private bool _closed;

    // Video. Frames wait here in the order they arrived.
    private readonly record struct VideoFrame(byte[] Data, int Offset, int Length, PhoneFrameHeader Header, bool Restart);
    private readonly Queue<VideoFrame> _video = new();
    private long _videoBytes;
    private bool? _canDecode;       // whether this Windows decodes H.264; null until found out
    // The phones video has been given up for, when, and why. JPEG only for
    // each until a window is opened on it GiveUpWearsOffMs or more later.
    private readonly Dictionary<string, (long At, string Why)> _givenUp = new();
    private readonly Action<string, string>? _gaveUp;
    private long? _jpegOnlySaidAt;  // when the phone was last told that only JPEG is taken
    private byte[]? _parameterSets; // the stream's last SPS and PPS, for a keyframe that comes without
    private H264Decoder? _decoder;  // made and used on the feed's thread, let go from any
    private readonly H264PictureHandler _onDecoded;
    private PhoneVideoPicture? _decodedInto;    // the feed's thread only
    private long _decodedTag;                   // the feed's thread only: the number the decoder put on that picture
    private Exception? _convertTrouble;         // the feed's thread only: what went wrong turning a picture into colours
    // The feed's thread only: the headers of the frames handed to the
    // decoder whose pictures have not come out, oldest first. A picture is
    // matched to its frame by the number the decoder gives back with it, not
    // by which frame happened to be going in when it came out.
    private readonly Queue<PhoneFrameHeader> _fed = new();
    // A picture is owed by the decoder: when to ask again for it, and how
    // long was left between the last two askings.
    private long? _pollAt;
    private long _pollStep;
    private ulong? _owedStream;
    // The picture owed is a keyframe's: the frames behind it wait in the
    // queue until it has come or been given up (H264Decoder.OwesKeyframe).
    private bool _holdFrames;

    /// <summary>
    /// Video given up for a phone is offered to it again when a window is
    /// opened on it this long afterwards or later. Long enough that a PC
    /// which cannot decode a phone's video is not made to prove it at every
    /// opening; short enough that one bad spell does not cost the session.
    /// </summary>
    public const long GiveUpWearsOffMs = 10 * 60_000;

    /// <summary>For tests: called with each decoder the feed makes, on the feed's thread.</summary>
    internal Action<H264Decoder>? DecoderMade;

    /// <summary>For tests: called on the feed's thread as a decoded picture's
    /// colours are about to be converted, which is the feed's own work and
    /// not the decoder's.</summary>
    internal Action? Converting;

    /// <summary>For tests: called on the feed's thread when a frame has been
    /// through the decoder and before anything is made of the result, which
    /// is where another thread's doings during the decoding land.</summary>
    internal Action? WhileDecoding;

    /// <summary>Decoded video pictures on their way to the window.</summary>
    public PhoneVideoPictures Video { get; } = new();

    /// <param name="draw">Decodes a JPEG and hands it on to be shown. Called on the feed's own thread.</param>
    /// <param name="send">Sends a message to the phone. Called on the thread
    /// that reads the socket, and on the feed's own.</param>
    /// <param name="nowMs">A steady clock.</param>
    /// <param name="ownThread">False in tests, which call <see cref="Pump"/> where the thread would run.</param>
    /// <param name="drawVideo">Hands a decoded video picture on to be shown:
    /// it is to be published to <see cref="Video"/>, or returned to it.
    /// Called on the feed's own thread. Without it no video is offered.</param>
    /// <param name="canDecodeH264">Whether this Windows decodes H.264. Left
    /// out, the feed's thread finds out as it starts, which takes a moment
    /// and so is kept off the window's thread; a feed with no thread never
    /// finds out and offers none.</param>
    /// <param name="connection">Which connection to the relay this PC is on:
    /// a number that moves on whenever one opens or closes. Nothing is sent to
    /// the phone on any connection but the one it was last asked on. Left out,
    /// everything is sent.</param>
    /// <param name="gaveUp">Told when video is given up for a phone: its peer
    /// id, and why. Called under the feed's lock, on whichever thread found
    /// out, so it must only pass the word on.</param>
    public PhoneFeed(Action<PhonePicture> draw, Action<JsonObject> send, Func<long> nowMs, bool ownThread = true,
        Action<PhoneVideoPicture>? drawVideo = null, bool? canDecodeH264 = null, Action<string, string>? gaveUp = null,
        Func<int>? connection = null)
    {
        _connection = connection;
        _gaveUp = gaveUp;
        _draw = draw;
        _send = send;
        _nowMs = nowMs;
        _drawVideo = drawVideo;
        _onDecoded = OnDecoded;
        _canDecode = drawVideo == null ? false : canDecodeH264 ?? (ownThread ? null : false);
        if (ownThread) new Thread(Run) { IsBackground = true, Name = "phone-feed" }.Start();
    }

    /// <summary>
    /// <c>start-view</c> for a phone. <c>codecs</c> says this viewer draws
    /// type 5 frames and acknowledges them, and is offered only to a phone
    /// this PC has approved: the stream's id is believed on that phone's
    /// word. Every start-view to such a phone carries it, since each one
    /// replaces what the phone was told before. <paramref name="h264"/> is
    /// what <see cref="View"/> answered.
    /// </summary>
    public static JsonObject StartView(string phoneId, bool offerCodecs, bool h264 = false)
    {
        var msg = new JsonObject { ["type"] = "start-view", ["to"] = phoneId };
        if (offerCodecs) msg["codecs"] = h264 ? new JsonArray(H264, Jpeg) : new JsonArray(Jpeg);
        return msg;
    }

    /// <summary>The window is asking this phone for its screen, and has, or
    /// has not, offered it <c>codecs</c>. Called before the start-view goes.</summary>
    /// <returns>Whether the offer is to include video: only to a phone that
    /// is offered codecs at all, on a Windows that can decode it, and not
    /// while video is given up for that phone.</returns>
    public bool View(string phoneId, bool offered)
    {
        lock (_gate)
        {
            // A window has been opened on this phone (and not: the window that
            // is open is asking again).
            bool opened = phoneId != _phoneId;
            // Another phone, or another arrangement with this one: what was announced no longer holds.
            if (opened || offered != _offered) Reset();
            if (opened)
            {
                // Giving up wears off, for this phone and for any that has not been seen since.
                long now = _nowMs();
                foreach (var old in _givenUp.Where(g => now - g.Value.At >= GiveUpWearsOffMs).Select(g => g.Key).ToList())
                    _givenUp.Remove(old);
            }
            _phoneId = phoneId;
            _offered = offered;
            _viewedOn = _connection?.Invoke() ?? 0;
            _stream.OffersH264 = offered && _canDecode == true && !_givenUp.ContainsKey(phoneId);
            return _stream.OffersH264;
        }
    }

    /// <summary>The window on this phone has closed.</summary>
    public void Stop(string phoneId)
    {
        lock (_gate)
        {
            if (phoneId != _phoneId) return;
            Reset();
            _phoneId = null;
            _offered = false;
            _stream.OffersH264 = false;
            // The window watched the link, and it has gone. The next one says
            // so for itself.
            _watched = false;
        }
    }

    /// <summary>
    /// The phone being viewed has left the session, or this PC's connection
    /// has dropped: its id is dead, and its window is waiting for the same
    /// phone to come back under another (see <see cref="DeviceLink"/>).
    /// Everything that hung on the id is over, as when the window closes.
    /// </summary>
    /// <returns>Whether video was given up for that phone, and since when
    /// and why: to be handed to <see cref="Returned"/> if the phone comes
    /// back, so that it is not offered video again before its time. It is
    /// kept here no longer: the id may be another device's next.</returns>
    public (long At, string Why)? Left(string phoneId)
    {
        lock (_gate)
        {
            (long At, string Why)? gaveUp = _givenUp.Remove(phoneId, out var entry) ? entry : null;
            if (phoneId == _phoneId)
            {
                Reset();
                _phoneId = null;
                _offered = false;
                _stream.OffersH264 = false;
            }
            return gaveUp;
        }
    }

    /// <summary>The phone is back under <paramref name="phoneId"/>, with what
    /// <see cref="Left"/> answered for it. Called before <see cref="View"/>.</summary>
    public void Returned(string phoneId, (long At, string Why)? gaveUp)
    {
        lock (_gate)
        {
            if (gaveUp is { } entry) _givenUp[phoneId] = entry;
        }
    }

    /// <summary>This PC's connection has dropped. Every id is dead, and may
    /// be handed to another device when the PC is back, so nothing is
    /// remembered by one.</summary>
    public void IdsDied()
    {
        lock (_gate) _givenUp.Clear();
    }

    /// <summary>Under the lock.</summary>
    private void Reset()
    {
        _stream.Forget();
        _acks.Forget();
        _stats.Reset();
        _link.Reset();
        _jpegOnlySaidAt = null;
        _waiting = null;
        DropVideo();
        // A frame may be in the decoder at this moment, on the feed's thread.
        // That is allowed for: it is finished there and then thrown away.
        _decoder?.Dispose();
        _decoder = null;
    }

    /// <summary>Under the lock: the video that waits, decoded or not, is not to be shown.</summary>
    private void DropVideo()
    {
        _video.Clear();
        _videoBytes = 0;
        _parameterSets = null;
        _pollAt = null;
        _owedStream = null;
        _holdFrames = false;
        Video.Clear();
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A whole number, however the JSON came by it; null for anything else.</summary>
    private static long? Number(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var whole)) return whole;
        if (v.TryGetValue<int>(out var small)) return small;
        return v.TryGetValue<double>(out var real) && Math.Abs(real) < 1e15 ? (long)real : null;
    }

    /// <summary>
    /// A <c>screen-info</c> arrived. Its word about a stream is taken only
    /// from the phone being viewed, and only if this PC has approved that
    /// phone, which is when it was offered <c>codecs</c>. Called on the
    /// thread that reads the socket, before the message goes to the window.
    /// </summary>
    public void OnScreenInfo(JsonNode msg)
    {
        if (msg is not JsonObject info || Text(info["from"]) is not { } from) return;
        var (stream, paused) = PhoneVideoStream.Read(msg);
        lock (_gate)
        {
            if (_phoneId == null || from != _phoneId) return;
            _stats.Size((int)(Number(info["width"]) ?? 0), (int)(Number(info["height"]) ?? 0));
            if (!_offered) return;
            _stats.Announce(Text(info["capture"]), Text(info["codec"]));
            bool another = stream != _stream.Current;
            _stream.Announce(stream, paused);
            // A picture still waiting is of what was announced before.
            if (!_stream.DrawsType1 && _waiting is { Header: null }) _waiting = null;
            // And so is video, of another stream or of one that has been paused.
            if (another) DropVideo();
        }
    }

    /// <summary>
    /// A type 1 or type 5 frame arrived, as <c>[type][payload]</c>. Called on
    /// the thread that reads the socket. A type 5 frame is drawn only if it
    /// carries the id the phone announced, and is acknowledged from here, as
    /// it arrives; a type 1 frame is drawn only while no stream is announced.
    /// </summary>
    public void OnFrame(byte[] data)
    {
        if (data.Length < 2) return;
        JsonObject? ack = null, keyframe = null, jpegOnly = null;
        lock (_gate)
        {
            if (_phoneId == null || _closed) return;
            long now = _nowMs();
            if (data[0] == Crypto.ChVideo)
            {
                if (!_stream.DrawsType1) return;
                _stream.Count(data.Length - 1, now);
                _stats.Arrived(data.Length - 1, null, now);
                _waiting = new PhonePicture(data, 1, data.Length - 1, null, now);
            }
            else if (data[0] == Crypto.ChPhone)
            {
                if (!PhoneFrame.TryParse(data.AsSpan(1), out var header)) return;
                int bytes = data.Length - 1 - PhoneFrame.HeaderSize;
                var picture = new ArraySegment<byte>(data, 1 + PhoneFrame.HeaderSize, bytes);
                // What a video frame is, is read from the frame: the keyframe
                // bit in its header is the phone's word for it.
                byte[]? sets = null;
                VideoKind? kind = header.Format == PhoneFrame.H264 && _stream.OffersH264 && header.Stream == _stream.Current
                    ? LookAtVideo(ref picture, out sets) : null;
                var verdict = _stream.Take(header, bytes, now, kind);
                if (verdict == FrameVerdict.Refuse) return;
                // Kept only from a frame that was taken: not from one played back.
                if (sets != null) _parameterSets = sets;
                _stats.Arrived(bytes, header, now);
                ack = _acks.Received(header.Stream, header.Seq, now)?.Message(_phoneId);
                switch (verdict)
                {
                    case FrameVerdict.Draw:
                        // Every JPEG is a whole picture, so the newest replaces any that is still waiting.
                        _waiting = new PhonePicture(data, 1 + PhoneFrame.HeaderSize, bytes, header, now);
                        break;
                    case FrameVerdict.Decode:
                    case FrameVerdict.Restart:
                        QueueVideo(new VideoFrame(picture.Array!, picture.Offset, picture.Count, header, verdict == FrameVerdict.Restart));
                        break;
                    // Skip: it arrived, and that is all. Frames from before a
                    // break in the chain are still good and stay in the queue.
                }
                keyframe = AskOrGiveUp(now);
                // Video that this PC is not taking, from a phone that was
                // offered JPEG: the start-view that said so was lost, or was
                // overtaken by an earlier one that still offered video. Said
                // again, at most once a second, for as long as it comes.
                if (header.Format == PhoneFrame.H264 && _offered && !_stream.OffersH264 && keyframe == null &&
                    (_jpegOnlySaidAt is not { } said || now - said >= 1000))
                {
                    _jpegOnlySaidAt = now;
                    jpegOnly = StartView(_phoneId, offerCodecs: true, h264: false);
                }
            }
            else return;
            Monitor.Pulse(_gate);
        }
        if (ack != null) Send(ack);
        if (keyframe != null) Send(keyframe);
        if (jpegOnly != null) Send(jpegOnly);
    }

    /// <summary>
    /// Under the lock: what a frame of video holds. The parameter sets it
    /// carries are handed back for keeping, and an IDR picture that comes
    /// without any is given the ones kept, so that it is a keyframe the
    /// decoder can start from. The phone is meant to send the two together;
    /// one that hands on its encoder's parameter sets as a frame of their
    /// own, or sends them only with its first keyframe, is shown all the same.
    /// </summary>
    private VideoKind LookAtVideo(ref ArraySegment<byte> picture, out byte[]? sets)
    {
        var units = H264Decoder.Scan(picture);
        sets = H264Decoder.ParameterSets(picture);
        if ((units & H264Decoder.Units.Slice) == 0)
            return (units & (H264Decoder.Units.Sps | H264Decoder.Units.Pps)) != 0 ? VideoKind.ParameterSets : VideoKind.Ordinary;
        if ((units & H264Decoder.Units.Idr) == 0) return VideoKind.Ordinary;
        if ((units & H264Decoder.Units.Keyframe) == H264Decoder.Units.Keyframe) return VideoKind.Keyframe;
        if (_parameterSets == null) return VideoKind.Ordinary;
        picture = new ArraySegment<byte>(H264Decoder.WithParameterSets(picture, _parameterSets));
        return VideoKind.Keyframe;
    }

    /// <summary>
    /// Under the lock: the message to send about a keyframe, if one is due.
    /// A request for one, at most once a second while one is waited for; or,
    /// when the stream's rules say video is to be given up, the start-view
    /// that asks the phone for JPEG.
    /// </summary>
    private JsonObject? AskOrGiveUp(long now)
    {
        if (_phoneId == null) return null;
        if (_stream.KeyframeRequestDue(now)) return _stream.KeyframeRequest(_phoneId);
        if (!_stream.GivenUp || _givenUp.ContainsKey(_phoneId)) return null;
        return GiveUp(_stream.Unanswered >= PhoneVideoStream.UnansweredToGiveUp
            ? "the phone sent no keyframe when asked" : "the decoder failed");
    }

    /// <summary>Under the lock: H.264 is given up, and the phone is to be told by the start-view this returns.</summary>
    private JsonObject GiveUp(string why)
    {
        _givenUp[_phoneId!] = (_nowMs(), why);
        _jpegOnlySaidAt = _nowMs();
        _stream.OffersH264 = false;
        _video.Clear();
        _videoBytes = 0;
        _pollAt = null;
        _holdFrames = false;
        _decoder?.Dispose();
        _decoder = null;
        Video.Clear();
        // Said where it can be seen: the readout has it too, with the reason.
        try { _gaveUp?.Invoke(_phoneId!, why); }
        catch (Exception ex) { Debug.WriteLine($"Phone feed: {ex.Message}"); }
        return StartView(_phoneId!, offerCodecs: true, h264: false);
    }

    /// <summary>Under the lock.</summary>
    private void QueueVideo(VideoFrame frame)
    {
        if (frame.Restart)
        {
            // Nothing before a keyframe that ends a wait is of any use, and
            // nor is a picture still owed from before it.
            _video.Clear();
            _videoBytes = 0;
            _pollAt = null;
            _holdFrames = false;
        }
        else if (frame.Header.Keyframe && _video.Count >= SkipToKeyframeAt)
        {
            // Behind, and here is a picture that needs none of what waits.
            _video.Clear();
            _videoBytes = 0;
            frame = frame with { Restart = true };
        }
        else if (_video.Count >= MaxWaitingFrames || _videoBytes + frame.Length > MaxWaitingBytes)
        {
            // The PC is not keeping up. This frame goes with the rest: it
            // could only be decoded after them.
            _video.Clear();
            _videoBytes = 0;
            _stream.Overflowed();
            return;
        }
        _video.Enqueue(frame);
        _videoBytes += frame.Length;
    }

    /// <summary>
    /// A <c>diagnostic-pong</c> arrived. Timed here, on the thread that reads
    /// the socket; only the viewed phone's answer to a ping of ours counts.
    /// </summary>
    public void OnPong(JsonNode msg)
    {
        if (msg is not JsonObject pong || Text(pong["from"]) is not { } from) return;
        if (Number(pong["nonce"]) is not { } nonce || Number(pong["hostTimeMs"]) is not { } hostTime) return;
        lock (_gate)
        {
            if (from != _phoneId) return;
            long now = _nowMs();
            _stats.Pong(nonce, hostTime, Number(pong["hostQueueBytes"]) ?? 0, now);
            _link.Answered(nonce, now);
            // Said by a phone that is sending video; one that is not leaves it out.
            _stats.TargetBitrate = Number(pong["bitrate"]) is > 0 and var bitrate ? bitrate : null;
        }
    }

    /// <summary>The window has put a picture on show. <paramref name="header"/>
    /// is the header it came behind, if it had one.</summary>
    public void Drawn(PhoneFrameHeader? header)
    {
        if (header is not { } drawn) return;
        lock (_gate)
            if (_stream.Current == drawn.Stream) _stats.Drawn(drawn, _nowMs());
    }

    /// <summary>
    /// Whether the window on the phone watches the link. While it does, the
    /// phone is pinged every two seconds: its answers are what the bars on
    /// the window go by (<see cref="LookAtLink"/>), and what the readout's
    /// delay is worked out from.
    /// </summary>
    public void WatchLink(bool watched)
    {
        lock (_gate)
        {
            _watched = watched;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>How the link to the phone being viewed is, as its answers to pings say.</summary>
    /// <param name="online">This PC is on the relay.</param>
    /// <param name="phoneHere">The phone is in the session and answering as a viewed phone does.</param>
    /// <param name="quietMs">How long since anything arrived from the relay.</param>
    public LinkLook LookAtLink(bool online, bool phoneHere, long? quietMs) => _link.Look(_nowMs(), online, phoneHere, quietMs);

    /// <summary>The readout's text, as things stand now.</summary>
    public string StatsText()
    {
        lock (_gate)
        {
            NoteVideo();
            return _stats.Text(_nowMs());
        }
    }

    /// <summary>The last minute's figures as text, for the clipboard.</summary>
    public string StatsHistory()
    {
        lock (_gate)
        {
            NoteVideo();
            return _stats.History(_nowMs());
        }
    }

    /// <summary>Under the lock: what the readout says about the video itself.</summary>
    private void NoteVideo()
    {
        _stats.Lost = _stream.Gaps;
        _stats.Video =
            _phoneId != null && _givenUp.TryGetValue(_phoneId, out var gave)
                ? $"H.264 given up for this phone ({gave.Why}). Tried again when its window is opened ten minutes later or more."
            : _stream.WaitingForKeyframe ? $"Waiting for a keyframe · asked {_stream.KeyframesAsked} times"
            : _stream.KeyframesAsked > 0 ? $"Keyframes asked for: {_stream.KeyframesAsked}"
            : null;
    }

    /// <summary>The stream of the phone being viewed, for a test to look at.</summary>
    internal (ulong? Stream, bool DrawsType1, long Gaps) State
    {
        get { lock (_gate) return (_stream.Current, _stream.DrawsType1, _stream.Gaps); }
    }

    /// <summary>The video of the phone being viewed, for a test to look at.</summary>
    internal (bool Offered, bool Waiting, int Queued, int Failures, bool GivenUp, bool Owed) VideoState
    {
        get
        {
            lock (_gate)
                return (_stream.OffersH264, _stream.WaitingForKeyframe, _video.Count, _stream.Failures,
                    _phoneId != null && _givenUp.ContainsKey(_phoneId), _pollAt != null);
        }
    }

    /// <summary>Does what the feed's thread would do now: sends what has
    /// come due and decodes one picture that is waiting. False if there was
    /// nothing to do.</summary>
    internal bool Pump()
    {
        Work work;
        lock (_gate)
            if (!TakeWork(out work)) return false;
        Do(work);
        return true;
    }

    private void Run()
    {
        FindOutAboutH264();
        while (true)
        {
            Work work;
            lock (_gate)
            {
                while (true)
                {
                    if (_closed) return;
                    if (TakeWork(out work)) break;
                    // Asleep until a frame arrives, or until an acknowledgement
                    // that is owed may go, or until the next ping or the next
                    // request for a keyframe is due.
                    long now = _nowMs();
                    long? wait = _acks.DueIn(now);
                    if (_watched && _phoneId != null) wait = Math.Min(wait ?? long.MaxValue, _stats.PingDueIn(now));
                    if (_phoneId != null && _stream.KeyframeRequestDueIn(now) is { } ask) wait = Math.Min(wait ?? long.MaxValue, ask);
                    if (_pollAt is { } poll) wait = Math.Min(wait ?? long.MaxValue, Math.Max(0, poll - now));
                    if (wait is { } ms) Monitor.Wait(_gate, (int)Math.Clamp(ms, 1, 1000));
                    else Monitor.Wait(_gate);
                }
            }
            Do(work);
        }
    }

    /// <summary>
    /// On the feed's thread, once: whether this Windows decodes H.264. If it
    /// does and a window got its start-view out first, the phone is asked
    /// again with video in the offer.
    /// </summary>
    private void FindOutAboutH264()
    {
        bool known;
        lock (_gate) known = _canDecode != null;
        if (known) return;
        bool can = false;
        try { can = H264Decoder.IsAvailable; }
        catch { /* then it cannot */ }
        JsonObject? again = null;
        lock (_gate)
        {
            _canDecode = can;
            if (can && !_closed && _phoneId != null && _offered && !_givenUp.ContainsKey(_phoneId))
            {
                _stream.OffersH264 = true;
                again = StartView(_phoneId, offerCodecs: true, h264: true);
            }
        }
        if (again != null) Send(again);
    }

    private readonly record struct Work(PhonePicture? Picture, VideoFrame? Frame, bool Poll, JsonObject? Ack, JsonObject? Ping, JsonObject? Keyframe);

    /// <summary>Under the lock.</summary>
    private bool TakeWork(out Work work)
    {
        long now = _nowMs();
        var picture = _waiting;
        _waiting = null;
        VideoFrame? frame = null;
        // While a keyframe's picture is owed, the frames behind it wait.
        if (_video.Count > 0 && !_holdFrames)
        {
            frame = _video.Dequeue();
            _videoBytes -= frame.Value.Length;
        }
        // With no frame to decode, a picture the decoder owes is asked for
        // again when its time comes. (A frame going in brings it out anyway.)
        bool poll = frame == null && _pollAt is { } at && now >= at;
        if (poll) _pollAt = null;
        JsonObject? ack = _phoneId != null ? _acks.Due(now)?.Message(_phoneId) : null;
        JsonObject? ping = null;
        if (_watched && _phoneId != null && _stats.PingDueIn(now) == 0)
        {
            // The time is noted as it is handed to the socket, a line from here.
            long nonce = _stats.Ping(now);
            _link.Sent(nonce, now);
            ping = new JsonObject { ["type"] = "diagnostic-ping", ["to"] = _phoneId, ["nonce"] = nonce };
        }
        // Asked again every second for as long as no keyframe has come, and not for ever.
        JsonObject? keyframe = AskOrGiveUp(now);
        work = new Work(picture, frame, poll, ack, ping, keyframe);
        return picture != null || frame != null || poll || ack != null || ping != null || keyframe != null;
    }

    private void Do(Work work)
    {
        if (work.Ping != null) Send(work.Ping);
        if (work.Ack != null) Send(work.Ack);
        if (work.Keyframe != null) Send(work.Keyframe);
        // Nothing here may end the thread: a picture that won't decode is one picture lost.
        try
        {
            if (work.Picture is { } waiting)
            {
                long started = Stopwatch.GetTimestamp();
                _draw(waiting);
                double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                lock (_gate) if (_phoneId != null) _stats.Decoded(ms, _nowMs());
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Phone feed: {ex.Message}");
        }
        if (work.Frame != null || work.Poll) DecodeVideo(work.Frame);
    }

    private void Send(JsonObject message)
    {
        // Not under an id from a connection that is over.
        if (_connection != null && _connection() != Volatile.Read(ref _viewedOn)) return;
        try { _send(message); }
        catch (Exception ex) { Debug.WriteLine($"Phone feed: {ex.Message}"); }
    }

    /// <summary>
    /// The feed's thread, outside the lock: one video frame through the
    /// decoder, its colours converted, and the picture handed on. With no
    /// frame, the decoder is asked again for a picture it owes.
    /// </summary>
    private void DecodeVideo(VideoFrame? next)
    {
        H264Decoder? decoder;
        ulong stream;
        lock (_gate)
        {
            if (_phoneId == null) return;
            if (next is { } queued)
            {
                // Of a stream that ended while it waited its turn.
                if (_stream.Current != queued.Header.Stream) return;
                stream = queued.Header.Stream;
            }
            else
            {
                if (_owedStream is not { } owed || _stream.Current != owed || _decoder == null) return;
                stream = owed;
            }
            decoder = _decoder;
        }
        string failure = "";
        H264Decoded result;
        PhoneVideoPicture? picture = null;
        long tag = 0;
        bool owes = false, owesKeyframe = false;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (decoder == null)
            {
                decoder = H264Decoder.TryCreate(out failure);
                lock (_gate)
                {
                    // Viewing may have stopped while it was being made.
                    if (decoder != null && (_closed || _phoneId == null || _stream.Current != stream))
                    {
                        decoder.Dispose();
                        return;
                    }
                    _decoder = decoder;
                }
                if (decoder != null) DecoderMade?.Invoke(decoder);
            }
            if (decoder == null) result = H264Decoded.Failed;
            else
            {
                _decodedInto = null;
                if (next is { } frame)
                {
                    if (frame.Restart)
                    {
                        decoder.Reset();
                        _fed.Clear();
                    }
                    while (_fed.Count >= 64) _fed.Dequeue();
                    _fed.Enqueue(frame.Header);
                    result = decoder.Decode(frame.Data.AsSpan(frame.Offset, frame.Length), frame.Header.Seq, _onDecoded);
                }
                else result = decoder.Poll(_onDecoded);
                picture = _decodedInto;
                tag = _decodedTag;
                _decodedInto = null;
                owes = decoder.Owes;
                owesKeyframe = decoder.OwesKeyframe;
                if (result == H264Decoded.Failed) failure = decoder.LastFailure;
            }
        }
        catch (Exception ex)
        {
            // Not expected from the decoder; counted like a failure of its own.
            result = H264Decoded.Failed;
            failure = ex.Message;
            picture = _decodedInto;
            tag = _decodedTag;
            _decodedInto = null;
        }
        if (_convertTrouble is { } trouble)
        {
            // The decoder did its part; it was turning the picture into
            // colours that went wrong, here. That picture is lost and the
            // decoder is not blamed: the next frame draws over it.
            _convertTrouble = null;
            Debug.WriteLine($"Phone feed: {trouble.Message}");
            if (picture != null) Video.Return(picture);
            picture = null;
        }
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // Whose picture it is: the frame the decoder says, which is not
        // always the one that was going in when it came out.
        PhoneFrameHeader? header = null;
        if (picture != null)
        {
            while (_fed.Count > 0)
            {
                var fed = _fed.Dequeue();
                if (fed.Seq != (uint)tag) continue;
                header = fed;
                break;
            }
        }
        WhileDecoding?.Invoke();

        JsonObject? keyframe = null, jpegOnly = null;
        bool show = false;
        lock (_gate)
        {
            // While it was in the decoder the stream may have ended, paused
            // or changed, or the window closed. Then this picture is nobody's.
            bool current = !_closed && _phoneId != null && _stream.Current == stream;
            if (current)
            {
                long now = _nowMs();
                switch (result)
                {
                    case H264Decoded.Picture:
                        // The time is the decoder's own only when the picture came with its frame.
                        if (next != null && picture != null) _stats.Decoded(ms, now);
                        show = picture != null && header != null;
                        break;
                    case H264Decoded.NeedsKeyframe:
                    case H264Decoded.Failed:
                        _stream.DecoderLost(failed: result == H264Decoded.Failed);
                        _video.Clear();
                        _videoBytes = 0;
                        owes = false;
                        // Twice, and this PC is not going to decode this: JPEG from here on.
                        if (_stream.Failures >= PhoneVideoStream.FailuresToGiveUp)
                            jpegOnly = GiveUp(failure.Length > 0 ? failure : "the decoder failed");
                        else keyframe = AskOrGiveUp(now);
                        break;
                }
                if (owes && _decoder != null)
                {
                    // A picture is owed. Asked for again soon, and less often the longer it takes.
                    _pollStep = next == null && result == H264Decoded.Pending ? Math.Min(_pollStep * 2, 50) : 2;
                    _pollAt = now + _pollStep;
                    _owedStream = stream;
                    _holdFrames = owesKeyframe;
                }
                else
                {
                    _pollAt = null;
                    _holdFrames = false;
                }
            }
            if (show) picture!.Header = header!.Value;
        }
        if (jpegOnly != null) Send(jpegOnly);
        if (keyframe != null) Send(keyframe);
        if (picture == null) return;
        if (!show || _drawVideo == null) { Video.Return(picture); return; }
        try { _drawVideo(picture); }
        catch (Exception ex)
        {
            Debug.WriteLine($"Phone feed: {ex.Message}");
            Video.Return(picture);
        }
    }

    /// <summary>The decoder's handler: the picture's colours are converted
    /// here, while its memory is still good.</summary>
    private unsafe void OnDecoded(in Nv12Picture decoded)
    {
        // Nothing is thrown through the decoder: what goes wrong here is
        // this class's trouble, noted for DecodeVideo to deal with.
        try
        {
            // Two pictures from one call: one was owed. The newer is the one to show.
            if (_decodedInto != null) Video.Return(_decodedInto);
            _decodedInto = null;
            Converting?.Invoke();
            var picture = Video.Rent(decoded.Width, decoded.Height);
            fixed (byte* target = picture.Bgra) Nv12Converter.ToBgra(decoded, target, picture.Stride);
            _decodedInto = picture;
            _decodedTag = decoded.Tag;
        }
        catch (Exception ex)
        {
            _convertTrouble = ex;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _waiting = null;
            DropVideo();
            _decoder?.Dispose();
            _decoder = null;
            Monitor.PulseAll(_gate);
        }
    }
}
