using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Markup;
using System.Xml.Linq;
using Microsoft.Win32;
using RemoteDesktopWin;

internal static class PrivacyLifecycleTests
{
    internal static void Run()
    {
        // Exercise real host event handlers without connecting to a relay,
        // altering saved settings, covering monitors, or installing input hooks.
        // Use the host's styles without App.OnStartup, which opens the main
        // window. Pumping the dispatcher must not start a second host or use
        // saved settings.
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var markup = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "AppResources.xaml"));
        var resources = new XElement(presentation + "ResourceDictionary",
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            markup.Root!.Element(presentation + "Application.Resources")!.Elements());
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        string storage = Path.Combine(Path.GetTempPath(), "privacy-lifecycle-" + Guid.NewGuid().ToString("N"));
        var auth = new PeerAuth(storage);
        var host = new MainWindow(new AppSettings { AutoConnect = false }, auth, trayIcon: false);
        var ws = Field<WsClient>(host, "_ws");
        // Allow privacy acknowledgements to encrypt normally; no socket or
        // outgoing queue is opened, so the messages stay on this machine.
        typeof(WsClient).GetField("_encKey", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(ws, Crypto.DeriveKeys("privacy-lifecycle-test-key").encKey);
        var privacy = Field<PrivacyOverlayManager>(host, "_privacy");
        var streamer = Field<ScreenStreamer>(host, "_streamer");
        var trusted = Field<HashSet<string>>(auth, "_trustedPeers");
        // What the host would tell the person at this PC is never put on the screen of whoever runs this.
        Toast.Capture = Quiet;
        const string peer = "viewer";
        const string reconnected = "reconnected-viewer";
        try
        {
            // Seed only enabled state: Disable still executes real cleanup if a
            // session-ending path accidentally restores the physical desktop.
            typeof(PrivacyOverlayManager).GetProperty("IsEnabled", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(privacy, true);
            trusted.Add(peer);
            streamer.Regions.AddViewer(peer);

            Json("stop-view", peer);
            ExpectPrivate("viewer closes");
            if (streamer.Regions.IsViewing(peer)) throw new Exception("Closed viewer retained its viewport");
            streamer.Stop();
            ExpectPrivate("stream stops");
            Invoke(host, "DisconnectRow", new MainWindow.DeviceRow { PeerId = peer });
            ExpectPrivate("host disconnects a device");
            Invoke(host, "OnAuthResult", peer, "disconnected");
            ExpectPrivate("peer ends the session");
            Json("peer-left", id: peer);
            ExpectPrivate("privacy-enabling peer leaves and authentication changes");
            Invoke(host, "OnState", "disconnected: network lost");
            ExpectPrivate("relay drops and authentication resets");
            Invoke(host, "OnState", "connecting");
            ExpectPrivate("host reconnects");
            auth.OnPeerJoined(reconnected, "Phone", "android");
            ExpectPrivate("reconnecting peer awaits authentication");
            Invoke(host, "OnAuthResult", reconnected, "revoked");
            ExpectPrivate("approval is revoked");
            Invoke(privacy, "SessionChanged", host, new SessionSwitchEventArgs(SessionSwitchReason.RemoteDisconnect));
            Invoke(privacy, "SessionChanged", host, new SessionSwitchEventArgs(SessionSwitchReason.ConsoleDisconnect));
            // Drain queued session cleanup callbacks before checking privacy.
            host.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            ExpectPrivate("Windows desktop session disconnects");

            Json("privacy-mode", reconnected, enabled: false);
            ExpectPrivate("unapproved peer tries to turn privacy off");
            trusted.Add(reconnected);
            Json("privacy-mode", reconnected, enabled: false);
            if (privacy.IsEnabled) throw new Exception("Approved reconnected peer could not restore the desktop");
            Console.WriteLine("PASS: privacy survives session endings and an approved peer can disable it after reconnect");

            // Never capture the real desktop in these lifecycle tests.
            streamer.Gate = () => false;
            foreach (var end in new Action[] {
                () => Json("stop-view", peer),
                () => Json("peer-left", id: peer),
                () => Invoke(host, "OnState", "disconnected: network lost"),
                () => Invoke(host, "DisconnectRow", new MainWindow.DeviceRow { PeerId = peer }),
                () => Invoke(host, "OnAuthResult", peer, "disconnected"),
                () => Invoke(host, "OnAuthResult", peer, "revoked"),
            })
            {
                trusted.Add(peer);
                Json("start-view", peer, autoUnprivacy: true);
                SeedPrivacy();
                end();
                if (privacy.IsEnabled) throw new Exception("Auto un-privacy did not restore desktop on session ending");
                streamer.Stop();
            }

            trusted.Add(peer);
            Json("start-view", peer, autoUnprivacy: true);
            SeedPrivacy();
            Json("stop-view", "unapproved");
            ExpectPrivate("unapproved peer sends stop-view");
            // The latest start-view policy replaces any previous opt-in.
            Json("start-view", peer, autoUnprivacy: false);
            Json("stop-view", peer);
            ExpectPrivate("auto un-privacy is turned off");
            Json("start-view", "unapproved", autoUnprivacy: true);
            Invoke(host, "OnState", "disconnected: network lost");
            ExpectPrivate("unapproved peer tries to register auto un-privacy");
            Console.WriteLine("PASS: opted-in viewers restore privacy on close, disconnect, revocation and relay loss");

            // Clipboard requests follow the input rules: no answer at all for
            // unapproved peers, and every request, even a plain copy to this
            // PC, needs the control switch. Only refusals run here; a real copy
            // would press keys on this desktop.
            var sent = new List<JsonObject>();
            typeof(MainWindow).GetField("_clip", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(host, new ClipboardService(sent.Add,
                    p => host.AllowStreamCheck.IsChecked == true && auth.IsTrusted(p),
                    () => host.AllowFilesCheck.IsChecked == true));
            Invoke(host, "OnJson", new JsonObject { ["type"] = "clip-get", ["from"] = "unapproved", ["reqId"] = "1" });
            Invoke(host, "OnJson", new JsonObject { ["type"] = "clip-set", ["from"] = "unapproved", ["reqId"] = "2", ["text"] = "x" });
            if (sent.Count != 0) throw new Exception("An unapproved peer got a clipboard answer");
            // Keep the switch below out of the saved settings.
            typeof(MainWindow).GetField("_settingsInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(host, false);
            host.AllowStreamCheck.IsChecked = false;
            trusted.Add(peer);
            Invoke(host, "OnJson", new JsonObject { ["type"] = "clip-get", ["from"] = peer, ["reqId"] = "3" });
            Invoke(host, "OnJson", new JsonObject
                { ["type"] = "clip-set", ["from"] = peer, ["reqId"] = "4", ["text"] = "x", ["paste"] = true });
            Invoke(host, "OnJson", new JsonObject
                { ["type"] = "clip-set", ["from"] = peer, ["reqId"] = "5", ["text"] = "x" });
            if (sent.Count != 3 ||
                sent[0]["type"]?.GetValue<string>() != "clip-get-result" || sent[0]["reqId"]?.GetValue<string>() != "3" ||
                sent[1]["type"]?.GetValue<string>() != "clip-set-result" || sent[1]["reqId"]?.GetValue<string>() != "4" ||
                sent[2]["type"]?.GetValue<string>() != "clip-set-result" || sent[2]["reqId"]?.GetValue<string>() != "5" ||
                sent.Any(m => m["error"]?.GetValue<string>() != ClipboardService.ControlOffError))
                throw new Exception("Clipboard requests went through with remote control turned off");
            // A malformed message is dropped, not rethrown into the socket loop.
            Invoke(host, "OnJson", new JsonObject { ["type"] = 5, ["from"] = peer });
            Console.WriteLine("PASS: clipboard requests need an approved peer and the control switch, and bad messages are dropped");

            // Messages as they come off the socket, on a thread that is not
            // the window's. None of these may get out as an exception: the
            // receive loop would end, and the PC would drop off the relay
            // each time any device in the session sent one.
            // The control switch stays off, so the clip-get at the end is refused and presses no keys.
            sent.Clear();
            // Three of them do throw where the socket client handles them,
            // shown by leaving out the guard it has round that. If one stops
            // doing so, it proves nothing below and another has to be found.
            foreach (var bad in new object[] { "{", "{\"type\":\"enc\",\"d\":\"not base64!\"}", Sealed("not json", "unapproved") })
                if (!ThrowsWhereItIsHandled(bad, binary: false))
                    throw new Exception("A message meant to make the socket client throw no longer does");
            foreach (var text in new[]
            {
                "null", "5", "[1]", "\"x\"", "{", "", "{\"type\":5}", "{\"type\":[\"welcome\"]}", "{\"type\":\"enc\"}",
                "{\"type\":\"enc\",\"d\":5}", "{\"type\":\"enc\",\"d\":\"not base64!\"}", "{\"type\":\"enc\",\"d\":\"AAAA\"}",
                "{\"type\":\"enc\",\"d\":\"AAAA\",\"from\":7}",
            })
                OffSocket(text, binary: false);
            // Encrypted with the session key, as an unapproved device in the session can, and still no message.
            foreach (var inner in new[] { "null", "[1]", "7", "not json", "{\"type\":5}", "{\"type\":{\"a\":1}}", "{\"type\":\"screen-info\",\"stream\":5}",
                         "{\"type\":\"fs-begin\",\"xferId\":\"x\"}", "{\"type\":\"peer-joined\"}", "{\"type\":\"screen-info\",\"width\":\"wide\"}" })
                OffSocket(Sealed(inner, "unapproved"), binary: false);
            foreach (var frame in new[] { Array.Empty<byte>(), new byte[] { 1 }, new byte[] { 2, 0, 0 }, new byte[] { 5, 1, 2, 3 }, new byte[40],
                         Frame(2, new byte[2]), Frame(3, new byte[3]), Frame(5, new byte[5]), Frame(1, new byte[4]) })
                OffSocket(frame, binary: true);
            // The same for whatever goes wrong further on, in a window that
            // is listening, with a message or with a picture.
            int choked = 0;
            Action<JsonNode> chokeOnMessage = _ => { Interlocked.Increment(ref choked); throw new InvalidOperationException("A window choked on a message"); };
            Action<byte[]> chokeOnFrame = _ => { Interlocked.Increment(ref choked); throw new InvalidOperationException("A window choked on a frame"); };
            ws.JsonReceived += chokeOnMessage;
            ws.BinaryReceived += chokeOnFrame;
            try
            {
                OffSocket(Sealed("{\"type\":\"something-new\"}", "unapproved"), binary: false);
                OffSocket(Frame(1, new byte[4]), binary: true);
            }
            finally
            {
                ws.JsonReceived -= chokeOnMessage;
                ws.BinaryReceived -= chokeOnFrame;
            }
            if (choked != 2) throw new Exception("The message and the frame did not reach the listener that was to choke on them");
            // None of all that was answered, and the next good one is still heard.
            OffSocket(Sealed("{\"type\":\"clip-get\",\"reqId\":\"6\"}", peer), binary: false);
            if (sent.Count != 1 || sent[0]["reqId"]?.GetValue<string>() != "6")
                throw new Exception("A message that makes no sense stopped the ones after it");
            Console.WriteLine("PASS: a message that makes no sense is skipped on the socket's thread, and the next one is heard");

            // A device's message that is not encrypted is not heard, though
            // the relay names an approved device as its sender: without this
            // the session key would not be needed to be answered.
            sent.Clear();
            OffSocket("{\"type\":\"clip-get\",\"reqId\":\"7\",\"from\":\"" + peer + "\"}", binary: false);
            if (sent.Count != 0) throw new Exception("A message that was not encrypted was answered");
            // The sender is who the relay says, whatever the message itself claims.
            OffSocket(Sealed("{\"type\":\"clip-get\",\"reqId\":\"8\",\"from\":\"" + peer + "\"}", "unapproved"), binary: false);
            if (sent.Count != 0) throw new Exception("A device was taken for the one it said it was");
            // A device posing as the relay, encrypted or not, to have a viewer dropped.
            streamer.Regions.AddViewer(peer);
            OffSocket("{\"type\":\"peer-left\",\"id\":\"" + peer + "\",\"from\":\"unapproved\"}", binary: false);
            OffSocket(Sealed("{\"type\":\"peer-left\",\"id\":\"" + peer + "\"}", "unapproved"), binary: false);
            OffSocket(Sealed("{\"type\":\"welcome\",\"id\":\"9\",\"peers\":[]}", "unapproved"), binary: false);
            if (!streamer.Regions.IsViewing(peer)) throw new Exception("A device posing as the relay had a viewer dropped");
            // The relay's own word, which has no sender.
            OffSocket("{\"type\":\"peer-left\",\"id\":\"" + peer + "\"}", binary: false);
            if (streamer.Regions.IsViewing(peer)) throw new Exception("The relay's own peer-left was not heard");
            Console.WriteLine("PASS: only an encrypted message is a device's, and only the relay says who is in the session");

            // A phone's pictures, all the way: off the socket on one thread,
            // through the feed, decoded on its thread, shown by the window.
            // The window is never put on screen. What it sends is kept in a
            // queue of the socket client's own kind, to be read back.
            const string phone = "phone-7";
            trusted.Add(phone);
            var outbox = Activator.CreateInstance(typeof(Queue<>).MakeGenericType(
                typeof(WsClient).GetNestedType("OutFrame", BindingFlags.NonPublic)!))!;
            typeof(WsClient).GetField("_reliable", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ws, outbox);
            // A viewer pings the device it views every two seconds, for the
            // bars on its window. Those are left out unless asked for: what
            // is checked here is everything else a window sends. The last one
            // is kept, to be answered.
            JsonObject? lastPing = null;
            List<JsonObject> Outgoing(bool pings = false)
            {
                var list = new List<JsonObject>();
                lock (Field<object>(ws, "_outLock"))
                {
                    foreach (var frame in (System.Collections.IEnumerable)outbox)
                    {
                        var envelope = JsonNode.Parse((byte[])frame.GetType().GetField("Data")!.GetValue(frame)!)!;
                        var inner = Crypto.Decrypt(Field<byte[]>(ws, "_encKey"), Convert.FromBase64String(envelope["d"]!.GetValue<string>()), Crypto.ChJson)!;
                        var msg = JsonNode.Parse(inner)!.AsObject();
                        bool ping = msg["type"]?.GetValue<string>() == "diagnostic-ping";
                        if (ping) lastPing = msg;
                        if (pings || !ping) list.Add(msg);
                    }
                    outbox.GetType().GetMethod("Clear")!.Invoke(outbox, null);
                }
                return list;
            }
            // What this PC says about itself to a viewer's Stats that asks.
            // It is answered on the socket's thread, and the window's thread
            // is given nothing to do here: the answer is wanted most when
            // that thread has fallen behind and answers nothing else.
            void AskForReport(string from, string reqId)
            {
                var asked = Task.Run(() => ws.Dispatch(Sealed("{\"type\":\"diagnostic-report-get\",\"reqId\":\"" + reqId + "\"}", from), false));
                if (!asked.Wait(TimeSpan.FromSeconds(10))) throw new Exception("Asking the PC for its report never returned");
            }
            Invoke(host, "PublishApproved");
            Outgoing();
            AskForReport(phone, "r1");
            var reports = Outgoing();
            if (reports.Count != 1 || reports[0]["type"]?.GetValue<string>() != "diagnostic-report" ||
                reports[0]["to"]?.GetValue<string>() != phone || reports[0]["reqId"]?.GetValue<string>() != "r1" ||
                reports[0]["report"]?.GetValue<string>() is not { } account ||
                !account.StartsWith("Remote Desktop ") || !account.Contains("\nWindow: ") || !account.Contains("\nStream: "))
                throw new Exception("An approved device was not sent the PC's report: " + string.Join(" ", reports.Select(r => r.ToJsonString())));
            AskForReport("unapproved", "r2");
            if (Outgoing().Count != 0) throw new Exception("A device that is not approved was sent the PC's report");
            // On the next connection that id may be some other device's, and
            // the window, working through the last one's messages, still has
            // it down as approved.
            var generation = typeof(WsClient).GetField("_generation", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int reportConnection = (int)generation.GetValue(ws)!;
            generation.SetValue(ws, reportConnection + 2);
            AskForReport(phone, "r3");
            if (Outgoing().Count != 0) throw new Exception("An id approved on an earlier connection was sent the PC's report on the next");
            generation.SetValue(ws, reportConnection);
            Console.WriteLine("PASS: the PC's report goes to an approved device, from the socket's thread, and only on the connection it was approved on");

            // Whether this Windows decodes H.264 is found out on the feed's
            // thread as the app starts, and decides what a phone is offered.
            var feed = Field<PhoneFeed>(host, "_phoneFeed");
            for (int i = 0; i < 500 && typeof(PhoneFeed).GetField("_canDecode", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feed) == null; i++)
                Pump(20);
            bool video = H264Decoder.IsAvailable;
            // No decoder is one thing; a decoder that is there and could not be set up is a fault.
            if (!video && !H264Decoder.IsNotInstalled)
                throw new Exception("Windows has an H.264 decoder and it could not be set up: " + H264Decoder.WhyNotAvailable);
            string codecs = video ? "[\"h264\",\"jpeg\"]" : "[\"jpeg\"]";
            var view = new PhoneViewWindow(ws, phone, "Test phone", feed, auth.IsTrusted);
            typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, view);
            try
            {
                var screen = (System.Windows.Controls.Image)view.FindName("ScreenImage");
                var asked = Outgoing();
                if (asked.Count == 0 || asked[0].ToJsonString() != "{\"type\":\"start-view\",\"to\":\"phone-7\",\"codecs\":" + codecs + "}")
                    throw new Exception("The phone window did not offer codecs to an approved phone: " + (asked.Count > 0 ? asked[0].ToJsonString() : "nothing"));
                byte[] jpeg;
                using (var bitmap = new System.Drawing.Bitmap(8, 16))
                using (var bytes = new MemoryStream())
                {
                    bitmap.Save(bytes, System.Drawing.Imaging.ImageFormat.Jpeg);
                    jpeg = bytes.ToArray();
                }
                byte[] Type5(uint seq, uint captureMs) => Frame(Crypto.ChPhone, PhoneFrame.Build(
                    new PhoneFrameHeader(0xaa, seq, true, PhoneFrame.Jpeg, false, false, 8, 16, captureMs), jpeg));
                void Until(Func<bool> done, string what)
                {
                    for (int i = 0; i < 100 && !done(); i++) Pump(20);
                    if (!done()) throw new Exception(what);
                }

                // The stream is named, and its first frame is right behind.
                OffSocket(Sealed("{\"type\":\"screen-info\",\"width\":8,\"height\":16,\"typing\":true," +
                    "\"stream\":\"00000000000000aa\",\"codec\":\"jpeg\",\"capture\":\"accessibility\"}", phone), binary: false);
                OffSocket(Type5(0, 0), binary: true);
                Until(() => screen.Source != null, "A type 5 frame that followed its announcement was not shown");
                if (screen.Source is not System.Windows.Media.Imaging.BitmapSource { PixelWidth: 8, PixelHeight: 16 })
                    throw new Exception("The picture shown is not the one that was sent");
                var acks = Outgoing();
                if (acks.Count != 1 || acks[0].ToJsonString() != "{\"type\":\"frame-ack\",\"to\":\"phone-7\",\"stream\":\"00000000000000aa\",\"seq\":0}")
                    throw new Exception("The frame was not acknowledged");
                // A bare JPEG, which names no sender, is not drawn beside a stream.
                var shown = screen.Source;
                OffSocket(Frame(Crypto.ChVideo, jpeg), binary: true);
                Pump(200);
                if (!ReferenceEquals(shown, screen.Source)) throw new Exception("A type 1 frame was drawn while a stream was announced");
                Console.WriteLine("PASS: a phone's type 5 frame goes from the socket to its window, and is acknowledged");

                // The readout: the window pings the phone for its bars, and the
                // answer and the next picture give a delay.
                var readout = (System.Windows.Controls.TextBlock)view.FindName("StatsText");
                view.ToggleStats();
                Outgoing();
                JsonObject? ping = lastPing;
                Until(() => (ping ??= Outgoing(pings: true).LastOrDefault(m => m["type"]?.GetValue<string>() == "diagnostic-ping")) != null,
                    "The window did not ping the phone");
                // The phone's clock reads a million, and its next picture was captured 40 ms before that.
                OffSocket(Sealed("{\"type\":\"diagnostic-pong\",\"nonce\":" + ping!["nonce"]!.GetValue<long>() +
                    ",\"hostTimeMs\":1000000,\"hostQueueBytes\":2048,\"codec\":\"jpeg\",\"capture\":\"accessibility\",\"fps\":2}", phone), binary: false);
                OffSocket(Type5(1, 999_960), binary: true);
                Until(() => !ReferenceEquals(shown, screen.Source), "The second frame was not shown");
                Until(() => System.Text.RegularExpressions.Regex.IsMatch(readout.Text, @"Delay \d+ ms · average \d+ · worst \d+ \(± \d+ ms\)"),
                    "The readout shows no delay: " + readout.Text);
                if (!readout.Text.StartsWith("Accessibility viewing · JPEG · 8 × 16") || !readout.Text.Contains("phone's queue 2.0 KB") ||
                    !readout.Text.EndsWith("Frames lost: 0"))
                    throw new Exception("The readout is not what was measured: " + readout.Text);
                string? copied = null;
                if (view.CopyStats(text => copied = text) != "Copied the last minute of figures." ||
                    copied == null || !copied.StartsWith("Remote Desktop phone viewer, the last") || !copied.Contains("Accessibility viewing · JPEG · 8 × 16"))
                    throw new Exception("Copying the figures gave: " + copied);
                // The bars over the picture go by the same answer, and are shown
                // only if it was not good. (How fast it came depends on when the
                // ping went, so only that it counted.)
                var bars = (LinkBars)view.FindName("LinkBarsIcon");
                var overlay = (System.Windows.Controls.Border)view.FindName("LinkOverlay");
                Until(() => bars.Level is LinkLevel.Good or LinkLevel.Slow or LinkLevel.Poor,
                    "The bars did not go by the phone's answer");
                if ((overlay.Visibility == Visibility.Visible) != LinkQuality.Shown(bars.Level))
                    throw new Exception($"The bars over the phone's picture were {overlay.Visibility} at {bars.Level}");
                view.ToggleStats();
                Console.WriteLine("PASS: the window pings the phone, and the readout shows the delay of the pictures that are drawn");

                // Every start-view the window sends says what it can draw, the
                // later ones too: the phone takes the latest as the whole of it.
                List<string> StartViews() => Outgoing().Where(m => m["type"]?.GetValue<string>() == "start-view")
                    .Select(m => m.ToJsonString()).ToList();
                string offer = "{\"type\":\"start-view\",\"to\":\"phone-7\",\"codecs\":" + codecs + "}";
                const string plain = "{\"type\":\"start-view\",\"to\":\"phone-7\"}";
                Outgoing();
                view.ResendStartView();
                if (!StartViews().SequenceEqual(new[] { offer }))
                    throw new Exception("Asking for the stream again took back the offer of type 5 frames");
                // Nothing about the phone's approval has changed, so it is not asked again.
                view.TrustChanged();
                if (StartViews().Count != 0) throw new Exception("The phone was asked again though its approval had not changed");
                // This PC stops approving the phone: it is asked again, as a phone that is not approved is.
                trusted.Remove(phone);
                view.TrustChanged();
                if (!StartViews().SequenceEqual(new[] { plain }))
                    throw new Exception("A phone that is no longer approved was not asked again without the offer");
                view.ResendStartView();
                if (!StartViews().SequenceEqual(new[] { plain }))
                    throw new Exception("A phone that is not approved was offered type 5 frames when asked again");
                trusted.Add(phone);
                view.TrustChanged();
                if (!StartViews().SequenceEqual(new[] { offer }))
                    throw new Exception("A phone that is approved again was not offered type 5 frames");
                Console.WriteLine("PASS: each start-view from the phone window says what it can draw, and a change of approval asks again");

                // Video, all the way: an H.264 stream made here by the app's own
                // encoder from a drawn picture, off the socket, through the
                // feed and the decoder on the feed's thread, into the window.
                // The pictures are greys, which every colour standard reads alike.
                var encoded = video ? VideoOf(96, 160, System.Drawing.Color.FromArgb(40, 40, 40)) : null;
                var encodedAgain = video ? VideoOf(96, 160, System.Drawing.Color.FromArgb(220, 220, 220)) : null;
                var encodedTurned = video ? VideoOf(160, 96, System.Drawing.Color.FromArgb(128, 128, 128)) : null;
                if (encoded == null || encodedAgain == null || encodedTurned == null)
                {
                    if (video && H264Encoder.AnyRegistered())
                        throw new Exception("Windows lists an H.264 encoder and H264Encoder could not make a stream with one");
                    Console.WriteLine("SKIP: no H.264 decoder or encoder in this Windows, so video was not put through the phone window");
                }
                else
                {
                    byte[] Video(ulong stream, uint seq, List<byte[]> units, int unit, int w = 96, int h = 160) => Frame(Crypto.ChPhone, PhoneFrame.Build(
                        new PhoneFrameHeader(stream, seq, unit == 0, PhoneFrame.H264, false, false, w, h, 0), units[unit]));
                    (int r, int g, int b) Middle()
                    {
                        var source = (System.Windows.Media.Imaging.BitmapSource)screen.Source;
                        var pixel = new byte[4];
                        source.CopyPixels(new Int32Rect(source.PixelWidth / 2, source.PixelHeight / 2, 1, 1), pixel, 4, 0);
                        return (pixel[2], pixel[1], pixel[0]);
                    }
                    bool Near((int r, int g, int b) colour, int r, int g, int b) =>
                        Math.Abs(colour.r - r) <= 12 && Math.Abs(colour.g - g) <= 12 && Math.Abs(colour.b - b) <= 12;
                    List<JsonObject> Of(List<JsonObject> messages, string type) => messages.Where(m => m["type"]?.GetValue<string>() == type).ToList();
                    string VideoInfo(string stream) => "{\"type\":\"screen-info\",\"width\":96,\"height\":160,\"typing\":true," +
                        "\"stream\":\"" + stream + "\",\"codec\":\"h264\",\"capture\":\"screen-share\"}";

                    // The window offers video again now that it is approved; the stream is named, and its keyframe is right behind.
                    Outgoing();
                    OffSocket(Sealed(VideoInfo("00000000000000bb"), phone), binary: false);
                    OffSocket(Video(0xbb, 0, encoded, 0), binary: true);
                    Until(() => screen.Source is System.Windows.Media.Imaging.WriteableBitmap, "A video keyframe that followed its announcement was not shown");
                    if (screen.Source is not System.Windows.Media.Imaging.WriteableBitmap { PixelWidth: 96, PixelHeight: 160 })
                        throw new Exception("The video picture shown is not the size that was sent");
                    Until(() => Near(Middle(), 40, 40, 40), "The video picture shown is not the dark one that was sent: " + Middle());
                    var videoBitmap = screen.Source;
                    OffSocket(Video(0xbb, 1, encoded, 1), binary: true);
                    OffSocket(Video(0xbb, 2, encoded, 2), binary: true);
                    Pump(200);
                    if (!ReferenceEquals(videoBitmap, screen.Source)) throw new Exception("Later video frames are not drawn into the bitmap that is already on show");
                    var videoSent = Outgoing();
                    var acked = Of(videoSent, "frame-ack");
                    if (acked.Count == 0 || acked[^1]["seq"]!.GetValue<long>() != 2 || acked[^1]["stream"]!.GetValue<string>() != "00000000000000bb")
                        throw new Exception("The video frames were not acknowledged up to the last");
                    if (Of(videoSent, "request-keyframe").Count != 0) throw new Exception("A keyframe was asked of a healthy stream");
                    view.ToggleStats();
                    Until(() => readout.Text.StartsWith("Smooth sharing · H264 · 96 × 160") && readout.Text.Contains("Decode "),
                        "The readout does not name the codec and the decoding time: " + readout.Text);
                    view.ToggleStats();

                    // A frame is lost: the next is not drawn, a keyframe is asked for, and the one that comes is drawn.
                    Outgoing();
                    OffSocket(Video(0xbb, 4, encoded, 4), binary: true);
                    Pump(100);
                    var request = Of(Outgoing(), "request-keyframe");
                    if (request.Count != 1 || request[0].ToJsonString() != "{\"type\":\"request-keyframe\",\"to\":\"phone-7\",\"stream\":\"00000000000000bb\"}")
                        throw new Exception("A lost video frame was not answered with a request for a keyframe");
                    if (!Near(Middle(), 40, 40, 40)) throw new Exception("Something was drawn from a frame that leaned on a lost one");
                    OffSocket(Video(0xbb, 5, encodedAgain, 0), binary: true);
                    Until(() => Near(Middle(), 220, 220, 220), "The keyframe that was asked for was not shown: " + Middle());

                    // The phone is turned: the same stream at another size.
                    OffSocket(Video(0xbb, 6, encodedTurned, 0, 160, 96), binary: true);
                    Until(() => screen.Source is System.Windows.Media.Imaging.WriteableBitmap { PixelWidth: 160, PixelHeight: 96 } && Near(Middle(), 128, 128, 128),
                        "A turned phone's video was not shown at its new size");

                    // A pause: what arrives is nobody's. Then a JPEG stream, as after the decoder was given up.
                    OffSocket(Sealed("{\"type\":\"screen-info\",\"width\":96,\"height\":160,\"typing\":true,\"paused\":true}", phone), binary: false);
                    var turnedBitmap = screen.Source;
                    OffSocket(Video(0xbb, 7, encoded, 0), binary: true);
                    Pump(200);
                    if (!ReferenceEquals(turnedBitmap, screen.Source) || !Near(Middle(), 128, 128, 128)) throw new Exception("A video frame was drawn while the phone had paused");
                    OffSocket(Sealed("{\"type\":\"screen-info\",\"width\":8,\"height\":16,\"typing\":true," +
                        "\"stream\":\"00000000000000cc\",\"codec\":\"jpeg\",\"capture\":\"accessibility\"}", phone), binary: false);
                    OffSocket(Frame(Crypto.ChPhone, PhoneFrame.Build(new PhoneFrameHeader(0xcc, 0, true, PhoneFrame.Jpeg, false, false, 8, 16, 0), jpeg)), binary: true);
                    Until(() => screen.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 8, PixelHeight: 16 }, "A JPEG stream after video was not shown");

                    // And video again, with the window closing while frames are still being decoded.
                    var closing = new PhoneViewWindow(ws, phone, "Test phone", feed, auth.IsTrusted);
                    typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, closing);
                    OffSocket(Sealed(VideoInfo("00000000000000dd"), phone), binary: false);
                    for (int i = 0; i < encoded.Count; i++)
                    {
                        byte[] frame = Video(0xdd, (uint)i, encoded, i);
                        Task.Run(() => ws.Dispatch(frame, true)).Wait();
                    }
                    closing.Close();
                    typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, view);
                    Pump(300);
                    if (feed.Video.Take() != null) throw new Exception("A picture was left waiting for a window that had closed");
                    // The first window is still there and asks again; the phone answers with a new stream.
                    view.ResendStartView();
                    OffSocket(Sealed(VideoInfo("00000000000000ee"), phone), binary: false);
                    OffSocket(Video(0xee, 0, encodedAgain, 0), binary: true);
                    Until(() => screen.Source is System.Windows.Media.Imaging.WriteableBitmap { PixelWidth: 96 } && Near(Middle(), 220, 220, 220),
                        "After a window closed in the middle of a stream, the next stream was not shown");
                    Outgoing();
                    Console.WriteLine("PASS: a phone's video goes from the socket through the decoder to its window, through a lost frame, a turn, a pause and a closing window");
                }

                // Smooth video: the row is there only for a phone that says it
                // can be asked, and only an approved phone is believed. What
                // the person would be told is taken here, not put on the screen.
                var told = new List<string>();
                Toast.Capture = told.Add;
                try
                {
                    var row = (System.Windows.Controls.Button)view.FindName("SmoothButton");
                    var tick = (System.Windows.Controls.TextBlock)view.FindName("SmoothTick");
                    string Info(string smooth) => "{\"type\":\"screen-info\",\"width\":8,\"height\":16,\"typing\":true," +
                        "\"capture\":\"accessibility\",\"smooth\":\"" + smooth + "\"}";
                    string Status(string rest) => "{\"type\":\"smooth-status\"," + rest + "}";
                    void Click() => row.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    List<string> Asked() => Outgoing().Select(m => m.ToJsonString()).Where(m => m.Contains("smooth")).ToList();

                    if (row.Visibility == Visibility.Visible) throw new Exception("Smooth video was offered before the phone said it could be asked");
                    trusted.Remove(phone);
                    OffSocket(Sealed(Info("available"), phone), binary: false);
                    if (row.Visibility == Visibility.Visible) throw new Exception("A phone this PC has not approved put a row in the menu");
                    trusted.Add(phone);
                    OffSocket(Sealed(Info("available"), phone), binary: false);
                    if (row.Visibility != Visibility.Visible || !row.IsEnabled || tick.Visibility == Visibility.Visible)
                        throw new Exception("Smooth video was not offered, unticked, for a phone that says it is available");

                    Outgoing();
                    Click();
                    if (!Asked().SequenceEqual(new[] { "{\"type\":\"request-smooth\",\"to\":\"phone-7\"}" }))
                        throw new Exception("Choosing Smooth video did not ask the phone to start");
                    // Another device's word about it is not the phone's.
                    OffSocket(Sealed(Status("\"state\":\"started\""), "unapproved"), binary: false);
                    if (told.Count != 0 || tick.Visibility == Visibility.Visible) throw new Exception("A smooth-status from another device was believed");
                    // Nor is the phone's own word, while this PC does not approve it. (The
                    // check above never got this far: it is turned away for not being the phone.)
                    trusted.Remove(phone);
                    OffSocket(Sealed(Status("\"state\":\"started\""), phone), binary: false);
                    trusted.Add(phone);
                    if (told.Count != 0 || tick.Visibility == Visibility.Visible)
                        throw new Exception("A smooth-status from a phone this PC has not approved was believed");
                    // A state from some later app says nothing to this one, and is not
                    // the answer: the phone is still waited for, to be reported if it says no more.
                    var waiting = Field<System.Windows.Threading.DispatcherTimer>(view, "_smoothTimer");
                    if (!waiting.IsEnabled) throw new Exception("Asking the phone did not start the wait for its answer");
                    OffSocket(Sealed(Status("\"state\":\"later\""), phone), binary: false);
                    if (told.Count != 0 || !waiting.IsEnabled)
                        throw new Exception("A state this PC does not know ended the wait for the phone's answer");
                    OffSocket(Sealed(Status("\"state\":\"prompting\""), phone), binary: false);
                    if (!told.SequenceEqual(new[] { SmoothVideo.PromptText })) throw new Exception("The person was not told the phone is asking");
                    if (waiting.IsEnabled) throw new Exception("The phone answered and was still being waited for");
                    OffSocket(Sealed(Status("\"state\":\"started\""), phone), binary: false);
                    if (tick.Visibility != Visibility.Visible || told[^1] != "Smooth video is on.")
                        throw new Exception("Smooth video was not ticked when the phone said it started");

                    Click();
                    if (!Asked().SequenceEqual(new[] { "{\"type\":\"stop-smooth\",\"to\":\"phone-7\"}" }))
                        throw new Exception("Choosing the ticked row did not ask the phone to stop");
                    OffSocket(Sealed(Status("\"state\":\"ended\",\"reason\":\"Smooth video was stopped from Test PC.\""), phone), binary: false);
                    if (tick.Visibility == Visibility.Visible || told[^1] != "Smooth video was stopped from Test PC.")
                        throw new Exception("The end of smooth video, and why, was not shown");

                    OffSocket(Sealed(Info("unavailable"), phone), binary: false);
                    if (row.Visibility != Visibility.Visible || row.IsEnabled) throw new Exception("An unavailable Smooth video row was not greyed");
                    Click();
                    if (Asked().Count != 0) throw new Exception("A greyed row asked the phone anyway");
                    Console.WriteLine("PASS: the Smooth video row follows what an approved phone says, asks it to start and stop, and says what came of it");
                }
                finally
                {
                    Toast.Capture = Quiet;
                }

                // Copy to this PC: offered only by a phone that says it can
                // copy, asked once at a time, and ended only by the phone's
                // own answer to that ask. An answer with text isn't tried
                // here: it would replace the clipboard of whoever runs this.
                var copySaid = new List<string>();
                Toast.Capture = copySaid.Add;
                try
                {
                    var copyRow = (System.Windows.Controls.Button)view.FindName("CopyButton");
                    void CopyClick() => copyRow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    List<JsonObject> Gets() => Outgoing().Where(m => m["type"]?.GetValue<string>() == "clip-get").ToList();
                    string Answer(string reqId, string error) =>
                        "{\"type\":\"clip-get-result\",\"reqId\":\"" + reqId + "\",\"fresh\":true,\"error\":\"" + error + "\"}";

                    Outgoing();
                    CopyClick();
                    if (copyRow.Visibility == Visibility.Visible || Gets().Count != 0)
                        throw new Exception("Copy to this PC was offered before the phone said it could copy");
                    OffSocket(Sealed("{\"type\":\"phone-state\",\"volume\":7,\"volumeMax\":15,\"muted\":false,\"rotation\":\"auto\"," +
                        "\"can\":[\"volume\",\"copy\"]}", phone), binary: false);
                    Until(() => copyRow.Visibility == Visibility.Visible, "Copy to this PC was not offered by a phone that says it can copy");

                    CopyClick();
                    var gets = Gets();
                    if (gets.Count != 1 || gets[0]["to"]?.GetValue<string>() != phone || ClipboardService.Str(gets[0]["reqId"]) is not { } reqId)
                        throw new Exception("Copy to this PC did not ask the phone: " + string.Join(", ", gets.Select(m => m.ToJsonString())));
                    if (copyRow.IsEnabled) throw new Exception("Copy to this PC was not greyed while the phone answers");
                    CopyClick();
                    if (Gets().Count != 0) throw new Exception("The phone was asked to copy again before it had answered");

                    // Not the answer to this ask, another device's, and the phone's while this PC doesn't approve it.
                    OffSocket(Sealed(Answer("other", "An old answer"), phone), binary: false);
                    OffSocket(Sealed(Answer(reqId, "Another device's answer"), "unapproved"), binary: false);
                    trusted.Remove(phone);
                    OffSocket(Sealed(Answer(reqId, "An unapproved phone's answer"), phone), binary: false);
                    trusted.Add(phone);
                    Pump(200);
                    if (copySaid.Count != 0 || copyRow.IsEnabled)
                        throw new Exception("An answer that was not the phone's own to this copy was taken: " + string.Join(" | ", copySaid));

                    OffSocket(Sealed(Answer(reqId, "Test phone is locked or its screen is off. Unlock it, then copy again."), phone), binary: false);
                    Until(() => copySaid.Count > 0, "The phone's refusal was not said");
                    if (!copySaid.SequenceEqual(new[] { "Test phone is locked or its screen is off. Unlock it, then copy again." }) || !copyRow.IsEnabled)
                        throw new Exception("The phone's refusal ended the copy wrongly: " + string.Join(" | ", copySaid));
                    // And the phone may be asked again.
                    CopyClick();
                    if (Gets().Count != 1) throw new Exception("After its answer the phone could not be asked again");
                    Console.WriteLine("PASS: Copy to this PC is offered by a phone that can copy, asks it once at a time, and takes only its own answer");
                }
                finally
                {
                    Toast.Capture = Quiet;
                }
            }
            finally
            {
                view.Close();
                typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
            }

            // This PC as the one being viewed, when its connection drops. Its
            // screen goes to its viewers' ids, and those are dead: after the
            // relay restarts, one may be handed to a device that never asked
            // to view. So the stream ends with the connection, nothing is
            // taken for approved until the relay has said who is there, and a
            // viewer has to ask again.
            host.AllowStreamCheck.IsChecked = true;   // not saved: see above
            trusted.Add(peer);
            Json("start-view", peer);
            if (!streamer.IsStreaming || !streamer.Regions.IsViewing(peer)) throw new Exception("setup: the PC is not being viewed");
            Invoke(host, "OnState", "disconnected: connection closed");
            if (streamer.IsStreaming || streamer.Regions.HasViewers)
                throw new Exception("This PC went on streaming to its viewers' old ids after its connection dropped");
            if (auth.AllPeersTrusted) throw new Exception("With the connection gone, everyone was taken for approved");
            Invoke(host, "OnState", "connecting");
            Invoke(host, "OnState", "connected");
            if (streamer.IsStreaming || auth.AllPeersTrusted)
                throw new Exception("Back on the relay, and before it has said who is there, this PC would send to everybody");
            Invoke(host, "OnJson", new JsonObject { ["type"] = "welcome", ["id"] = "this-pc", ["peers"] = new JsonArray(
                new JsonObject { ["id"] = peer, ["device"] = "android", ["name"] = "Someone else" }),
                ["latest"] = Updater.RunningVersion, ["latestChecked"] = 120 });
            if (streamer.IsStreaming || auth.AllPeersTrusted || auth.IsTrusted(peer))
                throw new Exception("A device that was handed a viewer's old id was sent this PC's screen, or taken for approved");
            // The welcome also names the newest release, and how long ago the relay had that from GitHub.
            if (Field<Updater>(host, "_updater").CheckedAt is not { } releaseCheckedAt ||
                releaseCheckedAt > DateTime.Now.AddSeconds(-120) || releaseCheckedAt < DateTime.Now.AddSeconds(-125))
                throw new Exception("The relay's age for its last check for a release was not made a time on this PC");
            host.AllowStreamCheck.IsChecked = false;
            // The same for what a device asked of the clipboard before the drop:
            // neither carried out nor answered under an id that has changed hands.
            int connection = 1;
            var answered = new List<JsonObject>();
            var clipboard = new ClipboardService(answered.Add, _ => false, () => true, () => connection);
            Task clipAsk = clipboard.HandleGetAsync(peer, "9", press: false);
            while (!clipAsk.IsCompleted) Pump(5);
            if (answered.Count != 1) throw new Exception("setup: a clipboard request on the same connection was not answered");
            answered.Clear();
            // The connection changes while the request waits its turn, which is when the switch is asked about.
            clipboard = new ClipboardService(answered.Add, _ => { connection++; return false; }, () => true, () => connection);
            clipAsk = clipboard.HandleGetAsync(peer, "10", press: false);
            while (!clipAsk.IsCompleted) Pump(5);
            clipAsk = clipboard.HandleSetAsync(new JsonObject { ["reqId"] = "11", ["text"] = "x" }, peer, "Someone else");
            while (!clipAsk.IsCompleted) Pump(5);
            if (answered.Count != 0) throw new Exception("A clipboard request was answered under an id from before a reconnection");
            Console.WriteLine("PASS: when this PC's connection drops it stops streaming, and nothing goes to an old id or to everybody until its viewers have asked again");

            // A window that is open on a device follows that device through
            // reconnections, by the key it proved and never by its id or its
            // name. First the relay restarts, as it does for every release:
            // this PC drops, everyone is back under new ids, and no "left"
            // message ever comes for the old ones. The devices here prove
            // their keys as real ones do, by signing this PC's challenge.
            var approvedKeys = Field<Dictionary<string, PeerAuth.TrustedDevice>>(auth, "_trusted");
            var challenges = Field<Dictionary<string, byte[]>>(auth, "_outstandingNonce");
            DeviceIdentity KeyOf(string name)
            {
                var key = DeviceIdentity.LoadOrCreate(Path.Combine(storage, name + ".bin"));
                approvedKeys[key.Fingerprint] = new PeerAuth.TrustedDevice(key.Fingerprint, name, "android", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                return key;
            }
            var phoneKey = KeyOf("Test phone");
            var otherKey = KeyOf("Other phone");
            JsonObject Peer(string id, string name) => new() { ["id"] = id, ["device"] = "android", ["name"] = name };
            void Welcome(params JsonObject[] peers) => Invoke(host, "OnJson", new JsonObject
                { ["type"] = "welcome", ["id"] = "this-pc", ["peers"] = new JsonArray(peers.Cast<JsonNode?>().ToArray()) });
            void Proves(string id, DeviceIdentity key)
            {
                var nonce = challenges[id];
                Invoke(host, "OnJson", new JsonObject
                {
                    ["type"] = "auth-response", ["from"] = id, ["nonce"] = Convert.ToBase64String(nonce),
                    ["pub"] = Convert.ToBase64String(key.PublicKey), ["sig"] = Convert.ToBase64String(key.Sign(nonce, "")),
                });
            }
            void WaitFor(Func<bool> done, string what)
            {
                for (int i = 0; i < 100 && !done(); i++) Pump(20);
                if (!done()) throw new Exception(what);
            }
            byte[] picture;
            using (var bitmap = new System.Drawing.Bitmap(8, 16))
            using (var bytes = new MemoryStream())
            {
                bitmap.Save(bytes, System.Drawing.Imaging.ImageFormat.Jpeg);
                picture = bytes.ToArray();
            }
            byte[] PictureOf(ulong stream, uint seq) => Frame(Crypto.ChPhone, PhoneFrame.Build(
                new PhoneFrameHeader(stream, seq, true, PhoneFrame.Jpeg, false, false, 8, 16, 0), picture));
            string Announce(string stream, string extra = "") => "{\"type\":\"screen-info\",\"width\":8,\"height\":16,\"typing\":true," +
                "\"stream\":\"" + stream + "\",\"codec\":\"jpeg\",\"capture\":\"accessibility\"" + extra + "}";
            // What the windows send. The main window tells every approved device where it
            // stands with this PC as it joins, whichever device that is, and that is left out.
            List<JsonObject> FromWindows() => Outgoing()
                .Where(m => m["type"]!.GetValue<string>() is not ("file-access" or "privacy-state")).ToList();
            var words = new List<string>();
            Toast.Capture = words.Add;
            PhoneViewWindow? follower = null;
            FileExplorerWindow? files = null;
            bool closed = false;
            var explorers = Field<List<FileExplorerWindow>>(host, "_fileExplorers");
            try
            {
                Invoke(host, "OnState", "connected");
                Welcome(Peer("p1", "Test phone"));
                Proves("p1", phoneKey);
                if (!auth.IsTrusted("p1")) throw new Exception("setup: the phone that proved an approved key is not approved");
                Outgoing();
                follower = new PhoneViewWindow(ws, "p1", "Test phone", feed, auth.IsTrusted, phoneKey.Fingerprint);
                follower.Closed += (_, _) => closed = true;
                typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, follower);
                files = new FileExplorerWindow(ws, Field<FsService>(host, "_fs"), "p1", "Test phone", Field<AppSettings>(host, "_settings"),
                    () => { }, _ => { }, phoneKey.Fingerprint);
                explorers.Add(files);
                var shownAt = (System.Windows.Controls.Image)follower.FindName("ScreenImage");
                var away = (System.Windows.Controls.Border)follower.FindName("AwayBox");
                var awayText = (System.Windows.Controls.TextBlock)follower.FindName("AwayText");
                var caption = (System.Windows.Controls.Border)follower.FindName("CaptionBox");
                var smoothRow = (System.Windows.Controls.Button)follower.FindName("SmoothButton");
                var fileStatus = (System.Windows.Controls.TextBlock)files.FindName("StatusText");
                var opened = Outgoing();
                if (!opened.Any(m => m["type"]!.GetValue<string>() == "start-view" && m["to"]!.GetValue<string>() == "p1" && m["codecs"] != null) ||
                    !opened.Any(m => m["type"]!.GetValue<string>() == "fs-list" && m["to"]!.GetValue<string>() == "p1"))
                    throw new Exception("setup: the windows did not ask the phone for its screen and its files");

                // The phone is viewed: a picture, smooth video on, and asleep behind its lock.
                OffSocket(Sealed(Announce("00000000000000a1", ",\"smooth\":\"on\""), "p1"), binary: false);
                OffSocket(PictureOf(0xa1, 0), binary: true);
                OffSocket(Sealed("{\"type\":\"lock-state\",\"screenOn\":false,\"locked\":true}", "p1"), binary: false);
                WaitFor(() => shownAt.Source != null, "setup: the phone's picture was not shown");
                if (smoothRow.Visibility != Visibility.Visible || caption.Visibility != Visibility.Visible)
                    throw new Exception("setup: the window does not show what the phone said about itself");
                var lastPicture = shownAt.Source;
                Outgoing();

                // This PC drops off the relay.
                Invoke(host, "OnState", "disconnected: connection closed");
                if (follower.PeerId != null || files.PeerId != null) throw new Exception("A window kept the id of a device after this PC lost its connection");
                if (away.Visibility != Visibility.Visible || awayText.Text != "This PC has lost its connection. Reconnecting…")
                    throw new Exception("The viewer does not say that this PC is reconnecting: " + awayText.Text);
                if (smoothRow.Visibility == Visibility.Visible || caption.Visibility == Visibility.Visible)
                    throw new Exception("What the phone said under its old id was kept after it went away");
                if (fileStatus.Text != "This PC has lost its connection. Reconnecting…")
                    throw new Exception("The files window does not say that this PC is reconnecting: " + fileStatus.Text);
                Invoke(host, "OnState", "connecting");

                // Back on the relay. Another approved phone has been handed the id
                // the first one had, and calls itself by the same name.
                Invoke(host, "OnState", "connected");
                if (awayText.Text != "Test phone has lost its connection. Waiting for it to come back…")
                    throw new Exception("The viewer does not say that it is waiting for the phone: " + awayText.Text);
                Welcome(Peer("p1", "Test phone"), Peer("p9", "Test phone"));
                Proves("p1", otherKey);
                if (!auth.IsTrusted("p1")) throw new Exception("setup: the other phone is not approved");
                if (follower.PeerId != null || files.PeerId != null)
                    throw new Exception("A window was attached to another device because it has the old id and the same name");
                // Whatever is typed, clicked or asked for meanwhile goes nowhere, and what
                // the device with the old id sends is not the phone's.
                Invoke(follower, "SendText", "secret");
                Invoke(follower, "SendAction", "homebtn");
                follower.ResendStartView();
                Invoke(files, "RequestList", "");
                OffSocket(Sealed(Announce("00000000000000a2"), "p1"), binary: false);
                OffSocket(PictureOf(0xa2, 0), binary: true);
                OffSocket(PictureOf(0xa1, 1), binary: true);
                OffSocket(Sealed("{\"type\":\"lock-state\",\"screenOn\":false,\"locked\":true}", "p1"), binary: false);
                Pump(200);
                var leaked = FromWindows();
                if (leaked.Count != 0) throw new Exception("Something was sent while the phone was away: " + leaked[0].ToJsonString());
                if (!ReferenceEquals(lastPicture, shownAt.Source) || caption.Visibility == Visibility.Visible)
                    throw new Exception("A device that has the phone's old id was drawn or believed in the phone's window");
                // Nor are that device's transfers the phone's, to be shown in the phone's files window.
                string fileStatusBefore = fileStatus.Text;
                Invoke(files, "OnTransferChanged", new TransferUpdate(77, "p1", Sending: false, "Not this window's.jpg", 10, TransferState.Running));
                Pump(20);
                if (fileStatus.Text != fileStatusBefore)
                    throw new Exception("The files window showed the transfer of another device that has the phone's old id: " + fileStatus.Text);

                // The phone itself is back, under a new id, and proves its key.
                Proves("p9", phoneKey);
                if (follower.PeerId != "p9" || files.PeerId != "p9") throw new Exception("The windows were not attached to the phone under its new id");
                // Being in the session again is not being viewed again: until the phone
                // answers, the viewer still says its picture is not live, and sends no input.
                if (away.Visibility != Visibility.Visible || awayText.Text != "Test phone is back. Asking for its screen again…")
                    throw new Exception("The viewer does not say that it is asking the phone again: " + awayText.Text);
                var again = FromWindows();
                if (again.Any(m => m["to"]?.GetValue<string>() != "p9"))
                    throw new Exception("Something went to an id other than the phone's new one: " + again.First(m => m["to"]?.GetValue<string>() != "p9").ToJsonString());
                // It is asked for its screen, and told that nobody opened this viewer just now: the
                // phone is not to wake for it or announce it. Its files are asked for again too.
                bool Resumes(JsonObject m) => m["type"]!.GetValue<string>() == "start-view" && m["codecs"] != null &&
                    m["resume"] is JsonValue marked && marked.TryGetValue<bool>(out var yes) && yes;
                if (again.Count(Resumes) != 1 || !again.Any(m => m["type"]!.GetValue<string>() == "fs-list"))
                    throw new Exception("The phone was not asked for its screen, as a viewer that is only back, and for its files: " +
                        string.Join(" ", again.Select(m => m.ToJsonString())));
                Invoke(follower, "SendText", "typed at the old picture");
                Invoke(follower, "SendAction", "homebtn");
                if (FromWindows().Count != 0) throw new Exception("Input went to a phone that has not answered yet, from a picture that is not live");
                // The phone approves this PC a moment after this PC approved it. The
                // request it had dropped until then is sent again, marked the same way.
                Invoke(host, "OnAuthResult", "p9", "trusted");
                if (FromWindows().Count(Resumes) != 1) throw new Exception("Asked again once the phone approved this PC, the viewer did not say it was only back");
                // Its answer: what it is sending. The picture is live from here, and its word is taken again.
                OffSocket(Sealed(Announce("00000000000000a3", ",\"smooth\":\"available\""), "p9"), binary: false);
                if (away.Visibility == Visibility.Visible) throw new Exception("The viewer still says the picture is not live after the phone answered");
                if (!FromWindows().Any(m => m["type"]!.GetValue<string>() == "get-phone-state"))
                    throw new Exception("The phone was not asked what it can do once it had answered");
                // From here a start-view is a viewer asking again, as before, and is not marked.
                follower.ResendStartView();
                if (FromWindows().Any(m => m["resume"] != null)) throw new Exception("A viewer that is live said it was only back");
                OffSocket(PictureOf(0xa3, 0), binary: true);
                WaitFor(() => !ReferenceEquals(lastPicture, shownAt.Source), "The phone's pictures were not shown under its new id");
                if (smoothRow.Visibility != Visibility.Visible) throw new Exception("The phone's word about smooth video was not taken under its new id");
                if (FromWindows().Any(m => m["to"]?.GetValue<string>() != "p9")) throw new Exception("A picture was acknowledged to the wrong id");
                Console.WriteLine("PASS: when this PC reconnects, its windows wait and carry on with the same device under its new id, and with no other");

                // Two files are on their way to the phone when it drops: the files
                // window is still finding the phone's Downloads folder for them.
                var sending = new[] { Path.Combine(storage, "first.txt"), Path.Combine(storage, "second.txt") };
                foreach (var path in sending) File.WriteAllText(path, "for the phone");
                var retry = (System.Windows.Controls.Button)files.FindName("RetryButton");
                Outgoing();
                Invoke(files, "UploadFilesAsync", (object)sending);
                if (!Outgoing().Any(m => m["type"]!.GetValue<string>() == "fs-list" && m["to"]!.GetValue<string>() == "p9"))
                    throw new Exception("setup: the upload did not begin by asking the phone where its Downloads folder is");

                // Only the phone's connection drops: it leaves, and joins again under another id.
                Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-left", ["id"] = "p9" });
                if (closed || follower.PeerId != null) throw new Exception("The viewer did not wait for a phone that left");
                // What was under way with the phone as it left still says how it ended, in its files window.
                Invoke(files, "OnTransferChanged", new TransferUpdate(78, "p9", Sending: false, "Holiday.jpg", 10, TransferState.Failed, Error: "Test phone went offline"));
                Pump(20);
                if (fileStatus.Text != "Receive failed: Test phone went offline")
                    throw new Exception("The files window did not show how a transfer ended when its phone left: " + fileStatus.Text);
                if (awayText.Text != "Test phone has lost its connection. Waiting for it to come back…")
                    throw new Exception("The viewer does not say that the phone has lost its connection: " + awayText.Text);
                Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-joined", ["peer"] = Peer("p12", "Test phone") });
                if (follower.PeerId != null) throw new Exception("The viewer was attached to a device that has proved nothing yet");
                Proves("p12", phoneKey);
                if (follower.PeerId != "p12" || awayText.Text != "Test phone is back. Asking for its screen again…")
                    throw new Exception("The viewer did not ask a phone that reconnected for its screen: " + awayText.Text);
                var rejoined = Outgoing();
                if (!rejoined.Any(m => Resumes(m) && m["to"]!.GetValue<string>() == "p12"))
                    throw new Exception("The phone that reconnected was not asked for its screen again, as by a viewer that is only back");
                OffSocket(Sealed(Announce("00000000000000a4"), "p12"), binary: false);
                if (away.Visibility == Visibility.Visible) throw new Exception("The viewer did not carry on with a phone that reconnected and answered");

                // The upload that the drop cut off says that it failed, once it has waited its
                // fifteen seconds for the old connection's answer, and offers the files again.
                // Nothing of it went to the id the phone had, and Retry goes to the id it has.
                for (int i = 0; i < 900 && retry.Visibility != Visibility.Visible; i++) Pump(20);
                if (retry.Visibility != Visibility.Visible || !fileStatus.Text.StartsWith("Couldn't upload 2 files"))
                    throw new Exception("An upload cut off by the phone's connection dropping did not fail with Retry: " + fileStatus.Text);
                if (FromWindows().Any(m => m["to"]?.GetValue<string>() != "p12"))
                    throw new Exception("Something of the upload went to the id the phone had before it dropped");
                retry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var retried = FromWindows();
                if (retried.Count != 1 || retried[0]["type"]!.GetValue<string>() != "fs-list" || retried[0]["to"]!.GetValue<string>() != "p12")
                    throw new Exception("Retry did not go to the phone under its new id: " + string.Join(" ", retried.Select(m => m.ToJsonString())));
                // The phone answers, and the files go to it. (No relay is connected here, so they fail again at once.)
                string Listing(string path) => "{\"type\":\"fs-list-result\",\"reqId\":\"" + Field<int>(files, "_reqCounter") +
                    "\",\"path\":\"" + path + "\",\"downloadsPath\":\"/sdcard/Download\",\"entries\":[]}";
                OffSocket(Sealed(Listing("/sdcard"), "p12"), binary: false);
                OffSocket(Sealed(Listing("/sdcard/Download"), "p12"), binary: false);
                for (int i = 0; i < 200 && Field<bool>(files, "_uploading"); i++) Pump(20);
                if (Field<bool>(files, "_uploading") || retry.Visibility != Visibility.Visible)
                    throw new Exception("The retried upload did not end: " + fileStatus.Text);
                if (FromWindows().Any(m => m["to"]?.GetValue<string>() != "p12"))
                    throw new Exception("A retried upload sent something to an id other than the phone's new one");
                Console.WriteLine("PASS: an upload cut off when the phone drops fails with Retry, and Retry goes to the phone's new id");

                // It leaves and stays away: the viewer waits a minute, says so, and closes. The files window stays.
                Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-left", ["id"] = "p12" });
                words.Clear();
                Invoke(host, "CheckLinks", DateTime.UtcNow + DeviceLink.Wait - TimeSpan.FromSeconds(5));
                if (closed) throw new Exception("The viewer gave up on its phone before the wait was over");
                Invoke(host, "CheckLinks", DateTime.UtcNow + DeviceLink.Wait + TimeSpan.FromSeconds(5));
                if (!closed) throw new Exception("The viewer stayed open on a phone that did not come back");
                if (!words.SequenceEqual(new[] { "Test phone did not come back online, so its window was closed." }))
                    throw new Exception("The person was not told why the viewer closed: " + string.Join(" | ", words));
                if (!explorers.Contains(files) || files.PeerId != null) throw new Exception("The files window did not go on waiting");
                Console.WriteLine("PASS: a viewer waits for a phone that reconnects, and closes with a word of why when it stays away");

                // Hanging up on a device from its row, or revoking it, closes this PC's
                // own windows on it. The device stops sending its screen here when it
                // hears, so a viewer left open would show its last picture for good.
                typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
                Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-joined", ["peer"] = Peer("p20", "Test phone") });
                Proves("p20", phoneKey);
                if (files.PeerId != "p20") throw new Exception("setup: the files window was not attached to the phone that came back");
                PhoneViewWindow Viewer()
                {
                    var window = new PhoneViewWindow(ws, "p20", "Test phone", feed, auth.IsTrusted, phoneKey.Fingerprint);
                    window.Closed += (_, _) => typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
                    typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, window);
                    return window;
                }
                bool Viewing() => typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host) != null;
                var onRow = new MainWindow.DeviceRow { PeerId = "p20", Fingerprint = phoneKey.Fingerprint, Name = "Test phone" };
                Viewer();
                Invoke(host, "DisconnectRow", new MainWindow.DeviceRow { PeerId = "p1", Name = "Other phone" });
                if (!Viewing()) throw new Exception("Hanging up on one device closed the viewer of another");
                Invoke(host, "DisconnectRow", onRow);
                if (Viewing()) throw new Exception("The viewer stayed open on a device this PC hung up on");
                if (!explorers.Contains(files) || files.PeerId != "p20") throw new Exception("Hanging up on a device closed its files window, which still works");
                // Revoked, after the question has been answered yes: no window stays on a device that is not approved.
                Viewer();
                files.Closed += (_, _) => explorers.Remove(files);
                Outgoing();
                Invoke(host, "Revoke", onRow, phoneKey.Fingerprint);
                // The viewer tells the phone it has stopped, and asks it for nothing more on the way out.
                var parting = FromWindows().Select(m => m["type"]!.GetValue<string>()).ToList();
                if (parting.Contains("start-view") || !parting.Contains("stop-view"))
                    throw new Exception("Revoking a device that is being viewed sent it: " + string.Join(", ", parting));
                if (Viewing() || explorers.Contains(files)) throw new Exception("A window stayed open on a device whose approval was taken away");
                if (auth.IsTrusted("p20")) throw new Exception("setup: the device is still approved");
                Console.WriteLine("PASS: hanging up on a device closes this PC's viewer of it, and revoking it closes every window on it");

                // A device that comes back and will not be viewed any more. While it was
                // away it stopped approving this PC, or had control switched off: it proves
                // its key as before, and then ignores what it is asked without a word. The
                // viewer must not sit on its last picture as if that were the phone now.
                string otherId = "p1";
                PhoneViewWindow OtherViewer()
                {
                    var window = new PhoneViewWindow(ws, otherId, "Other phone", feed, auth.IsTrusted, otherKey.Fingerprint);
                    window.Closed += (_, _) => typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
                    typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, window);
                    return window;
                }
                void ComesBackAs(string id)
                {
                    Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-left", ["id"] = otherId });
                    Invoke(host, "OnJson", new JsonObject { ["type"] = "peer-joined", ["peer"] = Peer(id, "Other phone") });
                    Proves(id, otherKey);
                    otherId = id;
                }
                var silent = OtherViewer();
                ComesBackAs("p31");
                var silentNotice = (System.Windows.Controls.TextBlock)silent.FindName("AwayText");
                if (silent.PeerId != "p31" || silentNotice.Text != "Other phone is back. Asking for its screen again…")
                    throw new Exception("setup: the viewer is not asking the phone that came back: " + silentNotice.Text);
                Outgoing();
                Invoke(silent, "SendText", "typed at the old picture");
                Invoke(silent, "SendAction", "homebtn");
                if (FromWindows().Count != 0) throw new Exception("Input went to a phone that has not answered since it came back");
                words.Clear();
                Invoke(host, "CheckLinks", DateTime.UtcNow + DeviceLink.Wait - TimeSpan.FromSeconds(5));
                if (!Viewing()) throw new Exception("The viewer gave up on a phone that came back before it had time to answer");
                Invoke(host, "CheckLinks", DateTime.UtcNow + DeviceLink.Wait + TimeSpan.FromSeconds(5));
                if (Viewing()) throw new Exception("The viewer stayed open, on its old picture, on a phone that came back and never answered");
                if (!words.SequenceEqual(new[] { DeviceLink.NoAnswerText("Other phone") }))
                    throw new Exception("The person was not told that the phone is there and sent nothing: " + string.Join(" | ", words));
                // And one that says no outright.
                OtherViewer();
                ComesBackAs("p32");
                words.Clear();
                Invoke(host, "OnAuthResult", "p32", "pending");
                if (!Viewing()) throw new Exception("The viewer closed while the phone was still asking its user");
                Invoke(host, "OnAuthResult", "p32", "denied");
                if (Viewing()) throw new Exception("The viewer stayed open on a phone that refused this PC");
                if (!words.Any(w => w.Contains("denied this device access"))) throw new Exception("The person was not told that the phone refused this PC");
                Console.WriteLine("PASS: a device that comes back and does not answer, or refuses, is not left looking viewed");

                // The window on another PC follows its device the same way.
                Outgoing();
                var pcWindow = new PcViewWindow(ws, otherId, "Other PC", otherKey.Fingerprint);
                typeof(MainWindow).GetField("_pcView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, pcWindow);
                try
                {
                    var hint = (System.Windows.Controls.TextBlock)pcWindow.FindName("HintText");
                    string usual = hint.Text;
                    if (!Outgoing().Any(m => m["type"]!.GetValue<string>() == "start-view" && m["to"]!.GetValue<string>() == "p32"))
                        throw new Exception("setup: the PC window did not ask for the screen");
                    Invoke(host, "OnState", "disconnected: connection closed");
                    if (pcWindow.PeerId != null || hint.Text != "This PC has lost its connection. Reconnecting…")
                        throw new Exception("The PC window does not say that this PC is reconnecting: " + hint.Text);
                    Invoke(pcWindow, "SendKey", "A", "down");
                    Invoke(host, "OnState", "connected");
                    // Another device has the id now; the PC that was viewed has a new one.
                    Welcome(Peer("p32", "Other PC"), Peer("p40", "Other PC"));
                    Proves("p32", KeyOf("Third device"));
                    Invoke(pcWindow, "SendKey", "A", "down");
                    if (pcWindow.PeerId != null || FromWindows().Count != 0)
                        throw new Exception("The PC window sent keys to, or was attached to, another device with the old id");
                    Proves("p40", otherKey);
                    if (pcWindow.PeerId != "p40" || hint.Text != "Other PC is back. Asking for its screen again…")
                        throw new Exception("The PC window was not attached to the PC under its new id: " + hint.Text);
                    Invoke(pcWindow, "SendKey", "A", "down");
                    var asked = FromWindows();
                    if (asked.Count != 1 || asked[0]["type"]!.GetValue<string>() != "start-view" || asked[0]["to"]!.GetValue<string>() != "p40")
                        throw new Exception("Back, the PC was not asked for its screen and nothing else: " + string.Join(" ", asked.Select(m => m.ToJsonString())));
                    OffSocket(Sealed("{\"type\":\"screen-info\",\"width\":800,\"height\":600}", "p40"), binary: false);
                    if (hint.Text != usual) throw new Exception("The PC window still says it is waiting after the PC answered: " + hint.Text);
                    Invoke(pcWindow, "SendKey", "A", "down");
                    var keysSent = FromWindows();
                    if (keysSent.Count != 1 || keysSent[0]["type"]!.GetValue<string>() != "key" || keysSent[0]["to"]!.GetValue<string>() != "p40")
                        throw new Exception("Keys did not go to the PC under its new id once it had answered");
                    Console.WriteLine("PASS: the window on another PC waits, is attached to the same PC under its new id, and sends nothing until it answers");
                }
                finally
                {
                    pcWindow.Close();
                    typeof(MainWindow).GetField("_pcView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
                }
            }
            finally
            {
                Toast.Capture = Quiet;
                if (!closed) follower?.Close();
                typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, null);
                if (files != null && explorers.Contains(files)) files.Close();
                explorers.Clear();
            }

            // The device list. View and Files are for a device this PC has
            // approved: what is typed in a viewer and the files that are sent
            // go to the device the row names, and until its key is approved
            // that name is only its own word. Four devices are online, one of
            // each standing short of revoked, set up as the handshake leaves them.
            var keys = Field<Dictionary<string, string>>(auth, "_peerFingerprint");
            var asking = Field<List<PeerAuth.PendingRequest>>(auth, "_pending");
            var refused = Field<HashSet<string>>(auth, "_deniedFingerprints");
            var said = new List<string>();
            Toast.Capture = said.Add;
            try
            {
                JsonObject Device(string id, string name) => new() { ["id"] = id, ["device"] = "android", ["name"] = name };
                Invoke(host, "OnJson", new JsonObject
                {
                    ["type"] = "welcome",
                    ["id"] = "this-pc",
                    ["peers"] = new JsonArray(Device("row-approved", "Approved phone"), Device("row-waiting", "Waiting phone"),
                        Device("row-refused", "Refused phone"), Device("row-new", "New phone")),
                });
                trusted.Add("row-approved");
                keys["row-approved"] = new string('a', 64);
                keys["row-waiting"] = new string('b', 64);
                asking.Add(new PeerAuth.PendingRequest("row-waiting", new string('b', 64), "Waiting phone", "android"));
                keys["row-refused"] = new string('c', 64);
                refused.Add(new string('c', 64));
                Invoke(host, "RefreshDeviceList");
                // The devices that are online; approved ones that are not have rows too.
                var rows = ((IEnumerable<MainWindow.DeviceRow>)host.DevicesList.ItemsSource).Where(r => r.PeerId != null)
                    .ToDictionary(r => r.PeerId!);
                if (!rows["row-approved"].CanOpen || rows["row-approved"].ViewTip != DeviceActions.ViewTip ||
                    rows["row-approved"].FilesTip != DeviceActions.FilesTip)
                    throw new Exception("An approved device's row does not offer View and Files");
                foreach (var (id, word) in new[] { ("row-waiting", "approve it"), ("row-refused", "refused"), ("row-new", "has not shown") })
                {
                    var row = rows[id];
                    if (row.CanOpen) throw new Exception("View and Files are offered on a device this PC has not approved: " + id);
                    if (!row.ViewTip.Contains(word) || !row.ViewTip.Contains("viewed") || !row.FilesTip.Contains(word) || !row.FilesTip.Contains("browsed"))
                        throw new Exception($"The row of {id} does not say why it can't be opened: {row.ViewTip} / {row.FilesTip}");
                    // Asked for all the same, nothing opens, and the reason is said.
                    said.Clear();
                    var button = new FrameworkElement { DataContext = row };
                    Invoke(host, "RowView_Click", button, new RoutedEventArgs());
                    Invoke(host, "RowFiles_Click", button, new RoutedEventArgs());
                    if (typeof(MainWindow).GetField("_phoneView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host) != null ||
                        typeof(MainWindow).GetField("_pcView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host) != null ||
                        Field<System.Collections.ICollection>(host, "_fileExplorers").Count != 0)
                        throw new Exception("A window was opened on a device this PC has not approved: " + id);
                    if (!said.SequenceEqual(new[] { row.ViewTip, row.FilesTip }))
                        throw new Exception("Asking to open a device that is not approved did not say why: " + string.Join(" | ", said));
                }
                // Only the waiting one can be approved or refused from its row.
                if (!rows["row-waiting"].ShowApprove || rows["row-refused"].ShowApprove || rows["row-new"].ShowApprove || rows["row-approved"].ShowApprove)
                    throw new Exception("Approve is offered on the wrong rows");
                Console.WriteLine("PASS: a device's row offers View and Files only once this PC has approved it, and says why until then");

                // A device that has this PC's screen open is marked on its row,
                // for as long as it has. The rows are redrawn once the message
                // is handled, so the dispatcher is let run before each look.
                MainWindow.DeviceRow Row(string id)
                {
                    Pump(20);
                    return ((IEnumerable<MainWindow.DeviceRow>)host.DevicesList.ItemsSource).Single(r => r.PeerId == id);
                }
                var settings = Field<AppSettings>(host, "_settings");
                host.AllowStreamCheck.IsChecked = true;   // not saved: see above
                if (Row("row-approved").Viewing) throw new Exception("setup: a device is marked as viewing before it asked to");
                Json("start-view", "row-approved");
                var watching = Row("row-approved");
                if (!watching.Viewing || !watching.ViewingTip.Contains("Approved phone") || !watching.DotTip.Contains("viewing this PC"))
                    throw new Exception("A device viewing this PC is not marked on its row");
                if (new[] { "row-waiting", "row-refused", "row-new" }.Any(id => Row(id).Viewing))
                    throw new Exception("A device that is not viewing this PC is marked as viewing it");
                // One this PC has not approved is never let in, so never marked.
                Json("start-view", "row-new");
                if (Row("row-new").Viewing) throw new Exception("A device this PC has not approved is marked as viewing it");
                // With control switched off nobody is viewing, whatever windows are open.
                settings.AllowRemoteControl = false;
                Invoke(host, "ShowDeviceRows");
                if (Row("row-approved").Viewing) throw new Exception("A device is marked as viewing this PC with control switched off");
                settings.AllowRemoteControl = true;
                Invoke(host, "ShowDeviceRows");
                if (!Row("row-approved").Viewing) throw new Exception("setup: the viewer's mark did not come back with control");
                Json("stop-view", "row-approved");
                if (Row("row-approved").Viewing) throw new Exception("A device that stopped viewing this PC is still marked as viewing it");
                // Its approval taken back ends its view, and the mark goes with it.
                Json("start-view", "row-approved");
                if (!Row("row-approved").Viewing) throw new Exception("setup: the viewer did not come back");
                auth.Revoke(new string('a', 64));
                if (Row("row-approved").Viewing) throw new Exception("A device whose approval went is still marked as viewing this PC");
                trusted.Add("row-approved");
                streamer.Stop();
                host.AllowStreamCheck.IsChecked = false;
                Console.WriteLine("PASS: a device's row is marked while it views this PC, and only then");
            }
            finally
            {
                Toast.Capture = Quiet;
            }

            // Updating restarts the app, which takes the privacy screen down
            // until the new copy puts it back. A device that asks for an update
            // is told that this is the only reason it won't, and may ask again
            // saying its user knows. The privacy screen is marked as up without
            // being put on this screen, and nothing is downloaded: the updater
            // is left as on a copy that can't update itself.
            var updater = Field<Updater>(host, "_updater");
            void SetBacking(object o, string property, object? value) => o.GetType()
                .GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(o, value);
            // With nothing newer out, the window says so and as of when. This
            // PC asks nobody itself: the relay asks GitHub every ten minutes
            // and says each time it found nothing new. Only the relay's own
            // word moves the time on.
            {
                var upToDate = (System.Windows.Controls.TextBlock)host.FindName("UpdateText");
                void Says(Func<bool> ok, string otherwise)
                {
                    for (int i = 0; i < 400 && !ok(); i++) Pump(5);
                    if (!ok()) throw new Exception($"{otherwise}: \"{upToDate.Text}\"");
                }
                var longAgo = new DateTime(2020, 1, 2, 3, 4, 0);
                SetBacking(updater, "CheckedAt", longAgo);
                Invoke(host, "OnJson", new JsonObject { ["type"] = "latest-checked", ["from"] = "a-device" });
                if (updater.CheckedAt != longAgo) throw new Exception("A device moved on the time this PC last heard there was nothing newer");
                Invoke(host, "OnJson", new JsonObject { ["type"] = "latest-checked" });
                if (updater.CheckedAt is not { } heard || heard < DateTime.Now.AddSeconds(-30))
                    throw new Exception("The relay's word that it had checked again did not move the time on");
                Says(() => upToDate.Text == Updater.UpToDateText(heard) && upToDate.Text.StartsWith("Up to date (last checked ") &&
                           upToDate.Visibility == Visibility.Visible,
                    "The window does not say it is up to date as of the relay's last check");
                // A release the relay has just seen was checked for just now.
                SetBacking(updater, "CheckedAt", longAgo);
                Invoke(host, "OnJson", new JsonObject { ["type"] = "latest", ["version"] = updater.CurrentVersion });
                if (updater.CheckedAt is not { } seen || seen < DateTime.Now.AddSeconds(-30))
                    throw new Exception("Being told of the newest release did not count as its having been checked for");
                Console.WriteLine("PASS: \"Up to date\" says when the relay last checked, and only the relay's word moves that on");

                // "Check for updates" asks the relay, which answers this PC
                // alone. Off the relay the window says it can't; the relay's
                // answer moves the time on, or says the check failed until the
                // relay next says how things stand. A device's answer is nothing.
                var detail = (System.Windows.Controls.TextBlock)host.FindName("UpdateDetail");
                var check = (System.Windows.Controls.Button)host.FindName("CheckUpdatesButton");
                void Shows(string? problem, string otherwise)
                {
                    bool ok = problem == null
                        ? detail.Visibility == Visibility.Collapsed
                        : detail.Visibility == Visibility.Visible && detail.Text.StartsWith(problem);
                    if (!ok || check.Visibility != Visibility.Visible || !check.IsEnabled)
                        throw new Exception($"{otherwise}: \"{detail.Text}\" ({detail.Visibility}), button {check.Visibility}/{check.IsEnabled}");
                }
                Shows(null, "Up to date, the window does not offer a check for updates");
                Invoke(host, "CheckForUpdates");
                Shows("Can't check for updates while this PC isn't connected", "Checking for updates off the relay does not say it can't");
                SetBacking(updater, "CheckedAt", longAgo);
                Invoke(host, "OnJson", new JsonObject
                    { ["type"] = "latest-answer", ["latest"] = updater.CurrentVersion, ["latestChecked"] = 5, ["from"] = "a-device" });
                if (updater.CheckedAt != longAgo) throw new Exception("A device's answer to a check for updates was taken as the relay's");
                Invoke(host, "OnJson", new JsonObject
                    { ["type"] = "latest-answer", ["latest"] = updater.CurrentVersion, ["latestChecked"] = 5 });
                if (updater.CheckedAt is not { } checkedFor || Math.Abs((DateTime.Now.AddSeconds(-5) - checkedFor).TotalSeconds) > 30)
                    throw new Exception("The relay's answer to a check for updates did not say when GitHub was last asked");
                Shows(null, "An answered check for updates still says what went wrong before");
                Invoke(host, "OnJson", new JsonObject
                    { ["type"] = "latest-answer", ["latest"] = updater.CurrentVersion, ["latestChecked"] = 700, ["failed"] = true });
                Shows("Couldn't check for updates just now", "A check for updates GitHub didn't answer does not say so");
                Invoke(host, "OnJson", new JsonObject { ["type"] = "latest-checked" });
                Shows(null, "The relay's next check left the failed check for updates on show");
                Console.WriteLine("PASS: \"Check for updates\" says when it can't, takes only the relay's answer, and says when that answer is a failure");
            }
            // With no internet the relay's name can't be looked up, and .NET
            // says only "Unable to connect to the remote server". The window
            // says what that nearly always means. ".invalid" is never a name.
            {
                using var probe = new System.Net.WebSockets.ClientWebSocket();
                Exception? lookupFailed = null;
                try { probe.ConnectAsync(new Uri("wss://relay.does-not-exist.invalid/ws"), CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception ex) { lookupFailed = ex; }
                if (lookupFailed == null || WsClient.LookupFailure(lookupFailed) == null)
                    throw new Exception($"A name that can't be looked up was not recognised as one: {lookupFailed?.Message}");
                if (WsClient.LookupFailure(new System.Net.WebSockets.WebSocketException("Unable to connect to the remote server",
                        new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))) != null)
                    throw new Exception("A refused connection was taken for no internet");
                var subtitle = (System.Windows.Controls.TextBlock)host.FindName("StatusSubtitle");
                Invoke(host, "ApplyState", $"disconnected: {WsClient.NoInternet} — retrying in 2s");
                if (subtitle.Text != "No internet connection. It reconnects by itself once you're back online.")
                    throw new Exception($"With no internet the window says \"{subtitle.Text}\"");
                Invoke(host, "ApplyState", "disconnected: closed by server (4000) — retrying in 2s");
                if (!subtitle.Text.Contains("closed by server")) throw new Exception($"Another reason was replaced: \"{subtitle.Text}\"");
                Console.WriteLine("PASS: a relay whose name can't be looked up is shown as no internet connection, and nothing else is");
            }
            const string asker = "update-asker";
            trusted.Add(asker);
            updater.OnLatest("99.0.0");
            SetBacking(updater, "Target", "99.0.0");
            SetBacking(updater, "State", Updater.Phase.Unsupported);
            SetBacking(privacy, "IsEnabled", true);
            try
            {
                List<JsonObject> Answers() => Outgoing().Where(m => m["type"]!.GetValue<string>() == "update-status").ToList();
                Outgoing();
                Invoke(host, "OnJson", new JsonObject { ["type"] = "update-now", ["from"] = asker });
                var refusal = Answers();
                if (refusal.Count != 1 || refusal[0]["to"]?.GetValue<string>() != asker ||
                    refusal[0]["state"]?.GetValue<string>() != "failed" || refusal[0]["reason"]?.GetValue<string>() != MainWindow.PrivacyReason ||
                    refusal[0]["error"]?.GetValue<string>() is not { } why || !why.Contains("privacy screen"))
                    throw new Exception("A PC with its privacy screen up did not say that was why it would not update: " +
                                        string.Join(" | ", refusal.Select(m => m.ToJsonString())));
                Invoke(host, "OnJson", new JsonObject { ["type"] = "update-now", ["from"] = asker, ["evenIfPrivate"] = true });
                var anyway = Answers();
                if (anyway.Count != 2 || anyway[0]["state"]?.GetValue<string>() != "updating" ||
                    anyway[1]["state"]?.GetValue<string>() != "failed" || anyway[1]["reason"] != null)
                    throw new Exception("A device whose user said to update anyway was still refused for the privacy screen: " +
                                        string.Join(" | ", anyway.Select(m => m.ToJsonString())));
            }
            finally
            {
                SetBacking(privacy, "IsEnabled", false);
                trusted.Remove(asker);
            }
            // The updated copy is told to put the privacy screen back up, and only a copy an update started does so by itself.
            if (MainWindow.RestartArguments(minimized: true, privacy: true) != "--restart --updated --minimized --privacy" ||
                MainWindow.RestartArguments(minimized: false, privacy: false) != "--restart --updated")
                throw new Exception("The updated copy is not started with what this one had: " +
                                    MainWindow.RestartArguments(minimized: true, privacy: true));
            if (!App.RestoresPrivacy(["--restart", "--updated", "--privacy"]) ||
                App.RestoresPrivacy(["--privacy"]) || App.RestoresPrivacy(["--restart", "--updated"]))
                throw new Exception("The privacy screen is put back up by a copy that no update started, or not by one that was");
            Console.WriteLine("PASS: a PC with its privacy screen up updates only when the asker says so, and the new copy puts it back up");

            // A device waits at this PC's prompt while an approved one views
            // it, as when a PC joins and its owner is at the other one. On a
            // relay that addresses frames the approved viewer still gets the
            // screen, so it can answer the prompt; on one that broadcasts them,
            // the stream waits and nothing is broadcast. A prompt that can no
            // longer do anything goes.
            {
                const string watcher = "approved-watcher", stranger = "waiting-pc";
                string watcherKey = new('e', 64), strangerKey = new('d', 64);
                var prompts = Field<Dictionary<string, ApprovalPrompt>>(host, "_approvalPrompts");
                bool StaysWithViewers() => (bool)typeof(MainWindow)
                    .GetProperty("StreamStaysWithViewers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                ApprovalPrompt PromptFor(string id) => (ApprovalPrompt)typeof(MainWindow)
                    .GetMethod("PromptFor", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(host, [asking.Single(r => r.PeerId == id)])!;
                void Asks(string id) => asking.Add(new PeerAuth.PendingRequest(id, strangerKey, "Waiting PC", "windows"));
                Field<AppSettings>(host, "_settings").AllowRemoteControl = true;

                Invoke(host, "OnJson", new JsonObject
                {
                    ["type"] = "welcome",
                    ["id"] = "this-pc",
                    ["peers"] = new JsonArray(
                        new JsonObject { ["id"] = watcher, ["device"] = "android", ["name"] = "Approved phone" },
                        new JsonObject { ["id"] = stranger, ["device"] = "windows", ["name"] = "Waiting PC" }),
                });
                trusted.Add(watcher);
                keys[watcher] = watcherKey;
                Field<Dictionary<string, PeerAuth.TrustedDevice>>(auth, "_trusted")[watcherKey] =
                    new PeerAuth.TrustedDevice(watcherKey, "Approved phone", "android", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                keys[stranger] = strangerKey;
                Asks(stranger);
                if (auth.AllPeersTrusted) throw new Exception("setup: everybody is taken for approved");

                SetBacking(ws, "RelayAddressesBinary", false);
                if (StaysWithViewers() || ws.MayBroadcastVideo!())
                    throw new Exception("Behind a relay that broadcasts frames, this PC would stream while a device waits for approval");
                SetBacking(ws, "RelayAddressesBinary", true);
                if (!StaysWithViewers())
                    throw new Exception("An approved viewer was shut out because another device waits for approval");
                if (ws.MayBroadcastVideo!())
                    throw new Exception("A frame could go to the whole session while a device waits for approval");
                Outgoing();
                Invoke(host, "SendPrivacyState", watcher, null);
                if (Outgoing().SingleOrDefault(m => m["type"]?.GetValue<string>() == "privacy-state") is not { } state ||
                    state["allowed"]?.GetValue<bool>() != true)
                    throw new Exception("The privacy screen was not offered to an approved viewer while a device waits for approval");

                // A viewer whose approval is taken back is sent no more of the stream.
                streamer.Regions.AddViewer(watcher);
                auth.Revoke(watcherKey);
                if (streamer.Regions.IsViewing(watcher)) throw new Exception("A revoked device stayed among the viewers");

                // The prompt goes when its device leaves, and its device asks afresh when it is back.
                bool gone = false;
                var prompt = PromptFor(stranger);
                prompt.Closed += (_, _) => gone = true;
                Json("peer-left", id: stranger);
                if (!gone || prompts.Count != 0) throw new Exception("A prompt stayed up for a device that had left");
                // And when it is answered in the devices list.
                keys["waiting-pc-again"] = strangerKey;
                Asks("waiting-pc-again");
                gone = false;
                prompt = PromptFor("waiting-pc-again");
                prompt.Closed += (_, _) => gone = true;
                auth.Approve(strangerKey);
                if (!gone || prompts.Count != 0) throw new Exception("A prompt stayed up for a device approved in the devices list");
                // Its own Allow button approves the device it asks about.
                auth.Revoke(strangerKey);
                Asks("waiting-pc-again");
                prompt = PromptFor("waiting-pc-again");
                var allow = LogicalTreeHelper.GetChildren((DependencyObject)LogicalTreeHelper.GetChildren((DependencyObject)prompt.Content)
                        .Cast<object>().Last()).OfType<System.Windows.Controls.Button>().Single(b => (string)b.Content == "Allow");
                allow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                if (!auth.IsTrusted("waiting-pc-again") || prompts.Count != 0)
                    throw new Exception("Allow in the prompt did not approve the device, or the prompt stayed up");
                SetBacking(ws, "RelayAddressesBinary", false);
                Console.WriteLine("PASS: approved viewers keep the screen while a device waits for approval, on a relay that addresses frames, and a prompt goes once it can do nothing");
            }

            // The window on another PC, zoomed into two 4K screens side by
            // side. It asks for the part on show, at the pixels it takes here,
            // and draws what comes back where it belongs: a pan carries what
            // both crops share, and a jump it can't carry waits for a full
            // picture, with the old one kept as the backdrop. Never on screen:
            // the view's size is set as if it had been laid out.
            {
                var zoomed = new PcViewWindow(ws, "zoom-pc", "Zoom PC");
                try
                {
                    Field<PcViewport>(zoomed, "_viewport").SetView(1600, 900);
                    List<JsonObject> Asked() => Outgoing().Where(m => m["type"]?.GetValue<string>() == "view-region").ToList();
                    void AskNow() => Invoke(zoomed, "Ask");
                    Outgoing();
                    zoomed.OnScreenInfo(1600, 450, 7680, 2160);
                    AskNow();
                    var asked = Asked();
                    if (asked.Count != 1 || asked[0]["to"]?.GetValue<string>() != "zoom-pc" || asked[0]["w"]?.GetValue<double>() != 1 ||
                        asked[0]["outW"]?.GetValue<int>() != 1600 || asked[0]["outH"]?.GetValue<int>() != 450)
                        throw new Exception("Fitting, the PC was not asked for its whole desktop at the size it is shown: " +
                                            string.Join(" ", asked.Select(m => m.ToJsonString())));
                    AskNow();
                    if (Asked().Count != 0) throw new Exception("The PC was asked again for what it was just asked for");
                    Invoke(zoomed, "ActualSize_Click", zoomed, new RoutedEventArgs());
                    AskNow();
                    asked = Asked();
                    if (asked.Count != 1 || asked[0]["outW"]?.GetValue<int>() != 2080 || asked[0]["outH"]?.GetValue<int>() != 1170)
                        throw new Exception("At 1:1 the PC was not asked for the part on show at its own detail: " +
                                            string.Join(" ", asked.Select(m => m.ToJsonString())));

                    // Pictures at half the desktop's detail: left half red, right half green.
                    byte[] Jpeg(int w, int h, Action<System.Drawing.Graphics> paint)
                    {
                        using var bmp = new System.Drawing.Bitmap(w, h);
                        using (var g = System.Drawing.Graphics.FromImage(bmp)) paint(g);
                        using var ms = new MemoryStream();
                        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                        return ms.ToArray();
                    }
                    byte[] Patch(uint seq, int flags, (int X, int Y, int W, int H) region, params (int X, int Y, int W, int H, byte[] Jpeg)[] tiles)
                    {
                        var b = new List<byte> { 3 };
                        void U16(int v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
                        void U32(long v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
                        U32(seq); b.Add((byte)flags); U16(1040); U16(585); U16(tiles.Length);
                        U16(region.X); U16(region.Y); U16(region.W); U16(region.H);
                        foreach (var t in tiles) { U16(t.X); U16(t.Y); U16(t.W); U16(t.H); U32(t.Jpeg.Length); b.AddRange(t.Jpeg); }
                        return b.ToArray();
                    }
                    (byte B, byte G, byte R) Pixel(int x, int y)
                    {
                        var px = new byte[4];
                        Field<System.Windows.Media.Imaging.WriteableBitmap>(zoomed, "_compose").CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
                        return (px[0], px[1], px[2]);
                    }
                    static bool Red((byte B, byte G, byte R) p) => p.R > 200 && p.G < 60 && p.B < 60;
                    static bool Green((byte B, byte G, byte R) p) => p.G > 100 && p.R < 60 && p.B < 60;
                    static bool Blue((byte B, byte G, byte R) p) => p.B > 200 && p.R < 60 && p.G < 60;

                    var first = Jpeg(1040, 585, g =>
                    {
                        g.FillRectangle(System.Drawing.Brushes.Red, 0, 0, 520, 585);
                        g.FillRectangle(System.Drawing.Brushes.Green, 520, 0, 520, 585);
                    });
                    zoomed.OnPatch(Patch(1, 1 | 2, (2800, 496, 2080, 1170), (0, 0, 1040, 585, first)));
                    if (!Red(Pixel(100, 300)) || !Green(Pixel(900, 300))) throw new Exception("setup: the first picture was not drawn");
                    // The crop moves 40 desktop pixels right: 20 of the picture's. Only the new strip comes.
                    var strip = Jpeg(20, 585, g => g.FillRectangle(System.Drawing.Brushes.Blue, 0, 0, 20, 585));
                    zoomed.OnPatch(Patch(2, 2 | 4, (2840, 496, 2080, 1170), (1020, 0, 20, 585, strip)));
                    if (!Red(Pixel(480, 300)) || !Green(Pixel(520, 300)) || !Green(Pixel(1000, 300)) || !Blue(Pixel(1030, 300)))
                        throw new Exception($"A pan was not carried across: {Pixel(480, 300)} {Pixel(520, 300)} {Pixel(1000, 300)} {Pixel(1030, 300)}");
                    if (Field<Int32Rect>(zoomed, "_composeRegion") != new Int32Rect(2840, 496, 2080, 1170))
                        throw new Exception("After a pan the picture is not where the PC said it is");
                    if (Outgoing().Any(m => m["type"]?.GetValue<string>() == "request-keyframe"))
                        throw new Exception("A pan the window could carry asked for a full picture");

                    // A jump elsewhere, not a full picture: nothing is drawn there until one comes.
                    zoomed.OnPatch(Patch(3, 2, (0, 0, 2080, 1170), (0, 0, 20, 585, strip)));
                    if (!Outgoing().Any(m => m["type"]?.GetValue<string>() == "request-keyframe"))
                        throw new Exception("A jump the window can't carry did not ask for a full picture");
                    if (Field<Int32Rect>(zoomed, "_composeRegion") != new Int32Rect(2840, 496, 2080, 1170) || !Red(Pixel(480, 300)))
                        throw new Exception("A jump drew over the picture before its full picture came");
                    if (((System.Windows.Controls.Image)zoomed.FindName("BackdropImage")).Source == null)
                        throw new Exception("The picture being left was not kept as the backdrop");
                    zoomed.OnPatch(Patch(4, 1 | 2, (0, 0, 2080, 1170), (0, 0, 1040, 585, first)));
                    if (Field<Int32Rect>(zoomed, "_composeRegion") != new Int32Rect(0, 0, 2080, 1170) || !Green(Pixel(900, 300)))
                        throw new Exception("The full picture of the new place was not drawn there");

                    // The pointer in the middle of the view is in the middle of the desktop.
                    var mid = typeof(PcViewWindow).GetMethod("Normalize", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(zoomed, [new System.Windows.Point(800, 450)]);
                    if (mid is not ValueTuple<double, double> n || Math.Abs(n.Item1 - 0.5) > 1e-9 || Math.Abs(n.Item2 - 0.5) > 1e-9)
                        throw new Exception("At 1:1 the middle of the view is not the middle of the desktop: " + mid);
                    Console.WriteLine("PASS: the window on another PC asks for the part on show, carries a pan across, and waits for a full picture after a jump");
                }
                finally
                {
                    zoomed.Close();
                    Outgoing();
                }
            }

            // The bars over the window of another PC's picture. It pings the
            // PC every two seconds; the PC's answer, timed on the socket's
            // thread, makes them green, and then they are not shown; three
            // seconds with none shows them red. With this PC off the relay they
            // are struck through, and the spell of no answers goes into app.log
            // once it is over. Real time: about five seconds.
            {
                var logged = new List<string>();
                AppLog.Capture = line => { lock (logged) logged.Add(line); };
                var pcView = typeof(MainWindow).GetField("_pcView", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var watched = new PcViewWindow(ws, "bars-pc", "Bars PC");
                pcView.SetValue(host, watched);
                try
                {
                    var bars = (LinkBars)watched.FindName("LinkBarsIcon");
                    var overlay = (System.Windows.Controls.Border)watched.FindName("LinkOverlay");
                    var quality = Field<LinkQuality>(watched, "_linkQuality");
                    string Words() => System.Windows.Automation.AutomationProperties.GetName(overlay);
                    bool Shown() => overlay.Visibility == Visibility.Visible;
                    void Wait(Func<bool> done, int ms, string what)
                    {
                        for (int waited = 0; waited < ms && !done(); waited += 50) Pump(50);
                        if (!done()) throw new Exception(what);
                    }
                    if (bars.Level != LinkLevel.Checking || Shown()) throw new Exception("Before any answer the bars said " + bars.Level + ", shown: " + Shown());
                    var pings = Outgoing(pings: true).Where(m => m["type"]?.GetValue<string>() == "diagnostic-ping").ToList();
                    if (pings.Count != 1 || pings[0]["to"]?.GetValue<string>() != "bars-pc")
                        throw new Exception("The window did not ping the PC as it opened: " + string.Join(" ", pings.Select(m => m.ToJsonString())));
                    long nonce = pings[0]["nonce"]!.GetValue<long>();
                    string Pong(long n) => $"{{\"type\":\"diagnostic-pong\",\"nonce\":{n}}}";
                    // Another device's answer, and the PC's to no ping of this window's, count for nothing.
                    OffSocket(Sealed(Pong(nonce), "someone-else"), binary: false);
                    OffSocket(Sealed(Pong(nonce + 1000), "bars-pc"), binary: false);
                    if (quality.LastRoundTrip != null) throw new Exception("An answer that was not the PC's to its ping counted");
                    OffSocket(Sealed(Pong(nonce), "bars-pc"), binary: false);
                    Wait(() => bars.Level == LinkLevel.Good, 1000, "The PC's answer did not turn the bars green: " + bars.Level + ", " + quality.LastRoundTrip);
                    if (!Words().StartsWith("Good connection to Bars PC · replies in "))
                        throw new Exception("The bars' words: " + Words());
                    if (Shown()) throw new Exception("The bars were shown over the picture while the link was good");

                    // The PC stops answering: the next ping goes out two seconds
                    // after the first, and three seconds after that it is red.
                    Wait(() => bars.Level == LinkLevel.NoReply, 6500, "Pings with no answer did not turn the bars red: " + bars.Level);
                    if (!Words().StartsWith("No reply from Bars PC for 3 s."))
                        throw new Exception("The words with no answer: " + Words());
                    if (!Shown()) throw new Exception("The bars were not shown over the picture with no answer");
                    if (Outgoing(pings: true).Count(m => m["type"]?.GetValue<string>() == "diagnostic-ping") < 2)
                        throw new Exception("The window stopped pinging the PC");

                    // This PC loses the relay: struck through, in the window's own words, and the spell is logged.
                    Invoke(host, "OnState", "disconnected: connection closed");
                    if (bars.Level != LinkLevel.Offline || LinkQuality.Bars(bars.Level) != 0 || !Shown())
                        throw new Exception("With this PC off the relay the bars said " + bars.Level + ", shown: " + Shown());
                    if (Words() != "This PC has lost its connection. Reconnecting…") throw new Exception("The words off the relay: " + Words());
                    string? spell;
                    lock (logged) spell = logged.LastOrDefault(l => l.StartsWith("Viewing: "));
                    if (spell == null || !spell.StartsWith("Viewing: No replies from Bars PC for ") || !spell.Contains(", then the connection dropped. It began at "))
                        throw new Exception("The spell was not logged as it should be: " + (spell ?? string.Join(" | ", logged)));
                    Outgoing(pings: true);
                    Pump(2600);
                    if (Outgoing(pings: true).Any(m => m["type"]?.GetValue<string>() == "diagnostic-ping"))
                        throw new Exception("The window pinged with this PC off the relay");
                    Invoke(host, "OnState", "connected");
                    Console.WriteLine("PASS: the bars over another PC's picture go by its answers: hidden while good, red with none, struck through off the relay, and the spell is logged");
                }
                finally
                {
                    AppLog.Capture = null;
                    pcView.SetValue(host, null);
                    watched.Close();
                    Outgoing();
                }
            }
        }
        finally
        {
            streamer.Stop();
            privacy.Dispose();
            Field<WsClient>(host, "_ws").Dispose();
            Field<System.Windows.Forms.NotifyIcon>(host, "_tray").Dispose();
            typeof(MainWindow).GetField("_exiting", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, true);
            host.Close();
            foreach (Window window in app.Windows.Cast<Window>().ToArray()) window.Close();
            Directory.Delete(storage, recursive: true);
        }

        // What the relay hands this PC: an envelope round a message encrypted with the session key.
        byte[] Sealed(string inner, string from) => System.Text.Encoding.UTF8.GetBytes(new JsonObject
        {
            ["type"] = "enc",
            ["from"] = from,
            ["d"] = Convert.ToBase64String(Crypto.Encrypt(Field<byte[]>(ws, "_encKey"), System.Text.Encoding.UTF8.GetBytes(inner), Crypto.ChJson)),
        }.ToJsonString());

        byte[] Frame(byte type, byte[] payload) => [type, .. Crypto.Encrypt(Field<byte[]>(ws, "_encKey"), payload, type)];

        // Six frames of H.264 from the app's own encoder: one flat colour, with a small bar that moves.
        List<byte[]>? VideoOf(int w, int h, System.Drawing.Color colour)
        {
            using var encoder = H264Encoder.TryCreate(w, h, 1_000_000, 30, hardware: false) ?? H264Encoder.TryCreate(w, h, 1_000_000, 30, hardware: true);
            if (encoder == null) return null;
            var units = new List<byte[]>();
            using var bitmap = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var g = System.Drawing.Graphics.FromImage(bitmap);
            using var brush = new System.Drawing.SolidBrush(colour);
            for (int i = 0; i < 40 && units.Count < 6; i++)
            {
                g.FillRectangle(brush, 0, 0, w, h);
                g.FillRectangle(System.Drawing.Brushes.Gray, (i * 5) % (w - 8), 4, 8, 8);
                if (encoder.Encode(bitmap, i == 0) is { } unit) units.Add(unit);
            }
            return units.Count == 6 ? units : null;
        }

        // Whether the socket client throws on this message where it handles
        // it, with the guard it has round that left out.
        bool ThrowsWhereItIsHandled(object message, bool binary)
        {
            var data = message as byte[] ?? System.Text.Encoding.UTF8.GetBytes((string)message);
            var handle = typeof(WsClient).GetMethod("Handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var done = Task.Run(() => handle.Invoke(ws, new object[] { data, binary }));
            while (!done.IsCompleted) Pump(5);
            Pump(20);
            return done.IsFaulted;
        }

        // Hands a message to the socket client on another thread, as the
        // receive loop does, and lets the window deal with what it posts.
        void OffSocket(object message, bool binary)
        {
            var data = message as byte[] ?? System.Text.Encoding.UTF8.GetBytes((string)message);
            var done = Task.Run(() => ws.Dispatch(data, binary));
            while (!done.IsCompleted) Pump(5);
            if (done.IsFaulted) throw new Exception("A message got out of the socket client as an exception", done.Exception);
            Pump(20);
        }

        void Pump(int ms)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        void ExpectPrivate(string action)
        {
            if (!privacy.IsEnabled) throw new Exception("Privacy cleared when " + action);
        }

        void SeedPrivacy() => typeof(PrivacyOverlayManager)
            .GetProperty("IsEnabled", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(privacy, true);

        void Json(string type, string? from = null, string? id = null, bool? enabled = null, bool? autoUnprivacy = null) =>
            Invoke(host, "OnJson", new JsonObject { ["type"] = type, ["from"] = from, ["id"] = id,
                ["enabled"] = enabled, ["autoUnprivacy"] = autoUnprivacy });
    }

    private static readonly Action<string> Quiet = _ => { };

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void Invoke(object instance, string name, params object?[] args) =>
        instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, args);
}
