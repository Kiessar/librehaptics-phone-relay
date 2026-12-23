# LibreHaptics Phone Relay (personal fork)

PC games/mods talk TrueGear protocol to `127.0.0.1:18233`; instead of TrueGear Player on the
PC driving the vest, the PC forwards that traffic to an Android phone running the fork's
*additional* Android project (a phone app), which drives a TrueGear ME01/ME02 vest over BLE.

```
game mod (TrueGearBridge / UE4SS / BepInEx)
      |  ws://127.0.0.1:18233/v1/tact/   (unchanged, mods need no edits)
      v
pc-relay/truegear_relay.py            (this PC, loopback port owner; adds X-LH-Key)
      |  TCP 18233 -> phone                  (key required; phone binds 0.0.0.0 only after opt-in)
      v
LibreHaptics Phone Relay APK          (phone, :loom_service foreground process)
      |  BLE GATT (AndroidTrueGearBleBridge)
      v
TrueGear ME01/ME02 vest
```

## Repo structure (restructured 2026-12-18)

The fork adds the phone app **in parallel** and leaves the upstream Quest app untouched:

- `src/LibreHaptics.Player.Quest/` — **identical to upstream `b416f4a`** (verified:
  `git diff b416f4a -- src/LibreHaptics.Player.Quest` is empty). ApplicationId, manifest,
  MainActivity, LoomForegroundService, resources all upstream. Nothing renamed, no landscape
  lock removed here.
- `src/LibreHaptics.Player.Android/` — **new project added by this fork** (a copy of the
  Android host app, not a modification of Quest):
  - ApplicationId stays `org.librehaptics.player.phone` (upgrade continuity with 0.5.x),
    label "LibreHaptics Phone Relay", versionName 0.5.8 / versionCode 6.
  - C# namespace `LibreHaptics.Player.Android`, components
    `org.librehaptics.player.android.{MainActivity,LoomForegroundService,LoomBindService}`.
    The BIND_LOOM_SERVICE action string remains `org.librehaptics.player.quest.BIND_LOOM_SERVICE`
    because the shared `LoomIpcContract.BindAction` constant (used by Quest games/mods) was
    not changed.
  - `Properties/AndroidManifest.xml`: no `screenOrientation` lock (rotates with the phone),
    `resizeableActivity=true`.
  - `LoomForegroundService.cs`: STOP_SERVICE IPC, idle auto-stop timer (IdleStopMinutes),
    LAN beacon + pairing server lifecycle (only while the PC link is on), pairing decision IPC
    (PAIRING_ACCEPT / PAIRING_REJECT) and status DTO pairing/key fields.
  - `Services/RelayPairingServer.cs` (TCP 18234 pairing channel: pair_begin -> phone prompt ->
    accept/reject/timeout -> DH + HMAC proof -> key persisted) and
    `Services/RelayBeaconBroadcaster.cs` (UDP 19877 broadcast beacon, 2 s cadence, also
    directed subnet broadcasts).
  - `LoomRelayProtocol.cs` in Player.Core: shared ports/protocol strings + DH group 14 key
    exchange, key derivation and phone proof (mirrored in the python relay).
  - Added to `LibreHapticsPlayerLite.sln` (GUID D1F4A8E0-…-100000000006).
- Shared libraries: changes are additive and **behaviour-gated by
  `PlatformCapabilities.IsPhoneRelay` / `PlayerConfig.PhoneRelayMode`** so desktop and Quest
  builds behave as upstream:
  - `PlayerConfig`: `PhoneRelayMode`, `IngressBindAddress` (default "0.0.0.0" = legacy),
    `IngressAccessKey`, `IdleStopMinutes` (default 10). `CreateDefault` sets PhoneRelayMode +
    IngressBindAddress 127.0.0.1 only when `capabilities.IsPhoneRelay`; `Load` forces
    PhoneRelayMode on for the phone build so older config files get the secure profile.
  - `LoomRuntimeHost`: only when `cfg.PhoneRelayMode` does the TrueGear emulator bind to
    `IngressBindAddress` and require the access key. Otherwise TrueGear binds loopback with
    **no key gate** (upstream behaviour); UDP ABI and bHaptics are loopback on both paths
    (same as upstream defaults).
  - `VirtualTrueGearServer`: optional `bindAddress`, nullable `accessKey`
    (null = key gate disabled / upstream; empty string = fail closed for LAN clients;
    non-empty = X-LH-Key header or `?key=` query, constant-time compare, 401 otherwise).
    `VirtualBhapticsServer` / `UdpEventReceiver`: optional bindAddress (default loopback)
    plus nullable `accessKey` — same X-LH-Key gate on the bHaptics WS server, and `LHK1` +
    HMAC-SHA256(key, payload)[:4] wrapped datagrams from non-loopback UDP senders
    (`IngressSecurity`, shared handshake/auth helpers for all ingress servers).
  - `PlatformCapabilities`: new optional `IsPhoneRelay` (default false).
  - UI (`LibreHaptics.Player.UI`): phone features are bound to `IsPhoneRelayBuild`:
    USER/DEV switch, PC/VEST LEDs, USER relay view, TEST tab, PHONE RELAY NETWORK settings
    card and its IDLE AUTO-STOP box are hidden on desktop/Quest; the upstream DEBUG tab
    content is embedded verbatim and shown when `!IsPhoneRelayBuild`; desktop and Quest open
    in the original DEV console (`InitializeRelayMonitor` uses developer default unless it is
    the phone build).
- `phone-relay/` in this fork: README, `build-phone-apk.sh`, `pc-relay/truegear_relay.py`,
  dev signing keystore.
- Outside the repo (`E:\dev\librehaptics-phone\`): `dist/` APKs, `keys/`, local build script.

Fork branch: `phone-relay` (default branch of the fork). Remote `origin` =
https://github.com/Kiessar/librehaptics-phone-relay ; upstream stays `upstream` =
https://github.com/LibreHaptics/LibreHaptics.git ; fork `main` untouched at b416f4a.

## Zero-config PC link: discovery, pairing, key exchange

Ports (mirrored in `src/LibreHaptics.Player.Core/LoomRelayProtocol.cs` and
`pc-relay/truegear_relay.py` — keep both files in sync):

- UDP 19877 — phone → LAN broadcast beacon (every 2 s while the PC link is on):
  `{"proto":"lhrelay1","id":…,"name":"<device>","port":18233,"ctl":18234,"hasKey":bool}`.
  Sent as IPv4 broadcast only (255.255.255.255 + directed subnet broadcasts); no IPv6
  multicast and no IPv6 address field in the beacon. No IP address needs to be typed
  anywhere.
- TCP 18234 — phone pairing channel (IPv4 listener; listens only while
  the PC link is on).
- TCP 127.0.0.1:18290 — PC web UI (loopback only, python relay; `--ui-port`).
- TCP 127.0.0.1:18233 — TrueGear WS port the PC relay serves to mods (unchanged).
- LAN event ingresses on the phone while PC link is on (all key-gated; phone 0.5.26+):
  TCP 18233 TrueGear WS, TCP 15881/15882/14801 bHaptics WS, UDP 19800 LH UDP ABI (LHK1
  wrapped). The PC relay serves the matching loopback front doors (127.0.0.1:18233,
  127.0.0.1:15881/15882/14801, 127.0.0.1:19800 while the phone route is active).

Flow:

1. Phone: USER view ⇒ ENABLE PC LINK (or SETTINGS ⇒ PC relay checkbox + SAVE & APPLY).
   The app binds the TrueGear WS ingress on IPv4 0.0.0.0 (discovery is IPv4-only), starts
   the beacon + pairing listener
   and shows the endpoint. TURN OFF PC LINK stops both and returns to loopback.
2. PC: `python truegear_relay.py` (no arguments) and open http://127.0.0.1:18290.
   The web UI lists the phone from its beacon (name, IP, ONLINE, key set/paired badges).
3. Click PAIR. The relay picks a random 2-digit verification code (00–99) and a fresh
   Diffie–Hellman key pair (RFC 3526 group 14, g=2) and sends
   `{"op":"pair_begin","code":"42","pub":<hex>,"client":<hostname> Relay}` over TCP 18234.
   The phone's USER view overlays "PC WANTS TO PAIR" with three tappable 2-digit numbers
   (the real code + two random decoys, shuffled, so the UI never highlights the right
   one), the client/IP and CANCEL. The PC web UI shows the single real code. Tap the
   number that matches the PC screen: only that one pairs; either wrong number (or
   CANCEL) declines.
4. When the matching number is tapped the phone generates its own DH pair, derives
   `key = hex(SHA-256("lhrelay1-key|" || shared_g_ab(256B BE) || "|" || code || "|" || pcPubHex || "|" || phonePubHex)[0..15])`
   and answers `{"op":"pair_result","status":"accept","pub":<phone hex>,"proof":HMAC-SHA256(key,"lhrelay1-phone-accept")}`.
   The PC recomputes the key from its private exponent and verifies the proof. The shared
   key never crosses the wire. The phone persists it as `IngressAccessKey` and rebinds the
   TrueGear server with it; the relay stores it in `pairing.json` next to the script and
   injects `X-LH-Key: <key>` automatically from then on. Both sides are now set up — no
   manual key copying.
5. Re-PAIR rotates the key (new DH exchange, phone overwrites its key).
   FORGET removes the entry on the PC (the phone keeps its key until TURN OFF PC LINK /
   NEW KEY); a wrong number, CANCEL or a 90 s timeout answers reject/timeout.
6. Manual mode still works: `python truegear_relay.py <phone-ip> --key <key>` (or the key
   shown in the phone's USER view) bypasses pairing entirely.

Pairing security: the control listener and beacon are exposed on the LAN only while the PC
link is enabled. `pair_begin` itself is unauthenticated (it must be, before a key exists),
so the phone shows three candidate numbers + client + IP and only tapping the one
matching the PC completes the exchange (32-bit-ish human check: guessing right is 1/3,
and an attacker's request shows their own code/IP on the phone);
only one request can be pending at a time and it expires after 90 s. The code is chosen by
the PC and verified by eye, so an attacker who races a `pair_begin` will show their own
code/IP on the phone — never accept a request you did not just start. Everything is still
plaintext on the LAN (no TLS): the DH secret is not transmitted, but the derived key then
travels as the X-LH-Key header on WS upgrades (sniffable) and the beacon reveals the phone
model name.

## Security model (phone build only — PhoneRelayMode)

- **Loopback by default**: on first run the phone build stores `IngressBindAddress =
  127.0.0.1` + `PhoneRelayMode = true`; nothing listens on WiFi until the user opts in
  ("ENABLE PC LINK" in the USER view or the SETTINGS checkbox).
- **WiFi exposure (phone 0.5.26+)**: with the PC link on, the phone binds all three event
  doors to the LAN: TrueGear WS :18233, bHaptics WS :15881/:15882/:14801 and the LH UDP ABI
  :19800. Every one requires the access key: WS servers take `X-LH-Key: <key>` or
  `?key=<key>` (loopback exempt, empty key in phone mode = fail closed, mismatch ->
  `HTTP/1.1 401 Unauthorized` + `RejectedUnauthorizedCount++`), the UDP ingress accepts
  plain 64-byte LH frames from loopback only and `LHK1` + HMAC-SHA256(key, payload)[:4]
  wrapped datagrams from the LAN (`RejectedUnauthorizedCount++` on bad tag/plain LAN).
  OWO 54020 and CS2 GSI 3000 stay loopback (loopback in upstream too).
- **Access key**: enabling the PC link auto-generates a 10-hex key (USER view shows it;
  SETTINGS allows edit + NEW KEY). Non-loopback clients must present `X-LH-Key: <key>` or
  `?key=<key>`; empty key in phone mode = all LAN clients rejected (fail closed); mismatch ->
  `HTTP/1.1 401 Unauthorized` ("LAN key required for relay") and
  `RejectedUnauthorizedCount++`. Loopback (TEST tab, local tools) is exempt.
- PC relay: `python truegear_relay.py <phone-ip> --key <key>` injects `X-LH-Key` into every
  proxied WS upgrade (TrueGear + bHaptics) and wraps forwarded LH UDP datagrams with the
  `LHK1` HMAC tag; without a key the phone refuses the client / drops the datagram.
- Changing bind/key rebinds the TrueGear server live on SAVE & APPLY. Diagnostics include
  the key *state* only, never the value.
- No TLS on any listener; the shared key crosses the LAN in plaintext (sniffable, no replay
  protection). EMS is limited by software caps (30 % default / 45 mA) and the kill switch.

## Screen off, battery and turning it off (phone build)

- Screen off: the app keeps relaying. `:loom_service` is a foreground service
  (ConnectedDevice/MediaProjection/SpecialUse), START_STICKY; the activity only detaches the
  UI on pause, so the WS ingress, BLE link and ATH keep running. Deep Doze / OEM WiFi
  power-save may delay delivery while idle; BATTERY EXEMPTION in SETTINGS
  (REQUEST_IGNORE_BATTERY_OPTIMIZATIONS) makes it reliable. No wake lock or WiFi lock held.
- Turning the WiFi relay off again: USER view FROM YOUR PC -> TURN OFF PC LINK (rebinds to
  loopback and saves), SETTINGS checkbox, or the relay checkbox. STOP HAPTICS only gates
  output; the service keeps running.
- Stopping the background service now: STOP SERVICE (USER footer) sends STOP_SERVICE to
  `:loom_service`, which removes the notification and stops itself (BLE, engine, audio capture
  released in OnDestroy). START SERVICE, or reopening/resuming the app, brings it back.
- Idle auto-stop (default 10 min, `IdleStopMinutes`): when the UI is in the background and no
  haptic input arrived for N minutes (WS/UDP/ATH packets, IPC commands, BLE binds count), the
  service stops itself (checked every 30 s). 0 = never. Editable in SETTINGS -> PHONE RELAY
  NETWORK -> IDLE AUTO-STOP (MIN); USER footer shows "Auto-sleep: N min idle". With the PC
  link on, the relay accepts again only after the app is reopened/started.
- ATH: the phone build uses `AndroidAudioPlaybackCapturer` (Android AudioPlaybackCapture via
  MediaProjection consent, USAGE_GAME/USAGE_MEDIA) — it reacts to audio played **on the
  phone**, not on the PC. The PC relay carries no audio. ATH auto-pauses 1.5 s while mod
  events arrive.

## PC relay app (web UI)

`pc-relay/truegear_relay.py` is a single Python 3 stdlib file (no pip packages) that is both
the TCP relay and its control panel:

- Relay: 127.0.0.1:18233 → selected/paired phone (IPv4 or IPv6, including link-local
  with scope id), injects the current key (from pairing or legacy `--key`); returns 503
  when no phone is selected/paired yet, 502 if the phone is unreachable.
- Discovery: binds UDP 19877 on IPv4 only and lists beacons (online = seen in the last 8 s).
  IPv6 TCP still works for a phone given manually with `--phone <ipv6>` (or a stored paired
  `last_ip` that is IPv6); there is no IPv6 beacon discovery.
- Pairing: runs the DH/code handshake against TCP 18234, stores `pairing.json`
  (`selected`, `paired: {id: {name, key, last_ip, last_scope, last_family}}`) next to the script.
- Web UI (http://127.0.0.1:18290, loopback only): phone list with PAIR / RE-PAIR / USE /
  FORGET, pairing card with the big 2-digit code and state (connecting / waiting_approval /
  accepted / rejected / timeout / error), test vibration controls (FRONT PULSE, BACK PULSE,
  ALL SHAKE, CENTER THUMP, STOP ALL, intensity 1–150, duration 50–1500 ms) and the live
  activity log. Test vibrations are real TrueGear effects sent with a minimal WS client to
  the relay's own 127.0.0.1:18233 port, so they exercise key injection + forwarding +
  phone emulator end-to-end and report refusal (e.g. 401) back to the UI.
- Flags: `--ui-port`, `--no-ui`, `--discovery-port`, `--control-port`, `--store`,
  `--listen-port`, `--phone-port`, `--route auto|phone|librehaptics`, `--lh-host`, `--lh-port`,
  `--bhaptics-port`, `--bhaptics-secondary-port`, `--bhaptics-legacy-port`, `--udp-port`,
  `--prefer-ipv6`, legacy `[phone] [--key]`; `--udp` is obsolete (LH UDP forwarding is
  managed by the ingress settings).

## Unified route: LibreHaptics desktop + bHaptics bridge

Default `--route auto`: the relay scans for a running LibreHaptics desktop process every
3 s (`LibreHaptics.exe` on Windows via tasklist; Linux /proc comm+cmdline; pgrep elsewhere).

- **LibreHaptics running** — every protocol event is mapped into the native 64-byte
  `LH_EventPacket` (ABI v1.1) and sent over UDP to `127.0.0.1:19800`, the same unified
  ingress VR mods use. Web UI header shows `route: LibreHaptics UDP 19800 (unified)`.
  - TrueGear WS ingress (18233) becomes a real WS server here: `play_no_registered` /
    `play_effect_by_content` (Shake mass centroid over the 5×4 front/back grid with the same
    spread / sharpness / 140 Hz rules as `VirtualTrueGearServer`), `play` /
    `play_effect_by_uuid` (registered effects), `register`, `seek_by_uuid` /
    `pre_seek_effect` (synthetic fallback effect), `ping`/`status`, `stop`/`stop_all` →
    LH `StopByHash` control frames for tracked effect hashes.
  - bHaptics SDK1 WS ingress opened on `127.0.0.1:15881` and `:14801` (plus plain HTTP
    device status): device presence spoofed, `Register` + `Submit` `dot` (weighted centroid
    over the X40 4×5 grid; head / hands / arms / feet zones like `VirtualBhapticsServer`),
    `path` (one packet per point), `key`/`submitRegistered` (uses the spatial hints derived
    from the registered `.tact` project), SDK2 `Play`, `Stop`/`StopAll`/`IsPlaying`/
    `Command`/`GetDeviceList`.
  - Byte-level parity: `lh_kinetic_packet` produces the same 64 bytes as
    `LH_EventPacket.CreateKinetic` (only `sequence_id` differs) and `lh_stop_packet` matches
    `CreateStopByHash(asControlPacket:true)`; FNV-1a hashes match the C# control vectors
    (`Flashlight` 0xE7060113, `Shotgun2x` 0x850757E7).
- **LibreHaptics not running (phone route, relay 0.6.0)** — every ingress is proxied raw to
  the paired phone with the access key injected: TrueGear ws :18233, bHaptics ws
  :15881/:15882/:14801 and LH UDP :19800 (64-byte frames wrapped as `LHK1` keyed datagrams).
  The phone adapts each protocol to LibreHaptics and renders onto whichever vest it has
  connected, so bHaptics mods, TrueGear mods and native LH UDP mods all drive the same vest
  (see "Ingress forwarding (relay 0.6.0)" below).
- Force one route with `--route phone` or `--route librehaptics`; endpoint overrides:
  `--lh-host`, `--lh-port`, `--bhaptics-port`, `--bhaptics-legacy-port` (0 disables).
- Conflicts: when LibreHaptics runs with its own TrueGear emulator enabled it holds 18233
  and the relay cannot bind — disable that emulator while the relay is the ingress. If
  LibreHaptics's own bHaptics emulator already holds 15881/14801, the relay logs the port
  as busy and leaves it to LibreHaptics.
- Limitations: TrueGear `Electrical`/EMS tracks become LH Kinetic packets at the arm zones
  (EMS current cannot travel through the UDP ingress — C# carries `EmsFrameParameters`
  only in-process); `play_effect_by_uuid` for vendor assets that were never registered
  returns a generic synthetic effect; bHaptics SDK2 (TLS 15882) is not emulated; registered
  `.tact` key playback approximates the original ADSR scheduler (spatial hints + layer
  freq/decay + path keyframe timing, intensity passed as energy, duration → `decay_ms`).

## Ingress forwarding (relay 0.6.0)

- **Phone route = raw transport, adaptation only on the phone.** TrueGear ws :18233 and bHaptics
  ws :15881/:15882/:14801 are transparent WS proxies (X-LH-Key injected, TCP_NODELAY, no
  re-encoding, 15 s reconnect grace kept for the game session); LH UDP :19800 forwards each
  64-byte `LH_EventPacket` datagram untouched inside an `LHK1` + HMAC-SHA256(key,payload)[:4]
  frame to the phone's UDP ingress. The phone runs the canonical adapters
  (`VirtualTrueGearServer` / `VirtualBhapticsServer` / `UdpEventReceiver` -> `LoomLiteEngine`
  -> HAL bridges), so one ingress protocol can drive any vest the phone supports
  (TrueGear BLE, bHaptics TactSuit/Tactosy BLE, OWO) with a single adaptation hop.
- **LibreHaptics route = relay-side conversion (unchanged):** TrueGear/bHaptics WS still map
  to LH packets here and go to the desktop Player on 127.0.0.1:19800; the relay's own UDP
  ingress stays unbound so the desktop Player owns port 19800. When the desktop Player is
  detected (auto) or pinned, the forwarder releases 19800 automatically; switching back to
  the phone route rebinds it.
- **Local front doors** (all on 127.0.0.1): TrueGear WS `--listen-port` (18233), bHaptics WS
  `--bhaptics-port` / `--bhaptics-secondary-port` / `--bhaptics-legacy-port`
  (15881/15882/14801), LH UDP `--udp-port` (19800). `--bhaptics-secondary-port 0` disables
  the secondary port.
- **Runtime toggles + config:** web UI card "Ingress & forwarding" with live checkboxes for
  TrueGear WS, bHaptics WS (SDK1+2) and LibreHaptics UDP ABI; each shows listening state,
  bound ports and counters (proxied connections, forwarded/dropped UDP). Toggles persist in
  `pairing.json` under `ingress: {truegear, bhaptics, lh_udp}` (default all true) and are
  applied immediately (listening sockets opened/closed; LH UDP also follows the route).
  API: `POST /api/ingress {name, enabled}`, `POST /api/test_bhaptics` (real bHaptics dot
  Submit through :15881), `POST /api/test_lh` (64-byte kinetic LH frame through :19800).
  `/api/state` -> `router.ingress` + `router.proxied {truegear, bhaptics}`.
- `--udp` is obsolete: LH UDP forwarding is automatic on the phone route whenever
  `ingress.lh_udp` is on.
- Requires phone app 0.5.26+ (LAN-bind + key gate on bHaptics WS and the UDP ingress,
  secondary port 15882 included). Older phone builds only serve those ingresses on loopback;
  the relay logs connection failures and the bHaptics/LH UDP paths fail until the phone is
  updated (TrueGear proxy still works).

## UI on the phone (0.5.23)

- Opens in USER view: colour-coded headline strip + pulsing dot while events arrive, three
  cards — EVENTS FROM PC (RECEIVING / WAITING / IDLE, count, last-event age), VEST (link +
  battery, CONNECT BLE while unpaired), FROM YOUR PC (ENABLE PC LINK -> ws://ip:18233,
  ACCESS KEY, relay command, COPY COMMAND, TURN OFF PC LINK; missing-key state offers
  CREATE ACCESS KEY) — plus battery footer ("Auto-sleep: N min idle" + STOP/START SERVICE).
  When a PC asks to pair, an amber overlay covers the FROM YOUR PC card: "PC WANTS TO
  PAIR", "Which number does the PC app show?", three large mono buttons with the 3
  candidate numbers, client · IP and CANCEL; the headline also reads "PC wants to pair —
  pick the matching number".
- Portrait/narrow layout: below 640 DIPs width the three state cards (EVENTS FROM PC, VEST, FROM YOUR PC) switch from 3 side-by-side columns to a vertical stack (EVENTS -> VEST -> FROM YOUR PC), and the battery footer turns vertical; re-evaluated on every SizeChanged (rotation).
- 0.5.23 connectivity + UI round (phone 0.5.23/code 21, relay 0.5.23): relay TCP_NODELAY on the phone upstream + phone TrueGear WS accepted sockets (`NoDelay`), Android TrueGear BLE requests `CONNECTION_PRIORITY_HIGH` on connect, foreground service holds a WiFi low-latency lock (`WAKE_LOCK` permission added) while running. Relay now keeps the game WS session alive if the phone link drops mid-game: client bytes are not read/lost during the outage, it retries the phone for `--phone-grace-seconds` (default 15 s), resends the cached WS upgrade, drains the new 101 and resumes the same game connection. PC web UI adds Connection control: route pin (`auto`/`phone`/`librehaptics`, persisted; reason shown), manual phone IP override (needs paired key), `RELEASE VEST TO PC` (authenticated `release_vest` control op -> phone disconnects BLE, disables auto-connect, updates phone UI/headline; phone refuses release without a key), chain/health line from keepalive telemetry (phone version, vest, battery, released flag, RTT/age) and DOWNLOAD DIAGNOSTICS (state+logs JSON). Phone keepalive ack now carries telemetry; beacon updates paired last_ip from fresh beacons and emits immediately after pairing; USER headline/diagnostics show release-to-PC state. Verified: relay reconnect test PASS (phone dropped after frame 1, second phone connection received frame 2 on same game socket), relay UI/API test PASS (telemetry, route pin, release, manual IP, HTML), relay E2E phone-route suite PASS, pair server 12/12 PASS, APK Release build 0/0 versionName 0.5.23/code 21. Not hardware-tested.
- 0.5.22 release-to-PC (phone only, relay unchanged at 0.5.21): USER vest card shows `RELEASE FOR PC` while connected; DEV/HARDWARE card has the same button. It immediately disconnects BLE, turns off scanning and persists `TrueGearBleAutoConnect=false`, so the service will not auto-connect/reconnect on config reload, UI attach, status requests or restart — the PC (TrueGear Player / LibreHaptics desktop) can bind the vest directly. When released, the phone button reads `RECONNECT VEST` and the hint says auto-connect is off; pressing it sets the flag true, saves config and scans again. Implemented via `ActionDisconnectTrueGearBle` + `AndroidTrueGearBleBridge.Disconnect()` and a guard around every `TryConnectFromSystemBluetooth` path; feature UI is gated to `Capabilities.IsPhoneRelay` so Quest is unchanged. Verified: APK Release build 0/0, versionName 0.5.22 / code 20.
- 0.5.21 keepalive (no vibration): while the PC relay runs it sends `{"op":"keepalive","proto":"lhrelay1","key":"..."}` every `--heartbeat-seconds` (default 20 s, 0 off) to the paired phone's control TCP port. Phone `RelayPairingServer` checks the key (FixedTimeEquals, empty key allowed before pairing), calls `TouchActivity` and answers `keepalive_ack ok` — no WS frame, no haptic command, nothing sent to the vest. This stops the phone foreground service from hitting the 10-minute idle auto-stop when the UI is detached/screen off while the relay/player is running. Relay logs one line when heartbeat becomes active or fails. Needs BOTH new files (phone side is new in 0.5.21; an older APK answers unknown_op). Verified: mock TCP control server received 3 keepalives in 4 s with the configured key; relay logged `[heartbeat] ... active`; APK Release build 0/0, versionName 0.5.21 / code 19.
- PC relay 0.5.20: fixed a JavaScript SYNTAX ERROR in the embedded web UI (`route` line had a duplicated `:`), which aborted the whole script: the page rendered static HTML only - no version string, no phone row rendering, and NO PAIR button. Verified in a headless browser against the real relay: header reads v0.5.20, a mock phone renders ONLINE with a PAIR button, and /api/state exposes relay_version. This is why the earlier 0.5.19 version/PAIR changes were not visible in the browser. Do not judge the relay by an old process: stop every running truegear_relay.py, run the new file, and hard-refresh with Ctrl+F5; the header must read v0.5.20.
- PC relay 0.5.19: `truegear_relay.py` now prints `[relay] truegear_relay.py v0.5.19 (absolute path)` on startup, shows `v0.5.19` in the web UI header and exposes `relay_version` in `/api/state`. The PAIR / RE-PAIR button is rendered for every listed phone (not only `online` ones), so an OFFLINE row still lets you click PAIR and see the exact error in the pairing card/web alert. Only one relay file should be run: the release asset / `dist/truegear_relay.py`; `repo/phone-relay/pc-relay/truegear_relay.py` is the tracked source and `pc-relay/truegear_relay.py` is kept byte-identical.
- 0.5.18: version label added to the top bar subtitle next to "Created by WeaVR" so it is visible in USER and DEV views; in portrait DEV the old sidebar footer (and its version) is inside the HARDWARE tab.
- 0.5.16/0.5.17 connection fixes: (1) phone TrueGear WS and pairing listeners are IPv4-only
  again (discovery is IPv4 broadcast; the dual-stack IPv6Any wildcard was removed from
  ResolveIngressBindAddress / RelayPairingServer / VirtualTrueGearServer). (2) LoomRuntimeHost
  now DISPOSES the old VirtualTrueGearServer before rebinding on a bind/key change. Before,
  the old listener stayed on port 18233 while the new one tried to bind the same port
  (deferred disposal): on Linux/Android the bind failed, leaving NO WS listener after
  enabling PC link or exchanging a pairing key - phone was discovered, but PC could never
  connect. (3) verify harness rebindtest: Initialize -> ReloadConfig with a new
  IngressAccessKey keeps a listener answering 101 after the rebind.
- 0.5.15 status fixes: the service only broadcast a status when the snapshot CHANGED, so the
  UI's 2.5 s watchdog declared it OFFLINE 1-2 s after START SERVICE even while the service
  and BLE vest were healthy. Status snapshots are now re-sent at least once per second
  (heartbeat) even when unchanged. The persistent notification is also updated from
  "Initializing Loom.Lite..." to "Loom.Lite active (Hz)" after initialization.
- 0.5.14 service/beacon fixes: (1) the discovery beacon is IPv4 broadcast only again - the
  ff02::1 multicast send, v6 JSON field and CHANGE_WIFI_MULTICAST_STATE permission are gone,
  and the PC relay discovery listener is IPv4-only; IPv6 stays available only on the TCP
  listeners / manual target. (2) USER START SERVICE sends ONE startForegroundService request
  with UI_ATTACHED and immediately shows STARTING...; StartForegroundService/StartService
  failures now Toast the exception and log under tag LHService. (3) LoomForegroundService
  logs StartForeground / Notification failures under tag LoomService and keeps trying
  connectedDevice -> specialUse -> plain notification fallbacks.
- Portrait DEV layout (0.5.13, < 640 DIPs): the top bar becomes three compact rows (brand + STOP, USER/DEV, telemetry strip wrapped); the tab strip wraps onto two rows (MODS/ATH/DEBUG/TEST then SETTINGS/HARDWARE); the 320 px hardware sidebar is hidden and its content moves to a full-width HARDWARE tab; MODS filter row wraps; DEBUG overview cards and matrix/logs stack vertically; TEST motor picker stacks above the parameters at full width; SETTINGS header stacks title / support / REVERT+SAVE. Landscape (> 640 DIPs) keeps the original sidebar + single-row tabs, and leaving portrait while HARDWARE is selected falls back to MODS. OPEN SETTINGS from the repository card now selects the phone SETTINGS tab (index 4, phone has TEST at 3).
- Top bar: USER / DEV switch (phone only), STOP HAPTICS/RESUME, DEV telemetry strip with
  PC/VEST LEDs.
- DEV console: original sidebar + MODS/ATH/DEBUG/TEST/SETTINGS tabs; DEBUG (phone variant)
  is scrollable with IPC & ENGINE, SAFETY & CONTROLS (COPY DIAGNOSTICS), port warnings, live
  matrix and packet log; SETTINGS has PHONE RELAY NETWORK (relay checkbox, access key box +
  NEW KEY, IDLE AUTO-STOP minutes, explanatory notes).
- TEST tab: sends TrueGear protocol messages from the phone to its own emulator socket
  (`ws://127.0.0.1:18233/v1/tact/`): 5x4 front/back motor toggles, intensity 0..150,
  duration, Const/FadeInAndOut, SEND SHAKE, EMS L/R safe test, STOP ALL, raw JSON box.

## Build

`bash /e/dev/librehaptics-phone/build-phone-apk.sh Release` (builds
`src/LibreHaptics.Player.Android/LibreHaptics.Player.Android.csproj`; .NET 8.0.428 + android
workload in `E:/dev/android-toolchain`, JDK 17, Android SDK 34; signing
`E:/dev/librehaptics-phone/keys/phone-relay.keystore`).

Built 2026-12-18: `dist/librehaptics-phone-relay-0.5.23.apk` (17.6 MB, arm64-v8a, minSdk 29,
targetSdk 34, versionName 0.5.23 / versionCode 21, label "LibreHaptics Phone Relay", launchable
`org.librehaptics.player.android.MainActivity`, ApplicationId `org.librehaptics.player.phone`,
0 warnings / 0 errors).

## Use

1. Install `dist/librehaptics-phone-relay-0.5.23.apk` (adb install -r or copy to phone).
   Note: activity name changed (Quest -> Android) in 0.5.8 so an older home-screen shortcut
   is stale; the app updates in place because ApplicationId + signing key are unchanged.
2. Start the app, pair the TrueGear vest (USER view CONNECT BLE, or DEV sidebar), tap
   ENABLE PC LINK in FROM YOUR PC (or tick the SETTINGS box and SAVE & APPLY).
3. On the PC run `python truegear_relay.py` (close TrueGear Player first; it holds 18233)
   and open http://127.0.0.1:18290. The phone appears from its beacon — click PAIR and tap
   on the phone the one number out of three that matches the code the web UI shows. Both
   sides now hold the exchanged key; the relay uses it automatically.
4. Optional: click FRONT PULSE / BACK PULSE / ALL SHAKE / CENTER THUMP in the web UI to
   confirm the vest responds through the relay (STOP ALL cancels). Legacy manual mode:
   `python truegear_relay.py <phone-ip> --key <key>` still works.
5. Launch the game/mod. USER view should flip to "Live — haptics are going to the vest";
   DEV -> DEBUG shows the PC link line and evt/min.

## Verification status

- Verified (relay 0.6.0 + phone 0.5.26 ingress forwarding): Android Release build 0 errors
  (8 pre-existing nullable warnings; aapt2 versionName 0.5.26 / versionCode 24); C# tests
  205/205 including new `PhoneRelayIngressSecurityTests` (5): HTTP gate loopback/LAN/query/
  fail-closed, LHK1 wrapper + HMAC tag, keyed UDP accept + forged/plain-LAN reject, keyed
  bHaptics server still serves loopback, v4-mapped loopback mapping. Python
  `pc-relay/test_relay_ingress.py` 7/7: LHK1 byte layout, LH UDP forward on phone route
  (forwarded datagram = LHK1 + tag + plain 64-byte packet), release + no forwarding on the
  LibreHaptics route, bHaptics proxy injects X-LH-Key and streams the phone 101, no-target
  answers HTTP 503, TrueGear proxy through the generic proxy path, ingress toggle closes
  the socket and persists (store reload sees `ingress.bhaptics == false`), lh_udp toggle
  closes the forwarder. Relay CLI smoke run: /api/state shows all ingresses bound, UI card + test
  buttons present, `/api/ingress` off -> 0 bHaptics sockets bound + persisted in
  pairing.json, on -> 3 ports bound, lh_udp off -> forwarder unbound. Hardware
  (phone+vest over LAN/BLE) not exercised here.
- Verified (portrait DEV, 0.5.13): Android Release build 0/0; aapt2 versionName 0.5.13 /
  versionCode 11. Offscreen Avalonia 11.3.9 render of MainView at 390x844 with phone
  capabilities (LibreHaptics.Player.UI + DarkMinimalTheme, real MainViewModel) produced
  screenshots of USER and all DEV tabs; inspected: top bar fits three rows, tabs wrap in
  two rows with all six visible, sidebar replaced by HARDWARE tab, TEST picker full-width
  above parameters, DEBUG/SETTINGS stack, no horizontal overflow or clipping. Preview
  harness lives at scratch/uipreview (not in repo).
- IPv6 history: TCP dual-stack and IPv6 beacon discovery were built in 0.5.12 and tested on
  net8/`::1` only (9/9 + 12/12), then removed on request: IPv6 beacon in 0.5.14, and phone
  IPv4-only listeners in 0.5.16. No IPv6 remains in the phone listeners or beacon. IPv4
  regressions after removal: relay e2e 12/12, bHaptics 9/9, LibreHaptics route 13/13.
- Verified (0.5.17): Android Release build 0/0; aapt2 versionName 0.5.17 / versionCode 15.
  net8 harness `rebindtest` (scratch): LoomRuntimeHost Initialize with key keyone1234,
  TrueGear WS answered 101 on 127.0.0.1:18261; ReloadConfig with key keytwo5678 answered
  101 again. Note Windows allows the old+new bind via SO_REUSEADDR, so the pre-fix bug
  does not reproduce on Windows; Linux/Android reject the second bind with EADDRINUSE.
  0.5.15 heartbeat: code-level only (service broadcasts at most 1 s apart), confirmed by
  user that the badge now stays green. 0.5.14/0.5.16: build 0/0.
- Verified (PC relay unified route): LH packet builder byte-identical to C#
  `LH_EventPacket.CreateKinetic` / `CreateStopByHash` on fixed inputs; FNV-1a control
  vectors match. Real LibreHaptics `LoomLiteEngine` + `UdpEventReceiver` scratch harness
  (13/13 PASS): relay `--route librehaptics`, TrueGear WS client sends
  `play_effect_by_content` [2,3] → front-right actuators 2/3 peak gain 0.55; bHaptics WS
  client `Submit dot VestBack[0]@100` → back-left actuator 20 peak gain 0.95; ping /
  seek_by_uuid fallback / stop_all / IsPlaying / Command DeviceList / turnOff answers all
  correct. bHaptics → phone route (9/9 PASS): dot VestFront[2,3]@100 arrives as TrueGear
  Shake on motors {2,3}, intensity 100, end_time 70, with X-LH-Key; turnOffAll → stop_all;
  phone-mode TrueGear proxy still 12/12 (old e2e). Auto detection verified with a dummy
  process named LibreHaptics.exe (auto route → librehaptics; no process → phone).
- Verified (0.5.11): Android Release build 0/0; aapt2 versionName 0.5.11 / versionCode 9.
  Pairing fix + 3-option picker: 800 generated keys all yield exactly 512-char public
  hex (27 with a legitimate zero top nibble); C#<->Python fixed-vector interop still
  byte-identical after adding pub normalization; real C# RelayPairingServer on net8:
  12/12 PASS (ack pending, 3 distinct 2-digit options including the PC code, prompt
  does not reveal which one is right, client+remote shown, correct pick -> accept, phone
  pub canonical 512, proof verifies, same key stored, wrong pick -> reject with no key,
  CANCEL -> reject with no key); PC relay e2e vs mock phone still 12/12 PASS.
  Root cause of "phone public value malformed": BigInteger.ToString("x") is
  two's-complement and prepends a '0' nibble when the top bit is set, so the phone's
  public hex was 513 chars for ~half of all keys; ToFixedHex returned it unchanged
  (>= 512) and the PC rejected it. Fixed by trimming to the last 512 nibbles and by
  canonical 512-hex normalization (NormalizePubHex / normalize_pub_hex) applied to
  both public values before key derivation on both sides. Old 0.5.9/0.5.10 APKs still
  have the bug - install 0.5.11 or later.
- Verified (0.5.10): Android Release build 0/0 after the responsive USER-view layout (see below); aapt2 shows versionName 0.5.10 / versionCode 8.
- Verified (0.5.9): C#<->Python DH/key-derivation interop on a fixed vector (public value,
  derived key and phone proof byte-identical); the real C# `RelayPairingServer` compiled
  for net8 and driven by a Python PC client: ack pending, prompt has code+client+remote,
  accept result, proof verifies, both sides store the same key, reject path returns reject
  and no key (7/7 PASS). PC relay end-to-end against a mock phone (UDP beacon, TCP control
  server, WS server): beacon discovered, web UI served, no-target test refuses (502), pair
  accepted with a 2-digit code, both sides derive the same key, selected phone persisted,
  test send ok with `X-LH-Key` injected, wire decodes to `play_effect_by_content` with
  front indices 0..19 / intensity 75 / 400 ms, `stop_all` delivered, raw mod-style WS
  connection forwarded with 101 (12/12 PASS; harnesses in the dev scratch dir, not in repo).
- Verified (0.5.8 structural): `git diff b416f4a -- src/LibreHaptics.Player.Quest` empty (Quest
  untouched); Quest project still builds Debug (0 warnings, 0 errors) with the shared
  libraries + gated UI; Android project builds Release (0/0); aapt2: package
  org.librehaptics.player.phone, versionCode 6, versionName 0.5.8, label "LibreHaptics Phone
  Relay", launchable org.librehaptics.player.android.MainActivity, native-code arm64-v8a,
  manifest has resizeableActivity=true and no screenOrientation.
- From 0.5.6/0.5.7 (code unchanged for these paths): relay `--key` header injection tested
  against a fake upstream; `IsAuthorizedRequest` tested via reflection harness (loopback
  bypass, missing/wrong/right header, query param, case-insensitivity, fail-closed with
  empty key).
- PC route: auto-detection scans process names, so a LibreHaptics launched via `dotnet run`
  (dotnet.exe host) is not recognized - use `--route librehaptics`. Real-desktop end-to-end
  (actual LibreHaptics GUI + relay + game) is untested; the Loom engine harness covers the UDP
  packet path. bHaptics SDK2/TLS and registered key-timing fidelity are best-effort.
- IPv6 is intentionally off: beacon is IPv4 broadcast only, phone listeners are IPv4, and
  PC relay discovery is IPv4 (manual `--phone` / `--lh-host` still pass IPv6 literals through
  the relay's TCP/UDP helpers). Local LibreHaptics UDP ingress, bHaptics ports and the web UI
  remain IPv4 loopback.
- Not verified on hardware: no phone/vest attached while writing this, BLE pairing, LAN
  connectivity, idle auto-stop firing with screen off, UI rendering/rotation on a phone,
  Quest rendering of the restored UI. Phone-side START SERVICE failure is unconfirmed at
  fault-injection level; 0.5.14 logs exceptions under LHService/LoomService and shows a
  Toast, so `adb logcat -s LHService LoomService AndroidRuntime` after tapping START
  SERVICE will name the cause if it still fails.

## Open points

- The Android project is a full copy of the Quest host app; upstream fixes to that host need
  to be mirrored into `LibreHaptics.Player.Android` manually.
- DEV console tabs are still the landscape Quest canvas; rotation is unlocked but only the USER view is responsive (portrait stacking not yet checked on a physical phone).
- Relay 0.6.0 bHaptics + LH UDP forwarding needs phone 0.5.26+ (LAN-bind + key gate on those
  ingresses). `pairing.json` is runtime state next to the script (paired phones, pinned
  route, ingress toggles) - delete it to forget all paired phones on the PC (also revoke on
  the phone with NEW KEY / TURN OFF).
- On a real phone the UDP broadcast beacon path (255.255.255.255 + directed subnet
  broadcasts) and the pairing prompt overlay are untested; some OEM WiFi stacks restrict
  broadcast sends - if no beacon arrives, fall back to the manual IP+key mode.
- Dev signing keystore + password are in the public repo (anyone can sign this app id).
- Not verified on a physical Quest that the restored UI renders identically to upstream.
