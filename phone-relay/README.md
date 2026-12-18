# LibreHaptics Phone Relay (personal fork)

PC games/mods talk TrueGear protocol to `127.0.0.1:18233`; instead of TrueGear Player on the
PC driving the vest, the PC now forwards that traffic to an Android phone running a phone
build of LibreHaptics, which drives a TrueGear ME01/ME02 vest over BLE.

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

## Security model

- **Loopback by default**: every ingress port (TrueGear WS 18233, UDP ABI 19800, bHaptics
  15881, OWO 54020, CS2 GSI 3000) binds `127.0.0.1` until the user explicitly enables the
  PC link (SETTINGS checkbox or the USER view "ENABLE PC LINK" button).
- **Only the TrueGear WS port is ever exposed on WiFi.** UDP ABI, bHaptics, OWO and CS2 GSI
  stay loopback-only (the PC relay's `--udp` flag is legacy and no longer useful over LAN).
- **Access key**: when the PC link is enabled, the app generates a 10-hex-char random key
  (SETTINGS -> PHONE RELAY NETWORK, viewable/editable/rotatable with NEW KEY; also shown in
  the USER view). The phone rejects every non-loopback connection without a matching key:
  `X-LH-Key: <key>` header or `?key=<key>` query on the WebSocket upgrade, constant-time
  compare, `HTTP/1.1 401 Unauthorized` otherwise. No key configured = all LAN clients are
  rejected (fail closed). Loopback clients (TEST view, local mods) never need the key.
- The PC relay injects the key itself: `python truegear_relay.py <phone-ip> --key <key>`
  (the USER view's COPY COMMAND copies the full line incl. the key). Running the relay
  without `--key` prints a warning and the mod's connection is refused by the phone.
- Changing bind address or key rebinds/restarts the TrueGear server live on SAVE & APPLY.
- Diagnostics copied from DEV -> DEBUG list the key state only ("key required"), never the
  key value.

## Screen off, battery and turning it off

- Screen off: the app keeps relaying. `:loom_service` is a foreground service
  (ConnectedDevice/MediaProjection/SpecialUse), START_STICKY; the activity only detaches the
  UI on pause, so the TrueGear WS ingress, the BLE link and ATH keep running with the screen
  off. Deep Doze / OEM WiFi power save may delay delivery while idle; BATTERY EXEMPTION in
  SETTINGS (upstream prompt, REQUEST_IGNORE_BATTERY_OPTIMIZATIONS) makes it reliable. No wake
  lock or WiFi lock is held.
- Turning the WiFi relay off again: USER view FROM YOUR PC -> TURN OFF PC LINK (rebinds to
  loopback 127.0.0.1 and saves) or uncheck the SETTINGS box. STOP HAPTICS only gates output;
  the service keeps running.
- Stopping the background service now: STOP SERVICE (USER view footer) sends STOP_SERVICE to
  `:loom_service`, which drops the notification and stops itself (BLE, engine and audio capture
  released in OnDestroy). START SERVICE, or simply reopening/resuming the app, brings it back.
- Idle auto-stop (new, default 10 min): when the UI is in the background and no haptic input
  arrived for `IdleStopMinutes` (WS/UDP/ATH packets, IPC commands, BLE binds all count), the
  service stops itself (checked every 30 s). `0` disables it. Editable in SETTINGS -> PHONE
  RELAY NETWORK -> IDLE AUTO-STOP (MIN) and shown in the USER footer as "Auto-sleep: N min idle".
  With the PC link on, the relay only works again after the app is opened/started.

## Layout

- `repo/` - clone of github.com/LibreHaptics/LibreHaptics at b416f4a with the fork edits below.
  Fork: https://github.com/Kiessar/librehaptics-phone-relay (branch `phone-relay`, remote `origin`;
  upstream stays in remote `upstream`). Push via gh credential helper (local git config set).
- UI on phone: opens in USER view. Headline strip gives one colour-coded sentence + next step
  (pulsing dot while events arrive) with three cards: EVENTS FROM PC (RECEIVING/WAITING/IDLE,
  count, last-event age), VEST (connected/battery, CONNECT BLE while unpaired, hidden once
  paired) and FROM YOUR PC (ENABLE PC LINK -> ws://ip:18233, ACCESS KEY, relay command,
  COPY COMMAND). Top bar switches USER/DEV and shows STOP HAPTICS/RESUME.
- DEV console keeps the sidebar + MODS/ATH/DEBUG/TEST/SETTINGS tabs. Telemetry strip has PC and
  VEST link LEDs. DEBUG is scrollable: IPC & ENGINE (clock, voices, UDP, SHM, BLE, network line,
  PC link with evt/min, emulator + LAN relay summary), SAFETY & CONTROLS (COPY DIAGNOSTICS,
  TEST PULSE, CLEAR LOGS), port warnings, live matrix and recent packets. SETTINGS has the
  PHONE RELAY NETWORK card (PC relay checkbox, access key box, NEW KEY).
- TEST tab (DEV console): sends TrueGear protocol messages from the phone to its own emulator
  socket ws://127.0.0.1:18233/v1/tact/ - 5x4 front (0..19) and back (100..119) motor toggles,
  intensity 0..150, duration, Const/FadeInAndOut, SEND SHAKE, EMS L/R safe test, STOP ALL, plus a
  raw JSON box (plain EffectObject or full {Method:...} wire message). No PC/relay needed; engine
  must run and TrueGear Emulator must be ON in SETTINGS. Works without access key (loopback).
- `build-phone-apk.sh` - builds the signed Release APK with the local toolchain.
- `keys/phone-relay.keystore` - dev signing key (store/key pass both `librehaptics`).
- `pc-relay/truegear_relay.py` - PC-side forwarder, Python 3 stdlib only (`--key`, `--listen-port`,
  `--phone-port`, legacy `--udp`).
- `/e/dev/android-toolchain/` - .NET 8.0.428 SDK + android workload, JDK 17, Android SDK 34.

## Fork edits (repo/)

1. `PlayerConfig`: `IngressBindAddress` (default `127.0.0.1` on every target) +
   `IngressAccessKey` (default empty).
2. `LoomRuntimeHost.ApplyIngressServersLocked`: TrueGear server bound to the configured
   address and re-created when the key changes; `UdpEventReceiver` and `VirtualBhapticsServer`
   are pinned to `IPAddress.Loopback`; OWO and CS2 GSI never bound off-loopback.
3. `VirtualTrueGearServer`: optional `bindAddress` + `accessKey` ctor args; handshake rejects
   non-loopback requests without a matching key (401), counts rejections.
4. `LibreHaptics.Player.Quest.csproj` + `AndroidManifest.xml`: ApplicationId/package
   `org.librehaptics.player.phone`, label "LibreHaptics Phone Relay", Meta `<layout>` block
   removed; screenOrientation lock removed (manifest + MainActivity attribute) so the phone
   build can rotate; the UI is still the landscape canvas from Quest.
5. `MainActivity.cs`: Activity label + UserAgentProduct renamed.
6. UI: USER/DEV views, TEST view, phone relay network card, diagnostics (see Layout).

## Use

Built 2026-12-18 with `build-phone-apk.sh Release` (0 warnings, 0 errors):
`dist/librehaptics-phone-relay-0.5.7.apk` (17.5 MB, arm64-v8a, minSdk 29, targetSdk 34,
versionName 0.5.7 / versionCode 5, signed with `keys/phone-relay.keystore`, package
`org.librehaptics.player.phone`).

1. Install the APK (`adb install -r <apk>` or copy to phone), start the app, pair the TrueGear
   vest (USER view CONNECT BLE, or DEV sidebar), then tap ENABLE PC LINK in FROM YOUR PC
   (or tick the SETTINGS checkbox) and press SAVE & APPLY if you changed SETTINGS by hand.
2. Copy the relay command from the USER view (or run
   `python truegear_relay.py <phone-ip> --key <key>`; close TrueGear Player first, it holds
   18233). Phone and PC must be on the same WiFi.
3. Launch game/mod on the PC. The USER view should flip to "Live - haptics are going to the
   vest"; DEV -> DEBUG shows evt/min and the PC link line.

## Verification status

- Verified (0.5.7): APK builds clean after adding the stop-service IPC, IdleStopMinutes config,
  the idle timer and the UI controls; aapt2 confirms versionName 0.5.7 / versionCode 5.
  Also verified from 0.5.6: APK builds clean; relay `--key` header injection tested against a fake upstream
  (header present with `--key`, absent + warning without); phone-side key check exercised via
  reflection harness (8/8 cases: loopback bypass, missing/wrong/right header, query param,
  case-insensitivity, fail-closed with empty key).
- Not verified on hardware: no phone/vest attached, BLE pairing, real LAN IP connectivity,
  idle auto-stop firing/delivery with screen off, UI rendering on a phone screen.

## Open points

- UI is still the Quest landscape layout; rotation is unlocked but the 3-card layout in
  portrait will be cramped (a phone-adaptive layout is still open).
- First run without a vest: pairing not tested on a physical phone yet; the BLE bridge is the
  upstream AndroidTrueGearBleBridge (verified upstream for TrueGear BLE v2.1).
- No mDNS auto-discovery; IP is passed manually.
- PC relay's `--udp` path is legacy: the phone's UDP ABI is loopback-only now, so UDP ABI over
  LAN is not offered.
