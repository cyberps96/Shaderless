using Shaderless.Core.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shaderless.Core.Games;

public class HeroicLinuxSource : IGameSource
{
    private readonly string? _homeOverride;
    private readonly string? _xdgConfigOverride;

    public HeroicLinuxSource(string? homeDir = null, string? xdgConfigHome = null)
    {
        _homeOverride = homeDir;
        _xdgConfigOverride = xdgConfigHome;
    }

    public GameSource SourceType => GameSource.Heroic;

    public async Task<IReadOnlyList<GameInfo>> DiscoverGamesAsync(CancellationToken cancellationToken = default)
    {
        var diag = await DiagnoseAsync(cancellationToken);
        return diag.DiscoveredGames;
    }

    public async Task<SourceDiagnostic> DiagnoseAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var checkedPaths = new List<CheckedPathInfo>();
            var discovered = new List<GameInfo>();
            var skipped = new List<SkippedItemInfo>();
            string? topError = null;

            try
            {
                string home = _homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string xdgConfig = AppPaths.GetXdgConfigHome(home, _xdgConfigOverride);
                string defaultConfig = Path.Combine(home, ".config");

                var candidateRoots = new List<(string Path, string Description, bool IsFlatpak)>();
                if (!string.Equals(AppPaths.GetCanonicalPath(xdgConfig), AppPaths.GetCanonicalPath(defaultConfig), StringComparison.Ordinal))
                {
                    candidateRoots.Add((Path.Combine(xdgConfig, "heroic"), "Native Heroic ($XDG_CONFIG_HOME/heroic)", false));
                }

                candidateRoots.AddRange(new[]
                {
                    (Path.Combine(home, ".config", "heroic"), "Native Heroic (~/.config/heroic)", false),
                    (Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic"), "Flatpak Heroic (~/.var/app/com.heroicgameslauncher.hgl/config/heroic)", true)
                });

                var activeRoots = new List<(string Root, bool IsFlatpak)>();
                var seenCanonicalRoots = new HashSet<string>(StringComparer.Ordinal);

                foreach (var candidate in candidateRoots)
                {
                    bool exists = Directory.Exists(candidate.Path);
                    checkedPaths.Add(new CheckedPathInfo(candidate.Path, candidate.Description, exists, candidate.IsFlatpak));
                    if (!exists) continue;

                    string canonical = AppPaths.GetCanonicalPath(candidate.Path);
                    if (seenCanonicalRoots.Add(canonical))
                    {
                        activeRoots.Add((candidate.Path, candidate.IsFlatpak));
                    }
                }

                foreach (var (heroicConfig, isFlatpak) in activeRoots)
                {
                    var seenIdsInScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var libraryArtwork = LoadHeroicLibraryArtworkMap(heroicConfig);

                    // 1. Epic Games from legendary installed.json
                    string legendaryInstalled = Path.Combine(heroicConfig, "legendaryConfig", "legendary", "installed.json");
                    bool legExists = File.Exists(legendaryInstalled);
                    checkedPaths.Add(new CheckedPathInfo(
                        legendaryInstalled,
                        isFlatpak ? "Flatpak Heroic Legendary (Epic) installed.json" : "Heroic Legendary (Epic) installed.json",
                        legExists,
                        isFlatpak));

                    if (legExists)
                    {
                        try
                        {
                            var json = File.ReadAllText(legendaryInstalled);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            {
                                foreach (var prop in doc.RootElement.EnumerateObject())
                                {
                                    var entry = prop.Value;
                                    string appId = prop.Name;
                                    string title = entry.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString())
                                        ? t.GetString()!
                                        : appId;
                                    string label = $"{title} ({appId})";

                                    if (entry.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True)
                                    {
                                        skipped.Add(new SkippedItemInfo(label, legendaryInstalled, "DLC entry", isFlatpak));
                                        continue;
                                    }

                                    string? installPath = entry.TryGetProperty("install_path", out var p) ? p.GetString() : null;
                                    string? exeName = entry.TryGetProperty("executable", out var e) ? e.GetString() : null;

                                    if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
                                    {
                                        skipped.Add(new SkippedItemInfo(label, installPath ?? legendaryInstalled, "Game install directory missing on disk", isFlatpak));
                                        continue;
                                    }

                                    string exePath = string.IsNullOrWhiteSpace(exeName)
                                        ? (GameEngineDetector.FindExecutable(installPath) ?? string.Empty)
                                        : Path.Combine(installPath, exeName.Replace('\\', '/'));

                                    if (!File.Exists(exePath))
                                    {
                                        exePath = GameEngineDetector.FindExecutable(installPath) ?? string.Empty;
                                    }

                                    if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                                    {
                                        skipped.Add(new SkippedItemInfo(label, installPath, "No Windows .exe found (Linux native build or empty folder)", isFlatpak));
                                        continue;
                                    }

                                    if (!seenIdsInScope.Add(appId)) continue;

                                    string? prefix = ReadGamePrefixFromHeroicConfig(heroicConfig, appId, title);
                                    var (engine, estimated) = GameEngineDetector.Detect(installPath);
                                    libraryArtwork.TryGetValue(appId, out var legArt);

                                    discovered.Add(new GameInfo(
                                        Id: isFlatpak ? $"flatpak_{appId}" : appId,
                                        Name: title,
                                        Source: GameSource.Heroic,
                                        InstallPath: installPath,
                                        ExecutablePath: exePath,
                                        PrefixPath: prefix,
                                        BannerPath: legArt.BannerPath,
                                        Engine: engine,
                                        State: CacheState.NeedsCompilation,
                                        TotalShadersEstimated: estimated,
                                        CompiledShadersCount: 0,
                                        LastCompiledAt: null,
                                        IsFlatpak: isFlatpak,
                                        LauncherRunner: "legendary",
                                        HeroPath: legArt.HeroPath ?? legArt.BannerPath
                                    ));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped.Add(new SkippedItemInfo("installed.json", legendaryInstalled, $"Invalid JSON: {ex.Message}", isFlatpak));
                        }
                    }

                    // 2. Sideloaded Heroic apps from sideload_apps/library.json
                    string sideloadLib = Path.Combine(heroicConfig, "sideload_apps", "library.json");
                    bool sideExists = File.Exists(sideloadLib);
                    checkedPaths.Add(new CheckedPathInfo(
                        sideloadLib,
                        isFlatpak ? "Flatpak Heroic sideload_apps/library.json" : "Heroic sideload_apps/library.json",
                        sideExists,
                        isFlatpak));

                    if (sideExists)
                    {
                        try
                        {
                            var json = File.ReadAllText(sideloadLib);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("games", out var gamesArr) && gamesArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in gamesArr.EnumerateArray())
                                {
                                    string? appId = item.TryGetProperty("app_name", out var an) ? an.GetString() : null;
                                    if (string.IsNullOrWhiteSpace(appId)) continue;

                                    string title = item.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString())
                                        ? t.GetString()!
                                        : appId;
                                    string label = $"{title} ({appId})";

                                    if (item.TryGetProperty("is_installed", out var inst) && inst.ValueKind == JsonValueKind.False)
                                    {
                                        skipped.Add(new SkippedItemInfo(label, sideloadLib, "Marked as not installed", isFlatpak));
                                        continue;
                                    }

                                    string? exePath = null;
                                    if (item.TryGetProperty("install", out var installObj) && installObj.ValueKind == JsonValueKind.Object)
                                    {
                                        if (installObj.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True)
                                        {
                                            skipped.Add(new SkippedItemInfo(label, sideloadLib, "DLC entry", isFlatpak));
                                            continue;
                                        }
                                        exePath = installObj.TryGetProperty("executable", out var ex) ? ex.GetString() : null;
                                    }

                                    string? folderName = item.TryGetProperty("folder_name", out var fn) ? fn.GetString() : null;
                                    string? installPath = null;

                                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                                    {
                                        installPath = GameEngineDetector.InferInstallRoot(exePath, folderName);
                                    }
                                    else if (!string.IsNullOrWhiteSpace(folderName) && Directory.Exists(folderName))
                                    {
                                        installPath = folderName;
                                        exePath = GameEngineDetector.FindExecutable(installPath);
                                    }

                                    if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
                                    {
                                        skipped.Add(new SkippedItemInfo(label, folderName ?? exePath ?? sideloadLib, "Game install directory missing on disk", isFlatpak));
                                        continue;
                                    }

                                    if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                    {
                                        skipped.Add(new SkippedItemInfo(label, installPath, "No Windows .exe found", isFlatpak));
                                        continue;
                                    }

                                    if (!seenIdsInScope.Add(appId)) continue;

                                    string? prefix = ReadGamePrefixFromHeroicConfig(heroicConfig, appId, title);
                                    var (engine, estimated) = GameEngineDetector.Detect(installPath);
                                    var sideArt = ResolveHeroicArtFromElement(item, Path.Combine(heroicConfig, "images-cache"));

                                    discovered.Add(new GameInfo(
                                        Id: isFlatpak ? $"flatpak_{appId}" : appId,
                                        Name: title,
                                        Source: GameSource.Heroic,
                                        InstallPath: installPath,
                                        ExecutablePath: exePath,
                                        PrefixPath: prefix,
                                        BannerPath: sideArt.BannerPath,
                                        Engine: engine,
                                        State: CacheState.NeedsCompilation,
                                        TotalShadersEstimated: estimated,
                                        CompiledShadersCount: 0,
                                        LastCompiledAt: null,
                                        IsFlatpak: isFlatpak,
                                        LauncherRunner: "sideload",
                                        HeroPath: sideArt.HeroPath ?? sideArt.BannerPath
                                    ));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped.Add(new SkippedItemInfo("sideload_apps/library.json", sideloadLib, $"Invalid JSON: {ex.Message}", isFlatpak));
                        }
                    }

                    // 3. GOG games from gog_store/installed.json
                    string gogInstalled = Path.Combine(heroicConfig, "gog_store", "installed.json");
                    bool gogExists = File.Exists(gogInstalled);
                    checkedPaths.Add(new CheckedPathInfo(
                        gogInstalled,
                        isFlatpak ? "Flatpak Heroic GOG installed.json" : "Heroic GOG installed.json",
                        gogExists,
                        isFlatpak));

                    if (gogExists)
                    {
                        try
                        {
                            var json = File.ReadAllText(gogInstalled);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("installed", out var instArr) && instArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in instArr.EnumerateArray())
                                {
                                    string? appId = item.TryGetProperty("appName", out var an) ? an.GetString() : null;
                                    if (string.IsNullOrWhiteSpace(appId)) continue;

                                    if (item.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True)
                                    {
                                        skipped.Add(new SkippedItemInfo(appId, gogInstalled, "GOG DLC entry", isFlatpak));
                                        continue;
                                    }

                                    string? installPath = item.TryGetProperty("install_path", out var ip) ? ip.GetString() : null;
                                    if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
                                    {
                                        skipped.Add(new SkippedItemInfo(appId, installPath ?? gogInstalled, "GOG install directory missing on disk", isFlatpak));
                                        continue;
                                    }

                                    string? exePath = GameEngineDetector.FindExecutable(installPath);
                                    if (string.IsNullOrEmpty(exePath))
                                    {
                                        skipped.Add(new SkippedItemInfo(appId, installPath, "No Windows .exe found (Linux native GOG build or empty folder)", isFlatpak));
                                        continue;
                                    }

                                    if (!seenIdsInScope.Add(appId)) continue;

                                    string title = Path.GetFileName(installPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                                    if (string.IsNullOrWhiteSpace(title)) title = appId;

                                    string? prefix = ReadGamePrefixFromHeroicConfig(heroicConfig, appId, title);
                                    var (engine, estimated) = GameEngineDetector.Detect(installPath);
                                    libraryArtwork.TryGetValue(appId, out var gogArt);

                                    discovered.Add(new GameInfo(
                                        Id: isFlatpak ? $"flatpak_{appId}" : appId,
                                        Name: title,
                                        Source: GameSource.Heroic,
                                        InstallPath: installPath,
                                        ExecutablePath: exePath,
                                        PrefixPath: prefix,
                                        BannerPath: gogArt.BannerPath,
                                        Engine: engine,
                                        State: CacheState.NeedsCompilation,
                                        TotalShadersEstimated: estimated,
                                        CompiledShadersCount: 0,
                                        LastCompiledAt: null,
                                        IsFlatpak: isFlatpak,
                                        LauncherRunner: "gog",
                                        HeroPath: gogArt.HeroPath ?? gogArt.BannerPath
                                    ));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped.Add(new SkippedItemInfo("gog_store/installed.json", gogInstalled, $"Invalid JSON: {ex.Message}", isFlatpak));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                topError = ex.Message;
            }

            return new SourceDiagnostic(GameSource.Heroic, checkedPaths, discovered, skipped, topError);
        }, cancellationToken);
    }

    private static string? ReadGamePrefixFromHeroicConfig(string heroicConfig, string gameId, string? title = null)
    {
        string gameConfig = Path.Combine(heroicConfig, "GamesConfig", $"{gameId}.json");
        if (File.Exists(gameConfig))
        {
            try
            {
                string? perGame = ReadWinePrefix(File.ReadAllText(gameConfig), gameId);
                if (!string.IsNullOrWhiteSpace(perGame))
                    return perGame;
            }
            catch { }
        }

        string globalConfig = Path.Combine(heroicConfig, "config.json");
        if (File.Exists(globalConfig))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(globalConfig));
                if (doc.RootElement.TryGetProperty("defaultSettings", out var ds) && ds.ValueKind == JsonValueKind.Object)
                {
                    string? baseDir = ds.TryGetProperty("defaultWinePrefix", out var dwp) && dwp.ValueKind == JsonValueKind.String
                        ? dwp.GetString()
                        : ds.TryGetProperty("defaultWinePrefixDir", out var dwpd) && dwpd.ValueKind == JsonValueKind.String
                            ? dwpd.GetString()
                            : null;

                    if (!string.IsNullOrWhiteSpace(baseDir) && !string.IsNullOrWhiteSpace(title))
                    {
                        foreach (var cand in new[]
                        {
                            Path.Combine(baseDir, title),
                            Path.Combine(baseDir, "default", title)
                        })
                        {
                            if (Directory.Exists(cand))
                                return cand;
                        }
                    }

                    if (ds.TryGetProperty("winePrefix", out var sharedWp) && sharedWp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(sharedWp.GetString()))
                    {
                        return sharedWp.GetString();
                    }
                }
            }
            catch { }
        }

        return null;
    }

    /// <summary>The game's Wine prefix from its Heroic config file. Heroic keeps the game's settings under a key named
    /// after the game's id (next to "version" and "explicit"); a plain top-level "winePrefix" is accepted too.</summary>
    internal static string? ReadWinePrefix(string json, string gameId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var settings = root.TryGetProperty(gameId, out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
        return settings.TryGetProperty("winePrefix", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() : null;
    }

    /// <summary>Reads the configured Proton binary path (`wineVersion.bin`) from a Heroic game config JSON if it points to a Proton script.</summary>
    internal static string? ReadProtonBinary(string json, string gameId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var settings = root.TryGetProperty(gameId, out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
        if (settings.TryGetProperty("wineVersion", out var wv) && wv.ValueKind == JsonValueKind.Object)
        {
            string? type = wv.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
            string? bin = wv.TryGetProperty("bin", out var bp) && bp.ValueKind == JsonValueKind.String ? bp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(bin) &&
                (string.Equals(type, "proton", StringComparison.OrdinalIgnoreCase) || bin.EndsWith("/proton", StringComparison.OrdinalIgnoreCase)))
            {
                return bin;
            }
        }
        return null;
    }

    private static Dictionary<string, (string? BannerPath, string? HeroPath)> LoadHeroicLibraryArtworkMap(string heroicConfig)
    {
        var map = new Dictionary<string, (string? BannerPath, string? HeroPath)>(StringComparer.OrdinalIgnoreCase);
        string imagesCache = Path.Combine(heroicConfig, "images-cache");
        if (!Directory.Exists(imagesCache))
            return map;

        string[] storeFiles =
        [
            Path.Combine(heroicConfig, "store_cache", "legendary_library.json"),
            Path.Combine(heroicConfig, "store_cache", "gog_library.json"),
            Path.Combine(heroicConfig, "store_cache", "nile_library.json")
        ];

        foreach (string libFile in storeFiles)
        {
            if (!File.Exists(libFile)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(libFile));
                JsonElement arr = default;
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    ((doc.RootElement.TryGetProperty("library", out arr) && arr.ValueKind == JsonValueKind.Array) ||
                     (doc.RootElement.TryGetProperty("games", out arr) && arr.ValueKind == JsonValueKind.Array)))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        string? appName = item.TryGetProperty("app_name", out var an) ? an.GetString() : null;
                        if (string.IsNullOrWhiteSpace(appName)) continue;
                        var art = ResolveHeroicArtFromElement(item, imagesCache);
                        if (art.BannerPath != null || art.HeroPath != null)
                        {
                            map[appName] = art;
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed optional store cache
            }
        }

        return map;
    }

    private static (string? BannerPath, string? HeroPath) ResolveHeroicArtFromElement(JsonElement item, string imagesCache)
    {
        string? cover = ResolveCachedHeroicArtUrl(item, "art_cover", imagesCache);
        string? square = ResolveCachedHeroicArtUrl(item, "art_square", imagesCache);
        string? bg = ResolveCachedHeroicArtUrl(item, "art_background", imagesCache);

        string? banner = cover ?? square ?? bg;
        string? hero = bg ?? cover ?? square;
        return (banner, hero);
    }

    private static string? ResolveCachedHeroicArtUrl(JsonElement item, string propName, string imagesCache)
    {
        if (!item.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        string? raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(raw, UriKind.Absolute, out var fileUri) &&
            File.Exists(fileUri.LocalPath))
        {
            return fileUri.LocalPath;
        }

        if (Path.IsPathRooted(raw) && File.Exists(raw))
            return raw;

        if (Directory.Exists(imagesCache))
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            string cachedPath = Path.Combine(imagesCache, Convert.ToHexStringLower(hash));
            if (File.Exists(cachedPath))
                return cachedPath;
        }

        return null;
    }
}
