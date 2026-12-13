using System.Net;
using System.Net.Http;
using System.Text;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services.Desktop;
using Xunit;

namespace LibreHaptics.Player.Tests;

public sealed class Cs2GsiBridgeServiceTests
{
    [Fact]
    public async Task Bridge_ValidatesHttpSecurity_And_DispatchesCs2EventsToLoomEngine()
    {
        using var engine = new LoomLiteEngine();
        int enqueuedCount = 0;
        string? lastSourceKey = null;
        engine.PacketEnqueued += src =>
        {
            Interlocked.Increment(ref enqueuedCount);
            lastSourceKey = src;
        };

        using var bridge = new Cs2GsiBridgeService(engine);
        const string token = "PLAYER_BUILTIN_CS2_TOKEN";
        Assert.True(bridge.Start(overridePort: 0, overrideToken: token, overrideRequireAuth: true, overrideConfigPath: Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.json")));
        Assert.True(bridge.IsRunning);
        Assert.True(bridge.BoundPort > 0);

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}/") };

            using var getResp = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, getResp.StatusCode);

            using var missingAuth = await http.PostAsync("/", new StringContent("""{"round":{"phase":"live"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, missingAuth.StatusCode);

            using var badAuth = await http.PostAsync("/", new StringContent("""{"auth":{"token":"WRONG"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, badAuth.StatusCode);

            // Baseline payload (freezetime -> emits round phase event)
            const string baseline = """
            {
              "auth": { "token": "PLAYER_BUILTIN_CS2_TOKEN" },
              "provider": { "steamid": "111" },
              "round": { "phase": "freezetime" },
              "player": {
                "steamid": "111", "activity": "playing",
                "state": { "health": 100, "armor": 100, "helmet": true },
                "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 30 } }
              }
            }
            """;
            using var resp1 = await http.PostAsync("/", new StringContent(baseline, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

            // AK-47 shot -> emits hand + shoulder recoil packets
            const string shot = """
            {
              "auth": { "token": "PLAYER_BUILTIN_CS2_TOKEN" },
              "provider": { "steamid": "111" },
              "round": { "phase": "live" },
              "player": {
                "steamid": "111", "activity": "playing",
                "state": { "health": 100, "armor": 100, "helmet": true },
                "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 29 } }
              }
            }
            """;
            using var resp2 = await http.PostAsync("/", new StringContent(shot, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

            Assert.True(Volatile.Read(ref enqueuedCount) >= 3);
            Assert.Equal(Cs2GsiBridgeService.SourceKey, lastSourceKey);
            Assert.True(bridge.EmittedPackets >= 3);
        }
        finally
        {
            bridge.Stop();
            Assert.False(bridge.IsRunning);
        }
    }

    [Fact]
    public void DesktopKnownGameHints_IncludesCs2DefaultWatchedExecutables()
    {
        var defaults = DesktopKnownGameHints.BuildDefaultWatchedExecutablesMap();
        Assert.True(defaults.TryGetValue("pc-CS2", out var exes));
        Assert.Contains("cs2", exes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("cs2.exe", exes, StringComparer.OrdinalIgnoreCase);

        var merged = DesktopKnownGameHints.BuildWatchedExecutablesMap(Array.Empty<GameCatalogEntry>(), CatalogTargetPlatform.DesktopAny);
        Assert.True(merged.ContainsKey("pc-CS2"));
        Assert.True(Cs2GsiBridgeService.IsCs2GameId("pc-CS2"));
        Assert.True(Cs2GsiBridgeService.IsCs2GameId("mod-CS2"));
        Assert.False(Cs2GsiBridgeService.IsCs2GameId("mod-Minecraft"));
    }

    [Fact]
    public async Task Bridge_HandlesReloadState_WeaponClasses_StrictHeadshot_And_BackgroundHeartbeat()
    {
        using var engine = new LoomLiteEngine();
        using var bridge = new Cs2GsiBridgeService(engine);
        const string token = "PLAYER_TEST_TOKEN";
        Assert.True(bridge.Start(overridePort: 0, overrideToken: token, overrideRequireAuth: true,
            overrideConfigPath: Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.json")));

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}/") };
            async Task Post(string body)
            {
                using var resp = await http.PostAsync("/", new StringContent(body, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }

            // 1. Baseline + AWP shot (spread 1.05 on torso, intact helmet)
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true},"weapons":{"w0":{"name":"weapon_awp","type":"SniperRifle","state":"active","ammo_clip":5}}}}""");
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true},"weapons":{"w0":{"name":"weapon_awp","type":"SniperRifle","state":"active","ammo_clip":4}}}}""");

            // 2. Reload via weapons.*.state == "reloading", then immediate next shot must fire cleanly
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true},"weapons":{"w0":{"name":"weapon_awp","type":"SniperRifle","state":"reloading","ammo_clip":4}}}}""");
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true},"weapons":{"w0":{"name":"weapon_awp","type":"SniperRifle","state":"active","ammo_clip":5}}}}""");
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true},"weapons":{"w0":{"name":"weapon_awp","type":"SniperRifle","state":"active","ammo_clip":4}}}}""");

            // 3. Planting via round.bomb, 55-dmg hit with intact helmet (NO headshot), then helmet break + flashbang
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live","bomb":"planting"},"player":{"steamid":"1","activity":"playing","state":{"health":45,"armor":85,"helmet":true,"flashed":210,"burning":180,"smoked":150},"weapons":{"w0":{"name":"weapon_c4","type":"C4","state":"planting"}}}}""");
            await Post("""{"auth":{"token":"PLAYER_TEST_TOKEN"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":15,"armor":0,"helmet":false,"flashed":0,"burning":0,"smoked":0}}}""");

            // 4. Wait during HTTP idle so background lub-dub heartbeat fires cleanly at (-0.30, 0.65, 0.95)
            await Task.Delay(750);

            var history = engine.GetRecentPacketHistory(64);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.WeaponRecoil && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Torso && MathF.Abs(h.SpreadRadius - 1.05f) < 1e-3f);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.UiFeedback && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.HandRight && h.DecayMs >= 42f);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.CriticalImpact && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Head);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.CriticalImpact && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Torso && MathF.Abs(h.PosY - 0.78f) < 1e-3f);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.CriticalImpact && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Torso && MathF.Abs(h.PosY - 0.35f) < 1e-3f);
            int vitalsBeats = history.Count(h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.PlayerVitals && MathF.Abs(h.PosX - (-0.30f)) < 1e-3f && MathF.Abs(h.PosY - 0.65f) < 1e-3f);
            Assert.True(vitalsBeats >= 2, $"Expected >=2 background lub-dub heartbeats during idle, got {vitalsBeats}");
            Assert.DoesNotContain(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.CriticalImpact && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Torso && h.TriggeredEms);
        }
        finally
        {
            bridge.Stop();
        }
    }

    [Fact]
    public async Task Bridge_StopPreventsZombieHeartbeatTimer_And_FireSmokeDoNotArmWatchdog_And_GetOptBoolParsesVariants()
    {
        using var engine = new LoomLiteEngine();
        int enqueuedCount = 0;
        engine.PacketEnqueued += _ => Interlocked.Increment(ref enqueuedCount);

        using var bridge = new Cs2GsiBridgeService(engine);
        const string token = "PLAYER_ZOMBIE_TEST";
        Assert.True(bridge.Start(overridePort: 0, overrideToken: token, overrideRequireAuth: true,
            overrideConfigPath: Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.json")));

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}/") };
            async Task Post(string body)
            {
                using var resp = await http.PostAsync("/", new StringContent(body, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }

            // 1. Numeric/string helmet bool parity + Fire & Smoke emission (must NOT set Sustained)
            await Post("""{"auth":{"token":"PLAYER_ZOMBIE_TEST"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":1,"burning":0,"smoked":0}}}""");
            await Post("""{"auth":{"token":"PLAYER_ZOMBIE_TEST"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":80,"armor":90,"helmet":"false","burning":180,"smoked":180}}}""");

            // Step LoomLiteEngine without new packets past WatchdogTimeoutMs (100 ms): watchdog must NOT trip
            Assert.True(engine.ProcessTick(16.0));
            Assert.True(engine.ProcessTick(140.0));
            Assert.False(engine.Safety.IsWatchdogTimedOut, "Cs2Fire and Cs2Smoke must not arm Sustained watchdog");

            var history = engine.GetRecentPacketHistory(16);
            Assert.Contains(history, h => h.Bus == LibreHaptics.Common.ABI.LH_BusID.CriticalImpact && h.Zone == LibreHaptics.Common.ABI.LH_ZoneHint.Head);

            // 2. Low-HP state arms background heartbeat timer, then Stop() disposes it cleanly (no zombie ticks)
            await Post("""{"auth":{"token":"PLAYER_ZOMBIE_TEST"},"provider":{"steamid":"1"},"round":{"phase":"live"},"player":{"steamid":"1","activity":"playing","state":{"health":15,"armor":90,"helmet":false,"burning":0,"smoked":0}}}""");
            await Task.Delay(250);
            Assert.True(Volatile.Read(ref enqueuedCount) >= 3);

            bridge.Stop();
            int countAtStop = Volatile.Read(ref enqueuedCount);
            await Task.Delay(500);
            Assert.Equal(countAtStop, Volatile.Read(ref enqueuedCount));
        }
        finally
        {
            bridge.Stop();
        }
    }
}
