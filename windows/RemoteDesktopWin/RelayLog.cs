using System.Net.Sockets;
using System.Text;

namespace RemoteDesktopWin;

/// <summary>
/// What app.log says about this PC's place on the relay: when it lost it and
/// why, why it couldn't connect again, and when it was back.
///
/// Until this a drop left nothing on the PC. On 2026-12-02 a view of this PC
/// ended after a minute and the PC was gone for two more: its VPN had stopped
/// carrying anything. That had to be pieced together from the VPN's logs and
/// Windows' own, and whether the app had noticed by a missed pong or a failed
/// send could not be told at all.
///
/// A PC can be off the relay for days and tries twice a minute, so a spell off
/// it writes each reason once, and only the first few.
/// </summary>
internal sealed class RelayLog
{
    private const int ReasonsPerSpell = 5;
    // The relay words some of these (a close reason, an error's message).
    private const int LongestReason = 300;

    private readonly Action<string> _write;
    private readonly object _gate = new();
    private readonly HashSet<string> _said = new();
    private DateTime? _joined;      // when the relay last let this PC in
    private DateTime? _offSince;    // when it was lost, or when the first try failed
    private bool _wasOn;            // this spell began with a connection that was lost
    private int _failedTries;

    internal RelayLog(Action<string> write) => _write = write;

    /// <summary>Someone ended the connection (Exit, new settings). That is not
    /// a loss, and whatever comes next is not a return from one.</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            _joined = null;
            _offSince = null;
            _wasOn = false;
            _failedTries = 0;
            _said.Clear();
        }
    }

    /// <summary>The relay let this PC in.</summary>
    internal void Joined(DateTime now)
    {
        string? line = null;
        lock (_gate)
        {
            if (_offSince is { } since)
            {
                string tries = _failedTries == 0 ? "" : _failedTries == 1 ? " (1 failed try)" : $" ({_failedTries} failed tries)";
                line = _wasOn
                    ? $"Back on the relay after {Span(now - since)} off it{tries}."
                    : $"Connected to the relay after {Span(now - since)} of trying{tries}.";
            }
            _joined = now;
            _offSince = null;
            _wasOn = false;
            _failedTries = 0;
            _said.Clear();
        }
        if (line != null) _write(line);
    }

    /// <summary>
    /// A connection ended, or never opened, and nobody asked for that.
    /// </summary>
    /// <param name="why">Why, in a few words.</param>
    /// <param name="failedTry">The whole line for a try that failed, where
    /// "Couldn't connect to the relay" is not the way to put it.</param>
    internal void Ended(DateTime now, string why, string? failedTry = null)
    {
        string? line = null;
        lock (_gate)
        {
            if (_joined is { } since)
            {
                line = $"Lost the relay after {Span(now - since)} on it: {Clean(why)}.";
                _joined = null;
                _offSince = now;
                _wasOn = true;
            }
            else
            {
                _offSince ??= now;
                _failedTries++;
                string said = failedTry != null ? Clean(failedTry) + "." : $"Couldn't connect to the relay: {Clean(why)}.";
                if (_said.Count < ReasonsPerSpell && _said.Add(said)) line = said;
            }
        }
        if (line != null) _write(line);
    }

    /// <summary>
    /// The reason with what lies at the bottom of the exception. On top there
    /// is often only "Unable to connect to the remote server", and it is
    /// Windows' own words underneath ("actively refused it", "forcibly closed
    /// by the remote host") that tell a relay that is down from a link that is.
    /// </summary>
    internal static string Detail(Exception ex, string reason)
    {
        Exception bottom = ex;
        while (bottom.InnerException != null) bottom = bottom.InnerException;
        if (bottom == ex) return reason;
        string said = bottom.Message.Trim().TrimEnd('.');
        // Windows words these in its own language; the name is the same everywhere.
        if (bottom is SocketException socket) said = $"{socket.SocketErrorCode}: {said}";
        return said.Length == 0 || reason.Contains(said, StringComparison.OrdinalIgnoreCase)
            ? reason
            : $"{reason.Trim().TrimEnd('.')} ({said})";
    }

    /// <summary>One line, of a length a log can take, with no full stop of its
    /// own: text from outside must not be able to start a line that looks like
    /// the app's.</summary>
    private static string Clean(string text)
    {
        var clean = new StringBuilder(Math.Min(text.Length, LongestReason));
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = clean.Length > 0;
                continue;
            }
            if (space) clean.Append(' ');
            space = false;
            clean.Append(c);
            if (clean.Length >= LongestReason)
            {
                clean.Append('…');
                break;
            }
        }
        return clean.ToString().TrimEnd('.', ' ');
    }

    internal static string Span(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero; // the clock was set back meanwhile
        return span.TotalSeconds < 10 ? $"{span.TotalSeconds:0.#} s"
            : span.TotalMinutes < 1 ? $"{span.Seconds} s"
            : span.TotalHours < 1 ? $"{span.Minutes} min {span.Seconds} s"
            : span.TotalDays < 2 ? $"{(int)span.TotalHours} h {span.Minutes} min"
            : $"{(int)span.TotalDays} days {span.Hours} h";
    }
}
