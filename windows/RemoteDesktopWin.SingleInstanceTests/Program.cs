using System.Diagnostics;
using Microsoft.Win32;
using RemoteDesktopWin;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            Console.WriteLine("starting");
            using var guard = SingleInstanceGuard.TryAcquire(
                args[0] == "wait" ? TimeSpan.FromSeconds(5) : TimeSpan.Zero, args[1]);
            Console.WriteLine(guard == null ? "blocked" : "acquired");
            if (guard == null) return 1;
            if (args[0] == "hold") Console.ReadLine();
            return 0;
        }

        CheckProfiles();
        CheckExplorerMenu();
        CheckSendHandoff();

        string name = @"Local\RemoteDesktopWin.SingleInstanceTests." + Guid.NewGuid().ToString("N");
        using (var first = SingleInstanceGuard.TryAcquire(TimeSpan.Zero, name)
            ?? throw new Exception("First instance did not acquire the lock"))
        {
            ExpectProbe(name, acquired: false);
            ExpectProbe(name, acquired: false);
            Console.WriteLine("PASS: repeated second launches are blocked while the first instance keeps running");
        }
        ExpectProbe(name, acquired: true);
        Console.WriteLine("PASS: a new launch succeeds after normal shutdown");

        SingleInstanceGuard? original = SingleInstanceGuard.TryAcquire(TimeSpan.Zero, name)
            ?? throw new Exception("Original instance did not acquire the lock");
        try
        {
            using var replacement = Start("wait", name);
            try
            {
                ExpectLine(replacement, "starting");
                if (replacement.WaitForExit(200)) throw new Exception("Replacement did not wait for the original");
                original.Dispose();
                original = null;
                ExpectLine(replacement, "acquired");
                ExpectExit(replacement, 0);
                Console.WriteLine("PASS: administrator restart waits for the original instance to release its lock");
            }
            finally { Stop(replacement); }
        }
        finally { original?.Dispose(); }

        using var crashed = Start("hold", name);
        try
        {
            ExpectLine(crashed, "starting");
            ExpectLine(crashed, "acquired");
            // Keep the kernel object alive so the next owner sees an abandoned
            // mutex rather than simply creating a fresh one after the crash.
            using var retained = new Mutex(initiallyOwned: false, name);
            crashed.Kill();
            ExpectExit(crashed, expectedCode: null);
            ExpectProbe(name, acquired: true);
            Console.WriteLine("PASS: a new launch recovers the lock after an abrupt process exit");
        }
        finally { Stop(crashed); }
        return 0;
    }

    /// <summary>A development copy (REMOTEDESKTOP_PROFILE, debug builds) must not share
    /// the installed app's data folder or lock, and the installed app's must not move.</summary>
    private static void CheckProfiles()
    {
        Expect(AppProfile.StorageFolder(null) == "RemoteDesktopWin", "The installed app's data folder changed");
        Expect(AppProfile.InstanceLock(null) == @"Local\RemoteDesktopWin.SingleInstance", "The installed app's lock changed");
        Expect(AppProfile.Parse(null) == null && AppProfile.Parse("") == null, "An unset profile must be the ordinary app");
        Console.WriteLine("PASS: without a profile the app keeps its usual data folder and lock");

        Expect(AppProfile.Parse("rig") == "rig", "A plain name must be accepted");
        Expect(AppProfile.StorageFolder("rig") == "RemoteDesktopWin-rig", "A profile must have its own data folder");
        Expect(AppProfile.InstanceLock("rig") != AppProfile.InstanceLock(null), "A profile must have its own lock");
        foreach (var bad in new[] { @"..\RemoteDesktopWin", "a/b", "a b", ".", new string('x', 33) })
        {
            try { AppProfile.Parse(bad); }
            catch (ArgumentException) { continue; }
            throw new Exception($"Profile name '{bad}' was accepted");
        }
        Console.WriteLine("PASS: a profile gets its own data folder and lock, and a bad name is refused");

        string profile = "test-" + Guid.NewGuid().ToString("N")[..16];
        using (SingleInstanceGuard.TryAcquire(TimeSpan.Zero, AppProfile.InstanceLock(profile))
            ?? throw new Exception("The profile's first copy did not acquire its lock"))
        {
            ExpectProbe(AppProfile.InstanceLock(profile), acquired: false);
            ExpectProbe(AppProfile.InstanceLock(profile + "-b"), acquired: true);
        }
        Console.WriteLine("PASS: a profile allows one copy of itself, beside copies under other profiles");
    }

    /// <summary>"Send to Remote Desktop" on Explorer's menu, written under a key of the test's own.</summary>
    private static void CheckExplorerMenu()
    {
        Expect(ExplorerMenu.KeyPath == @"Software\Classes\*\shell\RemoteDesktopWin.Send",
            "The menu item must stay where earlier versions put it, so turning it off finds it");
        var testKey = @"Software\RemoteDesktopWin.SingleInstanceTests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(testKey);
            const string exe = @"C:\Program Files\Remote Desktop\RemoteDesktop-Windows-x64.exe";
            ExplorerMenu.Apply(true, exe, root);
            using (var verb = root.OpenSubKey(ExplorerMenu.KeyPath) ?? throw new Exception("The menu item wasn't added"))
            using (var command = verb.OpenSubKey("command") ?? throw new Exception("The menu item has no command"))
            {
                Expect((string?)verb.GetValue("MUIVerb") == "Send to Remote Desktop", "The menu item's label changed");
                Expect((string?)verb.GetValue("MultiSelectModel") == "Player",
                    "Without Player, Explorer hides the item when more than 15 files are chosen (100 with it)");
                Expect((string?)command.GetValue("") == $"\"{exe}\" --send \"%1\"",
                    "The command must quote the exe and the file, which may both hold spaces");
            }
            const string moved = @"C:\moved\RemoteDesktop.exe";
            ExplorerMenu.Apply(true, moved, root);
            using (var command = root.OpenSubKey(ExplorerMenu.KeyPath + @"\command"))
                Expect((string?)command?.GetValue("") == $"\"{moved}\" --send \"%1\"",
                    "Adding it again points it at the exe that is running now");
            ExplorerMenu.Apply(false, exe, root);
            Expect(root.OpenSubKey(ExplorerMenu.KeyPath) == null, "Turning the setting off takes the menu item away");
            ExplorerMenu.Apply(false, exe, root);
            Console.WriteLine("PASS: the Explorer menu item is added with a quoted command, follows the exe, and goes when turned off");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false); }

        Expect(ExplorerMenu.FilesIn(new[] { "--minimized" }) == null, "Without --send there is nothing to send");
        Expect(ExplorerMenu.FilesIn(new[] { "--send", @"C:\a b.txt", "", @"D:\c.txt" })!
            .SequenceEqual(new[] { @"C:\a b.txt", @"D:\c.txt" }), "Every file after --send is sent");
        Expect(ExplorerMenu.ForLog(new[] { "--send", @"C:\Users\me\secret plans.docx" }) == "--send (1 file)" &&
               ExplorerMenu.ForLog(new[] { "--restart", "--updated" }) == "--restart --updated",
            "The log says how many files were sent, never which");
        Console.WriteLine("PASS: --send takes the files after it, and the log never names them");
    }

    /// <summary>How a copy Explorer starts hands its files to the copy that is running.</summary>
    private static void CheckSendHandoff()
    {
        var folder = Path.Combine(Path.GetTempPath(), "remote-desktop-send-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = SendHandoff.Write(folder, new[] { @"C:\one.txt", @"C:\twö.txt" });
            File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddSeconds(-2));
            var second = SendHandoff.Write(folder, new[] { @"C:\three.txt" });
            var stale = SendHandoff.Write(folder, new[] { @"C:\old.txt" });
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - SendHandoff.MaxAge - TimeSpan.FromSeconds(1));
            var partial = Path.Combine(folder, "half-written.tmp");
            File.WriteAllText(partial, @"C:\half.txt");
            File.SetLastWriteTimeUtc(partial, DateTime.UtcNow - SendHandoff.MaxAge - TimeSpan.FromSeconds(1));
            var freshPartial = Path.Combine(folder, "being-written.tmp");
            File.WriteAllText(freshPartial, @"C:\soon.txt");

            var taken = SendHandoff.TakeAll(folder, DateTime.UtcNow);
            Expect(taken.Count == 2 && taken[0].SequenceEqual(new[] { @"C:\one.txt", @"C:\twö.txt" }) &&
                   taken[1].SequenceEqual(new[] { @"C:\three.txt" }), "Each request's files come whole, oldest first");
            Expect(!File.Exists(first) && !File.Exists(second) && !File.Exists(stale),
                "A request taken is deleted, and so is one nobody is waiting for any more");
            Expect(!File.Exists(partial) && File.Exists(freshPartial),
                "An old half-written request is cleared away, one being written is left alone");
            Expect(SendHandoff.TakeAll(folder, DateTime.UtcNow).Count == 0, "A request is only taken once");
            Expect(SendHandoff.WaitTaken(first, TimeSpan.Zero), "A request that is gone was taken");
            var waiting = SendHandoff.Write(folder, new[] { @"C:\nobody.txt" });
            Expect(!SendHandoff.WaitTaken(waiting, TimeSpan.FromMilliseconds(150)), "Nobody taking a request is noticed");
            Console.WriteLine("PASS: requests are taken whole, oldest first and once, and stale ones are thrown away");

            // The running copy: what waited before it began, then each request as it comes.
            var received = new System.Collections.Concurrent.BlockingCollection<string[]>();
            using (new SendHandoff(folder, received.Add))
            {
                Expect(received.TryTake(out var before, 5000) && before.SequenceEqual(new[] { @"C:\nobody.txt" }),
                    "What was waiting when the app started is taken");
                var request = SendHandoff.Write(folder, new[] { @"E:\photo.jpg" });
                Expect(SendHandoff.WaitTaken(request, TimeSpan.FromSeconds(5)), "A new request is taken while the app runs");
                Expect(received.TryTake(out var files, 5000) && files.SequenceEqual(new[] { @"E:\photo.jpg" }),
                    "And its files reach the app");
                // The app started again, from a pinned icon or the Start menu.
                var show = SendHandoff.Write(folder, Array.Empty<string>());
                Expect(SendHandoff.WaitTaken(show, TimeSpan.FromSeconds(5)), "A request to show the window is taken");
                Expect(received.TryTake(out var none, 5000) && none.Length == 0,
                    "And reaches the app with no files, which shows its window");
                // Explorer starts a copy per file, all at once.
                var many = Enumerable.Range(0, 40).Select(i => Task.Run(() =>
                    SendHandoff.Write(folder, new[] { $@"F:\{i}.jpg" }))).ToArray();
                Task.WaitAll(many);
                var got = new HashSet<string>();
                while (got.Count < 40 && received.TryTake(out var more, 5000)) got.UnionWith(more);
                Expect(got.Count == 40 && many.All(t => SendHandoff.WaitTaken(t.Result, TimeSpan.FromSeconds(5))),
                    "Forty copies started at once all hand their files over");
            }
            Console.WriteLine("PASS: the running copy takes requests left before it started and as they come");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private static void Expect(bool condition, string failure)
    {
        if (!condition) throw new Exception(failure);
    }

    private static Process Start(string mode, string name)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(name);
        return Process.Start(start) ?? throw new Exception("Could not start test process");
    }

    private static void ExpectProbe(string name, bool acquired)
    {
        using var process = Start("probe", name);
        try
        {
            ExpectLine(process, "starting");
            ExpectLine(process, acquired ? "acquired" : "blocked");
            ExpectExit(process, acquired ? 0 : 1);
        }
        finally { Stop(process); }
    }

    private static void ExpectLine(Process process, string expected)
    {
        string? line = process.StandardOutput.ReadLineAsync()
            .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        if (line != expected) throw new Exception($"Expected '{expected}', got '{line}'");
    }

    private static void ExpectExit(Process process, int? expectedCode)
    {
        if (!process.WaitForExit(10_000)) throw new Exception("Test process did not exit");
        if (expectedCode.HasValue && process.ExitCode != expectedCode)
            throw new Exception($"Unexpected exit code: {process.ExitCode}");
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            process.WaitForExit(10_000);
        }
    }
}
