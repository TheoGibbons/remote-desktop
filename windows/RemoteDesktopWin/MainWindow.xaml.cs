using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RemoteDesktopWin;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly WsClient _ws = new();
    private readonly ScreenStreamer _streamer;
    // What the socket thread has heard and this window has not handled yet.
    private readonly MessageInbox _inbox;
    // A viewer's mouse and keyboard input, carried out off this window's thread.
    private readonly RemoteInputQueue _input = new(dropped => AppLog.Write(
        $"Dropped {dropped} of a viewer's mouse and keyboard events: each had waited over " +
        $"{RemoteInputQueue.StaleMs / 1000} s to be carried out."));
    private UiWatchdog? _watchdog;
    // When the message being handled reached this PC, by MessageInbox.Now, or
    // 0 for one that was not timed on its way in.
    private long _arrivedAt;
    // The connection to the relay that what this window is handling came in
    // on (WsClient.Generation as it arrived), and so the one that everything
    // the window knows about the devices belongs to. The window can be behind
    // the socket by a whole connection.
    private int _windowConnection;
    // More than 0 while handling something that came from the socket thread,
    // which said which connection it was on.
    private int _deliveries;
    // Which devices are approved, and on which connection, as this window
    // last knew it: see PublishApproved. Never changed once made.
    private sealed record Approved(int Connection, HashSet<string> Ids);
    private volatile Approved _approved = new(-1, new HashSet<string>());
    private readonly bool _elevated = IsElevated();
    private static readonly DateTime Started = DateTime.UtcNow;
    private readonly FsService _fs;
    private readonly ClipboardService _clip;
    private readonly PeerAuth _auth;
    private readonly PrivacyOverlayManager _privacy;
    private readonly HashSet<string> _autoUnprivacyViewers = new();
    // The approve/deny prompts showing, by the fingerprint each one asks about.
    private readonly Dictionary<string, ApprovalPrompt> _approvalPrompts = new();
    private readonly PhoneFeed _phoneFeed;
    // The phone picture that is decoded and waiting to be shown, with the
    // window it was decoded for. Only the newest is kept.
    private (PhoneViewWindow View, PhoneViewWindow.DecodedPicture Picture, PhoneFrameHeader? Header)? _phonePicture;
    private readonly object _phonePictureLock = new();
    private bool _phoneDrawPosted;
    private bool _phoneVideoPosted;
    private readonly FrameMailbox _pcPatches;

    // A few hundred milliseconds of a desktop stream. A window further behind
    // than that is better served by a keyframe than by catching up.
    private const int MaxWaitingPatches = 8;

    /// <summary>A device online in the session. Version is null for apps from
    /// before devices announced it.</summary>
    private record Peer(string Id, string Device, string Name, string? Version)
    {
        public static Peer From(JsonNode p) => new(
            p["id"]!.GetValue<string>(), p["device"]!.GetValue<string>(), p["name"]!.GetValue<string>(),
            ClipboardService.Str(p["version"]));
    }

    private readonly Updater _updater = new(Updater.RunningVersion, Environment.ProcessPath!);
    // Checks once a minute whether a downloaded update can go in without interrupting anyone.
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private int _idleMinutes;
    private const int IdleMinutesBeforeUpdate = 3;
    private string? _updateBalloonShownFor;
    private Action? _balloonClicked;

    /// <summary>One row of the devices list: an online peer, a pending approval,
    /// or a trusted-but-offline device from the trust store. Public so the
    /// XAML DataTemplate can bind to it.</summary>
    public sealed record DeviceRow
    {
        public string? PeerId { get; init; }
        public string? Fingerprint { get; init; }
        public string Name { get; init; } = "";
        /// <summary>"windows" or "android": PCs are listed above phones.</summary>
        public string Device { get; init; } = "";
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        /// <summary>The app version, shown fainter after the subtitle. Empty for
        /// apps too old to say and for devices that are offline.</summary>
        public string VersionText { get; init; } = "";
        public System.Windows.Media.Brush? Dot { get; init; }
        /// <summary>What the dot's colour means, for its tooltip and for screen
        /// readers: the colour alone says whether a device is online.</summary>
        public string DotTip { get; init; } = "";
        /// <summary>The device has this PC's screen open: marked on its row,
        /// so the person at this PC can see who is in.</summary>
        public bool Viewing { get; init; }
        public string ViewingTip { get; init; } = "";
        public bool ShowApprove { get; init; }
        public bool ShowView { get; init; }
        /// <summary>Whether View and Files can be used: only on a device this
        /// PC has approved (see <see cref="DeviceActions"/>). Greyed otherwise,
        /// with tooltips that say why.</summary>
        public bool CanOpen { get; init; }
        public string ViewTip { get; init; } = DeviceActions.ViewTip;
        public string FilesTip { get; init; } = DeviceActions.FilesTip;
        public bool ShowDisconnect { get; init; }
        public bool ShowRevoke { get; init; }
        /// <summary>The newer version this PC could be asked to update to.</summary>
        public string? UpdateTo { get; init; }
        public bool ShowMore => ShowDisconnect || ShowRevoke || UpdateTo != null;
    }

    private string _lastState = "disconnected";

    // Compact layout: once connected with devices in the session, only the
    // essentials stay visible; these track what the user opted to reveal.
    private bool _extrasShown;
    private bool _accessExpanded;
    private bool _simpleSized; // window is currently shrunk to the simple view
    private bool _simpleHeightChosen; // and the user has since dragged its edge
    private bool _fullHeightOwed; // the full layout came back while maximized
    // Long device lists scroll instead of growing the simple view off-screen.
    private const double SimpleViewMaxHeight = 800;

    private readonly List<Peer> _peers = new();
    private volatile PhoneViewWindow? _phoneView;   // read by the phone feed's thread too
    private PcViewWindow? _pcView;
    // One per device, so each upload goes to the device its window names.
    private readonly List<FileExplorerWindow> _fileExplorers = new();
    // "Send to Remote Desktop" in Explorer: each asks where its files go.
    private readonly List<SendFilesWindow> _sendWindows = new();
    private SendHandoff? _sendHandoff;
    // Looks once a second, while a window is waiting for its device to come
    // back, whether it has waited long enough (see DeviceLink).
    private readonly DispatcherTimer _linkTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TransferList _transfers;
    private readonly DownloadsFolderOpener _downloadsOpener;
    private TransfersWindow? _transfersWindow;
    private System.Windows.Forms.NotifyIcon? _tray;
    private readonly bool _trayIcon;
    private bool _exiting;
    private bool _trayTipShown;

    private bool _settingsInitialized;

    public MainWindow() : this(AppSettings.Load(), new PeerAuth(AppSettings.StorageDir)) { }

    /// <param name="trayIcon">False for a test, which builds this window without
    /// showing it: an icon in the notification area would be the one thing of it
    /// on the screen, and a run that crashed would leave it there.</param>
    internal MainWindow(AppSettings settings, PeerAuth auth, bool trayIcon = true)
    {
        _trayIcon = trayIcon;
        _settings = settings;
        _auth = auth;
        InitializeComponent();
        VersionText.Text = Updater.RunningVersion;
        _updater.Changed += () => Dispatcher.BeginInvoke(OnUpdaterChanged);
        _updateTimer.Tick += (_, _) => UpdateTick();
        _updateTimer.Start();
        if (App.JustUpdated) Loaded += (_, _) => Toast.Show($"Remote Desktop updated to version {Updater.RunningVersion}");
        _streamer = new ScreenStreamer(_ws)
        {
            Fps = _settings.Fps,
            JpegQuality = _settings.JpegQuality,
            MaxWidth = _settings.MaxStreamWidth,
        };
        _fs = new FsService(_ws);
        _transfers = new TransferList(_fs, PeerName);
        _downloadsOpener = new DownloadsFolderOpener(_transfers, _fs.IncomingDir,
            a => Dispatcher.BeginInvoke(DispatcherPriority.Background, a));
        // Posted like the transfer list's updates, so the list has heard the file is done.
        _fs.PushSaved += path => Dispatcher.BeginInvoke(() => _downloadsOpener.Saved(path));
        _clip = new ClipboardService(_ws.SendJson,
            peer => AllowStreamCheck.IsChecked == true && _auth.IsTrusted(peer),
            () => AllowFilesCheck.IsChecked == true,
            // A request is its sender's only on the connection it came in on.
            () => _ws.Generation);
        _privacy = new PrivacyOverlayManager(Dispatcher);
        _privacy.Changed += error =>
        {
            _streamer.RequestKeyframe();
            foreach (var peer in _peers) SendPrivacyState(peer.Id, error);
        };
        Closed += (_, _) => _privacy.Dispose();
        // Privacy normally survives session endings. An approved viewer may
        // explicitly request restoration when its viewing session ends.
        _streamer.StreamingChanged += streaming =>
        {
            if (!streaming) RestorePrivacyForEndedViewers();
        };
        // Once per run at most: the stream carries on as JPEG, and this says
        // why the graphics card's encoder was given up, for whoever is here.
        _streamer.H264Failed += why =>
            Toast.Show($"Screen sharing switched to JPEG until Remote Desktop restarts: {why}", 15_000);

        // Checked on the capture thread: use the persisted consent flag, not the CheckBox.
        _streamer.Gate = () => _settings.AllowRemoteControl && StreamStaysWithViewers;
        _ws.MayBroadcastVideo = () => _auth.AllPeersTrusted;
        // Viewers are only ever added once approved; one whose approval goes stops getting the stream.
        _auth.Changed += () =>
        {
            foreach (var viewer in _streamer.Regions.Viewers)
                if (!_auth.IsTrusted(viewer)) _streamer.Regions.RemoveViewer(viewer);
        };
        // Each row says whether that device is viewing this PC.
        _streamer.Regions.ViewersChanged += ShowDeviceRowsSoon;
        // BeginInvoke: the prompt brings this window up, which is no business of OnJson's.
        _auth.ApprovalNeeded += req => Dispatcher.BeginInvoke(() => ShowApprovalPrompt(req));
        // A prompt whose device left, or was answered in the devices list, would do nothing.
        _auth.Changed += CloseAnsweredPrompts;
        _auth.Changed += RefreshDeviceList;
        // A device that proves its key and is approved may be the one a window is waiting for.
        _auth.Changed += FindDevicesAgain;
        _linkTimer.Tick += (_, _) => CheckLinks(DateTime.UtcNow);
        Closed += (_, _) => _linkTimer.Stop();
        // A phone approved, or no longer approved, while its window is open is asked again.
        _auth.Changed += () => _phoneView?.TrustChanged();
        _auth.Changed += () =>
        {
            RestorePrivacyForEndedViewers();
            foreach (var peer in _peers) SendPrivacyState(peer.Id);
        };

        ServerUrlBox.Text = _settings.ServerUrl;
        SessionKeyBox.Text = _settings.SessionKey;
        DeviceNameBox.Text = _settings.DeviceName;
        OwnCodeText.Text = $"This device's code: {DeviceIdentity.ShortCode(_auth.OwnFingerprint)}";
        StartupCheck.IsChecked = _settings.StartWithWindows;
        AllowStreamCheck.IsChecked = _settings.AllowRemoteControl;
        AllowFilesCheck.IsChecked = _settings.AllowFileAccess;
        ExplorerMenuCheck.IsChecked = _settings.ExplorerMenu;
        _settingsInitialized = true;
        if (IsElevated())
        {
            ElevateButton.Visibility = Visibility.Collapsed;
            ElevateGrantedText.Visibility = Visibility.Visible;
            ElevateCaption.Text = "Admin-only windows like Task Manager can be viewed and controlled.";
            Title += " (administrator)";
        }
        if (AppProfile.Name is { } profile)
        {
            // A development copy beside the installed app: told apart by name,
            // and kept from the settings the two would otherwise share.
            Title += $" [{profile}]";
            StartupCheck.IsEnabled = false;
            ExplorerMenuCheck.IsEnabled = false;
            ElevateButton.IsEnabled = false;
        }

        // Frames are drawn below input and rendering, so a stream the PC cannot
        // keep up with costs frames rather than a frozen window.
        Action<Action> drawLater = draw => Dispatcher.BeginInvoke(DispatcherPriority.Background, draw);
        _phoneFeed = new PhoneFeed(DecodePhonePicture, _ws.SendJson,
            () => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency,
            drawVideo: PhoneVideoDecoded,
            // Said once, where the person at the PC will see it. The Stats readout has the reason.
            gaveUp: (phoneId, _) => Dispatcher.BeginInvoke(() =>
                Toast.Show($"This PC could not show {PeerName(phoneId)}'s video, so its screen is shown as pictures instead.")),
            connection: () => _ws.Generation);
        Closed += (_, _) => _phoneFeed.Dispose();
        _pcPatches = new FrameMailbox(MaxWaitingPatches, patch => _pcView?.OnPatch(patch), drawLater);

        // Never make the socket thread wait for the window: while it waits it
        // answers no pings, so the relay drops the PC, and the PC can neither
        // notice nor reconnect until the window catches up. The inbox keeps
        // the messages and the changes of state in order, and hands them to
        // the window one at a time.
        _inbox = new MessageInbox(DeliverFromInbox, deliver => Dispatcher.BeginInvoke(deliver))
        {
            Slow = (what, ms) => AppLog.Write($"Handling \"{what}\" took {ms / 1000.0:0.#} s."),
        };
        _ws.StateChanged += s => _inbox.PostState(s, _ws.Generation);
        _ws.JsonReceived += OnJsonReceived;
        _auth.Changed += PublishApproved;
        Closed += (_, _) =>
        {
            _watchdog?.Dispose();
            _input.Dispose();
        };
        _ws.BinaryReceived += OnBinary;
        _fs.TransferChanged += u => Dispatcher.BeginInvoke(() =>
        {
            // Null once that file has ended: a cancel can land between a chunk and its progress.
            if (_transfers.Apply(u) is not { } row) return;
            // Every device's transfers show here, so each names its device.
            if (u.HasProgress) TransferText.ShowTransfer(u.Sending, $"{u.Percent}% {u.Name} · {row.PeerName}");
            else if (u.Text is { } text) TransferText.Text = $"{text} · {row.PeerName}";
        });

        SetupTray();
        // Closing the window hides to the tray so paired devices can still
        // connect; the session only ends via the tray's Exit.
        Closing += OnClosingToTray;
        // Back from maximized, the window takes the height of the layout it shows now.
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Normal) return;
            if (_fullHeightOwed && !_simpleSized) Height = 800;
            _fullHeightOwed = false;
            FitSimpleView();
        };
        SourceInitialized += (_, _) => System.Windows.Interop.HwndSource
            .FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle).AddHook(NoteResizeByHand);

        // Launched at login (--minimized): come up in the tray, not on screen.
        // App.OnStartup shows the window regardless, so hide it once it's up — and
        // don't let it steal focus from whatever the user is doing meanwhile.
        // Started from Explorer to send files, only the window that sends them shows.
        if (App.StartMinimized || App.StartedToSend)
        {
            ShowActivated = false;
            Loaded += (_, _) => Hide();
        }

        // Refresh the login entry in the background (schtasks spawns processes):
        // it may predate --minimized, or point at an exe that has since moved.
        if (_settings.StartWithWindows)
            Task.Run(ApplyStartupRegistration);
        // And Explorer's menu, for the same reason.
        if (_settings.ExplorerMenu) ApplyExplorerMenu();

        // The copy this one replaced had its privacy screen up when it updated,
        // so it goes straight back up, before any viewer reconnects. Privacy
        // only ever covers a PC that allows remote control.
        if (App.RestorePrivacy && _settings.AllowRemoteControl)
        {
            try { _privacy.Enable(); }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    Toast.Show("Couldn't put the privacy screen back up after updating: " + ex.Message, 10000));
            }
        }

        if (_settings.AutoConnect && !string.IsNullOrWhiteSpace(_settings.SessionKey))
            Connect();
    }

    // ---------- tray ----------

    private void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = AppProfile.Name is { } profile ? $"Remote Desktop [{profile}]" : "Remote Desktop",
            Visible = _trayIcon,
        };
        try
        {
            var exe = Environment.ProcessPath!;
            _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch
        {
            _tray.Icon = System.Drawing.SystemIcons.Application;
        }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Transfers", null, (_, _) => ShowTransfers());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        _tray.BalloonTipClicked += (_, _) => _balloonClicked?.Invoke();
    }

    private void RestoreFromTray()
    {
        Show();
        // Left maximized if it was: the Start menu asks for a window already up.
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosingToTray(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true;
        Hide();
        if (!_trayTipShown)
        {
            _trayTipShown = true;
            _balloonClicked = null;
            _tray?.ShowBalloonTip(3000, "Remote Desktop is still running",
                "Paired devices can still connect. Right-click the tray icon and choose Exit to quit.",
                System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    private void ExitApp()
    {
        _exiting = true;
        _privacy.Disable();
        _streamer.Stop();
        _ws.Stop();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        Application.Current.Shutdown();
    }

    // ---------- updates ----------

    // The relay names the newest release; this PC downloads it straight away
    // and installs it once nobody has been using the app for a few minutes.

    /// <param name="checkedAgo">How long ago the relay had it from GitHub, if it said.</param>
    private void OnLatestRelease(string? version, TimeSpan? checkedAgo = null)
    {
        ForgetUpdateCheckProblem();
        // A development copy stays the build it is. Never hearing of a release
        // also keeps "update now" from a paired device from doing anything.
        if (AppProfile.Name != null) return;
        _updater.OnLatest(version, checkedAgo);
        _ = _updater.PrepareAsync();
        RefreshDeviceList(); // other PCs that are behind can now be asked to update
    }

    /// <summary>The relay's <c>latestChecked</c>: a whole number of seconds, or nothing usable.</summary>
    private static TimeSpan? SecondsAgo(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        // As a number read from text it is had as a double; one a program put there is whatever it was.
        double seconds;
        if (value.TryGetValue<double>(out var parsed)) seconds = parsed;
        else if (value.TryGetValue<long>(out var whole)) seconds = whole;
        else if (value.TryGetValue<int>(out var small)) seconds = small;
        else return null;
        return seconds >= 0 && seconds < 1e9 ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>The app can't update itself, so the user has to.</summary>
    private bool UpdateNeedsYou =>
        _updater.UpdateAvailable && _updater.Target == _updater.Latest &&
        _updater.State == Updater.Phase.Failed && !_updater.FailureIsTemporary;

    private void OnUpdaterChanged()
    {
        var latest = _updater.Latest;
        var phase = _updater.Target == latest ? _updater.State : Updater.Phase.Idle;
        var newer = _updater.UpdateAvailable;
        // Beside the version, whether there's a newer one; below, how that's going.
        string? text = null, detail = null, button = null;
        var detailBrush = "RdOnSurfaceVariantBrush";
        if (latest != null && !newer) text = Updater.UpToDateText(_updater.CheckedAt);
        else if (newer)
        {
            text = $"Version {latest} available";
            (detail, button, detailBrush) = phase switch
            {
                Updater.Phase.Downloading => ("Downloading…", null, detailBrush),
                Updater.Phase.Ready => ("Installs automatically when nobody is using this PC remotely.", "Update now", "RdGoodBrush"),
                Updater.Phase.Failed when _updater.FailureIsTemporary =>
                    ($"Couldn't download it yet: {_updater.Error} It tries again within the hour.", "Download", "RdWarnBrush"),
                Updater.Phase.Failed => ($"This PC couldn't update itself: {_updater.Error}", "Download", "RdWarnBrush"),
                Updater.Phase.Unsupported => (_updater.Error, "Download", detailBrush),
                _ => (null, null, detailBrush),
            };
        }
        // Nothing newer known: whatever the last check for updates ran into.
        if (!newer && _updateCheckProblem != null) (detail, detailBrush) = (_updateCheckProblem, "RdWarnBrush");
        UpdateText.Text = text ?? "";
        UpdateText.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        // A newer version is news; "up to date" stays a quiet caption.
        UpdateText.FontSize = newer ? 13 : 12;
        UpdateText.SetResourceReference(TextBlock.ForegroundProperty, newer ? "RdOnSurfaceBrush" : "RdOnSurfaceVariantBrush");
        UpdateDetail.Text = detail ?? "";
        UpdateDetail.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateDetail.SetResourceReference(TextBlock.ForegroundProperty, detailBrush);
        UpdateButton.Content = button;
        UpdateButton.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        // With a newer version known, its own button takes this place.
        CheckUpdatesButton.Visibility = newer ? Visibility.Collapsed : Visibility.Visible;
        CheckUpdatesButton.IsEnabled = _updateCheckTimer == null;
        CheckUpdatesButton.Content = _updateCheckTimer == null ? "Check for updates" : "Checking…";
        ApplySectionVisibility();

        // Waiting in the tray, the window can't say so; once per version.
        if (UpdateNeedsYou && _updateBalloonShownFor != latest)
        {
            _updateBalloonShownFor = latest;
            _balloonClicked = OpenReleasesPage;
            _tray?.ShowBalloonTip(10000, $"Remote Desktop {latest} is available",
                $"This PC couldn't update itself: {_updater.Error} Click to download it.",
                System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    // "Check for updates" asks the relay, which asks GitHub there and then
    // (or answers from a request it made moments ago) and answers this PC
    // alone with latest-answer. A new release it finds also comes as latest.

    private static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromSeconds(30);
    private const string UpdateCheckOffline = "Can't check for updates while this PC isn't connected.";
    private const string UpdateCheckFailed = "Couldn't check for updates just now. Try again in a few minutes.";
    private const string UpdateCheckUnanswered = "No answer from the relay. Try again in a few minutes.";

    /// <summary>Running while the relay's answer is awaited, and gives up on it.</summary>
    private DispatcherTimer? _updateCheckTimer;

    /// <summary>What the last check for updates ran into, until the relay next says how things stand.</summary>
    private string? _updateCheckProblem;

    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => CheckForUpdates();

    private void CheckForUpdates()
    {
        if (_updateCheckTimer != null) return;
        if (!_ws.SendToRelay(new JsonObject { ["type"] = "check-latest" }))
        {
            EndUpdateCheck(UpdateCheckOffline);
            return;
        }
        _updateCheckProblem = null;
        _updateCheckTimer = new DispatcherTimer { Interval = UpdateCheckTimeout };
        _updateCheckTimer.Tick += (_, _) => EndUpdateCheck(UpdateCheckUnanswered);
        _updateCheckTimer.Start();
        OnUpdaterChanged();
    }

    /// <summary>The relay's answer to "check for updates", or why there is none.</summary>
    private void EndUpdateCheck(string? problem)
    {
        _updateCheckTimer?.Stop();
        _updateCheckTimer = null;
        _updateCheckProblem = problem;
        OnUpdaterChanged();
    }

    private void ForgetUpdateCheckProblem()
    {
        if (_updateCheckProblem == null) return;
        _updateCheckProblem = null;
        OnUpdaterChanged();
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_updater.ReadyToInstall)
        {
            OpenReleasesPage();
            return;
        }
        // The screen is covered here, so this is someone viewing the PC.
        if (_privacy.IsEnabled && MessageBox.Show(this,
                "The privacy screen is on. Updating restarts this app, which uncovers this PC's screen for a few seconds, " +
                "until the new version puts the privacy screen back up.\n\nUpdate now anyway?",
                "Update now", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;
        InstallUpdate();
    }

    private static void OpenReleasesPage()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.ReleasesPage)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Toast.Show("Couldn't open the browser: " + ex.Message); }
    }

    private void UpdateTick()
    {
        if (!_updater.UpdateAvailable) return;
        if (!_updater.ReadyToInstall)
        {
            _idleMinutes = 0;
            _ = _updater.PrepareAsync(); // retries a failed download once its hour is up
            return;
        }
        _idleMinutes = IsIdleForUpdate() ? _idleMinutes + 1 : 0;
        if (_idleMinutes >= IdleMinutesBeforeUpdate) InstallUpdate();
    }

    /// <summary>Restarting now would interrupt nobody: no one is viewing this
    /// PC or moving files, and none of this app's windows is being used. Nor is
    /// the privacy screen up: it ends with the app, uncovering the screen until
    /// the new copy puts it back, and nobody has said that is all right.</summary>
    private bool IsIdleForUpdate() =>
        !_privacy.IsEnabled &&
        !_streamer.IsStreaming &&
        _transfers.ActiveCount == 0 &&
        _auth.Pending.Count == 0 &&
        _pcView == null && _phoneView == null && _fileExplorers.Count == 0 &&
        !CaptureOfferCard.AnyOpen &&
        !Application.Current.Windows.OfType<Window>().Any(w => w.IsActive);

    /// <summary>Swaps in the downloaded exe, starts it, and exits. False if that
    /// failed, in which case this copy keeps running.</summary>
    private bool InstallUpdate()
    {
        var args = RestartArguments(minimized: !IsVisible, privacy: _privacy.IsEnabled);
        try
        {
            _updater.Install(exe => System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = false }));
        }
        catch (Exception ex)
        {
            Toast.Show($"Couldn't install version {_updater.Latest}: {ex.Message}");
            return false;
        }
        ExitApp();
        return true;
    }

    /// <summary>What the updated copy starts with: it waits for this one to
    /// exit, says it was updated, stays in the tray if this one was there, and
    /// puts the privacy screen back up if this one had it up.</summary>
    internal static string RestartArguments(bool minimized, bool privacy) =>
        $"{App.RestartSwitch} {App.UpdatedSwitch}" +
        (minimized ? " " + App.MinimizedSwitch : "") +
        (privacy ? " " + App.PrivacySwitch : "");

    /// <summary>The <c>reason</c> of an update-status that failed only because
    /// the privacy screen is up. The device that asked can ask again with
    /// <c>evenIfPrivate</c>, once its user has said yes.</summary>
    internal const string PrivacyReason = "privacy";

    /// <summary>A trusted device asked this PC to update now, e.g. from the
    /// phone that is viewing it. It answers with update-status as it goes.</summary>
    /// <param name="evenIfPrivate">Its user said to update even though the
    /// privacy screen is up, which uncovers the screen while the app restarts.</param>
    private async Task UpdateForPeerAsync(string peerId, bool evenIfPrivate)
    {
        // Only on the connection the request came in on: after another, the id is not that device's.
        int connection = _ws.Generation;
        void Reply(string state, string? error = null, string? reason = null)
        {
            if (_ws.Generation != connection) return;
            _ws.SendJson(new JsonObject
            {
                ["type"] = "update-status",
                ["to"] = peerId,
                ["state"] = state,
                ["version"] = state == "current" ? Updater.RunningVersion : _updater.Latest,
                ["error"] = error,
                ["reason"] = reason,
            });
        }

        if (_updater.Latest == null)
        {
            Reply("failed", "The relay hasn't said which version is newest yet.");
            return;
        }
        if (!_updater.UpdateAvailable)
        {
            Reply("current");
            return;
        }
        // Apps before evenIfPrivate show this text; newer ones ask their user instead.
        const string privacyOn = "Its privacy screen is on, and restarting would uncover the screen. Turn privacy off, then update.";
        if (_privacy.IsEnabled && !evenIfPrivate)
        {
            Reply("failed", privacyOn, PrivacyReason);
            return;
        }
        Reply("updating");
        Toast.Show($"{PeerName(peerId)} asked this PC to update to version {_updater.Latest}");
        if (!await _updater.PrepareAsync(retryFailed: true))
        {
            Reply("failed", _updater.Error ?? "The download failed.");
            return;
        }
        if (_privacy.IsEnabled && !evenIfPrivate) Reply("failed", privacyOn, PrivacyReason); // turned on during the download
        else if (!InstallUpdate()) Reply("failed", _updater.Error ?? "Installing it failed.");
    }

    /// <summary>Asks another PC to update now.</summary>
    private void AskToUpdate(string peerId, bool evenIfPrivate = false)
    {
        var msg = new JsonObject { ["type"] = "update-now", ["to"] = peerId };
        if (evenIfPrivate) msg["evenIfPrivate"] = true;
        _ws.SendJson(msg);
        Toast.Show($"Asked {PeerName(peerId)} to update");
    }

    /// <summary>A PC this one asked to update has its privacy screen up, so
    /// it asks the person here whether to update it anyway.</summary>
    private void ConfirmUpdateDespitePrivacy(string peerId)
    {
        var name = PeerName(peerId);
        if (MessageBox.Show(this,
                $"{name}'s privacy screen is on. Updating restarts the app there, which uncovers its screen " +
                "for a few seconds, until the new version puts the privacy screen back up.\n\nUpdate it anyway?",
                $"Update {name}", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;
        if (_peers.All(p => p.Id != peerId))
        {
            Toast.Show($"{name} is no longer online.");
            return;
        }
        AskToUpdate(peerId, evenIfPrivate: true);
    }

    /// <summary>How a PC this one asked to update is getting on.</summary>
    private void OnPeerUpdateStatus(string peerId, JsonNode msg)
    {
        var name = PeerName(peerId);
        var version = ClipboardService.Str(msg["version"]);
        switch (ClipboardService.Str(msg["state"]))
        {
            case "updating":
                Toast.Show($"{name} is updating to version {version}. It reconnects when it restarts.");
                break;
            case "current":
                Toast.Show($"{name} is already up to date");
                break;
            case "failed" when ClipboardService.Str(msg["reason"]) == PrivacyReason:
                // The box is modal, so it opens after this message has been handled.
                Dispatcher.BeginInvoke(() => ConfirmUpdateDespitePrivacy(peerId));
                break;
            case "failed":
                Toast.Show($"{name} couldn't update: {ClipboardService.Str(msg["error"])}", 8000);
                break;
        }
    }

    // ---------- elevation & run at login ----------

    // Windows UIPI silently discards SendInput into higher-integrity windows
    // (Task Manager auto-elevates, so does any UAC-elevated app). Running this
    // app elevated is the supported way to control those remotely.

    internal static bool IsElevated()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        // The elevated copy may not inherit the profile, and would then start as the installed app.
        if (AppProfile.Name != null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = App.RestartSwitch,
            });
            ExitApp();
        }
        catch
        {
            // User declined the UAC prompt — keep running as-is.
        }
    }

    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsInitialized) return;
        _settings.StartWithWindows = StartupCheck.IsChecked == true;
        _settings.Save();
        ApplyStartupRegistration();
        ApplySectionVisibility();
    }

    private void ExplorerMenu_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsInitialized) return;
        _settings.ExplorerMenu = ExplorerMenuCheck.IsChecked == true;
        _settings.Save();
        if (ApplyExplorerMenu() && _settings.ExplorerMenu)
            Toast.Show($"Right-click files in File Explorer and choose {ExplorerMenu.Label}.", 6000);
    }

    /// <summary>Adds "Send to Remote Desktop" to Explorer's menu, pointing at this copy, or takes it away.</summary>
    /// <returns>Whether that worked.</returns>
    private bool ApplyExplorerMenu()
    {
        // The menu item has one name, and it belongs to the installed app.
        if (AppProfile.Name != null) return false;
        try
        {
            ExplorerMenu.Apply(_settings.ExplorerMenu, Environment.ProcessPath!, Microsoft.Win32.Registry.CurrentUser);
            return true;
        }
        catch (Exception ex)
        {
            Toast.Show("Couldn't change File Explorer's menu: " + ex.Message);
            return false;
        }
    }

    private void Consent_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsInitialized) return;
        _settings.AllowRemoteControl = AllowStreamCheck.IsChecked == true;
        if (!_settings.AllowRemoteControl)
        {
            _privacy.Disable();
            _input.Forget(null); // nor is what a viewer already asked for carried out
        }
        _settings.AllowFileAccess = AllowFilesCheck.IsChecked == true;
        _settings.Save();
        foreach (var peer in _peers) SendFileAccess(peer.Id);
        foreach (var peer in _peers) SendPrivacyState(peer.Id);
        // With control off, nobody is viewing this PC, though their windows stay open.
        ShowDeviceRows();
        ApplySectionVisibility();
    }

    private void SendFileAccess(string peerId)
    {
        if (!_auth.IsTrusted(peerId)) return;
        _ws.SendJson(new JsonObject
        {
            ["type"] = "file-access",
            ["to"] = peerId,
            ["allowed"] = _settings.AllowFileAccess && _auth.AllPeersTrusted,
        });
    }

    /// <summary>
    /// Register (or remove) launch-at-login matching the current elevation:
    /// a plain HKCU Run entry when not elevated, a highest-run-level scheduled
    /// task when elevated (the Run key cannot start elevated programs). Either
    /// way the app is launched with --minimized so a login doesn't pop the
    /// window open — it waits in the tray.
    /// </summary>
    private void ApplyStartupRegistration()
    {
        // The startup entry has one name, and it belongs to the installed app.
        if (AppProfile.Name != null) return;
        var exe = Environment.ProcessPath!;
        try
        {
            using var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run");
            run.DeleteValue("RemoteDesktopWin", throwOnMissingValue: false);
            RunSchtasks("/Delete /F /TN RemoteDesktopWin"); // stale task from an elevated install

            if (!_settings.StartWithWindows) return;
            if (IsElevated())
                RunSchtasks($"/Create /F /TN RemoteDesktopWin /SC ONLOGON /RL HIGHEST /TR \"\\\"{exe}\\\" {App.MinimizedSwitch}\"");
            else
                run.SetValue("RemoteDesktopWin", '"' + exe + "\" " + App.MinimizedSwitch);
        }
        catch (Exception ex)
        {
            Toast.Show("Could not update startup setting: " + ex.Message);
        }
    }

    private static void RunSchtasks(string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(5000);
        }
        catch { }
    }

    private void GenKey_Click(object sender, RoutedEventArgs e)
    {
        string key;
        do
        {
            var bytes = RandomNumberGenerator.GetBytes(24);
            key = Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        } while (SessionKeyPolicy.WeaknessOf(key) != null); // ~1 in 3000 random keys contains a run
        SessionKeyBox.Text = key;
    }

    private void Qr_Click(object sender, RoutedEventArgs e)
    {
        var key = SessionKeyBox.Text.Trim();
        if (string.IsNullOrEmpty(key))
        {
            MessageBox.Show("Enter or generate a session key first.", "Pair by QR code");
            return;
        }
        new QrWindow(ServerUrlBox.Text.Trim(), key) { Owner = this }.ShowDialog();
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => Connect();

    private void Connect()
    {
        _settings.ServerUrl = ServerUrlBox.Text.Trim();
        _settings.SessionKey = SessionKeyBox.Text.Trim();
        _settings.DeviceName = DeviceNameBox.Text.Trim();
        _settings.Save();

        var weakness = SessionKeyPolicy.WeaknessOf(_settings.SessionKey);
        if (weakness != null)
        {
            MessageBox.Show(
                $"This session key is too easy to guess: {weakness}.\n\n" +
                "Anyone who guesses the key gets full control of this computer — use Generate for a strong one.",
                "Weak session key");
            return;
        }
        _peers.Clear();
        _auth.Attach(_ws);
        _auth.OnSessionStart(Crypto.DeriveKeys(_settings.SessionKey).pairId); // wipes trust if the key changed
        RefreshDeviceList();
        _ws.Start(_settings.ServerUrl, _settings.SessionKey, _settings.DeviceName, _settings.DeviceUid);
    }

    private void OnState(string state)
    {
        // Called straight, as a test does, it is about the connection there is now.
        if (_deliveries == 0) _windowConnection = _ws.Generation;
        // Posted from the socket thread, so an exception here would end the app.
        try { ApplyState(state); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Ignored a state change that failed: {ex}"); }
    }

    private void ApplyState(string state)
    {
        _lastState = state;
        if (state != "connected")
        {
            // First, while each window still knows the id it was using: the
            // ids are dead, and when this PC is back they may be other devices'.
            EachLink(link => link.ConnectionLost());
            _phoneFeed.IdsDied();
            // And this PC as the one being viewed. Its screen goes to the
            // ids of its viewers, and those ids are dead: when the PC is
            // back, one of them may belong to a device that never asked to
            // view, and until the relay says who is there, a frame with
            // nobody to address goes to everybody. So the stream ends here,
            // with every viewer's viewport. A viewer that wants it back asks
            // again, once it has proved its key again.
            _streamer.Stop();
            _input.Forget(null); // and what its viewers asked for is not carried out
            _peers.Clear();
            _auth.ResetConnection(); // peer ids are stale after a drop
            CaptureOfferCard.PeerLeft(null);
            // After the cards, which cancel their own downloads.
            _fs.PeerLeft(null, RelayLostError(state));
            RefreshDeviceList();
            // The relay's answer went with the connection.
            if (_updateCheckTimer != null) EndUpdateCheck(UpdateCheckOffline);
        }
        // Back on the relay: each window's device is waited for from now.
        else EachLink(link => link.Connected(DateTime.UtcNow));
        UpdateStatusCard();
        foreach (var send in _sendWindows) send.DevicesChanged();
    }

    // ---------- windows that are open on a device ----------

    // A window sends to the id the relay gave its device, and ids do not
    // last: see DeviceLink. This is where the three kinds of window are told
    // that their device has gone, and are attached to it again when the same
    // approved key turns up in the session under another id.

    private IEnumerable<IDeviceWindow> DeviceWindows()
    {
        if (_phoneView is { } phone) yield return phone;
        if (_pcView is { } pc) yield return pc;
        foreach (var files in _fileExplorers) yield return files;
    }

    /// <summary>Makes a change to every window's link, and tells the windows it changed something for.</summary>
    private void EachLink(Func<DeviceLink, bool> change)
    {
        foreach (var window in DeviceWindows().ToList())
        {
            var was = window.Link.PeerId;
            if (change(window.Link)) window.LinkChanged(was);
        }
        WatchLinks();
    }

    private void WatchLinks() => _linkTimer.IsEnabled = DeviceWindows().Any(w => w.Link.GiveUpAt != null);

    /// <summary>
    /// Attaches each window whose device is away to that device, if it is in
    /// the session again: one that has proved the same key, and is approved.
    /// Never by its name, and never by the id it had.
    /// </summary>
    private void FindDevicesAgain() => EachLink(link =>
        link.Away && link.Identity != null &&
        _peers.FirstOrDefault(p => _auth.IsTrusted(p.Id) && _auth.FingerprintOf(p.Id) == link.Identity) is { } back &&
        link.Returned(back.Id, _auth.FingerprintOf(back.Id), DateTime.UtcNow));

    /// <summary>Has each window that has waited long enough for its device say so and close.</summary>
    private void CheckLinks(DateTime now)
    {
        foreach (var window in DeviceWindows().Where(w => w.Link.GaveUp(now)).ToList()) window.GaveUp();
        WatchLinks();
    }

    /// <summary>Why transfers failed, with this PC's own reason for the drop when it has
    /// one: the app keeps no log, and this is the clue to a connection that keeps dropping.</summary>
    private static string RelayLostError(string state)
    {
        const string lost = "The connection to the relay was lost";
        const string prefix = "disconnected: ";
        if (!state.StartsWith(prefix)) return lost;
        var why = state[prefix.Length..];
        var retry = why.IndexOf(" — retrying", StringComparison.Ordinal);
        return $"{lost} ({(retry >= 0 ? why[..retry] : why).TrimEnd('.')})";
    }

    private const string NoInternetText = "No internet connection. It reconnects by itself once you're back online.";

    private void UpdateStatusCard()
    {
        var s = _lastState;
        if (s == "connected")
        {
            StatusTitle.Text = "Connected";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("RdGoodBrush");
            StatusSubtitle.Text = _peers.Count == 0
                ? "No paired devices online"
                : "Paired: " + string.Join(", ", DeviceOrder.Sort(_peers, p => p.Device, _ => true, p => p.Name,
                    p => _auth.FingerprintOf(p.Id) ?? p.Id).Select(p => $"{p.Name} ({p.Device})"));
        }
        else if (s == "connecting")
        {
            StatusTitle.Text = "Connecting…";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("RdWarnBrush");
            StatusSubtitle.Text = _settings.ServerUrl;
        }
        else
        {
            StatusTitle.Text = "Not connected";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("RdDangerBrush");
            StatusSubtitle.Text =
                !s.StartsWith("disconnected") ? "Save & connect to join the session"
                // app.log keeps the lookup that failed; here it is what that nearly always means.
                : s.StartsWith("disconnected: " + WsClient.NoInternet) ? NoInternetText
                : s;
        }
        ApplySectionVisibility();
    }

    /// <summary>
    /// Once connected with devices in the session the window slims down to the
    /// essentials: the devices list and any incomplete permissions, with the
    /// window shrunk to fit. Everything else hides behind "Show more settings".
    /// Outside that state the full layout is shown, as before.
    /// </summary>
    private void ApplySectionVisibility()
    {
        bool compact = _lastState == "connected" && _peers.Count > 0;
        bool extras = !compact || _extrasShown;

        SessionCard.Visibility = extras ? Visibility.Visible : Visibility.Collapsed;
        StatusCard.Visibility = extras ? Visibility.Visible : Visibility.Collapsed;
        ComputerCard.Visibility = extras ? Visibility.Visible : Visibility.Collapsed;
        // Also when this PC can't update itself, so the Download button is in reach.
        VersionCard.Visibility = extras || UpdateNeedsYou ? Visibility.Visible : Visibility.Collapsed;

        bool detail = !compact || _accessExpanded;
        AccessDetailPanel.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
        AccessSummaryText.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        AccessToggleButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        AccessToggleButton.Content = detail ? "\uE70E" : "\uE70D"; // chevron up / down
        AccessToggleButton.ToolTip = detail ? "Hide the permission switches" : "Show the permission switches";

        int granted = (AllowStreamCheck.IsChecked == true ? 1 : 0)
                    + (AllowFilesCheck.IsChecked == true ? 1 : 0)
                    + (StartupCheck.IsChecked == true ? 1 : 0)
                    + (IsElevated() ? 1 : 0);
        AccessSummaryText.Text = $"{granted}/4 permissions granted";
        AccessCard.Visibility = extras || granted < 4 ? Visibility.Visible : Visibility.Collapsed;

        MoreButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = _extrasShown ? "Hide extra settings" : "Show more settings";

        // The simple view holds far less content, so let the window hug it
        // (it re-fits as devices come and go); restore the tall fixed window
        // whenever the full layout is back.
        bool simple = compact && !_extrasShown;
        if (simple != _simpleSized)
        {
            _simpleSized = simple;
            _simpleHeightChosen = false;
            _fullHeightOwed = false;
            if (simple)
            {
                MinHeight = 240;
                FitSimpleView();
            }
            else
            {
                MinHeight = 600;
                if (WindowState == WindowState.Normal) Height = 800;
                else _fullHeightOwed = true;
            }
        }
    }

    /// <summary>
    /// Fits the simple view's height to what it shows, up to <see cref="SimpleViewMaxHeight"/>,
    /// while the window is neither maximized nor sized by hand. Not with
    /// SizeToContent and MaxHeight: WPF holds a maximized window to both, so it
    /// covered only the top of the screen.
    /// </summary>
    private void FitSimpleView()
    {
        if (!_simpleSized || _simpleHeightChosen || WindowState != WindowState.Normal) return;
        // Not laid out yet: the first layout reports the content's height.
        if (ContentScroller.ActualHeight == 0) return;
        double frame = ActualHeight - ContentScroller.ActualHeight;
        Height = Math.Clamp(ContentScroller.ExtentHeight + frame, MinHeight, SimpleViewMaxHeight);
    }

    // The content's height changes as cards and device rows come and go.
    private void ContentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0) FitSimpleView();
    }

    // WM_SIZING comes only while the user drags an edge of the window: the
    // height they give the simple view then stays, as it did under SizeToContent.
    private IntPtr NoteResizeByHand(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SIZING = 0x0214;
        if (msg == WM_SIZING && _simpleSized) _simpleHeightChosen = true;
        return IntPtr.Zero;
    }

    private void AccessToggle_Click(object sender, RoutedEventArgs e)
    {
        _accessExpanded = !_accessExpanded;
        ApplySectionVisibility();
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        _extrasShown = !_extrasShown;
        ApplySectionVisibility();
    }

    private void OnJsonReceived(JsonNode msg)
    {
        // On the socket thread nothing may throw: a type that is not text is no type.
        var type = msg["type"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        // What a phone says about its stream is read here, on the socket
        // thread, where it is still in order with the frames behind it. The
        // window hears the rest of the message later, like any other.
        if (type == "screen-info") _phoneFeed.OnScreenInfo(msg);
        // And its answer to a ping is timed here, not when the window gets to
        // it; so is a PC's, for the bars on the window that views it.
        else if (type == "diagnostic-pong")
        {
            _phoneFeed.OnPong(msg);
            _pcView?.OnPong(msg);
        }
        // A viewer's Stats asking what this PC has to say for itself. Answered
        // here: it is wanted most when the window is not answering.
        if (type == "diagnostic-report-get")
        {
            AnswerReport(msg);
            return;
        }
        // fs-begin is the exception: it opens the file that the chunks behind
        // it are written to, and chunks are written on the socket thread.
        if (type == "fs-begin")
            Dispatcher.Invoke(() =>
            {
                _deliveries++;
                try { OnJson(msg); }
                finally { _deliveries--; }
            });
        else _inbox.Post(msg, _ws.Generation);
    }

    /// <summary>Hands this window the next thing the socket thread heard.</summary>
    private void DeliverFromInbox(MessageInbox.Item item)
    {
        long arrivedBefore = _arrivedAt;
        _arrivedAt = item.ArrivedAt;
        _windowConnection = item.Connection;
        _deliveries++;
        try
        {
            if (item.State is { } state) OnState(state);
            else OnJson(item.Message!);
        }
        finally
        {
            _deliveries--;
            _arrivedAt = arrivedBefore;
        }
    }

    /// <summary>
    /// Says which devices are approved, for the one question that is answered
    /// off this window's thread (<see cref="AnswerReport"/>), together with
    /// the connection that is true of. An id is a device's only on the
    /// connection it was approved on, and the window may still be working
    /// through an earlier connection's messages when the socket is on the
    /// next: whoever reads this must be on the same connection, or take
    /// nobody for approved.
    /// </summary>
    private void PublishApproved() =>
        _approved = new Approved(_windowConnection, new HashSet<string>(_auth.TrustedPeerIds));

    /// <summary>
    /// Sends an approved device this PC's account of itself (see <see
    /// cref="HostReport"/>). On the socket thread, where nothing may throw.
    /// </summary>
    private void AnswerReport(JsonNode msg)
    {
        try
        {
            var from = ClipboardService.Str(msg["from"]);
            var approved = _approved;
            if (from == null || approved.Connection != _ws.Generation || !approved.Ids.Contains(from)) return;

            int viewers = _streamer.Regions.Viewers.Length;
            string stream = !_streamer.IsStreaming || viewers == 0
                ? "not sending this screen to anybody"
                : $"sending this screen to {(viewers == 1 ? "1 device" : viewers + " devices")} as " +
                  (_streamer.ActiveCodec == "h264" ? "H.264" : $"JPEG {_streamer.ActiveQuality}") +
                  $", {_streamer.ActiveFps} FPS, " +
                  (_streamer.ActiveWidth > 0 ? $"{_streamer.ActiveWidth} px wide" : "full size");
            var (monitors, width, height) = HostReport.Screen();
            _ws.SendJson(new JsonObject
            {
                ["type"] = "diagnostic-report",
                ["to"] = from,
                ["reqId"] = ClipboardService.Str(msg["reqId"]),
                ["report"] = HostReport.Build(new HostReport.Facts(
                    _settings.DeviceName, Updater.RunningVersion, _elevated, DateTime.UtcNow - Started, _inbox.Look(),
                    monitors, width, height, HostReport.SecondsSinceInput(),
                    stream, ScreenStreamer.H264Note, _ws.QueuedBinaryBytes, _ws.VideoFramesDropped, AppLog.Recent())),
            });
        }
        catch { }
    }

    /// <summary>
    /// Starts watching this window's thread for stalls (see <see
    /// cref="UiWatchdog"/>). The app itself asks for it; a window that a test
    /// builds is not watched.
    /// </summary>
    internal void WatchForStalls() => _watchdog ??= new UiWatchdog(
        answer => Dispatcher.BeginInvoke(DispatcherPriority.Send, answer), _inbox.Look, AppLog.Write, StallDump.Request);

    /// <summary>
    /// Has a viewer's input carried out: off this window's thread, in the
    /// order asked for, and not at all once it has waited too long (see <see
    /// cref="RemoteInputQueue"/>). Whether the viewer may send input was
    /// decided before this.
    /// </summary>
    private void Inject(RemoteInputQueue.Kind kind, string? from, Action act) =>
        _input.Post(kind, from, _arrivedAt != 0 ? _arrivedAt : MessageInbox.Now(), act);

    /// <summary>The phone feed's thread: turns the newest picture into a
    /// bitmap there, and leaves it for the window to show when it next can.</summary>
    private void DecodePhonePicture(PhonePicture picture)
    {
        if (_phoneView is not { } view || view.Decode(picture.Data, picture.Offset, picture.Length) is not { } decoded) return;
        lock (_phonePictureLock)
        {
            _phonePicture = (view, decoded, picture.Header);
            if (_phoneDrawPosted) return;
            _phoneDrawPosted = true;
        }
        // Drawn below input and rendering, so a stream the PC cannot keep up
        // with costs pictures rather than a frozen window.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowPhonePicture);
    }

    private void ShowPhonePicture()
    {
        (PhoneViewWindow View, PhoneViewWindow.DecodedPicture Picture, PhoneFrameHeader? Header)? waiting;
        lock (_phonePictureLock)
        {
            waiting = _phonePicture;
            _phonePicture = null;
            _phoneDrawPosted = false;
        }
        // Not into a window that has been closed, or opened on another phone, meanwhile.
        if (waiting is not { } latest || !ReferenceEquals(latest.View, _phoneView)) return;
        latest.View.ShowPicture(latest.Picture);
        // For the readout: this is the moment the picture's age is counted to.
        _phoneFeed.Drawn(latest.Header);
    }

    /// <summary>The phone feed's thread: a video picture has been decoded.
    /// It is left for the window to show when it next can; one that the
    /// window has not shown by the time the next is ready is passed over.</summary>
    private void PhoneVideoDecoded(PhoneVideoPicture picture)
    {
        if (_phoneView is not { } view)
        {
            _phoneFeed.Video.Return(picture);
            return;
        }
        view.Look(picture);
        _phoneFeed.Video.Publish(picture);
        lock (_phonePictureLock)
        {
            if (_phoneVideoPosted) return;
            _phoneVideoPosted = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowPhoneVideo);
    }

    private void ShowPhoneVideo()
    {
        lock (_phonePictureLock) _phoneVideoPosted = false;
        if (_phoneFeed.Video.Take() is not { } picture) return;
        try
        {
            // Not into a window that has been closed, or opened on another phone, meanwhile.
            if (_phoneView is not { } view || !ReferenceEquals(picture.Owner, view)) return;
            view.ShowVideo(picture);
            _phoneFeed.Drawn(picture.Header);
        }
        finally
        {
            _phoneFeed.Video.Return(picture);
        }
    }

    private void OnJson(JsonNode msg)
    {
        // Called straight, as a test does, it is about the connection there is now.
        if (_deliveries == 0) _windowConnection = _ws.Generation;
        // Posted from the socket thread: an exception here would end the app,
        // and under Invoke one malformed message would drop the relay connection.
        try { HandleJson(msg); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Ignored a message that failed: {ex}"); }
    }

    private void HandleJson(JsonNode msg)
    {
        var from = msg["from"]?.GetValue<string>();
        // Host-side consent: the toggle must be on AND the sender must be an
        // approved device (see PROTOCOL.md, "Device authentication").
        bool controlAllowed = AllowStreamCheck.IsChecked == true && _auth.IsTrusted(from);

        var type = msg["type"]?.GetValue<string>();
        // Only the relay says who is in the session, and its own messages
        // have no sender. From a device, these are a device posing as the
        // relay, whether or not it encrypted them.
        if (from != null && type is "welcome" or "peer-joined" or "peer-left" or "error" or "latest" or "latest-checked"
                or "latest-answer") return;

        switch (type)
        {
            case "welcome":
                // The relay has said who is in the session. Until each of
                // them has proved an approved key, nothing is broadcast.
                _auth.OnSessionKnown();
                _peers.Clear();
                foreach (var p in msg["peers"]!.AsArray())
                    _peers.Add(Peer.From(p!));
                foreach (var p in _peers)
                    _auth.OnPeerJoined(p.Id, p.Name, p.Device);
                RefreshDeviceList();
                OnLatestRelease(ClipboardService.Str(msg["latest"]), SecondsAgo(msg["latestChecked"]));
                break;

            case "latest":
                // Only the relay's own word counts; a peer's message carries "from".
                // It is sent the moment the relay sees the release, so it was checked now.
                if (from == null) OnLatestRelease(ClipboardService.Str(msg["version"]), TimeSpan.Zero);
                break;

            case "latest-checked":
                // The relay asked GitHub again and there is nothing newer.
                if (from != null) break;
                ForgetUpdateCheckProblem();
                if (AppProfile.Name == null) _updater.OnChecked();
                break;

            case "latest-answer":
            {
                // The relay's answer to this PC's "check for updates": the newest
                // release as it last had it from GitHub, and whether GitHub failed
                // to answer this time.
                if (from != null) break;
                var answered = ClipboardService.Str(msg["latest"]);
                OnLatestRelease(answered, SecondsAgo(msg["latestChecked"]));
                bool failed = msg["failed"] is JsonValue f && f.TryGetValue<bool>(out var didFail) && didFail;
                EndUpdateCheck(failed || answered == null ? UpdateCheckFailed : null);
                break;
            }

            case "update-now":
                // Another device saw this PC is behind and asked it to update now.
                if (_auth.IsTrusted(from) && from != null)
                    _ = UpdateForPeerAsync(from, msg["evenIfPrivate"] is JsonValue v && v.TryGetValue<bool>(out var anyway) && anyway);
                break;

            case "update-status":
                if (from != null) OnPeerUpdateStatus(from, msg);
                break;

            case "peer-joined":
                var joined = Peer.From(msg["peer"]!);
                _peers.Add(joined);
                _auth.OnPeerJoined(joined.Id, joined.Name, joined.Device);
                RefreshDeviceList();
                Toast.Show($"{joined.Name} ({joined.Device}) is online");
                break;

            case "peer-left":
                var leftId = msg["id"]?.GetValue<string>();
                var leftName = PeerName(leftId);
                _peers.RemoveAll(p => p.Id == leftId);
                if (leftId != null)
                {
                    // A window open on it waits for the same device to come
                    // back: a phone whose connection dropped is in the session
                    // again a moment later, under a new id. Before the id is
                    // forgotten, so the window is never taken for unapproved.
                    EachLink(link => link.Left(leftId, DateTime.UtcNow));
                    _auth.OnPeerLeft(leftId);
                    _input.Forget(leftId);
                    // Drop their viewport, or the stream stays cropped to a
                    // region nobody is looking at any more.
                    _streamer.Regions.RemoveViewer(leftId);
                    CaptureOfferCard.PeerLeft(leftId);
                    _fs.PeerLeft(leftId, $"{leftName} went offline");
                }
                RefreshDeviceList();
                break;

            case "error":
                StatusSubtitle.Text = "Error: " + msg["message"]?.GetValue<string>();
                break;

            case "auth-challenge":
            case "auth-response":
                _auth.HandleJson(msg);
                break;

            case "auth-result":
                OnAuthResult(from, msg["status"]?.GetValue<string>());
                break;

            case "get-file-access":
                if (from != null) SendFileAccess(from);
                break;

            case "diagnostic-ping":
                if (_auth.IsTrusted(from) && from != null)
                {
                    var pong = new JsonObject
                    {
                        ["type"] = "diagnostic-pong",
                        ["nonce"] = msg["nonce"]?.GetValue<long>() ?? -1,
                        ["hostQueueBytes"] = _ws.QueuedBinaryBytes,
                        // Report what the stream is actually doing after
                        // adaptation, not the configured ceiling — the whole
                        // point of the panel is to show where it settled.
                        ["targetFps"] = _streamer.ActiveFps,
                        ["jpegQuality"] = _streamer.ActiveQuality,
                        ["maxWidth"] = _streamer.ActiveWidth,
                        ["codec"] = _streamer.ActiveCodec,
                        ["to"] = from,
                    };
                    // Which graphics-card encoder this PC streams with, or
                    // why it stopped using one. Left out until there is
                    // anything to say; viewers before it ignore it.
                    if (ScreenStreamer.H264Note is { } note) pong["h264Note"] = note;
                    _ws.SendJson(pong);
                }
                break;

            case "start-view":
                if (controlAllowed)
                {
                    if (from != null)
                    {
                        _streamer.Regions.AddViewer(from);
                        if (msg["autoUnprivacy"] is JsonValue option &&
                            option.TryGetValue<bool>(out var restore) && restore)
                            _autoUnprivacyViewers.Add(from);
                        else _autoUnprivacyViewers.Remove(from);
                    }
                    _streamer.Start();
                    _streamer.RequestKeyframe(); // joining mid-stream needs a full frame
                    if (from != null) SendPrivacyState(from);
                    Toast.Show($"{PeerName(from)} started viewing this screen");
                }
                break;

            case "view-region":
                // The viewer is telling us which part of the desktop it can
                // actually show, so we stop encoding the rest.
                if (_auth.IsTrusted(from) && from != null)
                {
                    _streamer.Regions.SetRegion(from, new ViewRegion(
                        msg["x"]?.GetValue<double>() ?? 0,
                        msg["y"]?.GetValue<double>() ?? 0,
                        msg["w"]?.GetValue<double>() ?? 1,
                        msg["h"]?.GetValue<double>() ?? 1,
                        msg["outW"]?.GetValue<int>() ?? 0,
                        msg["outH"]?.GetValue<int>() ?? 0));
                    _streamer.Regions.SetH264(from, msg["h264"]?.GetValue<bool>() ?? false);
                }
                break;

            case "request-keyframe":
                if (_auth.IsTrusted(from)) _streamer.RequestKeyframe();
                break;

            case "stop-view":
                if (!_auth.IsTrusted(from)) break;
                if (from != null) _streamer.Regions.RemoveViewer(from);
                _streamer.Stop();
                Toast.Show($"{PeerName(from)} stopped viewing this screen");
                break;

            case "get-privacy-state":
                if (from != null) SendPrivacyState(from);
                break;

            case "privacy-mode":
                if (!controlAllowed || from == null) break;
                if (msg["enabled"] is not JsonValue value || !value.TryGetValue<bool>(out var enabled)) break;
                try
                {
                    if (enabled)
                    {
                        if (!StreamStaysWithViewers || !_streamer.IsStreaming || !_streamer.Regions.IsViewing(from))
                        {
                            SendPrivacyState(from, "Start viewing the desktop before enabling privacy.");
                            break;
                        }
                        _privacy.Enable();
                    }
                    else _privacy.Disable();
                    SendPrivacyState(from);
                }
                catch (Exception ex) { SendPrivacyState(from, ex.Message); }
                break;

            case "cad":
                if (controlAllowed) InputInjector.CtrlAltDel();
                break;

            case "mouse":
                if (!controlAllowed) break;
                var action = msg["action"]!.GetValue<string>();
                var x = msg["x"]!.GetValue<double>();
                var y = msg["y"]!.GetValue<double>();
                if (action == "move") Inject(RemoteInputQueue.Kind.Move, from, () => InputInjector.MouseMove(x, y));
                else
                {
                    var button = msg["button"]?.GetValue<string>() ?? "left";
                    bool down = action == "down";
                    Inject(down ? RemoteInputQueue.Kind.Other : RemoteInputQueue.Kind.Release, from,
                        () => InputInjector.MouseButton(button, down, x, y));
                }
                break;

            case "scroll":
                if (controlAllowed)
                {
                    var wheelX = msg["dx"]?.GetValue<double>() ?? 0;
                    var wheelY = msg["dy"]?.GetValue<double>() ?? 0;
                    Inject(RemoteInputQueue.Kind.Other, from, () => InputInjector.Scroll(wheelX, wheelY));
                }
                break;

            case "key":
                if (controlAllowed)
                {
                    var keyCode = msg["code"]!.GetValue<string>();
                    var keyAction = msg["action"]?.GetValue<string>() ?? "press";
                    Inject(keyAction == "up" ? RemoteInputQueue.Kind.Release : RemoteInputQueue.Kind.Other, from,
                        () => InputInjector.KeyEvent(keyCode, keyAction));
                }
                break;

            case "text":
                if (controlAllowed)
                {
                    var typed = msg["text"]?.GetValue<string>() ?? "";
                    Inject(RemoteInputQueue.Kind.Other, from, () => InputInjector.TypeText(typed));
                }
                break;

            // Clipboard requests need the control switch, which the service
            // checks when each one's turn comes and answers with an error.
            // Unapproved peers get no answer at all.
            case "clip-get":
                if (_auth.IsTrusted(from) && from != null)
                    _ = _clip.HandleGetAsync(from, ClipboardService.Str(msg["reqId"]),
                        press: ClipboardService.Flag(msg["press"], true));
                break;

            case "clip-set":
                if (_auth.IsTrusted(from) && from != null)
                    _ = _clip.HandleSetAsync(msg, from, PeerName(from));
                break;

            case "clip-get-result":
                if (_pcView != null && _pcView.IsOn(from)) _pcView.OnClipResult(msg);
                // What a phone copied goes on this PC's clipboard: only an approved phone's.
                else if (_phoneView != null && _phoneView.IsOn(from) && _auth.IsTrusted(from)) _phoneView.OnClipResult(msg);
                break;
            case "clip-set-result":
                if (_pcView != null && _pcView.IsOn(from)) _pcView.OnPasteResult(msg);
                break;

            case "screen-info":
                var siW = msg["width"]?.GetValue<int>() ?? 0;
                var siH = msg["height"]?.GetValue<int>() ?? 0;
                if (_phoneView != null && _phoneView.IsOn(from))
                    _phoneView.OnScreenInfo(siW, siH, msg["typing"]?.GetValue<bool>() ?? false,
                        // Whether it can be asked for smooth video. Only an approved phone's word puts a row in the menu.
                        _auth.IsTrusted(from) && msg["smooth"] is JsonValue smooth && smooth.TryGetValue<string>(out var word) ? word : null);
                if (_pcView != null && _pcView.IsOn(from))
                    _pcView.OnScreenInfo(siW, siH, msg["desktopWidth"]?.GetValue<int>() ?? 0, msg["desktopHeight"]?.GetValue<int>() ?? 0);
                break;

            case "phone-state":
                // The phone being viewed says what its menu can offer, and its volume.
                if (_phoneView != null && _phoneView.IsOn(from) && msg is JsonObject phoneState)
                    _phoneView.OnPhoneState(phoneState);
                break;

            case "lock-state":
                // The phone being viewed says whether its screen is on and whether it is locked.
                if (_phoneView != null && _phoneView.IsOn(from) && msg is JsonObject lockState)
                    _phoneView.OnLockState(lockState);
                break;

            case "smooth-status":
                // The phone being viewed says how a request for smooth video went, in
                // words of its own that are shown: only an approved phone's are.
                if (_phoneView != null && _phoneView.IsOn(from) && _auth.IsTrusted(from) && msg is JsonObject smoothStatus)
                    _phoneView.OnSmoothStatus(smoothStatus);
                break;

            case "fs-list":
            case "fs-get":
            case "fs-begin":
            case "fs-end":
            case "fs-cancel":
                // File chunks are broadcast like video, so serving also requires
                // that no unapproved device is present in the session.
                _fs.HandleJson(msg, peerAccessAllowed:
                    AllowFilesCheck.IsChecked == true && _auth.IsTrusted(from) && _auth.AllPeersTrusted);
                break;

            case "fs-offer":
                // A phone just took a photo, video or screenshot. Only an
                // approved device may put a card on this screen.
                if (_auth.IsTrusted(from) && from != null &&
                    CaptureOffer.Parse(_ws, _fs, from, PeerName(from), msg, a => Dispatcher.BeginInvoke(a)) is { } offer)
                    CaptureOfferCard.Show(offer);
                break;

            case "fs-list-result":
                _fileExplorers.FirstOrDefault(w => w.IsOn(from))?.OnListResult(msg);
                break;
            case "fs-saved":
                // The answer to a file this PC sent, which an upload waits for.
                _fs.HandleJson(msg, peerAccessAllowed: false);
                _fileExplorers.FirstOrDefault(w => w.IsOn(from))?.OnUploadResult(msg);
                break;
        }
    }

    private void SendPrivacyState(string peerId, string? error = null)
    {
        if (!_auth.IsTrusted(peerId)) return;
        _ws.SendJson(new JsonObject
        {
            ["type"] = "privacy-state",
            ["to"] = peerId,
            ["enabled"] = _privacy.IsEnabled,
            ["supported"] = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041),
            ["allowed"] = _settings.AllowRemoteControl && StreamStaysWithViewers,
            ["error"] = error,
        });
    }

    /// <summary>
    /// Whether the screen can go out without reaching a device that is not
    /// approved. Frames are addressed to approved viewers alone, and a relay
    /// that says so in its welcome delivers them only there, so a device
    /// waiting at a prompt here is never sent one. An older relay broadcasts
    /// every frame, and any key holder can decrypt it, so there the stream
    /// waits until everybody in the session is approved. Any thread.
    /// </summary>
    private bool StreamStaysWithViewers => _auth.AllPeersTrusted || _ws.RelayAddressesBinary;

    private void RestorePrivacyForEndedViewers()
    {
        if (_autoUnprivacyViewers.RemoveWhere(id =>
                !_auth.IsTrusted(id) || !_streamer.Regions.IsViewing(id)) > 0)
            _privacy.Disable();
    }

    /// <summary>A peer told us where we stand with it (we are the viewer here).</summary>
    private void OnAuthResult(string? from, string? status)
    {
        if (from == null) return;
        switch (status)
        {
            case "trusted":
                // Approved (possibly after a prompt): re-request any stream whose
                // start-view was dropped while we were still unapproved.
                if (_pcView != null && _pcView.IsOn(from)) _pcView.ResendStartView();
                if (_phoneView != null && _phoneView.IsOn(from)) _phoneView.ResendStartView();
                break;
            case "pending":
                // Someone there has to answer: a window that is waiting for that device waits afresh.
                foreach (var window in DeviceWindows()) window.Link.StillAsking(from, DateTime.UtcNow);
                Toast.Show($"{PeerName(from)} is asking its user to approve this device — " +
                           $"code {DeviceIdentity.ShortCode(_auth.OwnFingerprint)}");
                break;
            case "denied":
                // It will send this PC nothing: a viewer left open would show
                // nothing, or its last picture from before, for good.
                if (_pcView != null && _pcView.IsOn(from)) _pcView.Close();
                if (_phoneView != null && _phoneView.IsOn(from)) _phoneView.Close();
                Toast.Show($"{PeerName(from)} denied this device access");
                break;
            case "revoked":
            case "disconnected":
                if (_pcView != null && _pcView.IsOn(from)) _pcView.Close();
                if (_phoneView != null && _phoneView.IsOn(from)) _phoneView.Close();
                if (from != null) _streamer.Regions.RemoveViewer(from);
                _streamer.Stop(); // a full hang-up: stop streaming to them too
                Toast.Show(status == "revoked"
                    ? $"{PeerName(from)} revoked this device's access"
                    : $"{PeerName(from)} ended this device's session");
                break;
        }
    }

    private void ShowApprovalPrompt(PeerAuth.PendingRequest req)
    {
        // Posted, so by now the device may have left or been answered in the devices list.
        if (!_auth.Pending.Any(p => p.Fingerprint == req.Fingerprint)) return;
        RestoreFromTray();
        if (_approvalPrompts.TryGetValue(req.Fingerprint, out var open)) open.Activate();
        else PromptFor(req).Show();
    }

    /// <summary>The prompt for this request, wired up and kept track of, not yet shown.</summary>
    private ApprovalPrompt PromptFor(PeerAuth.PendingRequest req)
    {
        var prompt = new ApprovalPrompt(req);
        if (IsVisible) prompt.Owner = this; // only a window that has been shown can own one
        prompt.Allowed += () => _auth.Approve(req.Fingerprint);
        prompt.Denied += () => _auth.Deny(req.Fingerprint);
        prompt.Closed += (_, _) => _approvalPrompts.Remove(req.Fingerprint);
        _approvalPrompts[req.Fingerprint] = prompt;
        return prompt;
    }

    private void CloseAnsweredPrompts()
    {
        foreach (var (fingerprint, prompt) in _approvalPrompts.ToList())
            if (!_auth.Pending.Any(p => p.Fingerprint == fingerprint)) prompt.Close();
    }

    private void OnBinary(byte[] data)
    {
        if (data.Length == 0) return;
        switch (data[0])
        {
            case 1: // full-frame JPEG (phone host on an older app, or with an older viewer beside this one)
            case 5: // the same behind a header naming its stream (phone host)
                _phoneFeed.OnFrame(data);
                break;
            case 2: // file chunk
                _fs.HandleFileChunk(data);
                break;
            case 3: // dirty-rect screen patch (Windows host)
                _pcPatches.Post(data);
                break;
            // No case 4: this viewer does not decode H.264, so it never sets
            // h264 on its view-region, and a host will not put a session on
            // that path unless every viewer in it has.
        }
    }

    /// <summary>Rebuild the devices list: online peers (with their trust state)
    /// plus trusted devices that are currently offline. Each row carries its
    /// own action buttons (approve/deny, view/files, disconnect/revoke).</summary>
    private void RefreshDeviceList()
    {
        foreach (var peer in _peers) SendFileAccess(peer.Id);
        ShowDeviceRows();
    }

    private bool _rowsPosted;

    /// <summary>Who is viewing changed. The rows are shown again once the
    /// message that changed it is handled, so a burst of changes (a stream
    /// that stops with everyone's viewport) redraws them once.</summary>
    private void ShowDeviceRowsSoon()
    {
        if (_rowsPosted) return;
        _rowsPosted = true;
        Dispatcher.BeginInvoke(() =>
        {
            _rowsPosted = false;
            ShowDeviceRows();
        });
    }

    /// <summary>The rows of the devices list, from what this PC knows now.
    /// Unlike <see cref="RefreshDeviceList"/>, tells the devices nothing.</summary>
    private void ShowDeviceRows()
    {
        var good = (System.Windows.Media.Brush)FindResource("RdGoodBrush");
        var warn = (System.Windows.Media.Brush)FindResource("RdWarnBrush");
        var offline = (System.Windows.Media.Brush)FindResource("RdOfflineBrush");

        var rows = new List<DeviceRow>();
        foreach (var p in _peers)
        {
            var fp = _auth.FingerprintOf(p.Id);
            var trusted = _auth.IsTrusted(p.Id);
            var pending = _auth.Pending.Any(r => r.PeerId == p.Id);
            // The green dot already says "online", so the text only adds what
            // the dot can't: the code, and why a device isn't approved yet.
            var status =
                trusted ? "" :
                pending ? "waiting for your approval" :
                fp != null ? "not approved" :
                "Verifying…";
            var code = fp == null ? "" : $"Code {DeviceIdentity.ShortCode(fp)}";
            var subtitle = code.Length > 0 && status.Length > 0 ? $"{code} — {status}" : code + status;
            var standing = StandingOf(p.Id);
            // Only an approved device is let in, and only while control is allowed.
            var viewing = trusted && _settings.AllowRemoteControl && _streamer.Regions.IsViewing(p.Id);
            rows.Add(new DeviceRow
            {
                PeerId = p.Id,
                Fingerprint = fp,
                Name = p.Name,
                Device = p.Device,
                Title = $"{p.Name} ({p.Device})",
                Subtitle = subtitle,
                VersionText = p.Version == null ? "" : $" · v{p.Version.TrimStart('v')}",
                Dot = trusted ? good : warn,
                DotTip = viewing ? "Online, viewing this PC" : trusted ? "Online" : "Online, not approved",
                Viewing = viewing,
                ViewingTip = viewing ? $"{p.Name} is viewing this PC's screen and can control it" : "",
                ShowApprove = pending,
                ShowView = true,
                CanOpen = DeviceActions.CanOpen(standing),
                ViewTip = DeviceActions.TipForView(standing),
                FilesTip = DeviceActions.TipForFiles(standing),
                ShowDisconnect = trusted,
                ShowRevoke = fp != null && _auth.TrustedDevices.Any(d => d.Fingerprint == fp),
                // Only PCs can update themselves; a phone's user installs the APK.
                UpdateTo = trusted && p.Device == "windows" && p.Version != null && _updater.Latest is { } latest &&
                           Updater.CompareVersions(latest, p.Version) > 0 ? latest : null,
            });
        }
        foreach (var d in _auth.TrustedDevices)
            if (rows.All(r => r.Fingerprint != d.Fingerprint))
                rows.Add(new DeviceRow
                {
                    Fingerprint = d.Fingerprint,
                    Name = d.Name,
                    Device = d.Device,
                    Title = $"{d.Name} ({d.Device})",
                    Subtitle = $"Code {DeviceIdentity.ShortCode(d.Fingerprint)} — " +
                               $"offline, trusted (last seen {d.LastSeen.ToLocalTime():g})",
                    Dot = offline,
                    DotTip = "Offline",
                    ShowRevoke = true,
                });

        DevicesList.ItemsSource = DeviceOrder.Sort(rows, r => r.Device, r => r.PeerId != null, r => r.Name,
            r => r.Fingerprint ?? r.PeerId);
        DevicesEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusCard();
        foreach (var send in _sendWindows) send.DevicesChanged();
    }

    /// <summary>How a device that is online stands with this PC.</summary>
    private DeviceActions.Standing StandingOf(string peerId)
    {
        var fp = _auth.FingerprintOf(peerId);
        return DeviceActions.Of(_auth.IsTrusted(peerId), _auth.Pending.Any(r => r.PeerId == peerId),
            verified: fp != null, refused: fp != null && _auth.IsRefused(fp));
    }

    private static DeviceRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as DeviceRow;

    private void RowApprove_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Fingerprint is { } fp) _auth.Approve(fp);
    }

    private void RowDeny_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Fingerprint is { } fp) _auth.Deny(fp);
    }

    /// <summary>Disconnect/Revoke live in a per-row "⋯" menu.</summary>
    private void RowMore_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var menu = new ContextMenu { Style = (Style)FindResource("RdMenu") };
        if (row.UpdateTo is { } version && row.PeerId is { } peerId)
        {
            var item = new MenuItem
            {
                Header = $"Update to version {version}",
                Style = (Style)FindResource("RdMenuItem"),
                ToolTip = "That PC downloads the new version and restarts the app (its viewers reconnect)",
            };
            item.Click += (_, _) => AskToUpdate(peerId);
            menu.Items.Add(item);
        }
        if (row.ShowDisconnect)
        {
            var item = new MenuItem
            {
                Header = "Disconnect",
                Style = (Style)FindResource("RdMenuItem"),
                ToolTip = "End this device's current session (it stays trusted)",
            };
            item.Click += (_, _) => DisconnectRow(row);
            menu.Items.Add(item);
        }
        if (row.ShowRevoke)
        {
            var item = new MenuItem
            {
                Header = "Revoke",
                Style = (Style)FindResource("RdMenuItemDanger"),
                ToolTip = "Forget this device — it must be approved again to connect",
            };
            item.Click += (_, _) => RevokeRow(row);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void RevokeRow(DeviceRow row)
    {
        if (row.Fingerprint is not { } fp) return;
        var res = MessageBox.Show(this,
            $"Revoke \"{row.Name}\" ({DeviceIdentity.ShortCode(fp)})?\n\n" +
            "It will be disconnected and must be approved again before it can connect.",
            "Revoke device", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (res != MessageBoxResult.Yes) return;
        Revoke(row, fp);
    }

    /// <summary>Revokes a device, once the person has said yes.</summary>
    private void Revoke(DeviceRow row, string fp)
    {
        // Its windows go with its approval, and go first. The device stops
        // sending this PC its screen and its files when it hears, so a window
        // left open would show the last picture for good; and no window is to
        // be open on a device that is not approved, whether it is here now or
        // expected back. Closed while it is still approved, a viewer tells the
        // device that it has stopped; closed after, it would first ask the
        // device again, as for any change of approval.
        foreach (var window in DeviceWindows().Where(w => w.Link.Identity == fp).ToList()) ((Window)window).Close();
        _auth.Revoke(fp); // untrusting the live peer also pauses the stream via the gate
        Toast.Show($"Revoked {row.Name}");
    }

    private void DisconnectRow(DeviceRow row)
    {
        if (row.PeerId is not { } id) return;
        _auth.DisconnectPeer(id);
        // Hang up whatever it was watching. (Sessions are expected to hold two
        // devices, so stopping the streamer outright is fine.)
        _streamer.Stop();
        // And this PC's own view of it: the device stops sending its screen
        // here when it hears, and the viewer would show its last picture for good.
        if (_pcView != null && _pcView.IsOn(id)) _pcView.Close();
        if (_phoneView != null && _phoneView.IsOn(id)) _phoneView.Close();
        Toast.Show($"Disconnected {row.Name} (it stays trusted and may reconnect)");
    }

    /// <summary>The device name lives outside the session card, so apply it as
    /// soon as the field loses focus (the name is announced when joining).</summary>
    private void DeviceName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (DeviceNameBox.Text.Trim() != _settings.DeviceName &&
            !string.IsNullOrWhiteSpace(_settings.SessionKey))
            Connect();
    }

    private void RowView_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.PeerId is { } id)
            OpenViewFor(_peers.FirstOrDefault(p => p.Id == id));
    }

    private void RowFiles_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.PeerId is { } id)
            OpenFilesFor(_peers.FirstOrDefault(p => p.Id == id));
    }

    private string PeerName(string? id) =>
        _peers.FirstOrDefault(p => p.Id == id)?.Name ?? "A paired device";

    private void OpenViewFor(Peer? peer)
    {
        if (peer == null) { Toast.Show("That device is no longer online."); return; }
        // The button is greyed for a device that is not approved; this is for
        // one that stopped being approved as it was clicked.
        if (DeviceActions.WhyNot(StandingOf(peer.Id), "viewed") is { } why) { Toast.Show(why, 7000); return; }
        if (peer.Device == "windows") OpenPcView(peer);
        else OpenPhoneView(peer);
    }

    private void OpenPhoneView(Peer phone)
    {
        if (_phoneView == null || !_phoneView.IsLoaded)
        {
            var view = new PhoneViewWindow(_ws, phone.Id, phone.Name, _phoneFeed, _auth.IsTrusted,
                _auth.FingerprintOf(phone.Id));
            _phoneView = view;
            view.Closed += (_, _) => { _phoneView = null; WatchLinks(); };
            view.Show();
        }
        else
        {
            _phoneView?.Activate();
        }
    }

    private void OpenPcView(Peer pc)
    {
        if (_pcView == null || !_pcView.IsLoaded)
        {
            _pcView = new PcViewWindow(_ws, pc.Id, pc.Name, _auth.FingerprintOf(pc.Id));
            _pcView.Closed += (_, _) => { _pcView = null; WatchLinks(); };
            _pcView.Show();
        }
        else
        {
            _pcView.Activate();
        }
    }

    private void OpenFilesFor(Peer? peer)
    {
        if (peer == null) { Toast.Show("That device is no longer online."); return; }
        if (DeviceActions.WhyNot(StandingOf(peer.Id), "browsed") is { } why) { Toast.Show(why, 7000); return; }
        if (_fileExplorers.FirstOrDefault(w => w.IsOn(peer.Id)) is { } open)
        {
            open.Activate();
            return;
        }
        var explorer = new FileExplorerWindow(_ws, _fs, peer.Id, peer.Name, _settings, ShowTransfers,
            _downloadsOpener.Saved, _auth.FingerprintOf(peer.Id));
        _fileExplorers.Add(explorer);
        explorer.Closed += (_, _) => _fileExplorers.Remove(explorer);
        explorer.Show();
    }

    private void Transfers_Click(object sender, RoutedEventArgs e) => ShowTransfers();

    // ---------- send from Explorer ----------

    /// <summary>
    /// Sends the files this copy was started with from Explorer, if any, then
    /// the ones other copies started from Explorer hand over (see SendHandoff),
    /// and shows this window when the app is started again.
    /// Called once the window is up; a test that builds this window doesn't.
    /// </summary>
    internal void TakeFilesToSend(string[]? started)
    {
        if (started != null) SendFiles(started);
        _sendHandoff = new SendHandoff(SendHandoff.Folder(AppSettings.StorageDir),
            files => Dispatcher.BeginInvoke(() =>
            {
                if (files.Length == 0) RestoreFromTray();
                else SendFiles(files);
            }));
        Closed += (_, _) => _sendHandoff.Dispose();
    }

    /// <summary>
    /// Files chosen in Explorer. Explorer hands them over a file at a time, so
    /// they join a window that has not begun sending; once one has, the next
    /// files get a window of their own.
    /// </summary>
    private void SendFiles(string[] files)
    {
        if (_sendWindows.FirstOrDefault(w => w.TakesMoreFiles) is { } open)
        {
            open.AddFiles(files);
            open.BringToFront();
            return;
        }
        var window = new SendFilesWindow(_fs, _settings, () => _lastState == "connected", SendTargets,
            RestoreFromTray, ShowTransfers, files);
        _sendWindows.Add(window);
        window.Closed += (_, _) => _sendWindows.Remove(window);
        window.Show();
        window.BringToFront();
    }

    /// <summary>The other devices online, which files can go to once this PC has approved them.</summary>
    private IReadOnlyList<SendTarget> SendTargets() => DeviceOrder.Sort(
        _peers.Select(p => new SendTarget(p.Id, _auth.FingerprintOf(p.Id), p.Name, p.Device, StandingOf(p.Id) switch
        {
            DeviceActions.Standing.Approved => null,
            DeviceActions.Standing.Pending => "waiting for your approval",
            DeviceActions.Standing.Refused => "refused",
            DeviceActions.Standing.Revoked => "no longer approved",
            _ => "verifying…",
        })),
        t => t.Device, _ => true, t => t.Name, t => t.Identity ?? t.PeerId);

    private void ShowTransfers()
    {
        if (_transfersWindow == null)
        {
            _transfersWindow = new TransfersWindow(_transfers);
            _transfersWindow.Closed += (_, _) => _transfersWindow = null;
            _transfersWindow.Show();
        }
        else
        {
            if (_transfersWindow.WindowState == WindowState.Minimized) _transfersWindow.WindowState = WindowState.Normal;
            _transfersWindow.Activate();
        }
    }
}
