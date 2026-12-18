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
    phone capability set (`IsPhoneRelay = true`).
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
    `VirtualBhapticsServer` / `UdpEventReceiver`: optional bindAddress (default loopback).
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

## Security model (phone build only — PhoneRelayMode)

- **Loopback by default**: on first run the phone build stores `IngressBindAddress =
  127.0.0.1` + `PhoneRelayMode = true`; nothing listens on WiFi until the user opts in
  ("ENABLE PC LINK" in the USER view or the SETTINGS checkbox).
- **Only the TrueGear WS port (:18233) is ever exposed on WiFi.** UDP ABI 19800, bHaptics
  15881, OWO 54020, CS2 GSI 3000 stay loopback (UDP ABI / bHaptics / OWO / GSI are loopback
  in upstream too). PC relay `--udp` is legacy and not useful over LAN.
- **Access key**: enabling the PC link auto-generates a 10-hex key (USER view shows it;
  SETTINGS allows edit + NEW KEY). Non-loopback clients must present `X-LH-Key: <key>` or
  `?key=<key>`; empty key in phone mode = all LAN clients rejected (fail closed); mismatch ->
  `HTTP/1.1 401 Unauthorized` ("LAN key required for relay") and
  `RejectedUnauthorizedCount++`. Loopback (TEST tab, local tools) is exempt.
- PC relay: `python truegear_relay.py <phone-ip> --key <key>` injects the header into each
  client's WS upgrade; without `--key` it warns and the phone refuses the client.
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

## UI on the phone (0.5.8)

- Opens in USER view: colour-coded headline strip + pulsing dot while events arrive, three
  cards — EVENTS FROM PC (RECEIVING / WAITING / IDLE, count, last-event age), VEST (link +
  battery, CONNECT BLE while unpaired), FROM YOUR PC (ENABLE PC LINK -> ws://ip:18233,
  ACCESS KEY, relay command, COPY COMMAND, TURN OFF PC LINK; missing-key state offers
  CREATE ACCESS KEY) — plus battery footer ("Auto-sleep: N min idle" + STOP/START SERVICE).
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

Built 2026-12-18: `dist/librehaptics-phone-relay-0.5.8.apk` (17.5 MB, arm64-v8a, minSdk 29,
targetSdk 34, versionName 0.5.8 / versionCode 6, label "LibreHaptics Phone Relay", launchable
`org.librehaptics.player.android.MainActivity`, ApplicationId `org.librehaptics.player.phone`,
0 warnings / 0 errors).

## Use

1. Install `dist/librehaptics-phone-relay-0.5.8.apk` (adb install -r or copy to phone).
   Note: activity name changed (Quest -> Android) so an existing 0.5.7 home-screen shortcut
   is stale; the app updates in place because ApplicationId + signing key are unchanged.
2. Start the app, pair the TrueGear vest (USER view CONNECT BLE, or DEV sidebar), tap
   ENABLE PC LINK in FROM YOUR PC (or tick the SETTINGS box and SAVE & APPLY).
3. Copy the relay command from the USER view, or run on the PC
   `python truegear_relay.py <phone-ip> --key <key>` (close TrueGear Player first; it holds
   18233). Phone and PC on the same WiFi.
4. Launch the game/mod. USER view should flip to "Live — haptics are going to the vest";
   DEV -> DEBUG shows the PC link line and evt/min.

## Verification status

- Verified (0.5.8): `git diff b416f4a -- src/LibreHaptics.Player.Quest` empty (Quest
  untouched); Quest project still builds Debug (0 warnings, 0 errors) with the shared
  libraries + gated UI; Android project builds Release (0/0); aapt2: package
  org.librehaptics.player.phone, versionCode 6, versionName 0.5.8, label "LibreHaptics Phone
  Relay", launchable org.librehaptics.player.android.MainActivity, native-code arm64-v8a,
  manifest has resizeableActivity=true and no screenOrientation.
- From 0.5.6/0.5.7 (code unchanged for these paths): relay `--key` header injection tested
  against a fake upstream; `IsAuthorizedRequest` tested via reflection harness (loopback
  bypass, missing/wrong/right header, query param, case-insensitivity, fail-closed with
  empty key).
- Not verified on hardware: no phone/vest attached, BLE pairing, LAN connectivity, idle
  auto-stop firing with screen off, UI rendering/rotation on a phone, Quest rendering of the
  restored UI.

## Open points

- The Android project is a full copy of the Quest host app; upstream fixes to that host need
  to be mirrored into `LibreHaptics.Player.Android` manually.
- UI is still the landscape Quest canvas; rotation is unlocked but portrait is cramped.
- No mDNS discovery (IP entered manually). Relay `--udp` legacy.
- Dev signing keystore + password are in the public repo (anyone can sign this app id).
- Not verified on a physical Quest that the restored UI renders identically to upstream.
