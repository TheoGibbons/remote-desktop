using System.IO;
using System.Text;
using Microsoft.Win32;

namespace RemoteDesktopWin;

/// <summary>
/// "Send to Remote Desktop" on the right-click menu of files in File Explorer,
/// which the "Send from File Explorer" setting adds and takes away: the PC's
/// version of the phone's share sheet. It is a plain verb under the user's own
/// HKCU\Software\Classes, for every file type and never for folders, since
/// uploads send files. Windows 11 lists such verbs under "Show more options";
/// its first menu only takes packaged apps' verbs.
///
/// Explorer starts the command once for each file chosen, each a copy of the
/// app with <see cref="SendSwitch"/>. The first, if the app isn't running, is
/// the app; every other hands its file to it (see <see cref="SendHandoff"/>).
///
/// No WPF here: RemoteDesktopWin.SingleInstanceTests compiles this file in.
/// </summary>
internal static class ExplorerMenu
{
    /// <summary>Followed by the files to send.</summary>
    internal const string SendSwitch = "--send";

    internal const string Label = "Send to Remote Desktop";

    /// <summary>Under HKCU. "*" is every file; folders are under Directory, and left out.</summary>
    internal const string KeyPath = @"Software\Classes\*\shell\RemoteDesktopWin.Send";

    internal static string Command(string exe) => $"\"{exe}\" {SendSwitch} \"%1\"";

    /// <summary>
    /// Adds the verb, pointing at <paramref name="exe"/>, or takes it away.
    /// Added again at each start, like the startup entry: the exe may have moved.
    /// </summary>
    /// <param name="root">HKCU, or a key of a test's own.</param>
    internal static void Apply(bool on, string exe, RegistryKey root)
    {
        root.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
        if (!on) return;
        using var verb = root.CreateSubKey(KeyPath);
        verb.SetValue("MUIVerb", Label);
        verb.SetValue("Icon", exe + ",0");
        // Shown for up to 100 files rather than 15. Either way Explorer starts the
        // command once per file, all at once (measured 2026-11-29: 20 files, 20 copies).
        verb.SetValue("MultiSelectModel", "Player");
        using var command = verb.CreateSubKey("command");
        command.SetValue("", Command(exe));
    }

    /// <summary>The files after <see cref="SendSwitch"/>, or null when it isn't there.</summary>
    internal static string[]? FilesIn(string[] args)
    {
        var at = Array.FindIndex(args, a => a.Equals(SendSwitch, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? null : args[(at + 1)..].Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
    }

    /// <summary>The arguments as the log gives them: what is being sent is nobody's business but the user's.</summary>
    internal static string ForLog(string[] args)
    {
        var at = Array.FindIndex(args, a => a.Equals(SendSwitch, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return string.Join(' ', args);
        var files = args.Length - at - 1;
        return string.Join(' ', args[..(at + 1)].Append($"({files} file{(files == 1 ? "" : "s")})"));
    }
}

/// <summary>
/// How a copy of the app that Explorer started hands its files to the copy
/// that is running: a request file in the app's own folder under %AppData%,
/// which the running copy watches, takes and deletes. A request with no files
/// asks the running copy to show its window: the app was started again, from
/// a pinned icon, the Start menu or the exe itself. A folder rather than a
/// pipe or a window message, because the running copy may be elevated, which
/// shuts a copy Explorer or a click starts out of both, and the folder is the
/// user's alone. A request that waited longer than <see cref="MaxAge"/> is
/// thrown away unread: whoever asked is not waiting any more.
/// </summary>
internal sealed class SendHandoff : IDisposable
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
    private const string Extension = ".send";

    internal static string Folder(string storageDir) => Path.Combine(storageDir, "send-requests");

    /// <summary>Leaves a request for the running copy.</summary>
    /// <returns>The request, which is gone once it was taken.</returns>
    internal static string Write(string folder, IEnumerable<string> files)
    {
        Directory.CreateDirectory(folder);
        var name = Guid.NewGuid().ToString("N");
        var partial = Path.Combine(folder, name + ".tmp");
        File.WriteAllLines(partial, files, Encoding.UTF8);
        // Whole when it appears: the watcher only looks for this extension.
        var request = Path.Combine(folder, name + Extension);
        File.Move(partial, request);
        return request;
    }

    /// <summary>Whether the request was taken within <paramref name="timeout"/>.</summary>
    internal static bool WaitTaken(string request, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (File.Exists(request))
        {
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    /// <summary>Takes every request waiting, oldest first, and deletes it.</summary>
    /// <returns>Each request's files, in the order they were given: none for a
    /// request to show the window.</returns>
    internal static List<string[]> TakeAll(string folder, DateTime nowUtc)
    {
        var taken = new List<string[]>();
        FileInfo[] requests;
        try { requests = new DirectoryInfo(folder).GetFiles("*" + Extension); }
        catch (IOException) { return taken; }
        foreach (var request in requests.OrderBy(r => r.LastWriteTimeUtc))
        {
            try
            {
                var fresh = nowUtc - request.LastWriteTimeUtc < MaxAge;
                var files = fresh ? File.ReadAllLines(request.FullName, Encoding.UTF8) : null;
                request.Delete();
                if (files != null) taken.Add(files.Where(f => f.Length > 0).ToArray());
            }
            catch (IOException) { } // deleted meanwhile, or still being moved: the next look has it
            catch (UnauthorizedAccessException) { }
        }
        // And what a copy that was stopped half way through writing left.
        try
        {
            foreach (var partial in new DirectoryInfo(folder).GetFiles("*.tmp"))
                if (nowUtc - partial.LastWriteTimeUtc >= MaxAge) partial.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return taken;
    }

    private readonly string _folder;
    private readonly Action<string[]> _received;
    private readonly FileSystemWatcher _watcher;
    private readonly object _taking = new();

    /// <summary>Takes what is waiting now, then each request as it comes.</summary>
    /// <param name="received">Told each request's files, none to show the window, on a pool thread.</param>
    internal SendHandoff(string folder, Action<string[]> received)
    {
        _folder = folder;
        _received = received;
        Directory.CreateDirectory(folder);
        _watcher = new FileSystemWatcher(folder, "*" + Extension) { NotifyFilter = NotifyFilters.FileName };
        _watcher.Created += (_, _) => Take();
        _watcher.Renamed += (_, _) => Take();
        // Too many at once: look at the whole folder.
        _watcher.Error += (_, _) => Take();
        _watcher.EnableRaisingEvents = true;
        // After the watcher starts, so nothing falls between the two.
        Task.Run(Take);
    }

    private void Take()
    {
        lock (_taking)
            foreach (var files in TakeAll(_folder, DateTime.UtcNow)) _received(files);
    }

    public void Dispose() => _watcher.Dispose();
}
