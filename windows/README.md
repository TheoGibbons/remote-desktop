# Windows app (RemoteDesktopWin)

C# / WPF app targeting **.NET 10 (Windows)**. It:

- streams the whole virtual desktop — **all monitors stitched** into one image —
  as dirty-rect JPEG tiles when a phone **or another PC** asks to view it;
- injects mouse and keyboard (via `SendInput`, incl. Win/Ctrl/Alt/Shift and
  absolute multi-monitor positioning);
- **views and controls another Windows PC** (full keyboard + mouse), as well as
  showing a phone's screen and sending taps/swipes;
- browses the other device's files and transfers files both ways.

## Build & run

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows.

```powershell
cd windows\RemoteDesktopWin
dotnet run
```

To produce a single self-contained exe:

```powershell
dotnet publish -c Release -r win-x64 --self-contained ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
# output in bin\Release\net10.0-windows\win-x64\publish\
```

For a public build with the production relay pre-filled for new installations,
add `-p:DefaultRelayServerUrl=wss://relay.remote-desktop.co/ws`. Existing user settings are
not overwritten. Tagged GitHub releases build, sign through Azure Artifact
Signing, timestamp, and verify the EXE automatically. Local `dotnet publish`
does not perform that signing. For setup and publishing steps, see
[`../RELEASING.md`](../RELEASING.md).

(You can also open the folder in Visual Studio 2022 — it will detect the
`.csproj` — and press F5.)

To run a build beside the installed app, start a debug build with the
environment variable `REMOTEDESKTOP_PROFILE` set to a short name, such as `dev`.
That copy keeps its settings, identity and trusted devices in
`%AppData%\RemoteDesktopWin-dev`, holds its own instance lock, and joins a
session as a separate PC. It never registers to start with Windows, adds
itself to File Explorer's menu, updates itself or restarts as administrator.
Release builds ignore the variable.

Run the deterministic H.264 idle/recovery regression checks from the repository
root with `dotnet run --project windows/RemoteDesktopWin.Tests`. They exercise
the production capture loop with capture, encoder and transport doubles, including
an idle keyframe request behind a busy lane and the periodic repair of a final
inter frame. They also cover what keeps a window that has fallen behind from
taking the PC with it: the inbox the relay's messages wait in, the queue a
viewer's input is carried out from, the watchdog, and the PC's account of
itself. They take about 11 seconds and do not require a relay or GPU encoder.

Run `dotnet run --project windows/RemoteDesktopWin.SingleInstanceTests` for
cross-process checks of duplicate-launch rejection, normal shutdown, restart
handoff, recovery after a crash, the requests a second copy leaves for the one
running (files to send, or the window), and that a `REMOTEDESKTOP_PROFILE` copy
gets a lock and data folder of its own. These checks use an isolated lock and do
not launch the UI or connect to a relay.

Run `dotnet run --project windows/RemoteDesktopWin.FileTransferTests` for file
save confirmations, duplicate names, incomplete and cancelled transfers (from
either end, before and after they begin),
unknown sizes, empty files and save failures, and for downloading what a phone
offers when it takes a photo or screenshot. These checks use temporary files
and a transport double, without connecting to a relay.

Run `dotnet run --project windows/RemoteDesktopWin.ClipboardTests` for the
clipboard's HTML envelope (including non-ASCII offsets), its size limit and the
terminal shortcuts. They never touch the real clipboard or press keys.

Run `dotnet run --project windows/RemoteDesktopWin.PhoneViewTests` for the phone
viewer: when its title-bar menu opens and closes, how the window is sized round
the phone's picture and follows a phone that turns, how its volume slider paces
what it sends and which of the phone's answers it shows, which rows the menu
offers for what a phone says about itself, when it says a phone didn't
rotate, how the Smooth video row asks, waits and reports, what is said and
drawn over a locked phone's picture, which of the
frames that arrive are the phone's own and how they are acknowledged, and how
the Stats readout works out how old a picture is. They need no window, phone
or relay.

## Clipboard

When a phone taps **Copy**, this app presses copy in the window in front, waits
for the clipboard to change, and sends back the text along with its HTML version
when the app offered one. Copy is Ctrl+Insert rather than Ctrl+C almost
everywhere: with nothing selected, Ctrl+C stops the program running in a
terminal, and VS Code's or an IDE's terminal shares its window class with the
editor, so it can't be singled out. File Explorer gets Ctrl+C, a classic console
window gets its own Edit > Copy command, and PuTTY copies on select. If the
clipboard didn't change, the phone is shown what was already on it and asked
before using it; something a password manager marked private is never sent
that way. Long-pressing **Copy** on the phone takes the clipboard as it is,
without pressing anything. Copied files arrive as paths the phone can download
while **Browse and transfer files** is on.

A phone's **Paste** puts its text on this clipboard and presses Ctrl+V (Shift+Insert
in terminals). Text sent with **Copy to PC** only lands on the clipboard, with a
toast. Everything the clipboard does needs **View and control this computer**,
and nothing happens while the PC is locked. Like any injected input, the keys
can't reach a window running as administrator unless this app runs elevated
too, and the phone is told which of those it hit. Private copies arriving here
are kept out of clipboard history and cloud sync.

The PC viewer's **Copy to this PC** and **Paste from this PC** buttons do the
same with another PC. Clipboard work runs on its own threads with a time
limit, so an app that is slow to hand over what it copied can't stall the
connection.

## Privacy mode

While viewing from Android, tap **Privacy** to cover each physical Windows
monitor with a black, click-through screen containing small centered
**type unlock** text. The Android button turns red while privacy is active and
returns to its normal colour when the host confirms that it is off. Tap
**Show PC** to restore the screens, or type `unlock` on the physical keyboard
(no Enter needed; case insensitive). Other local
keyboard and mouse events are suppressed while the app's remote input keeps
working. Standard Windows pointer shapes are blanked during privacy, reapplied
when Windows settings change and once a second to repair silent cursor scheme
reloads. The configured cursor scheme is restored afterward. A hidden helper also restores
the scheme if the host process exits without cleanup. Android still draws its
own remote pointer. By default, privacy stays active when the viewer pauses or closes, a
device disconnects, approval is revoked, or the relay connection drops. Android's
**Settings → Privacy → Auto privacy** can enable privacy when viewing starts;
**Auto un-privacy** opts that viewing session into restoring local access when
it ends, including a dropped connection. Both are off by default. **Remember
privacy screen**, on by default, instead reapplies whatever the phone last set
for this PC each time viewing starts. Reconnecting
viewers receive the current privacy state and can tap **Show PC** to restore local
access. Typing `unlock` locally still works without a remote session. Turning off
remote control, locking/logging off Windows, or exiting the host also restores
local access. Privacy does not persist across host restarts.

Requires Windows 10 version 2004 or later. The overlays use
[`WDA_EXCLUDEFROMCAPTURE`](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity)
and remain absent from the app's DXGI and GDI captures. If overlay creation or
input-hook installation fails, activation rolls back and Android shows the
error. Display changes resize/recreate the overlays. This is a convenience
filter: Windows secure desktops (including UAC and Ctrl+Alt+Del) and applications
that read hardware through raw input are outside the low-level hook boundary.

Run `dotnet run --project windows/RemoteDesktopWin.PrivacyTests` for the
deterministic unlock/input-policy and host-session lifecycle checks. The lifecycle
checks use an isolated trust store and never connect to a relay or hide screens.
On an interactive Windows desktop,
add `-- --capture-smoke --input-smoke --cursor-smoke` to verify both actual capture paths,
click-through/no-focus behavior, native hook pass/block behavior, and cursor
restoration during normal cleanup and an abrupt host exit. The capture
check briefly shows a small test window; the input check briefly installs hooks
and consumes its injected test events before they reach any desktop application.
The cursor check briefly blanks standard pointer shapes and restores them.

## First-run setup (once)

Only one app instance can run per Windows session, including while it is hidden
in the tray. Starting it again, from a pinned taskbar or Start icon or the exe
itself, brings up the window of the copy already running instead, so pinning
the app works. A copy started with Windows (`--minimized`) while one runs just
exits.

1. Launch the app.
2. Click **Generate** to create a session key (or paste the one from your phone).
3. Set the **Server URL** (e.g. `ws://192.168.1.50:8090/ws` or `wss://relay.remote-desktop.co/ws`).
4. **Save & Connect.** Settings persist to
   `%APPDATA%\RemoteDesktopWin\settings.json` and the app auto-connects on every
   launch from then on.

Leave **"Allow paired devices to view and control this computer"** checked for
a phone **or another paired PC** to be able to control this computer.
**"Allow paired devices to browse and transfer files on this computer"** gates
file access separately — with it off, peers cannot list or download this PC's
files (your own downloads from other devices still work). Both toggles persist
across restarts.

**Approving devices.** The first time a device connects it must be approved
here (and this PC must be approved there): a prompt shows its name and a short
**device code** — approve only if the same code is shown on that device (each
device's own code appears under the checkboxes). Approval sticks across
reconnects and restarts; it is keyed to the device's cryptographic identity in
`%APPDATA%\RemoteDesktopWin\` (`identity.bin`, `trusted-devices.json`), not to
its name. The **Devices** list shows every approved or connected device with
**Approve / Deny / Revoke / Disconnect** buttons — *Revoke* deletes the
approval (the device must be approved again to connect), *Disconnect* just ends
its current session. Either one also closes this PC's own viewer of that
device, and *Revoke* its files window too. Changing the session key resets all approvals. While an
unapproved device is present in the session, file serving pauses, and the screen
goes only to approved viewers (behind an older relay streaming pauses too), so
a device you have approved can still view this PC and answer the prompt from
afar. A prompt closes by itself if its device leaves before you answer it.
A device's **View** and **Files** buttons are greyed until this PC has
approved it, and say why when the pointer rests on them: what you type in a
viewer and the files you send go to that device, and until its code has been
checked its name is only what it calls itself. A device you refused is asked
about again after Remote Desktop is closed from its tray icon and started
again.

**When a connection drops.** A window that is open on a device carries on by
itself. If this PC loses its connection, or the device does, or the relay is
restarted (every release does that), the window says so over the last picture
and sends nothing meanwhile. When the same device is back and approved, the
window asks for its screen again and goes on. It knows the device by the key
that was approved, not by its name: another device that calls itself the same
is never taken for it. The picture counts as live again only when the device
answers: until then the window says it is asking, and clicks and typing are
not sent. A viewer waits a minute for its device to come back, and a minute
for it to answer, then closes and says which it was; it closes at once if the
device refuses this PC. A **Files** window keeps waiting, and files that were
on their way fail with a **Retry**.

- Press **View** on a device's row in **Devices** → opens a live view:
  - **another PC** → full desktop control: move/click/scroll with the mouse and
    type with your real keyboard (shortcuts, modifiers and arrows included) while
    the window is focused. A **Ctrl+Alt+Del** button covers the one combo Windows
    won't let apps send directly. The remote PC must have *Allow paired devices…*
    checked. **Zoom** in the toolbar: **Fit** shows the whole desktop, **1:1**
    one remote pixel per pixel of this screen, and the slider anything between
    and up to 400%. The remote PC sends just the part on show, at the detail this
    screen can use, so text stays sharp. Zoomed in, push the pointer against an
    edge of the picture to see more that way: after a moment the picture pans,
    faster the nearer the edge; once there is no more that way the pointer moves
    on out of the window. **Full screen** covers the whole monitor; its toolbar
    comes down when the pointer reaches the middle of the top edge, and
    **Ctrl+Alt+Break** switches it on and off. In full screen the Windows key,
    Alt+Tab, Alt+Esc and Ctrl+Esc go to the remote PC.
  - **a phone** → click = tap, press-and-drag = real drag, hold in place =
    long-press, mouse wheel = pinch zoom in/out, right-click = Back,
    middle-click = Home. If the phone shows its own navigation buttons,
    clicking them works too. The **⋯** button in the title bar opens a menu;
    rest the pointer on it or click it. It has Back, Home, Recents and
    Notifications; a slider for the phone's media volume, with a speaker icon
    that mutes; **Rotation** (Auto, Portrait or Landscape), which holds the
    phone's screen that way while the window is open, whichever way the
    phone is lying; Quick settings; Screenshot, which pops up on this PC like
    any capture the phone takes; **Copy to this PC** (below); and Lock
    screen. The menu stays open after
    a click, so Back can be pressed several times. A phone whose app is older
    shows only the first four, and a line saying to update it. A sleeping
    phone wakes when the window opens. A line over the picture says when the
    phone is asleep and when it didn't wake. Android leaves the unlock screen
    out of the picture, so the window draws it over the black: the pattern's
    nine dots, or the PIN's keys, where the phone says they are, with the
    phone's message above. Draw the pattern with the mouse (the drag leaves
    a trail until you let go), or click the PIN's keys or type the digits,
    with Backspace and Enter for its delete and OK keys; typed digits go to
    the phone as taps on those keys, never as text. A password is typed,
    then Enter. A phone whose app is older has its unlock screen left black,
    with a line saying that clicks and drags still reach it. While the
    window is focused, your keyboard types
    into the phone's focused text box (Android 13 and later), with Enter,
    Backspace, arrows and Ctrl shortcuts; Esc is Back, and Ctrl+V pastes this
    PC's clipboard. **Copy to this PC**, or Ctrl+C, does the reverse: this
    PC gets what the phone copied, with its formatting when the phone's app
    copied some (Chrome and Gmail do). Text selected in a text box is
    copied for you (Android 13 and later). Anywhere else, tap the phone's
    own Copy first, in its selection menu or the app's Copy button, then
    copy here; if the phone's clipboard is more than a minute old you're
    asked first. The phone briefly brings an invisible screen to the front
    to read its clipboard, so Android 12 and later say on the phone that
    Remote Desktop pasted from the clipboard. A phone whose app is older has
    no Copy row, and Ctrl+C copies only on the phone. **F8**, or **Stats** in the menu, shows in a corner of the
    picture how the phone is capturing its screen, how many pictures a second
    arrive and how big they are, how old a picture is when it is drawn (give
    or take the figure after the ±), the round trip to the phone, and how many
    pictures were lost on the way. **Shift+F8** copies the last minute of
    those figures as text. A phone whose app is older shows no delay: it does
    not say when its pictures were taken. **Smooth video** in the menu asks
    the phone to share its screen as video, which is smoother than ordinary
    viewing. Android shows a prompt on the phone; it appears in the picture,
    so click **Share screen** there, or tap it on the phone. With the phone on
    its side, scroll the prompt up to reach its button. The row is ticked
    while smooth video is on; choose it again to go back, for example when
    Android blanks a password field. Where smooth video is the only way a
    phone can show its screen (Android 10 and earlier, or its Accessibility
    service is off) the row is ticked and greyed: it can be stopped on the
    phone, not from here, where it would leave no picture. A toast says what happened: the prompt
    was declined, nobody answered it within a minute, the phone must be
    unlocked first, or why smooth video ended (some phones on Android 15 and
    later end it when the phone locks). While you view in smooth video the phone keeps its
    screen on, until ten minutes pass without a click or a key from you. The
    row is missing for a phone whose app is older.
- **Browse files** → a file explorer to download from / upload to the selected
  device (a PC or a phone), titled with its name. Each device gets its own
  window, so files can go to two phones at once, and each window's status line
  shows only that device's transfers. It opens in that device's Downloads
  folder, newest first; the sort button changes the order (name, size or date,
  either way) and can group folders first, and remembers your choice. On a
  phone with an SD card (or a USB drive), the up arrow at the top of its storage
  lists them all by name; pick one to switch to it. Downloads are saved to
  your Downloads folder — asked of Windows rather than assumed, so a relocated
  Downloads is honoured; uploads land in the peer's `Downloads` folder on
  Windows or Android alike. A name that clashes with a file already there gets
  a counter appended — nothing is overwritten.
  Select files and folders (Shift and Ctrl pick several) and choose
  **Download**, or double-click a file. A folder comes with everything in it,
  subfolders and all, into a folder of its own in Downloads; its files are
  counted first, and a download of more than 10 files or 100 MB asks before it
  starts. Files come two at a time from each device, the rest waiting in
  **Transfers**. Once nothing is left under way there, Downloads opens in File
  Explorer with the download selected, unless Explorer already shows Downloads,
  and at most once a minute. The same goes for files a device sends this PC
  unasked, such as from a phone's share sheet.
  Choose **Upload** or drag files onto the device's files window to send them
  — several at once, also when the app runs as administrator. Files added while
  an upload runs join its queue. The browser moves to the phone's Downloads
  folder as the upload starts and refreshes after the phone confirms the saved
  files. **Cancel**, beside the status line while a download or upload runs
  (or a folder is being counted), stops that window's transfers: a
  part-downloaded file is deleted, and the rest of a download's or upload's
  queue is dropped.
- **Transfers** (beside the main window's transfer line, beside a files
  window's **Download**, or in the tray menu) lists every file sent or received
  this session, with which device it went to or came from, its progress and how
  it ended. Each file still under way has its own cancel button, which stops
  just that file; **Clear finished** tidies the list. Files still to come from a
  device that goes offline, or from any device when this PC loses the relay,
  fail rather than wait for good.
- **Send from File Explorer** (under *This Computer*, off until you turn it on)
  adds **Send to Remote Desktop** to the right-click menu of files, the PC's
  version of the phone's share sheet. On Windows 11 it is under *Show more
  options*. Pick files (up to 100 at a time; folders are left out) and choose it:
  a window lists the devices online, and only one this PC has approved can be
  chosen. The device files were last sent to is picked for you, or the only one
  there is. The files go one at a time into that device's Downloads, each counted
  as sent only once the device says it saved it. A file that fails stops the
  rest, and **Send remaining files** sends only what didn't arrive. Closing the
  window while it sends lets the files carry on (Transfers shows them, and a
  toast says how it went); **Stop sending** stops them. If the app isn't
  running, choosing it starts the app in the tray with only that window showing.
  Explorer starts a copy of the app for each file chosen; each hands its file to
  the copy already running through a request in `%AppData%\RemoteDesktopWin\send-requests`
  (a folder rather than a pipe, so that it also reaches an app running as
  administrator), and a request nobody takes within a minute is thrown away. A
  copy started again without files leaves a request with none, which asks for
  the window. The
  menu item is a per-user verb under `HKCU\Software\Classes\*\shell`; turning the
  switch off removes it.
- **New photos and screenshots from a phone** pop up as a card in the corner of
  the screen, with a preview, for a minute (longer while the pointer rests on
  it). Click it to download them into Downloads, then click again to open the
  file, or the folder for several; **Show in folder** opens Downloads with the
  file selected. **✕** dismisses it, or cancels a download
  under way; a failed download can be retried with another click. The card
  never takes focus from what you are typing in. To stop them, turn off
  **Offer new photos to PCs** on the phone.
- **QR code** (next to *Generate*) → shows the server URL + session key as a QR
  code the phone scans to pair in one step.
- Closing the window hides the app to the **tray** — paired devices can still
  connect. Right-click the tray icon → Exit to quit, and tick **Start with
  Windows** so the PC is reachable after a reboot without opening anything.
  A startup launch passes `--minimized`, so after logging in the app sits in
  the tray without showing its window or taking focus; double-click the tray
  icon (or right-click → Open) to bring it up.
- **Controlling elevated windows** (Task Manager, UAC-elevated installers):
  Windows UIPI silently blocks injected input into higher-integrity windows,
  so remote control appears to "stop working" while they have focus. Click
  **Restart as administrator** to fix that; *Start with Windows* then switches
  from a Run-key entry to a highest-run-level scheduled task automatically
  (the Run key can't start elevated programs). The UAC consent dialog itself
  lives on the secure desktop and can never be captured or clicked remotely —
  that one is by design and has no workaround.

## Notes

- Screen capture uses the **DXGI Desktop Duplication API** (the OS reports
  exactly which regions changed, at low CPU cost), falling back automatically
  to GDI `CopyFromScreen` + frame diffing where duplication isn't available
  (secure desktop, some RDP sessions, rotated monitors) and retrying DXGI
  every ~10 s while on the fallback. Capture pauses briefly on the secure
  desktop (UAC prompt / lock screen) and resumes automatically.
- Streaming is **dirty-rect based**: only changed regions are sent as JPEG
  tiles (plus a keyframe on start/resize/request and every ~10 s while things
  change). A static screen costs almost no bandwidth, which is why streaming
  defaults to **native resolution** and JPEG quality 80.
- Frame rate/quality/scale are in `settings.json` (`Fps`, `JpegQuality`,
  `MaxStreamWidth` — `0` means native resolution; set e.g. `1600` to clamp
  width on very slow links).
- **When the PC is online and answers nothing.** Everything a device asks of
  the PC is answered on the app's window thread, so a window that stalls
  takes the PC with it while it stays connected. Three things limit that and
  record it:
  - The relay's messages wait in an inbox of the app's own and reach the
    window one at a time, in order. A pointer position or a viewport
    replaces the one still waiting just ahead of it, so a window that has
    fallen behind is handed where the pointer is now, not everywhere it has
    been.
  - A viewer's mouse and keyboard input is carried out on a thread of its
    own. Input that has waited more than 5 s is dropped, not replayed onto
    whatever is on the screen by then; a button or key coming up is always
    carried out.
  - A watchdog looks at the window thread once a second. If it has not run
    for 10 s, or the relay's messages have waited 10 s for it, that goes
    into `%AppData%\RemoteDesktopWin\app.log` with what the window was
    handling and how many messages were waiting, and again when it ends.
    Anything that takes the window a second or more to handle is logged too,
    and so is time in which the whole app was not running, as when the PC
    slept: that is not counted as a stall.
    The first stall in a run also saves the app's memory to
    `%LocalAppData%\RemoteDesktopWin\dumps`, from which what each thread
    was doing can be read afterwards. Only the newest file is kept, none is
    written within 12 hours of the last or with under 4 GB free, and each is
    several hundred megabytes. **It holds whatever the app had in memory,
    the session key included**: it stays on the PC, and should not be passed
    on without that in mind.
  The log holds times, message types and counts, never what a message said.
  An approved device viewing the PC can ask for the PC's own account of
  itself, which the Android viewer's **Stats → Export** includes: that is
  answered off the window thread, so it still comes when nothing else does.
- **When the PC drops off the relay.** The same `app.log` gets a line when
  the PC loses the relay, with how long it had been on it and why: the relay
  stopped answering pings, the connection was reset, or the relay closed it
  and what it said. While the PC is off the relay, each different reason a
  try to connect fails is logged once (the first five), and so is the moment
  it is back, with how long it was off and how many tries failed. A
  connection the app ended itself, on Exit or new settings, is not logged.
