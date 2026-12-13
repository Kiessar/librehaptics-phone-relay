using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services.Desktop;

/// <summary>
/// Built-in desktop discovery metadata hints for catalog entries that do not yet carry
/// Desktop-specific fields in remote manifests. Explicit remote manifest fields always take precedence.
/// </summary>
public sealed record KnownDesktopGameHint(
    string GameId,
    int? SteamAppId = null,
    string? SteamFolderName = null,
    IReadOnlyList<string>? ExecutableNames = null,
    string? ModLoader = null,
    string? ProtonSupport = null,
    IReadOnlyList<string>? InstallPathHints = null,
    bool IsMinecraft = false);

public static class DesktopKnownGameHints
{
    private static readonly HashSet<string> GenericRuntimeProcessDenylist = new(StringComparer.OrdinalIgnoreCase)
    {
        "java", "java.exe", "javaw", "javaw.exe",
        "wine", "wine64", "wine-preloader", "wine64-preloader", "wineserver",
        "proton", "pressure-vessel", "reaper",
        "sh", "bash", "zsh", "dash", "cmd", "cmd.exe", "powershell", "powershell.exe",
        "python", "python.exe", "python3", "dotnet", "dotnet.exe"
    };

    private static readonly Dictionary<string, KnownDesktopGameHint> HintsById =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["mod-BladeAndSorcery"] = new KnownDesktopGameHint(
                GameId: "mod-BladeAndSorcery",
                SteamAppId: 629730,
                SteamFolderName: "Blade & Sorcery",
                ExecutableNames: ["BladeAndSorcery.exe"],
                ProtonSupport: "proton",
                InstallPathHints: ["steamapps/common/Blade & Sorcery"]),

            ["mod-Minecraft"] = new KnownDesktopGameHint(
                GameId: "mod-Minecraft",
                SteamAppId: null,
                SteamFolderName: null,
                ExecutableNames: Array.Empty<string>(),
                ModLoader: "fabric",
                IsMinecraft: true),

            ["pc-CS2"] = new KnownDesktopGameHint(
                GameId: "pc-CS2",
                SteamAppId: 730,
                SteamFolderName: "Counter-Strike Global Offensive",
                ExecutableNames: ["cs2", "cs2.exe"],
                ProtonSupport: "native",
                InstallPathHints: ["steamapps/common/Counter-Strike Global Offensive"])
        };

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildDefaultWatchedExecutablesMap()
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var hint in HintsById.Values)
        {
            if (hint.ExecutableNames == null || hint.ExecutableNames.Count == 0)
                continue;

            var valid = hint.ExecutableNames
                .Where(e => !IsGenericRuntimeProcessName(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (valid.Count > 0)
            {
                map[hint.GameId] = valid;
            }
        }
        return map;
    }

    public static bool TryGetHint(string? gameId, out KnownDesktopGameHint hint)
    {
        if (!string.IsNullOrWhiteSpace(gameId) && HintsById.TryGetValue(gameId.Trim(), out var found))
        {
            hint = found;
            return true;
        }

        hint = default!;
        return false;
    }

    public static bool IsGenericRuntimeProcessName(string? executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
            return true;

        string trimmed = Path.GetFileName(executableName.Trim().Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(trimmed) || GenericRuntimeProcessDenylist.Contains(trimmed);
    }

    public static int? GetEffectiveSteamAppId(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return null;

        int? explicitId = entry.GetEffectiveSteamAppId(platform);
        if (explicitId is > 0)
            return explicitId;

        return TryGetHint(entry.Id, out var hint) ? hint.SteamAppId : null;
    }

    public static string GetEffectiveSteamFolderName(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        string explicitName = entry.GetEffectiveSteamFolderName(platform);
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName;

        return TryGetHint(entry.Id, out var hint) ? (hint.SteamFolderName ?? string.Empty) : string.Empty;
    }

    public static IReadOnlyList<string> GetEffectiveExecutableNames(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (string exe in entry.GetEffectiveExecutableNames(platform))
        {
            if (!IsGenericRuntimeProcessName(exe) && !result.Contains(exe, StringComparer.OrdinalIgnoreCase))
                result.Add(exe);
        }

        if (result.Count == 0 && TryGetHint(entry.Id, out var hint) && hint.ExecutableNames != null)
        {
            foreach (string exe in hint.ExecutableNames)
            {
                if (!IsGenericRuntimeProcessName(exe) && !result.Contains(exe, StringComparer.OrdinalIgnoreCase))
                    result.Add(exe);
            }
        }

        return result;
    }

    public static string GetEffectiveModLoader(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        string explicitLoader = entry.GetEffectiveModLoader(platform);
        if (!string.IsNullOrWhiteSpace(explicitLoader))
            return explicitLoader;

        return TryGetHint(entry.Id, out var hint) ? (hint.ModLoader ?? string.Empty) : string.Empty;
    }

    public static string GetEffectiveProtonSupport(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        string explicitProton = entry.GetEffectiveProtonSupport(platform);
        if (!string.IsNullOrWhiteSpace(explicitProton))
            return explicitProton;

        return TryGetHint(entry.Id, out var hint) ? (hint.ProtonSupport ?? string.Empty) : string.Empty;
    }

    public static IReadOnlyList<string> GetEffectiveInstallPathHints(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (platform == CatalogTargetPlatform.Standalone)
            return Array.Empty<string>();

        var explicitHints = entry.GetEffectiveInstallPathHints(platform);
        if (explicitHints.Count > 0)
            return explicitHints;

        return TryGetHint(entry.Id, out var hint) && hint.InstallPathHints != null
            ? hint.InstallPathHints
            : Array.Empty<string>();
    }

    public static bool IsMinecraftEntry(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (TryGetHint(entry.Id, out var hint) && hint.IsMinecraft)
            return true;

        if (!string.IsNullOrWhiteSpace(entry.Id) &&
            entry.Id.Contains("minecraft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string loader = GetEffectiveModLoader(entry, platform);
        return loader.Equals("fabric", StringComparison.OrdinalIgnoreCase) ||
               loader.Equals("quilt", StringComparison.OrdinalIgnoreCase) ||
               loader.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
               loader.Equals("neoforge", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildWatchedExecutablesMap(
        IEnumerable<GameCatalogEntry> entries,
        CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (platform == CatalogTargetPlatform.Standalone)
            return map;

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
                continue;

            var exes = GetEffectiveExecutableNames(entry, platform);
            if (exes.Count > 0)
            {
                map[entry.Id] = exes;
            }
        }

        // Preserve built-in desktop hints (e.g. pc-CS2) even when catalog sync is offline or filtered
        foreach (var (gameId, defaultExes) in BuildDefaultWatchedExecutablesMap())
        {
            if (!map.ContainsKey(gameId))
            {
                map[gameId] = defaultExes;
            }
        }

        return map;
    }
}
