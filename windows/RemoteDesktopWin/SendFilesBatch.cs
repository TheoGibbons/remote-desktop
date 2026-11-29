using System.IO;

namespace RemoteDesktopWin;

/// <summary>
/// The files "Send to Remote Desktop" was given in Explorer, sent one at a time
/// to the device chosen for them. Like the phone's share sheet it never retries
/// a file by itself or changes where they go: a file that fails stops the
/// batch, and it and the files after it wait to be sent again. A file counts as
/// sent only once the device says it saved it.
///
/// No WPF here: RemoteDesktopWin.FileTransferTests compiles this file in.
/// </summary>
internal sealed class SendFilesBatch
{
    public enum End { Sent, Cancelled, Failed }

    private readonly List<string> _files = new();
    private bool _cancelled;

    /// <summary>The files still to send, in the order they were given.</summary>
    public IReadOnlyList<string> Files => _files;

    /// <summary>How many have been saved on the device.</summary>
    public int Sent { get; private set; }

    public bool Running { get; private set; }

    /// <summary>The transfer under way, which <see cref="Cancel"/> stops.</summary>
    public uint? Current { get; private set; }

    /// <summary>Why the last run stopped, when it failed.</summary>
    public string? Error { get; private set; }

    /// <summary>Adds the files not already waiting. Only until the batch starts:
    /// files chosen after that go to a batch of their own.</summary>
    /// <returns>How many were left out because they are folders or no longer there.</returns>
    public int Add(IEnumerable<string> paths, Func<string, bool>? isFile = null)
    {
        if (!Open) throw new InvalidOperationException("This batch has started");
        isFile ??= File.Exists;
        var refused = 0;
        foreach (var path in paths)
        {
            if (!isFile(path)) refused++;
            else if (!_files.Contains(path, StringComparer.OrdinalIgnoreCase)) _files.Add(path);
        }
        return refused;
    }

    /// <summary>Whether more files may join: none has gone yet.</summary>
    public bool Open => !Running && Sent == 0;

    /// <summary>Sends what is left, the first file first.</summary>
    /// <param name="destination">The id the chosen device has now, or null while it is away.</param>
    /// <param name="send">Sends one file to an id under a transfer id, and says how it ended once the device has said it saved it.</param>
    public async Task<End> SendAsync(Func<string?> destination, Func<uint> nextId,
        Func<string, string, uint, Task<TransferUpdate>> send, string deviceName)
    {
        if (Running) throw new InvalidOperationException("Already sending");
        Running = true;
        _cancelled = false;
        Error = null;
        try
        {
            while (_files.Count > 0)
            {
                if (_cancelled) return End.Cancelled;
                if (destination() is not { } to)
                {
                    Error = $"{deviceName} is no longer online";
                    return End.Failed;
                }
                var id = nextId();
                Current = id;
                var result = await send(to, _files[0], id);
                Current = null;
                switch (result.State)
                {
                    case TransferState.Done:
                        _files.RemoveAt(0);
                        Sent++;
                        break;
                    // Cancelled here: the batch stops, and the file waits with the rest.
                    case TransferState.Cancelled when _cancelled:
                        return End.Cancelled;
                    // Cancelled in the transfers window: that file is not wanted, the others are.
                    case TransferState.Cancelled:
                        _files.RemoveAt(0);
                        break;
                    default:
                        Error = result.Error ?? "The file didn't arrive";
                        return End.Failed;
                }
            }
            // Cancelled as the last file arrived is all of them sent.
            return End.Sent;
        }
        finally
        {
            Running = false;
            Current = null;
        }
    }

    /// <summary>Stops after the file under way, which <paramref name="cancelTransfer"/> stops too.</summary>
    public void Cancel(Action<uint> cancelTransfer)
    {
        if (!Running) return;
        _cancelled = true;
        if (Current is { } id) cancelTransfer(id);
    }
}
