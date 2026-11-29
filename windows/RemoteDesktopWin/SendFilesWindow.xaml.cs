using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RemoteDesktopWin;

/// <summary>A device files can be sent to, as the main window knows it now.</summary>
/// <param name="Identity">The fingerprint of its key, by which it is known again
/// under another id. Null until it has proved one.</param>
/// <param name="NotReady">Why it can't be chosen, or null once this PC has approved it.</param>
public sealed record SendTarget(string PeerId, string? Identity, string Name, string Device, string? NotReady);

/// <summary>
/// Asks which device the files that "Send to Remote Desktop" was given in
/// Explorer go to, and sends them into its Downloads folder one at a time (see
/// <see cref="SendFilesBatch"/>). Only a device this PC has approved can be
/// chosen. It is known by its key, so a device that reconnects is still the
/// one chosen, under its new id.
/// </summary>
public partial class SendFilesWindow : Window
{
    public sealed record DeviceChoice(string Key, string Title, string Subtitle, string Glyph, bool CanChoose);
    public sealed record FileRow(string Path, string Name, string Size);

    private readonly FsService _fs;
    private readonly Func<bool> _connected;
    private readonly Func<IReadOnlyList<SendTarget>> _targets;
    private readonly Action _showApp;
    private readonly Action _showTransfers;
    private readonly AppSettings _settings;
    private readonly SendFilesBatch _batch = new();
    private int _refused;
    // The chosen device's key, kept while it is away so that it is chosen again when back.
    private string? _chosen;
    private string _chosenName = "";
    // How many files the run under way set out to send, and how many had gone before it.
    private int _runTotal;
    private int _runStart;
    private string? _lastSentName;
    // How the last run stopped, when it didn't send everything: said until the next one.
    private string? _outcome;
    private bool _closed;
    private bool _rendering;
    private IReadOnlyList<DeviceChoice> _shownChoices = Array.Empty<DeviceChoice>();

    /// <param name="connected">Whether this PC is on the relay.</param>
    /// <param name="targets">The other devices online, in the order to list them.</param>
    /// <param name="showApp">Brings up the main window, where devices are approved.</param>
    internal SendFilesWindow(FsService fs, AppSettings settings, Func<bool> connected,
        Func<IReadOnlyList<SendTarget>> targets, Action showApp, Action showTransfers, IEnumerable<string> files)
    {
        InitializeComponent();
        _fs = fs;
        _settings = settings;
        _connected = connected;
        _targets = targets;
        _showApp = showApp;
        _showTransfers = showTransfers;
        _refused = _batch.Add(files);
        _fs.TransferChanged += OnTransferChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _fs.TransferChanged -= OnTransferChanged;
        };
        Render();
    }

    /// <summary>Whether files chosen now may join these: none of these has gone yet.</summary>
    public bool TakesMoreFiles => _batch.Open && !_closed;

    public void AddFiles(IEnumerable<string> files)
    {
        _refused += _batch.Add(files);
        Render();
    }

    /// <summary>The devices online, or how they stand with this PC, changed.</summary>
    public void DevicesChanged() => Render();

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private static string Key(SendTarget t) => t.Identity ?? t.PeerId;

    private SendTarget? Chosen() => _connected() && _chosen != null
        ? _targets().FirstOrDefault(t => t.NotReady == null && t.Identity == _chosen)
        : null;

    private void Render()
    {
        var files = _batch.Files;
        CountText.Text = (files.Count == 0 && _batch.Sent == 0 ? "No files to send" :
            $"{files.Count} file{(files.Count == 1 ? "" : "s")} to send") +
            (_batch.Sent > 0 ? $" · {_batch.Sent} sent" : "");
        HintText.Text = files.Count == 1
            ? "Choose a device to send it to. It goes in that device's Downloads folder."
            : "Choose a device to send them to. They go in that device's Downloads folder.";
        if (FileList.Items.Count != files.Count || !FileList.Items.Cast<FileRow>().Select(r => r.Path).SequenceEqual(files))
            FileList.ItemsSource = files.Select(f => new FileRow(f, Path.GetFileName(f), SizeOf(f))).ToList();
        RefusedText.Visibility = _refused > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefusedText.Text = _refused == 1
            ? "1 item was left out: only files can be sent, not folders."
            : $"{_refused} items were left out: only files can be sent, not folders.";

        var connected = _connected();
        var targets = connected ? _targets() : Array.Empty<SendTarget>();
        var choosable = targets.Where(t => t.NotReady == null).ToList();
        // First the device sent to last time, else the only one there is.
        if (_chosen == null && !_batch.Running)
            _chosen = choosable.FirstOrDefault(t => t.Identity == _settings.LastSendTo)?.Identity ??
                      (choosable.Count == 1 ? choosable[0].Identity : null);
        var choices = targets.Select(t => new DeviceChoice(Key(t), t.Name,
            (t.Device == "windows" ? "PC" : t.Device == "android" ? "Phone" : t.Device) +
            (t.NotReady is { } why ? " · " + why : ""),
            t.Device == "windows" ? "\uE977" : "\uE8EA", t.NotReady == null)).ToList();
        _rendering = true;
        try
        {
            if (!choices.SequenceEqual(_shownChoices))
            {
                DeviceListBox.ItemsSource = choices;
                _shownChoices = choices;
            }
            DeviceListBox.SelectedItem = choices.FirstOrDefault(c => c.CanChoose && c.Key == _chosen);
        }
        finally { _rendering = false; }
        DeviceListBox.IsEnabled = !_batch.Running;
        DeviceListBox.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string? note =
            !connected ? "This PC isn't connected to the relay. Open Remote Desktop to check its connection." :
            targets.Count == 0 ? "No other device is online. Open Remote Desktop on your phone or another PC, in the same session." :
            choosable.Count < targets.Count ? "A device you haven't approved can't be chosen. Approve it in Remote Desktop's list of devices." :
            null;
        DevicesNote.Text = note ?? "";
        DevicesNote.Visibility = note != null ? Visibility.Visible : Visibility.Collapsed;
        OpenAppButton.Visibility = DevicesNote.Visibility;

        var destination = Chosen();
        SendButton.IsEnabled = !_batch.Running && files.Count > 0 && destination != null;
        SendButton.Content = _batch.Sent > 0 ? "Send remaining files" : _batch.Error != null ? "Try again" : "Send";
        CloseButton.Content = _batch.Running ? "Stop sending" : _batch.Sent > 0 ? "Close" : "Cancel";
        Progress.Visibility = _batch.Running ? Visibility.Visible : Visibility.Collapsed;
        // While sending, the status line follows the file under way.
        if (!_batch.Running)
            StatusText.Text = _outcome ?? (files.Count == 0 ? "" :
                destination != null ? $"Ready to send to {destination.Name}." :
                _chosen != null && choosable.Count > 0 ? "The device you chose isn't online. Choose another, or wait for it." :
                choosable.Count > 0 ? "Choose a device." : "");
    }

    private static string SizeOf(string path)
    {
        try { return FileEntry.FormatSize(new FileInfo(path).Length); }
        catch (Exception) { return ""; }
    }

    private void Device_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || DeviceListBox.SelectedItem is not DeviceChoice choice || !choice.CanChoose) return;
        _chosen = choice.Key;
        Render();
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_batch.Running || Chosen() is not { } device) return;
        _chosenName = device.Name;
        if (_settings.LastSendTo != device.Identity)
        {
            _settings.LastSendTo = device.Identity;
            try { _settings.Save(); } catch (Exception) { } // only a convenience
        }
        _runTotal = _batch.Files.Count;
        _runStart = _batch.Sent;
        _outcome = null;
        Progress.Value = 0;
        var identity = device.Identity;
        var task = _batch.SendAsync(
            () => _connected() ? _targets().FirstOrDefault(t => t.NotReady == null && t.Identity == identity)?.PeerId : null,
            _fs.NextXferId,
            async (to, file, id) =>
            {
                // The files sent so far are off the list by now.
                Render();
                ShowSending(Path.GetFileName(file), -1);
                // Off this window's thread: reading and queueing a big file is a lot of work.
                var result = await Task.Run(() => _fs.SendFileAsync(to, file, id, awaitSaved: true));
                if (result.State == TransferState.Done) _lastSentName = Path.GetFileName(file);
                return result;
            },
            device.Name);
        Render();
        var end = await task;
        if (end == SendFilesBatch.End.Sent)
        {
            Toast.Show(_batch.Sent == 1
                ? $"“{_lastSentName}” sent to the Downloads folder on {_chosenName}."
                : $"{_batch.Sent} files sent to the Downloads folder on {_chosenName}.");
            if (!_closed) Close();
            return;
        }
        var failed = $"Couldn't send “{Path.GetFileName(_batch.Files[0])}” to {_chosenName}: {_batch.Error?.TrimEnd('.')}.";
        // Closed while it sent: the window that would say so has gone.
        if (_closed)
        {
            if (end == SendFilesBatch.End.Failed) Toast.Show(failed, 8000);
            return;
        }
        _outcome = end == SendFilesBatch.End.Cancelled
            ? (_batch.Sent > 0 ? $"Stopped after sending {_batch.Sent}. The rest wait here." : "Stopped. Nothing was sent.")
            : failed + (_batch.Sent > 0 ? $" {_batch.Sent} already sent; sending again sends only the rest." : "");
        Render();
    }

    private void ShowSending(string name, int percent)
    {
        var position = _runTotal > 1 ? $" ({_batch.Sent - _runStart + 1} of {_runTotal})" : "";
        StatusText.Text = $"Sending “{name}”{position} to {_chosenName}…" + (percent >= 0 ? $" {percent}%" : "");
        Progress.Value = Math.Max(0, percent);
    }

    private void OnTransferChanged(TransferUpdate u)
    {
        if (!u.Sending || !u.HasProgress) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (u.XferId == _batch.Current) ShowSending(u.Name, u.Percent);
        });
    }

    /// <summary>"Stop sending" while it sends. Closing the window instead lets
    /// the files carry on, like uploads from the file browser: the transfers
    /// window shows them, and a toast says how they went.</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_batch.Running) _batch.Cancel(_fs.Cancel);
        else Close();
    }

    private void OpenApp_Click(object sender, RoutedEventArgs e) => _showApp();

    private void Transfers_Click(object sender, RoutedEventArgs e) => _showTransfers();
}
