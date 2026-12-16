# Remote Desktop

Remote Desktop pairs your own devices over one small WebSocket protocol so you can
control a Windows PC from Android, control Android from Windows, control one PC from
another, and move files in any of those directions — configured once with a shared
session key, with no login, no token expiry and no re-authentication after updates.

## Download

- [Latest release](https://github.com/TheoGibbons/remote-desktop/releases/latest) — the Windows app (.exe) and the Android app (.apk)
- [www.remote-desktop.co](https://www.remote-desktop.co/) — the download site

## Repo

https://github.com/TheoGibbons/remote-desktop

## Deploying to LIVE

Standalone. This stack publishes its own host ports and serves plain HTTP on port 80;
no shared proxy is involved.

```bash
git clone https://github.com/TheoGibbons/remote-desktop.git ~/projects/remote-desktop
cd ~/projects/remote-desktop
cp .env.production.example .env

# Set before continuing:
#   USE_TRAEFIK        0, so deploy.sh takes the standalone path
#   SITE_BIND          0.0.0.0, so the site is reachable from off the host
#   SITE_PORT          80
#   RELAY_BIND         0.0.0.0
#   RELAY_PORT         8090, the port both apps dial as ws://<host>:8090/ws
#   PUBLIC_SITE_URL    absolute URL the site answers on, no trailing slash,
#                      e.g. http://203.0.113.10
#   RELAY_TRUST_PROXY  1 only if you put your own reverse proxy in front of the
#                      relay, otherwise 0
#   SITE_HOST and RELAY_HOST are unused on this path and can be left alone
nano .env

bash scripts/deploy.sh
```

Each deploy on this path briefly takes the site and relay down while their containers
are replaced: the published host ports cannot be shared by an old and a new container.

TLS is the operator's job on this path — nothing here terminates HTTPS. The usual
options are Cloudflare in front of port 80, or an nginx or Caddy reverse proxy on the
host that holds the certificate and forwards to these ports. If you do add a proxy, set
`RELAY_TRUST_PROXY=1` so the relay's per-IP rate limiting reads `X-Forwarded-For`
rather than the proxy's own address.

Open these ports in the EC2 security group, and only these:

| TCP port | Allowed source | Purpose |
|---|---|---|
| 22 | Administrator IP | SSH and deployment |
| 80 | Public internet | Download site over HTTP |
| 8090 | Public internet | WebSocket relay, `ws://<host>:8090/ws` |

The security group is the enforcement boundary, not a host firewall. Docker publishes a
port by writing DNAT rules straight into iptables, which bypasses `ufw` — a `ufw deny`
rule does not close a published container port.

## Deploying to LIVE with hobby-traefik

The shared hobby-traefik proxy terminates TLS on 443 with Let's Encrypt and routes to
these containers over the external `traefik-public` Docker network. Deploy hobby-traefik
on the instance first; on this path this stack publishes no host ports of its own. Point
DNS A records for both hostnames at the instance before deploying, or Let's Encrypt
cannot issue certificates.

```bash
git clone https://github.com/TheoGibbons/remote-desktop.git ~/projects/remote-desktop
cd ~/projects/remote-desktop
cp .env.production.example .env

# Set before continuing:
#   USE_TRAEFIK      1, so deploy.sh adds the Traefik and Let's Encrypt overlays
#   SITE_HOST        hostname for the download site, with a DNS A record pointing
#                    at this instance, e.g. www.remote-desktop.co
#   RELAY_HOST       hostname for the relay, its own DNS A record pointing at this
#                    instance, e.g. relay.remote-desktop.co
#   PUBLIC_SITE_URL  https://<SITE_HOST>, no trailing slash
#   SITE_BIND, SITE_PORT, RELAY_BIND and RELAY_PORT are unused on this path
nano .env

bash scripts/deploy.sh
```

Both apps then connect to `wss://<RELAY_HOST>/ws`.

Deploys on this path do not take the site or the relay down. `scripts/deploy.sh` starts
each new release beside the running one, moves traffic to it once it passes its health
check, and only then stops the old one. A release that never turns healthy is discarded,
the previous release keeps serving, and the deploy fails with the new container's health
log and output.

Connected apps still reconnect once per deploy, about 2 seconds after the old relay
stops, because pairing lives in the relay's memory. For the 20 seconds while the old
relay is taken out of rotation, a device that connects may land on the new relay before
its peers do, and does not see them until they reconnect. A viewer or file window
that is open on the PC waits through this and carries on with the same device.

The release swap uses the [docker-rollout](https://github.com/wowu/docker-rollout) CLI
plugin, which belongs to the host. Deploying hobby-traefik installs it for the deploying
user. Where it is missing, `scripts/deploy.sh` stops before pulling and prints the
install command. The plugin is per user, so run deploys as the user CI connects as, not
with `sudo`.

| TCP port | Allowed source | Purpose |
|---|---|---|
| 22 | Administrator IP | SSH and deployment |
| 80, 443 | Public internet | Traefik HTTP/HTTPS |

The security group is the enforcement boundary, not a host firewall. Docker publishes a
port by writing DNAT rules straight into iptables, which bypasses `ufw` — a `ufw deny`
rule does not close a published container port.

## Deploying Locally

Loopback ports on your own machine. No DNS, no shared network, no proxy.

```bash
git clone https://github.com/TheoGibbons/remote-desktop.git ~/projects/remote-desktop
cd ~/projects/remote-desktop
cp .env.example .env

# Nothing here is required — .env.example runs as it ships. Change it only if a
# port is already busy:
#   SITE_PORT        host port for the download site, default 8087
#   RELAY_PORT       host port for the relay, default 8090
#   PUBLIC_SITE_URL  must match SITE_PORT, e.g. http://localhost:8087
nano .env

bash scripts/up-local.sh
```

The site is then on <http://127.0.0.1:8087> and the relay on `ws://127.0.0.1:8090/ws`.
Put that relay URL and one generated session key into both apps.

## Deploying Locally with hobby-traefik

Routed through a locally running hobby-traefik on `*.localhost`, port 8085. Start
hobby-traefik first — it creates the external `traefik-public` network this stack joins.

```bash
git clone https://github.com/TheoGibbons/remote-desktop.git ~/projects/remote-desktop
cd ~/projects/remote-desktop
cp .env.traefik.example .env.traefik

# Nothing here is required — .env.traefik.example runs as it ships. Change it only
# to use different names:
#   SITE_HOST        must end in .localhost, default remote-desktop.localhost
#   RELAY_HOST       must end in .localhost, default relay.remote-desktop.localhost
#   PUBLIC_SITE_URL  http://<SITE_HOST>:8085
nano .env.traefik

bash scripts/up-local-traefik.sh
```

The site is then on <http://remote-desktop.localhost:8085> and the relay on
`ws://relay.remote-desktop.localhost:8085/ws`. Names under `.localhost` resolve to
127.0.0.1 without a hosts-file entry.

## Setup push-to-deploy

A push to `main` runs `.github/workflows/deploy.yml`. It first runs the relay's tests
(`npm test` in `server/`). If they pass, it SSHes to the instance and runs
`bash scripts/deploy.sh <commit>` in `~/projects/remote-desktop`, naming the commit it
tested, and that commit goes live. If a test fails, nothing is deployed.

**Part 1 — once per server, not once per project.** The instance needs to read GitHub
so `git pull --ff-only` works. Skip this if another project on the same box has
already done it; skip it entirely if this repository is public.

```bash
# On the EC2 instance. Create a fine-grained PAT with Contents: Read-only,
# scoped to the repositories this box deploys:
#   https://github.com/settings/personal-access-tokens
read -rsp 'PAT: ' PAT && echo

git config --global credential.helper store
printf 'https://x-access-token:%s@github.com\n' "$PAT" > ~/.git-credentials
chmod 600 ~/.git-credentials
```

A deploy key cannot be shared between projects: GitHub binds one to a single
repository and rejects the same key on a second with "Key is already in use". One
PAT covers every repository on the box.

`TheoGibbons/remote-desktop` is public today, so Part 1 is not needed for this project.

**Part 2 — once per repository.** The same EC2 keypair is reused for every project,
so only these four secrets are new. Create a GitHub environment named `production`,
then:

```bash
# Locally, with the gh CLI authenticated:
gh secret set EC2_HOST            --env production --body '<ec2-public-dns>'
gh secret set EC2_USER            --env production --body 'ubuntu'
gh secret set EC2_SSH_PRIVATE_KEY --env production < ~/.ssh/<ec2-deploy-key>
gh secret set EC2_KNOWN_HOSTS     --env production \
  --body "$(ssh-keyscan -H <ec2-public-dns> 2>/dev/null)"
```

The deploy stops rather than overwrite tracked files edited directly on the server.

A push runs the `scripts/deploy.sh` already on the server, which then pulls. A change to
the deploy script therefore takes effect from the deploy after the one that ships it.

## What it is

This repository holds the always-on relay server, the public download site, and both
client apps. Three components share one small WebSocket protocol ([PROTOCOL.md](PROTOCOL.md)):

| Component | Folder | Tech | Role |
|-----------|--------|------|------|
| Relay server | [`server/`](server/) | Node.js + `ws` | Pairs devices by a shared **session key** and relays traffic. The only always-on, internet-facing piece. |
| Windows app | [`windows/`](windows/) | C# / WPF (.NET 10) | Streams all monitors (stitched) and injects mouse/keyboard; can also **view & control another PC** (full keyboard + mouse); serves & receives files. |
| Android app | [`android/`](android/) | Kotlin | Views & controls the PC (zoom, full keyboard incl. Win/Ctrl/Alt/Shift); offers persistent Accessibility screen viewing on Android 11+ and optional smooth screen sharing; serves & receives files. |

A fourth piece, [`site/`](site/), is the static download page the LIVE deployments
publish alongside the relay.

**Phone → PC**
- ✅ Always-visible mouse pointer (touchpad-style): drag to move it, tap = left
  click, 2-finger tap = right click, press & hold then drag = drag, 3-finger drag = scroll
- ✅ Full on-screen keyboard including **Win, Ctrl, Alt, Shift**, function keys, arrows, Esc/Tab/Print Screen/etc., plus native-IME typing for long text
- ✅ Multiple monitors **stitched** into one canvas
- ✅ Pinch to **zoom in/out** and 2-finger drag to **pan**
- ✅ **Copy** puts whatever is selected on the PC on the phone's clipboard, with
  formatting for apps that take rich paste; copied files can be saved to the
  phone instead. **Paste** sends the phone's clipboard to the PC and pastes it

- ✅ **New photos, videos and screenshots** taken on the phone pop up on the PC
  for a minute; click the card to download them into Downloads

**PC → Phone**
- ✅ Tap / swipe on the phone screen; right-click for Back, middle-click for Home
- ✅ A **⋯** menu in the phone window's title bar: Back, Home, Recents and
  Notifications; the phone's media volume, with mute; **Rotation**, which holds
  the phone's screen in portrait or landscape while you view it; Quick
  settings; Screenshot, which then pops up on the PC; and Lock screen
- ✅ **Smooth video** in that menu asks the phone to share its screen as video.
  Android's prompt appears in the picture, to be clicked there or tapped on
  the phone; the same row switches back
- ✅ Type into the phone with the PC's keyboard (Android 13 and later): Enter,
  Backspace, arrows and Ctrl shortcuts included, Esc for Back, and Ctrl+V pastes
  the PC's clipboard
- ✅ **Copy to this PC** in the ⋯ menu, or Ctrl+C, puts what the phone copied
  on the PC's clipboard, with formatting when the phone's app copied some
  (Chrome and Gmail do). A selection in a text box is copied for you; anywhere
  else, tap the phone's own Copy first
- ✅ **Copy to PC** in the phone's text-selection menu puts the selection on the
  PC's clipboard after you confirm, whether you are holding the phone or driving
  it from the PC; text and links shared to Remote Desktop go there too
- ✅ A sleeping phone turns its screen on when you start viewing it. The
  window says when the phone is asleep, and when it didn't wake and why
- ✅ A locked phone can be unlocked from the PC. Swipe the lock screen away,
  then draw the pattern with the mouse, or click or type the PIN. Android
  leaves that unlock screen out of the picture, so the window draws it: the
  pattern's dots or the PIN's keys, where the phone says they are, with the
  phone's own message ("Incorrect pattern drawn") above them. A password is
  typed, then Enter. Only a pattern has been tried on a real phone so far.
  A phone whose app is older shows the unlock screen black, and says that
  clicks and drags still reach it. After a restart the phone must be unlocked
  by hand once before the app runs at all, and fingerprint and face can't be
  used from the PC

**PC ↔ PC (computer-to-computer)**
- ✅ View and control another Windows PC: the same dirty-rect screen stream, full
  mouse (move / click / scroll), and your **physical keyboard** (shortcuts,
  modifiers, arrows, typing) while the view window is focused, plus a
  **Ctrl+Alt+Del** button. Uses the existing protocol unchanged.
- ✅ **Zoom** (Fit, 1:1, or a slider up to 400%) with the part on show streamed at
  full detail, panning by pushing the pointer against an edge, and **full
  screen**, where the Windows key and Alt+Tab go to the remote PC
- ✅ **Copy to this PC** brings the other PC's selection onto this PC's clipboard,
  and **Paste from this PC** pastes this PC's clipboard over there

**Both directions**
- ✅ File explorer (separate screen from the remote view) to browse the other device's filesystem and **send files back and forth** (phone *or* PC)
- ✅ Per-IP **rate limiting** on the session-key check so a leaked key can't be brute-forced/spammed
- ✅ **Staying up to date**: the relay announces each new release. A PC
  installs it once nobody is using it, a phone posts a notification with the
  download, and a phone can tell a PC that is behind to update now

### Roadmap

- ⬜ **Phone → Phone (Android-to-Android).** View and control one Android phone
  from another. The phone already streams its screen and takes taps, swipes and
  typing; what's missing is a phone viewer for another phone's stream (full-frame
  JPEG, type `1`) that sends `tap`/`touch`/`swipe`/`key`/`text` instead of
  desktop mouse input, plus a View button for phones in the Android devices list.

## How it works

Pairing is the "set up once" part:

1. Run the relay somewhere both devices can reach — any of the four deployments above,
   including just your LAN.
2. In **each** app's settings, enter the **same three things once**:
   - the server URL (`ws://host:8090/ws`, or `wss://…` behind TLS),
   - the **same long session key** (tap *Generate* on one device, copy it to the other —
     or click **QR code** on the PC and tap **Scan QR** on the phone to copy the
     server URL + key in one scan; a phone that is already set up shows the same
     code under *Session ID → Show QR code*),
   - a device name.
3. Press **Save & Connect**. That's it — forever. Both apps auto-reconnect with
   backoff and re-send the key on their own. There is **no login, no token
   expiry, no re-auth after updates**. Any devices holding the same key are in
   one session and can start/stop controlling each other at will.

The session key **is** the authentication, so make it long and secret (the apps
enforce ≥16 chars and the *Generate* button creates a 32-char random one). See
[Security notes](#security-notes).

## Configuration

Every deployment reads a single environment file. Which one, and which script reads it:

| File | Copied from | Read by |
|---|---|---|
| `.env` | `.env.example` locally, `.env.production.example` on LIVE | `scripts/up-local.sh`, `scripts/deploy.sh` |
| `.env.traefik` | `.env.traefik.example` | `scripts/up-local-traefik.sh` |

| Variable | Default | Meaning |
|---|---|---|
| `USE_TRAEFIK` | — | LIVE only. `0` deploys standalone, `1` deploys behind hobby-traefik. `scripts/deploy.sh` refuses to run without one of those two values. |
| `SITE_BIND` | `127.0.0.1` | Host interface the site is published on. Unused behind Traefik. |
| `SITE_PORT` | `8087` | Host port the site is published on. Unused behind Traefik. |
| `RELAY_BIND` | `127.0.0.1` | Host interface the relay is published on. Unused behind Traefik. |
| `RELAY_PORT` | `8090` | Host port the relay is published on. Unused behind Traefik. |
| `SITE_HOST` | — | Traefik only. Hostname routed to the site; the Traefik overlay fails validation without it. |
| `RELAY_HOST` | — | Traefik only. Hostname routed to the relay; the Traefik overlay fails validation without it. |
| `PUBLIC_SITE_URL` | `http://localhost:8087` | Absolute URL the site is served from, no trailing slash. Baked into the page at **build** time, so changing it needs a rebuild. |
| `RELAY_TRUST_PROXY` | `0` | `1` makes the relay read `X-Forwarded-For` for rate limiting. The Traefik overlays set it themselves. |

The Compose layers each deployment combines:

| File | Purpose |
|---|---|
| `docker-compose.yml` | Proxy-independent relay and site services |
| `docker-compose.override.yml` | Published host ports, standalone modes |
| `docker-compose.traefik.yml` | Shared network and HTTP routing labels |
| `docker-compose.prod.yml` | HTTPS and Let's Encrypt labels, LIVE only |

There are no secrets in any of these files. The session key that authenticates devices
never reaches the server or this repository — it lives only in the two apps.

## Operating it

Every script ends with `docker compose up -d --wait` followed by `docker compose ps`, so
a script that exits 0 has left healthy containers behind, and one that exits non-zero
has printed the failing service's logs. There is nothing extra to verify afterwards.

To inspect a running LIVE stack, rebuild the same argument list the deploy used:

```bash
cd ~/projects/remote-desktop

# Standalone (USE_TRAEFIK=0)
docker compose --env-file .env -f docker-compose.yml -f docker-compose.override.yml ps

# Behind hobby-traefik (USE_TRAEFIK=1)
docker compose --env-file .env -f docker-compose.yml -f docker-compose.traefik.yml \
  -f docker-compose.prod.yml logs -f --tail=100 relay
```

Behind hobby-traefik, container names change on every deploy (`remote-desktop-relay-1`,
then `-2`, then `-3`), so reach them through Compose with the service name, as above,
rather than with `docker logs` or `docker exec` and a container name.

Nothing the relay holds survives a deploy, any more than it survives a restart: device
pairings, peer lists and the per-IP rate-limit and ban counters all live in its memory.
Devices rebuild the pairings by reconnecting on their own.

A manual redeploy is the command the workflow runs, without a commit, which takes the
newest `main` and runs no tests:

```bash
ssh ubuntu@<ec2-public-dns> 'bash ~/projects/remote-desktop/scripts/deploy.sh'
```

App binaries are released separately from the server. Pushing a tag such as `v1.0.0`
triggers `.github/workflows/release.yml`, which publishes an Azure-signed self-contained Windows EXE,
a signed Android APK, a signed Play App Bundle (AAB), and a SHA-256 checksum file to GitHub Releases. The site links to
stable `releases/latest/download/...` URLs, so publishing app binaries never requires
committing them or redeploying the server. [RELEASING.md](RELEASING.md) covers the
Android signing secrets, Windows Azure Artifact Signing setup, and the npm patch
version, commit, and tagging steps.

## Security notes

- **The session key pairs; devices approve.** The key is the rendezvous +
  encryption secret — treat it like a password (generate it; don't type a weak
  one). But knowing the key is **not enough to control anything**: every install
  has a persistent device identity (EC P-256 keypair), and the first time a
  device connects, the other side shows an approve/deny prompt with a short
  device code to compare. Approved devices reconnect silently forever; each app
  has a devices list to **revoke** one (it must be re-approved) or disconnect it.
  A device that has this one's screen open is marked there (*Viewing this PC*,
  *Viewing this phone*), so you can see who is in.
  Changing the session key resets all approvals. While an *unapproved* device is
  in the session, hosts stop serving files, and stream only to approved viewers
  (each frame is addressed to them; behind an older relay, which broadcasts
  frames, streaming stops too). See [PROTOCOL.md](PROTOCOL.md#device-authentication).
- **End-to-end encrypted.** The raw session key **never leaves your devices**.
  Each device derives (HKDF-SHA256) a *pairing id* it sends to the server and a
  separate *encryption key* it keeps. All screen frames, input, file names and
  file data are encrypted with AES-256-GCM between the two devices, so **the
  relay only ever sees ciphertext.** A wrong key simply fails to pair. The relay
  can still see connection metadata (IP, timing/size, each device's type and
  name, routing ids) — see [PROTOCOL.md](PROTOCOL.md#end-to-end-encryption).
- **Rate limiting:** max 20 different session keys tried per IP per 10 minutes
  (a device reconnecting with its own key doesn't count); exceeding it bans the
  IP for 1 hour. Max 16 concurrent connections per IP. Connections that
  don't present a valid pairing id within 10s are dropped. Behind any proxy set
  `RELAY_TRUST_PROXY=1`, or every client looks like one IP.
- **Transport:** even though content is E2E encrypted, run the relay behind a TLS
  reverse proxy and use `wss://` over the internet (it protects the metadata and
  the pairing id too). Over a trusted LAN, `ws://` is fine.
- **Out of scope:** replay protection against a *malicious active* relay, and
  metadata privacy. The threat model is a passive/curious relay + eavesdroppers.

## Development

```
remote-desktop/
├── PROTOCOL.md                 # the wire protocol both apps implement
├── server/                     # Node relay (build & run here)
├── site/                       # static download page served on LIVE
├── scripts/                    # deployment entry points
├── windows/RemoteDesktopWin/   # .NET 10 WPF app
└── android/                    # Gradle/Kotlin app (open in Android Studio)
```

To iterate on the relay alone, skip Docker entirely:

```bash
cd server && npm ci && npm start
```

The client apps build from [`windows/README.md`](windows/README.md) and
[`android/README.md`](android/README.md).

This repository is developed on Windows and deployed to Linux, so `.gitattributes` pins
every file to LF. A shell script checked out with CRLF fails on the server with
`bad interpreter: /usr/bin/env bash^M`, a message that never mentions line endings.
Check a clone with:

```bash
git ls-files --eol -- '*.sh'   # want w/lf
git ls-files -s  -- '*.sh'     # want 100755
```

Record the executable bit through Git rather than with `chmod`, which
`core.filemode=false` silently ignores on Windows:

```bash
git update-index --chmod=+x scripts/deploy.sh
```
