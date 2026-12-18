using System.Windows;

namespace RemoteDesktopWin;

public partial class App : Application
{
    private SingleInstanceGuard? _instanceGuard;

    // The elevated replacement waits for the original app to finish cleanup.
    internal const string RestartSwitch = "--restart";

    /// <summary>True when launched by the Windows startup entry, which passes
    /// --minimized so the app comes up in the tray instead of on screen.</summary>
    public static bool StartMinimized { get; private set; }

    /// <summary>Command-line switch the startup registration appends.</summary>
    public const string MinimizedSwitch = "--minimized";

    /// <summary>Passed by the copy that just installed an update, so this one says so.</summary>
    internal const string UpdatedSwitch = "--updated";

    public static bool JustUpdated { get; private set; }

    /// <summary>Passed with --updated by a copy whose privacy screen was up as
    /// it updated, so that this one puts it straight back up.</summary>
    internal const string PrivacySwitch = "--privacy";

    public static bool RestorePrivacy { get; private set; }

    /// <summary>Only a copy that an update started puts the privacy screen up by itself.</summary>
    internal static bool RestoresPrivacy(string[] args) =>
        args.Contains(UpdatedSwitch, StringComparer.OrdinalIgnoreCase) &&
        args.Contains(PrivacySwitch, StringComparer.OrdinalIgnoreCase);

    /// <summary>Started by "Send to Remote Desktop" in Explorer, with the
    /// files it was given, or null. The main window stays in the tray, and
    /// the files open in a window that asks which device they go to.</summary>
    public static string[]? FilesToSend { get; private set; }

    /// <summary>Started by Explorer to send files, whether they came with this
    /// copy's own arguments or with a request another copy left for it.</summary>
    public static bool StartedToSend { get; private set; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private const int ASFW_ANY = -1;

    protected override void OnStartup(StartupEventArgs e)
    {
#if DEBUG
        // A test harness that loads this assembly for its styles creates an
        // App, and WPF then starts it the first time the harness pumps
        // messages. Left alone that is the whole app, running as the installed
        // one: it takes its lock, opens the main window, joins the session
        // with this PC's identity and rewrites the startup entry.
        if (System.Reflection.Assembly.GetEntryAssembly() != typeof(App).Assembly)
        {
            base.OnStartup(e);
            return;
        }
#endif
        // First, and in the helper copies too: the one that saves the app's
        // memory holds the whole app still until it is done.
        string? priority = OwnPriority.Restore();
        if (PrivacyCursorGuard.TryRun(e.Args) || StallDump.TryRun(e.Args))
        {
            Shutdown();
            return;
        }

        var timeout = e.Args.Contains(RestartSwitch, StringComparer.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(10)
            : TimeSpan.Zero;
        _instanceGuard = SingleInstanceGuard.TryAcquire(timeout, AppProfile.InstanceLock(AppProfile.Name));
        var sending = ExplorerMenu.FilesIn(e.Args);
        StartedToSend = sending != null;
        if (_instanceGuard == null && sending != null)
        {
            if (HandOff(sending)) return;
            // Carrying on as the app, which finds the request this copy left.
            sending = null;
        }
        FilesToSend = sending;
        StartMinimized = e.Args.Any(a =>
            a.Equals(MinimizedSwitch, StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));
        if (_instanceGuard == null)
        {
            bool restarting = timeout > TimeSpan.Zero;
            if (!restarting && StartMinimized)
            {
                // Started with Windows while already running: nobody asked for anything.
                Shutdown();
                return;
            }
            if (!restarting && ShowsRunningCopy)
            {
                // Started again, from a pinned icon, the Start menu or the exe
                // itself: the copy that is running shows its window instead.
                if (HandOff([])) return;
                // The copy that held the lock had gone, and this one is the app now.
            }
            else
            {
#if DEBUG
                // A debug build is started by scripts as often as by hand, and a
                // box would land on the screen of whoever is using the installed
                // app. Say it where a script can read it.
                Console.Error.WriteLine("Remote Desktop is already running: another copy holds " +
                    AppProfile.InstanceLock(AppProfile.Name) + ".");
#else
                MessageBox.Show(
                    "Remote Desktop is already running. Open it from the system tray, or exit the existing instance before starting it again.",
                    "Remote Desktop is already running",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
#endif
                Shutdown(1);
                return;
            }
        }

        JustUpdated = e.Args.Contains(UpdatedSwitch, StringComparer.OrdinalIgnoreCase);
        RestorePrivacy = RestoresPrivacy(e.Args);
        // The copy this one replaced, once it has exited.
        Updater.CleanUp(Environment.ProcessPath!);
        AppLog.Start(System.IO.Path.Combine(AppSettings.StorageDir, "app.log"));
        AppLog.Write($"Started version {Updater.RunningVersion}" +
            (e.Args.Length > 0 ? " with " + ExplorerMenu.ForLog(e.Args) : ""));
        if (priority != null) AppLog.Write(priority);

        // Catch any drift from the shared cross-language crypto vectors.
        System.Diagnostics.Debug.Assert(Crypto.SelfTest(), "Crypto self-test failed");
        base.OnStartup(e);

        // The main window is made here, not by a StartupUri in App.xaml: WPF
        // opens a StartupUri even after one of the returns above has asked to
        // shut down, and building the main window rewrites the startup entry
        // to point at this copy and begins to connect.
        var window = new MainWindow();
        window.Show();
        window.WatchForStalls();
        window.TakeFilesToSend(FilesToSend);
    }

    /// <summary>
    /// Whether a copy started while another runs asks that one to show its
    /// window. A debug build without a profile shares the installed app's lock,
    /// and one a script starts must not bring the user's window up.
    /// </summary>
    private static bool ShowsRunningCopy =>
#if DEBUG
        AppProfile.Name != null;
#else
        true;
#endif

    /// <summary>
    /// Gives the copy of the app that is running files Explorer chose, or with
    /// none asks it to show its window. Explorer starts a copy per file, so many
    /// may arrive at once, and the first of them may be the copy that is still
    /// starting up.
    /// </summary>
    /// <returns>False if this copy is now to be the app: the one that held the
    /// lock had gone without taking the request.</returns>
    private bool HandOff(string[] files)
    {
        // Explorer or a click started this copy, so it may bring a window to the
        // front, and passes that on to the running copy, whose window would
        // otherwise only flash on the taskbar. Before the request, which the
        // running copy may act on at once.
        AllowSetForegroundWindow(ASFW_ANY);
        var request = SendHandoff.Write(SendHandoff.Folder(AppSettings.StorageDir), files);
        if (SendHandoff.WaitTaken(request, TimeSpan.FromSeconds(10)))
        {
            Shutdown();
            return true;
        }
        _instanceGuard = SingleInstanceGuard.TryAcquire(TimeSpan.Zero, AppProfile.InstanceLock(AppProfile.Name));
        // Now the app, this copy finds files left for it and sends them. Its
        // window opens without being asked.
        if (_instanceGuard == null || files.Length == 0)
        {
            try { System.IO.File.Delete(request); } catch (System.IO.IOException) { }
        }
        if (_instanceGuard != null) return false;
#if DEBUG
        Console.Error.WriteLine("Remote Desktop is running but didn't take the request.");
#else
        MessageBox.Show(files.Length > 0
                ? "Remote Desktop is running but didn't answer, so nothing was sent. Open it from the system tray and try again."
                : "Remote Desktop is running but didn't answer. Open it from the system tray, or exit it there and start it again.",
            files.Length > 0 ? "Send to Remote Desktop" : "Remote Desktop",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
#endif
        Shutdown(1);
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { base.OnExit(e); }
        finally
        {
            _instanceGuard?.Dispose();
            _instanceGuard = null;
        }
    }
}
