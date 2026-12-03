using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RemoteDesktopWin;

/// <summary>
/// The real WsClient against a relay on this machine that lets it in and then
/// goes quiet, as one does behind a link that has stopped carrying anything.
/// </summary>
internal static class RelayConnectionTests
{
    internal static void Run()
    {
        LogsItsPlaceOnTheRelay();
        Task.Run(ReconnectsWhenTheRelayStopsAnswering).GetAwaiter().GetResult();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // What app.log is told as the PC loses the relay, fails to connect and gets
    // back, with the clock in the test's hands.
    private static void LogsItsPlaceOnTheRelay()
    {
        var lines = new List<string>();
        var log = new RelayLog(lines.Add);
        var at = new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);
        string Said() => string.Join(" | ", lines);

        log.Joined(at);
        Check(lines.Count == 0, "Connecting at the first try is not news for the log: " + Said());
        at = at.AddSeconds(72);
        log.Ended(at, "the relay stopped answering");
        Check(lines.Count == 1 && lines[0] == "Lost the relay after 1 min 12 s on it: the relay stopped answering.",
            "Losing the relay was logged as: " + Said());

        const string refused = "Unable to connect to the remote server (ConnectionRefused: No connection could be made)";
        for (int i = 0; i < 3; i++) log.Ended(at = at.AddSeconds(20), refused);
        Check(lines.Count == 2 && lines[1] == $"Couldn't connect to the relay: {refused}.",
            "Three tries that failed alike are one line: " + Said());
        for (int i = 0; i < 2; i++)
            log.Ended(at = at.AddSeconds(20), "no internet connection", "Couldn't look up the relay's address: No such host is known.");
        Check(lines.Count == 3 && lines[2] == "Couldn't look up the relay's address: No such host is known.",
            "A lookup that failed is logged in its own words, once: " + Said());
        at = at.AddSeconds(8);
        log.Joined(at);
        Check(lines.Count == 4 && lines[3] == "Back on the relay after 1 min 48 s off it (5 failed tries).",
            "Getting back was logged as: " + Said());

        // The next spell says its reasons again, and a relay can't fill the log.
        lines.Clear();
        log.Ended(at = at.AddHours(3).AddMinutes(4), "connection closed");
        Check(lines.Count == 1 && lines[0] == "Lost the relay after 3 h 4 min on it: connection closed.", "A second loss was logged as: " + Said());
        log.Ended(at = at.AddSeconds(2), refused);
        Check(lines.Count == 2, "A reason said in the last spell is not said in this one: " + Said());
        for (int i = 0; i < 20; i++) log.Ended(at = at.AddSeconds(30), $"closed by server (4000: reason {i})");
        Check(lines.Count == 6, $"A spell off the relay wrote {lines.Count} lines for 21 different reasons");
        log.Joined(at.AddSeconds(1));
        Check(lines.Count == 7 && lines[6].StartsWith("Back on the relay after 10 min 3 s off it (21 failed tries)."), "After many tries: " + lines[^1]);

        // Text from the relay stays one line of the app's, and a short one.
        lines.Clear();
        log.Ended(at, "x");
        log.Ended(at, "closed by server (4000: line one\r\n2026-12-02 00:00:00.000 -07:00  Started version 9.9.9" + new string('a', 2000) + ")");
        Check(lines.Count == 2 && !lines[1].Contains('\n') && !lines[1].Contains('\r') && lines[1].Length < 400,
            "A long reason of several lines went into the log as it came");

        // A PC that starts with no way to the relay was never on it.
        lines.Clear();
        log.Reset();
        log.Ended(at, refused);
        log.Joined(at.AddSeconds(5.2));
        Check(lines.Count == 2 && lines[1] == $"Connected to the relay after {5.2:0.#} s of trying (1 failed try).",
            "A first connection after a failed try was logged as: " + Said());

        // Exit and new settings end a connection; that is not losing it.
        lines.Clear();
        log.Reset();
        log.Ended(at, refused);
        Check(lines.Count == 1 && lines[0].StartsWith("Couldn't connect"), "A connection someone ended was logged as lost: " + Said());

        var reset = new System.Net.WebSockets.WebSocketException("The remote party closed the WebSocket connection without completing the close handshake.",
            new IOException("Unable to read data from the transport connection.", new SocketException((int)SocketError.ConnectionReset)));
        string detail = RelayLog.Detail(reset, reset.Message);
        Check(detail.StartsWith("The remote party closed the WebSocket connection without completing the close handshake (ConnectionReset: "),
            "What lay under a lost connection was logged as: " + detail);
        Check(RelayLog.Detail(new Exception("plain"), "plain") == "plain", "A reason with nothing under it was added to");
        Console.WriteLine("PASS: app.log is told when the PC loses the relay and why, each reason it can't connect once, and when it is back");
    }

    // On 2026-11-23 a PC lost the relay this way and never came back: a missed
    // pong surfaces as an OperationCanceledException, and the reconnect loop took
    // that for Stop(). The PC kept showing "connected" and the devices it last
    // saw, while those devices no longer saw it.
    private static async Task ReconnectsWhenTheRelayStopsAnswering()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int accepted = 0;
        var cameBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch { return; }
                if (Interlocked.Increment(ref accepted) == 2) cameBack.TrySetResult();
                _ = Task.Run(() => LetInThenGoQuiet(client));
            }
        });

        var keepAlive = WsClient.KeepAlive;
        WsClient.KeepAlive = TimeSpan.FromMilliseconds(500);
        var states = new ConcurrentQueue<string>();
        var logged = new ConcurrentQueue<string>();
        var ws = new WsClient();
        ws.StateChanged += states.Enqueue;
        AppLog.Capture = logged.Enqueue;
        try
        {
            ws.Start($"ws://127.0.0.1:{port}/", "relay-connection-test-key", "Test PC", "relay-connection-test");
            if (await Task.WhenAny(cameBack.Task, Task.Delay(15_000)) != cameBack.Task)
                throw new Exception("After the relay stopped answering pings, this PC never connected again. " +
                    "It said: " + string.Join(" | ", states));
            if (!states.Any(s => s.StartsWith("disconnected: the relay stopped answering")))
                throw new Exception("This PC did not say it had lost the relay. It said: " + string.Join(" | ", states));
            // The log is what is left to read the morning after.
            for (int i = 0; i < 100 && !logged.Any(l => l.StartsWith("Back on the relay after ")); i++) await Task.Delay(50);
            string log = string.Join(" | ", logged);
            if (!logged.Any(l => l.StartsWith("Lost the relay after ") && l.Contains("the relay stopped answering")))
                throw new Exception("The log does not say this PC lost the relay, and why. It says: " + log);
            if (!logged.Any(l => l.StartsWith("Back on the relay after ")))
                throw new Exception("The log does not say this PC got back on the relay. It says: " + log);
        }
        finally
        {
            ws.Stop();
            AppLog.Capture = null;
            WsClient.KeepAlive = keepAlive;
            listener.Stop();
        }
        Console.WriteLine("PASS: a PC whose relay stops answering says so, connects again, and leaves both in its log");
    }

    /// <summary>Completes the WebSocket handshake and lets the PC in, then reads and answers nothing, pings included.</summary>
    private static async Task LetInThenGoQuiet(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var buffer = new byte[8192];
        var request = new StringBuilder();
        try
        {
            while (!request.ToString().Contains("\r\n\r\n"))
            {
                int n = await stream.ReadAsync(buffer);
                if (n == 0) return;
                request.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }
            var key = request.ToString().Split("\r\n")
                .First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                .Split(':', 2)[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
            // One unmasked text frame: the relay's welcome, as it sends to a device it has let in.
            var welcome = Encoding.UTF8.GetBytes("{\"type\":\"welcome\",\"id\":\"test-pc\"}");
            await stream.WriteAsync(new byte[] { 0x81, (byte)welcome.Length }.Concat(welcome).ToArray());
            while (await stream.ReadAsync(buffer) > 0) { }
        }
        catch (IOException) { } // the PC gave up on this connection
    }
}
