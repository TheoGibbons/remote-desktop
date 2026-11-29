// Self-contained integration test: spawns the relay on a scratch port,
// exercises the protocol, then tears everything down. Run with `npm test`.
import { spawn } from "child_process";
import { once } from "events";
import http from "http";
import net from "net";
import WebSocket from "ws";

const PORT = 8099 + Math.floor(Math.random() * 300);
const URL = `ws://127.0.0.1:${PORT}/ws`;
const KEY = "test-session-key-1234567890";

// Stands in for GitHub's "latest release" API, which the relay polls.
const asset = (name, state = "uploaded") => ({ name, state });
let release = {
  tag_name: "v1.2.3",
  assets: [asset("RemoteDesktop-Windows-x64.exe"), asset("RemoteDesktop-Android.apk"), asset("SHA256SUMS.txt")],
};
// The relay that answers "check for updates" (4c) asks under /ask/, so its
// requests can be counted apart from the main relay's, and failed alone.
let askHits = 0;
let askGitHubDown = false;
const github = http.createServer((req, res) => {
  if (req.url.startsWith("/ask/")) {
    askHits++;
    if (askGitHubDown) { res.writeHead(503); return void res.end(); }
  }
  res.writeHead(200, { "content-type": "application/json" });
  res.end(JSON.stringify(release));
});
github.listen(0, "127.0.0.1");
await once(github, "listening");

const server = spawn(process.execPath, ["server.js"], {
  env: {
    ...process.env,
    PORT: String(PORT),
    RELEASES_URL: `http://127.0.0.1:${github.address().port}/releases/latest`,
    RELEASE_CHECK_MS: "200",
  },
  stdio: ["ignore", "pipe", "inherit"],
});
let relayLog = "";
server.stdout.on("data", (d) => (relayLog += d));
const leaveLine = (name) => relayLog.split(/\r?\n/).find((l) => l.startsWith(`[leave] ${name} `)) ?? "";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const results = [];
const ok = (name, cond) => results.push([name, !!cond]);

function connect(device, name, key = KEY, uid = undefined, version = undefined, url = URL) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url);
    const client = { ws, msgs: [], bins: [], checks: [], welcome: null, closed: false };
    ws.on("close", () => (client.closed = true));
    ws.on("open", () => ws.send(JSON.stringify({ type: "hello", session: key, device, name, uid, version })));
    ws.on("message", (data, isBinary) => {
      if (isBinary) return void client.bins.push(data);
      const m = JSON.parse(data.toString());
      // The relay says so every time it has asked GitHub and found nothing
      // new, every 200 ms here. Kept apart from what a test is counting.
      if (m.type === "latest-checked") return void client.checks.push(m);
      client.msgs.push(m);
      if (m.type === "welcome") { client.welcome = m; resolve(client); }
      if (m.type === "error") reject(new Error(m.code));
    });
    ws.on("error", reject);
    setTimeout(() => reject(new Error("welcome timeout")), 3000);
  });
}

async function main() {
  // Wait for the server to be listening.
  for (let i = 0; i < 50; i++) {
    try { const w = new WebSocket(URL); await once(w, "open"); w.close(); break; }
    catch { await sleep(100); }
  }

  // 1. Pairing
  const pc = await connect("windows", "my-pc");
  const phone = await connect("android", "my-phone");
  ok("pc welcome has empty peers", pc.welcome.peers.length === 0);
  ok("phone welcome lists pc", phone.welcome.peers.some((p) => p.device === "windows"));
  await sleep(150);
  ok("pc notified of phone join", pc.msgs.some((m) => m.type === "peer-joined" && m.peer.device === "android"));

  // 2. JSON routing + broadcast
  phone.ws.send(JSON.stringify({ type: "start-view", to: pc.welcome.id }));
  phone.ws.send(JSON.stringify({ type: "mouse", action: "down", button: "left", x: 0.5, y: 0.5 }));
  await sleep(150);
  ok("pc got routed start-view w/ from", pc.msgs.some((m) => m.type === "start-view" && m.from === phone.welcome.id));
  ok("pc got broadcast mouse", pc.msgs.some((m) => m.type === "mouse" && m.x === 0.5));

  // 3. Binary relay (video frame + dirty-rect patch)
  pc.ws.send(Buffer.concat([Buffer.from([1]), Buffer.from("fakejpeg")]));
  pc.ws.send(Buffer.concat([Buffer.from([3]), Buffer.from("fakepatch")]));
  await sleep(150);
  ok("phone got binary frame", phone.bins.some((b) => b[0] === 1));
  ok("phone got patch frame", phone.bins.some((b) => b[0] === 3));

  // 3b. Addressed binary frames reach only the peers they name, unwrapped to
  // the plain [type][payload] a receiver always gets. With a third device in
  // the session, a viewer otherwise receives every host's stream.
  ok("welcome says binary frames can be addressed", pc.welcome.binaryTo === true);
  const phone2 = await connect("android", "my-other-phone");
  await sleep(150);
  phone.bins.length = 0;
  const addressed = (type, ids, payload) => Buffer.concat([
    Buffer.from([0x80 | type, ids.length]),
    ...ids.map((id) => Buffer.concat([Buffer.from([Buffer.byteLength(id)]), Buffer.from(id)])),
    Buffer.from(payload),
  ]);
  pc.ws.send(addressed(3, [phone.welcome.id], "for-phone"));
  phone2.ws.send(addressed(1, [pc.welcome.id], "for-pc"));
  pc.ws.send(addressed(2, [phone.welcome.id, phone2.welcome.id, phone.welcome.id], "chunk"));
  await sleep(150);
  ok("addressed frame reaches its recipient unwrapped",
    phone.bins.some((b) => b.equals(Buffer.from("\x03for-phone"))));
  ok("addressed frame skips other peers", !phone2.bins.some((b) => b.includes("for-phone")));
  ok("phone's frame reaches only the pc",
    pc.bins.some((b) => b.equals(Buffer.from("\x01for-pc"))) && !phone.bins.some((b) => b.includes("for-pc")));
  ok("frame addressed to several peers reaches each once",
    phone.bins.filter((b) => b.includes("chunk")).length === 1 &&
    phone2.bins.filter((b) => b.includes("chunk")).length === 1);
  const before = phone.bins.length + phone2.bins.length;
  pc.ws.send(Buffer.from([0x83, 2, 5, 0x31])); // recipient list runs past the end
  pc.ws.send(Buffer.from([0x83, 0, 1, 2, 3])); // addressed to nobody
  await sleep(150);
  ok("malformed addressed frames are dropped", phone.bins.length + phone2.bins.length === before);

  // 3c. A phone's picture behind a header (type 5, "Phone frames" in
  // PROTOCOL.md) needs nothing new from the relay. Addressed, it reaches only
  // the viewers it names. And it counts as video: a viewer that has stopped
  // reading is passed over once 256 KiB is waiting for it, where a file chunk
  // would be kept for it up to 8 MiB.
  pc.bins.length = 0;
  phone2.bins.length = 0;
  phone.ws.send(addressed(5, [pc.welcome.id], "header+jpeg"));
  await sleep(150);
  ok("a type 5 frame reaches the viewer it names, unwrapped", pc.bins.some((b) => b.equals(Buffer.from("\x05header+jpeg"))));
  ok("a type 5 frame reaches nobody else", phone2.bins.length === 0);

  // How much of 24 MiB sent to a viewer that is not reading arrives once it reads again.
  const sentToStalled = 384 * 64 * 1024;
  const arrivesAtStalled = async (type) => {
    pc.bins.length = 0;
    pc.ws.pause();
    const frame = addressed(type, [pc.welcome.id], Buffer.alloc(64 * 1024, type));
    for (let i = 0; i < sentToStalled / (64 * 1024); i++) phone.ws.send(frame);
    // A message behind them to a device that is reading: when it arrives,
    // the relay has dealt with every frame before it.
    const marker = `after-type-${type}`;
    phone.ws.send(JSON.stringify({ type: marker, to: phone2.welcome.id }));
    for (let i = 0; i < 200 && !phone2.msgs.some((m) => m.type === marker); i++) await sleep(50);
    pc.ws.resume();
    for (let seen = -1; seen !== pc.bins.length;) { seen = pc.bins.length; await sleep(300); }
    return pc.bins.reduce((bytes, b) => bytes + b.length, 0);
  };
  // Video first: reading fast can widen what the system itself will hold for
  // this connection, which must not flatter the second figure's lead.
  const videoArrived = await arrivesAtStalled(5);
  const fileArrived = await arrivesAtStalled(2);
  ok("type 5 frames are dropped for a viewer that is not reading", videoArrived < sentToStalled / 2);
  ok("type 5 falls under the video buffer limit, not the file one", fileArrived - videoArrived >= 4 * 1024 * 1024);
  // 3d. Text that is no message (not JSON at all, or null, a number, a
  // string, a list) is dropped, before the hello and after it. `null` used
  // to end the relay. Messages that are objects with something wrong inside
  // them are 3e and 3f.
  const noMessage = ["null", "5", '"hello"', "[1,2]", "true", "{", "not json", ""];
  const odd = new WebSocket(URL);
  await once(odd, "open");
  for (const text of noMessage) odd.send(text);
  await sleep(150);
  odd.close();
  pc.msgs.length = 0;
  for (const text of noMessage) phone2.ws.send(text);
  phone2.ws.send(JSON.stringify({ type: "still-here", to: pc.welcome.id }));
  await sleep(200);
  ok("text that is no message does not end the relay", server.exitCode === null);
  ok("text that is no message is not passed on, and what follows it is",
    pc.msgs.length === 1 && pc.msgs[0].type === "still-here" && pc.msgs[0].from === phone2.welcome.id);

  // 3e. A field that is an object with a broken toString cannot be turned
  // into text, and trying used to end the relay: with a name, before any
  // session key was looked at. Such a name is not used, and such an address
  // names nobody.
  const hostile = { toString: 0, valueOf: 0 };
  const rude = new WebSocket(URL);
  const rudeMsgs = [];
  rude.on("message", (d) => rudeMsgs.push(JSON.parse(d.toString())));
  await once(rude, "open");
  pc.msgs.length = 0;
  rude.send(JSON.stringify({ type: "hello", session: KEY, device: "android", name: hostile }));
  await sleep(200);
  ok("a name that cannot be made into text does not end the relay", server.exitCode === null);
  ok("a device with such a name joins under its kind of device",
    rudeMsgs.some((m) => m.type === "welcome") &&
    pc.msgs.some((m) => m.type === "peer-joined" && m.peer.name === "android"));
  for (const c of [pc, phone, phone2]) c.msgs.length = 0;
  for (const to of [hostile, { toString: 0 }, [pc.welcome.id], true]) {
    rude.send(JSON.stringify({ type: "odd-address", to }));
  }
  rude.send(JSON.stringify({ type: "after-odd-address", to: pc.welcome.id }));
  await sleep(200);
  ok("an address that cannot be made into text does not end the relay", server.exitCode === null);
  ok("a message with such an address reaches nobody, and what follows it arrives",
    pc.msgs.length === 1 && pc.msgs[0].type === "after-odd-address" &&
    phone.msgs.length === 0 && phone2.msgs.length === 0);

  // 3f. Whatever else goes wrong while one message is handled costs the device
  // that sent it its connection, and nobody else anything. A message nested
  // 20,000 deep can be read but not written out again for the others: that
  // failed inside the relay and ended it. (Should a later Node write it out
  // after all, there is nothing to catch and the message is simply passed on.)
  const deep = `{"type":"deep","a":${"[".repeat(20000)}${"]".repeat(20000)}}`;
  let cannotBeWritten = false;
  try { JSON.stringify(JSON.parse(deep)); } catch { cannotBeWritten = true; }
  pc.msgs.length = 0;
  rude.send(deep);
  for (let i = 0; i < 40 && cannotBeWritten && rude.readyState !== WebSocket.CLOSED; i++) await sleep(50);
  phone.ws.send(JSON.stringify({ type: "after-deep", to: pc.welcome.id }));
  await sleep(200);
  ok("a message the relay fails on does not end the relay", server.exitCode === null);
  ok("a message the relay fails on costs its sender the connection",
    !cannotBeWritten || rude.readyState === WebSocket.CLOSED);
  ok("a message the relay fails on leaves the other devices talking",
    pc.msgs.some((m) => m.type === "after-deep" && m.from === phone.welcome.id) &&
    (!cannotBeWritten || !pc.msgs.some((m) => m.type === "deep")));
  ok("the relay's log says which device it dropped, and why",
    !cannotBeWritten || (relayLog.includes("[bad-message] from ") &&
      /^\[leave\] android \(android\) after \d+s: sent a message the relay could not handle, session peers=3$/
        .test(leaveLine("android"))));
  rude.close();

  phone2.ws.close(1000, "bye");
  await sleep(150);
  ok("leave log says the device closed, and how",
    /^\[leave\] my-other-phone \(android\) after \d+s: closed by the device \(1000: bye\), session peers=2$/
      .test(leaveLine("my-other-phone")));

  // A socket that just ends, with no close frame, is the network's doing.
  const vanished = await connect("android", "vanishing-phone");
  vanished.ws.terminate();
  await sleep(150);
  ok("leave log tells a lost connection from a closed one",
    leaveLine("vanishing-phone").includes(": connection lost (1006"));

  // 4. Reconnect with the same device uid replaces the stale peer entry
  const tab1 = await connect("android", "my-tab", KEY, "uid-tablet-1");
  await sleep(150);
  const tab2 = await connect("android", "my-tab", KEY, "uid-tablet-1");
  await sleep(150);
  ok("old connection is kicked on uid rejoin", tab1.closed);
  ok("rejoin welcome has no duplicate of itself",
    !tab2.welcome.peers.some((p) => p.id === tab1.welcome.id));
  ok("peers notified stale entry left",
    pc.msgs.some((m) => m.type === "peer-left" && m.id === tab1.welcome.id));
  ok("leave log says the stale entry was replaced",
    leaveLine("my-tab").includes(": replaced by its new connection,"));
  tab2.ws.close();
  await sleep(150);

  // Replacing a session's only peer must keep the replacement registered.
  // The old socket may still be alive when a desktop reconnects after a
  // network change; a later phone must discover and communicate with it.
  const soloKey = "solo-reconnect-session-1234567890";
  const solo1 = await connect("windows", "solo-pc", soloKey, "uid-solo-pc");
  const solo2 = await connect("windows", "solo-pc", soloKey, "uid-solo-pc");
  const soloPhone = await connect("android", "solo-phone", soloKey);
  await sleep(150);
  ok("sole peer replacement closes old socket", solo1.closed);
  ok("phone discovers reconnected sole desktop",
    soloPhone.welcome.peers.some((p) => p.id === solo2.welcome.id));
  ok("reconnected sole desktop notified of phone join",
    solo2.msgs.some((m) => m.type === "peer-joined" && m.peer.id === soloPhone.welcome.id));
  soloPhone.ws.send(JSON.stringify({ type: "start-view", to: solo2.welcome.id }));
  solo2.ws.send(JSON.stringify({ type: "desktop-ready", to: soloPhone.welcome.id }));
  solo2.ws.send(Buffer.from([1, 42]));
  await sleep(150);
  ok("reconnected sole desktop receives routed view request",
    solo2.msgs.some((m) => m.type === "start-view" && m.from === soloPhone.welcome.id));
  ok("reconnected sole desktop can send control messages",
    soloPhone.msgs.some((m) => m.type === "desktop-ready" && m.from === solo2.welcome.id));
  ok("reconnected sole desktop can send video",
    soloPhone.bins.some((b) => b.equals(Buffer.from([1, 42]))));
  solo2.ws.close();
  soloPhone.ws.close();
  await sleep(150);

  // 4b. Versions: each device's app version reaches the others, and the
  // newest release reaches everyone.
  const versionKey = "version-session-1234567890";
  for (let i = 0; i < 50 && !relayLog.includes("[release] latest apps are v1.2.3"); i++) await sleep(50);
  const oldPc = await connect("windows", "old-pc", versionKey, "uid-old-pc", "1.0.50");
  const newPhone = await connect("android", "new-phone", versionKey, "uid-new-phone", "1.2.3");
  const legacy = await connect("android", "legacy-phone", versionKey, "uid-legacy", "../../evil");
  await sleep(150);
  ok("welcome names the latest release", oldPc.welcome.latest === "1.2.3");
  ok("welcome says how many seconds ago GitHub was last asked",
    Number.isInteger(oldPc.welcome.latestChecked) && oldPc.welcome.latestChecked >= 0 && oldPc.welcome.latestChecked < 60);
  // The relay asks GitHub again every 200 ms here, and says so each time it finds nothing new.
  for (let i = 0; i < 50 && !(oldPc.checks.length && newPhone.checks.length); i++) await sleep(50);
  ok("connected devices hear of each check that found nothing new",
    oldPc.checks.length > 0 && newPhone.checks.length > 0 && oldPc.checks.every((m) => !("from" in m)) &&
    !oldPc.msgs.some((m) => m.type === "latest"));
  ok("welcome lists each peer's version",
    newPhone.welcome.peers.find((p) => p.id === oldPc.welcome.id)?.version === "1.0.50");
  ok("peer-joined carries the version",
    oldPc.msgs.some((m) => m.type === "peer-joined" && m.peer.id === newPhone.welcome.id && m.peer.version === "1.2.3"));
  ok("a malformed version is left out",
    legacy.welcome.peers.length === 2 &&
    oldPc.msgs.some((m) => m.type === "peer-joined" && m.peer.id === legacy.welcome.id && !("version" in m.peer)));
  ok("join log names the version", relayLog.includes("[join] old-pc (windows v1.0.50)"));

  // A release whose files are still uploading isn't announced yet.
  release = { tag_name: "v1.2.4", assets: [asset("RemoteDesktop-Windows-x64.exe"), asset("RemoteDesktop-Android.apk", "new")] };
  await sleep(600);
  ok("a half-uploaded release is not announced", !oldPc.msgs.some((m) => m.type === "latest"));
  // Nor does a check that could not name the newest release count as one.
  const checkedBefore = oldPc.checks.length;
  await sleep(600);
  ok("a check that found a release still uploading is not passed on", oldPc.checks.length === checkedBefore);
  release = { tag_name: "v1.2.5-beta", prerelease: true, assets: release.assets.map((a) => asset(a.name)) };
  await sleep(600);
  ok("a prerelease is not announced", !oldPc.msgs.some((m) => m.type === "latest"));
  release = { tag_name: "v1.2.4", assets: release.assets };
  for (let i = 0; i < 20 && !oldPc.msgs.some((m) => m.type === "latest"); i++) await sleep(100);
  ok("connected devices hear of a new release",
    oldPc.msgs.filter((m) => m.type === "latest").map((m) => m.version).join() === "1.2.4" &&
    newPhone.msgs.some((m) => m.type === "latest" && m.version === "1.2.4"));
  const status = await (await fetch(`http://127.0.0.1:${PORT}/`)).text();
  ok("status page shows both versions", /relay v\d+\.\d+\.\d+\nlatest apps v1\.2\.4\n/.test(status));
  for (const c of [oldPc, newPhone, legacy]) c.ws.close();
  await sleep(150);

  // 4c. "Check for updates": a device asks, and the relay asks GitHub there
  // and then, though not again within RELEASE_ASK_MIN_MS of its last request.
  // On a relay of its own whose regular check is an hour off, so every
  // request it makes after starting is one a device caused.
  const askPort = PORT + 401;
  const askRelay = spawn(process.execPath, ["server.js"], {
    env: {
      ...process.env,
      PORT: String(askPort),
      RELEASES_URL: `http://127.0.0.1:${github.address().port}/ask/releases/latest`,
      RELEASE_CHECK_MS: "3600000",
      RELEASE_ASK_MIN_MS: "500",
    },
    stdio: ["ignore", "pipe", "inherit"],
  });
  let askLog = "";
  askRelay.stdout.on("data", (d) => (askLog += d));
  for (let i = 0; i < 50 && !askLog.includes("[release] latest apps are v1.2.4"); i++) await sleep(100);
  await sleep(600); // past its own first request's RELEASE_ASK_MIN_MS
  const askUrl = `ws://127.0.0.1:${askPort}/ws`;
  const asker = await connect("windows", "asking-pc", versionKey, "uid-asking-pc", "1.2.4", askUrl);
  const bystander = await connect("android", "other-phone", versionKey, "uid-other-phone", "1.2.4", askUrl);
  const checkForUpdates = async (c) => {
    const before = c.msgs.length;
    c.ws.send(JSON.stringify({ type: "check-latest" }));
    for (let i = 0; i < 60; i++) {
      const answer = c.msgs.slice(before).find((m) => m.type === "latest-answer");
      if (answer) return answer;
      await sleep(50);
    }
    return null;
  };
  release = { tag_name: "v1.2.6", assets: release.assets };
  let asked = askHits;
  const found = await checkForUpdates(asker);
  ok("checking for updates asks GitHub there and then",
    askHits === asked + 1 && found?.latest === "1.2.6" && found.latestChecked < 2 && !("failed" in found) && !("from" in found));
  await sleep(150);
  ok("a release found that way reaches every device",
    bystander.msgs.some((m) => m.type === "latest" && m.version === "1.2.6" && !("from" in m)));
  ok("a check for updates is neither passed on nor answered to other devices",
    !bystander.msgs.some((m) => m.type === "check-latest" || m.type === "latest-answer"));
  asked = askHits;
  const again = await checkForUpdates(asker);
  ok("asking again at once is answered from the last request, without another",
    askHits === asked && again?.latest === "1.2.6" && !("failed" in again));
  askGitHubDown = true;
  await sleep(600);
  const down = await checkForUpdates(asker);
  ok("a check GitHub didn't answer says so, with the release it last named",
    askHits === asked + 1 && down?.failed === true && down.latest === "1.2.6" && Number.isInteger(down.latestChecked));
  askGitHubDown = false;
  ok("the relay stayed up through every check", askRelay.exitCode === null);
  for (const c of [asker, bystander]) c.ws.close();
  askRelay.kill();

  // 5. Session isolation
  const other = await connect("android", "x", "a-totally-different-key-9999");
  ok("different key is isolated", other.welcome.peers.length === 0);

  // 6. Min key length rejected
  let shortErr = false;
  try { await connect("android", "x", "short"); } catch (e) { shortErr = e.message === "bad-hello"; }
  ok("short key rejected", shortErr);

  // 7. A device that keeps reconnecting with its key is not guessing, however
  // often a flaky network drops it (here, more often than the limit allows).
  const flakyKey = "flaky-network-session-1234567890";
  let rejoins = 0;
  for (let i = 0; i < 25; i++) {
    try {
      const c = await connect("android", "flaky-phone", flakyKey, "uid-flaky-phone");
      rejoins++;
      c.ws.close();
      await once(c.ws, "close");
    } catch { break; }
  }
  ok("same-key reconnects are not rate limited", rejoins === 25);

  // 8. Past the per-IP connection limit, the relay says why it refuses.
  const crowd = Array.from({ length: 17 }, () => {
    const c = { ws: new WebSocket(URL), error: null, code: null };
    c.ws.on("message", (d, b) => { if (!b) c.error = JSON.parse(d); });
    c.ws.on("close", (code) => (c.code = code));
    c.ws.on("error", () => {});
    return c;
  });
  await sleep(500);
  ok("connection limit refusal is explained",
    crowd.some((c) => c.error?.code === "too-many-connections" && c.code === 4002));
  for (const c of crowd) c.ws.terminate();
  await sleep(150);

  // 9. Brute-force rate limit (disconnect after each guess)
  let banned = null;
  for (let i = 0; i < 25 && !banned; i++) {
    await new Promise((res) => {
      const w = new WebSocket(URL);
      w.on("open", () => w.send(JSON.stringify({ type: "hello", session: "guess-" + i + "-aaaaaaaa", device: "android", name: "evil" })));
      w.on("message", (d, b) => { if (!b) { const m = JSON.parse(d); if (m.type === "error" && m.code === "rate-limited") banned = m; w.close(); } });
      w.on("close", res); w.on("error", res);
      setTimeout(res, 400);
    });
  }
  ok("rate limit bans brute force", banned);
  ok("ban reports its length", banned?.retryAfter === 3600);

  // 10. While banned, every connection is refused with the time left.
  const refusal = await new Promise((res) => {
    const w = new WebSocket(URL);
    let error = null;
    w.on("message", (d, b) => { if (!b) error = JSON.parse(d); });
    w.on("close", (code) => res({ error, code }));
    w.on("error", () => res({ error, code: null }));
    setTimeout(() => res({ error, code: null }), 2000);
  });
  ok("banned connection is told how long is left",
    refusal.error?.code === "banned" && refusal.error.retryAfter > 3500 && refusal.code === 4001);

  // 11. A malformed frame on a refused connection must not crash the relay.
  const raw = net.connect(PORT, "127.0.0.1");
  raw.on("error", () => {});
  raw.write("GET /ws HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
  await once(raw, "data");
  raw.write(Buffer.from([0xc1, 0x81, 1, 2, 3, 4, 0x41 ^ 1])); // RSV1 set: invalid without compression
  await sleep(300);
  raw.destroy();
  ok("malformed frame on a refused connection keeps the relay up", server.exitCode === null);

  // 12. A device that stops answering pings is dropped, and the log says so.
  // Run on its own relay with a short keepalive so the test needn't wait 60 s.
  const pingPort = PORT + 400;
  const pingRelay = spawn(process.execPath, ["server.js"], {
    env: { ...process.env, PORT: String(pingPort), KEEPALIVE_MS: "200", RELEASES_URL: "" },
    stdio: ["ignore", "pipe", "inherit"],
  });
  let pingLog = "";
  pingRelay.stdout.on("data", (d) => (pingLog += d));
  for (let i = 0; i < 50 && !pingLog.includes("listening"); i++) await sleep(100);
  const frozen = new WebSocket(`ws://127.0.0.1:${pingPort}/ws`, { autoPong: false });
  frozen.on("error", () => {});
  await once(frozen, "open");
  frozen.send(JSON.stringify({ type: "hello", session: KEY, device: "windows", name: "frozen-pc" }));
  await sleep(800);
  ok("a device that stops answering pings is dropped for it",
    /\[leave\] frozen-pc \(windows\) after \d+s: missed a ping \(no pong within 0\.2s\)/.test(pingLog));
  pingRelay.kill();

  let pass = 0;
  for (const [name, p] of results) { console.log((p ? "PASS" : "FAIL") + "  " + name); if (p) pass++; }
  console.log(`${pass}/${results.length} passed`);
  return pass === results.length;
}

main()
  .then((allPass) => { server.kill(); github.close(); process.exit(allPass ? 0 : 1); })
  .catch((e) => { console.error(e); server.kill(); github.close(); process.exit(1); });
