using Microsoft.Data.Sqlite;
using Shaderless.Core.Drivers;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using Shaderless.Engine.App;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shaderless.Core.Games;

public sealed record GameResetInspection(
    string GameId,
    string GameName,
    long CompiledCacheBytes,
    long RecordingBytes,
    int RecordedPsos,
    long MetadataBytes,
    long WorkDirBytes,
    bool RecorderArmed)
{
    public long TotalBytes => CompiledCacheBytes + RecordingBytes + MetadataBytes + WorkDirBytes;
    public bool HasAnythingToReset => TotalBytes > 0 || RecordedPsos > 0;
}

public sealed record OrphanedGameEntry(
    string GameId,
    string DisplayName,
    string SourceLabel,
    long ShaderCacheBytes,
    long GameFolderResidueBytes,
    long ShaderlessDataBytes,
    long CompatDataBytes,
    IReadOnlyList<string> FullDirsToDelete,
    IReadOnlyList<string> CompatDataDirsToDelete,
    IReadOnlyList<string> ExactFilesToDelete,
    IReadOnlyList<string> PruneEmptyRoots,
    IReadOnlyList<(string PrefixPath, string GameId)> NonSteamPrefixCachesToRemove,
    bool HasStateEntries)
{
    public long TotalBytes(bool includeCompatData) =>
        ShaderCacheBytes + GameFolderResidueBytes + ShaderlessDataBytes + (includeCompatData ? CompatDataBytes : 0);

    public bool HasAnyWork(bool includeCompatData) =>
        FullDirsToDelete.Count > 0 ||
        ExactFilesToDelete.Count > 0 ||
        NonSteamPrefixCachesToRemove.Count > 0 ||
        HasStateEntries ||
        (includeCompatData && CompatDataDirsToDelete.Count > 0);
}

public sealed record OrphanedCleanupPlan(
    IReadOnlyList<OrphanedGameEntry> Entries,
    bool IncludeCompatData,
    IReadOnlyList<string>? SilentPruneStateIds = null)
{
    public long TotalBytes => Entries.Sum(e => e.TotalBytes(IncludeCompatData));
    public int Count => Entries.Count;
}

/// <summary>Implements safe single-game full reset (<c>CC1.8</c>) and uninstalled-game leftover cleanup (<c>CC1.9</c>).</summary>
public static class GameDataCleaner
{
    private static readonly HashSet<string> ShaderlessSpecificResidueNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "shaderless.ini",
        "shaderless.armed",
        "shaderless.db",
        "shaderless.log",
        "shaderless.keys",
        "shaderless.warmed",
        "shaderless_creates.csv",
        "shaderless_failed.keys",
        "scskiller.ini",
        "scskiller.armed",
        "scskiller.db",
        "scskiller.log",
        "scskiller.keys",
        "scskiller.warmed",
        "scskiller_creates.csv",
        "scskiller_failed.keys"
    };

    private static readonly HashSet<string> AllowlistedResidueFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "shaderless.ini",
        "shaderless.armed",
        "shaderless.db",
        "shaderless.log",
        "shaderless.keys",
        "shaderless.warmed",
        "shaderless_creates.csv",
        "shaderless_failed.keys",
        "scskiller.ini",
        "scskiller.armed",
        "scskiller.db",
        "scskiller.log",
        "scskiller.keys",
        "scskiller.warmed",
        "scskiller_creates.csv",
        "scskiller_failed.keys",
        "vkd3d-proton.cache",
        "vkd3d-proton.cache.write"
    };

    private static readonly HashSet<string> ResetExeDirDeletableFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "shaderless.db",
        "scskiller.db",
        "shaderless.keys",
        "scskiller.keys",
        "shaderless.warmed",
        "scskiller.warmed",
        "shaderless_creates.csv",
        "scskiller_creates.csv",
        "shaderless.log",
        "scskiller.log",
        "shaderless_failed.keys",
        "scskiller_failed.keys"
    };

    private static readonly HashSet<string> DriverShaderCacheSubDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "nvidiav1",
        "VKD3D_shader_cache",
        "DXVK_state_cache",
        "AMDv1",
        "mesa",
        "mesa_shader_cache",
        "mesa_shader_cache_sf",
        "mesa_shader_cache_db",
        "fozpipelinesv6",
        "fozpipelinesv5",
        "fozpipelinesv4",
        "fozmedia"
    };

    public static bool IsDevTestEntryId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string raw = ProtonRunner.GetRawGameId(id);
        return raw.StartsWith("test_", StringComparison.OrdinalIgnoreCase) ||
               raw.Contains("_e2e_", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasShaderlessCacheMarker(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;

        try
        {
            if (File.Exists(Path.Combine(dir, "shaderless_runtime.stamp")) ||
                File.Exists(Path.Combine(dir, "installed-files.txt")))
            {
                return true;
            }

            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(dir, "*", opts))
            {
                string fn = Path.GetFileName(file);
                if (fn.StartsWith("shaderless_part", StringComparison.OrdinalIgnoreCase) ||
                    fn.StartsWith("shaderless_g", StringComparison.OrdinalIgnoreCase) ||
                    fn.Equals("shaderless_games.tsv", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    internal static bool HasShaderlessResidueMarker(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            string name = Path.GetFileName(file);
            if (ShaderlessSpecificResidueNames.Contains(name))
                return true;
            if ((name.Equals("d3d12.dll", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("dxgi.dll", StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(file))
            {
                try
                {
                    if (ShaderEngine.IsOurProxy(file))
                        return true;
                }
                catch { }
            }
        }
        return false;
    }

    /// <summary>Automatically sweeps leaked internal dev/unit-test entries (<c>test_verification_game</c>,
    /// <c>test_compiled_sl_*</c>, <c>flatpak_kcd2_e2e_*</c>) from Shaderless data folders and JSON state files.</summary>
    internal static void SweepLeakedDevTestArtifacts(string dataDir, bool includeSteamDefault)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
                return;

            foreach (var subName in new[] { "games", "work", "prefixes" })
            {
                string root = Path.Combine(dataDir, subName);
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root))
                    {
                        string name = Path.GetFileName(dir);
                        if (IsDevTestEntryId(name))
                        {
                            try { Directory.Delete(dir, recursive: true); } catch { }
                        }
                    }
                }
                catch { }
            }

            if (includeSteamDefault)
            {
                foreach (var sr in ProtonRunner.GetAllSteamRoots())
                {
                    string scTest = Path.Combine(sr, "steamapps", "shadercache", "test_verification_game");
                    if (Directory.Exists(scTest))
                    {
                        try { Directory.Delete(scTest, recursive: true); } catch { }
                    }
                }
            }

            var devKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fileName in new[] { "games-cache-state.json", "recorder-counts.json", "scan-readiness.json" })
            {
                string path = Path.Combine(dataDir, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        string id = fileName == "scan-readiness.json"
                            ? prop.Name.Split('|')[0]
                            : prop.Name;
                        if (IsDevTestEntryId(id))
                            devKeys.Add(id);
                    }
                }
                catch { }
            }

            if (devKeys.Count > 0)
            {
                PruneJsonStateFilesAt(dataDir, devKeys);
                if (string.Equals(Path.GetFullPath(dataDir), Path.GetFullPath(AppPaths.DataDir), StringComparison.Ordinal))
                {
                    RecorderManager.RemoveCountsCacheKeys(devKeys);
                    ShaderCompilerCoordinator.RemoveReadinessEntriesForGames(devKeys);
                }
            }
        }
        catch { }
    }

    public static bool IsAllowlistedResidueFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        string name = Path.GetFileName(filePath);
        if (AllowlistedResidueFileNames.Contains(name))
            return true;

        if (name.Equals("d3d12.dll", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("dxgi.dll", StringComparison.OrdinalIgnoreCase))
        {
            try { return ShaderEngine.IsOurProxy(filePath); }
            catch { return false; }
        }

        return false;
    }

    public static async Task<GameResetInspection> InspectResetGameAsync(
        GameInfo game,
        IDriverBackend backend,
        CancellationToken cancellationToken = default)
    {
        var (cacheBytes, _, _) = await backend.GetGameCacheStatsAsync(game.Id, game.Source, game.PrefixPath, game.InstallPath);

        return await Task.Run(() =>
        {
            string? exeDir = RecorderManager.ExeDir(game);
            bool recorderArmed = RecorderManager.IsInstalled(game);

            // Include any <workDir>/vkd3d-proton.cache* in compiled cache bytes
            var extraCacheFiles = new List<string>();
            foreach (var workCacheDir in ProtonRunner.GetGameVkd3dWorkingDirs(game.InstallPath, exeDir))
            {
                string f = Path.Combine(workCacheDir, "vkd3d-proton.cache");
                if (File.Exists(f)) extraCacheFiles.Add(f);
                string fw = f + ".write";
                if (File.Exists(fw)) extraCacheFiles.Add(fw);
            }
            long compiledBytes = cacheBytes + ProtonRunner.SumUniqueFileBytes(extraCacheFiles).Bytes;

            // Recording files (games/<id>/recording.db + exeDir inbox/logs/keys)
            var recordingFiles = new List<string>();
            foreach (var id in new[] { game.Id, game.RawId }.Distinct(StringComparer.Ordinal))
            {
                string rec = RecorderManager.RecordingPath(id);
                if (File.Exists(rec)) recordingFiles.Add(rec);
            }
            if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
            {
                foreach (var fn in new[] { "shaderless.db", "scskiller.db", "shaderless.keys", "scskiller.keys", "shaderless_creates.csv", "scskiller_creates.csv", "shaderless.log", "scskiller.log" })
                {
                    string p = Path.Combine(exeDir, fn);
                    if (File.Exists(p)) recordingFiles.Add(p);
                }
            }
            long recordingBytes = ProtonRunner.SumUniqueFileBytes(recordingFiles).Bytes;
            int recordedPsos = Math.Max(game.RecordedPsos, RecorderManager.RecordedPsos(game));

            // Warmed metadata & notes
            var metaFiles = new List<string>();
            foreach (var id in new[] { game.Id, game.RawId }.Distinct(StringComparer.Ordinal))
            {
                string gDir = RecorderManager.GameDir(id);
                foreach (var fn in new[] { "warmed-keys.txt", Recordings.WarmedFile, "scskiller.warmed", "compile-note.txt", "planned-count.txt" })
                {
                    string p = Path.Combine(gDir, fn);
                    if (File.Exists(p)) metaFiles.Add(p);
                }
            }
            if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
            {
                foreach (var fn in new[] { Recordings.WarmedFile, "scskiller.warmed" })
                {
                    string p = Path.Combine(exeDir, fn);
                    if (File.Exists(p)) metaFiles.Add(p);
                }
            }
            long metadataBytes = ProtonRunner.SumUniqueFileBytes(metaFiles).Bytes;

            // Work directory
            long workBytes = 0;
            string workDir = Path.Combine(RecorderManager.DataDir, "work", SanitizeDirId(game.Id));
            if (Directory.Exists(workDir))
                workBytes = MeasureDirectoryBytes(workDir);

            return new GameResetInspection(
                GameId: game.Id,
                GameName: game.Name,
                CompiledCacheBytes: compiledBytes,
                RecordingBytes: recordingBytes,
                RecordedPsos: recordedPsos,
                MetadataBytes: metadataBytes,
                WorkDirBytes: workBytes,
                RecorderArmed: recorderArmed);
        }, cancellationToken);
    }

    /// <summary>Deletes all compiled shader caches, recordings, warmed keys, notes, and working files for one game
    /// while leaving Recorder armed/off state (<c>d3d12.dll</c>, <c>dxgi.dll</c>, <c>shaderless.ini</c>, <c>shaderless.armed</c>)
    /// and any user <c>aes.key</c> intact.</summary>
    public static async Task<GameResetInspection> ResetGameAsync(
        GameInfo game,
        IDriverBackend backend,
        CancellationToken cancellationToken = default)
    {
        if (ProtonRunner.IsGameRunning(game))
            throw new InvalidOperationException($"{game.Name} is currently running. Close the game before resetting its Shaderless data.");

        var before = await InspectResetGameAsync(game, backend, cancellationToken);

        await backend.ClearGameCacheAsync(game.Id, game.Source, game.PrefixPath, cancellationToken, game.InstallPath);

        await Task.Run(() =>
        {
            ProtonRunner.RemoveGameWorkingDirVkd3dCaches(game);

            foreach (var id in new[] { game.Id, game.RawId }.Distinct(StringComparer.Ordinal))
            {
                RecorderManager.ClearWarmedKeys(id, game);
                RecorderManager.SaveCompileNote(id, null);
                RecorderManager.SavePlannedCount(id, null);

                string gDir = RecorderManager.GameDir(id);
                if (Directory.Exists(gDir))
                {
                    foreach (var fn in new[] { "recording.db", "recording.db.lock", "warmed-keys.txt", Recordings.WarmedFile, "scskiller.warmed", "compile-note.txt", "planned-count.txt" })
                    {
                        string p = Path.Combine(gDir, fn);
                        try { if (File.Exists(p)) File.Delete(p); } catch { }
                    }

                    // Only delete games/<id> if completely empty (preserves user aes.key if present)
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(gDir).Any())
                            Directory.Delete(gDir, false);
                    }
                    catch { }
                }

                string workDir = Path.Combine(RecorderManager.DataDir, "work", SanitizeDirId(id));
                if (Directory.Exists(workDir))
                {
                    try { Directory.Delete(workDir, recursive: true); } catch { }
                }

                RecorderManager.InvalidateCountsCache(id);
            }

            // Clean inbox/keys/warmed/logs beside the exe, strictly keeping d3d12.dll / dxgi.dll / shaderless.ini / shaderless.armed
            string? exeDir = RecorderManager.ExeDir(game);
            if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
            {
                foreach (var fn in ResetExeDirDeletableFiles)
                {
                    string p = Path.Combine(exeDir, fn);
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }

            new GameManager().RemoveGameState(game.Id);
            ShaderCompilerCoordinator.RemoveReadinessEntriesForGame(game.Id);
        }, cancellationToken);

        return before;
    }

    public static async Task<OrphanedCleanupPlan> ScanOrphanedGamesAsync(
        IReadOnlyList<GameInfo> installedGames,
        bool includeCompatData = false,
        string? homeOverride = null,
        string? dataDirOverride = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            string home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dataDir = dataDirOverride ?? AppPaths.DataDir;
            string xdgData = homeOverride != null
                ? Path.Combine(home, ".local", "share")
                : AppPaths.GetXdgDataHome(home);
            string xdgConfig = homeOverride != null
                ? Path.Combine(home, ".config")
                : AppPaths.GetXdgConfigHome(home);

            // 1. Build ironclad installed protection sets (never touch any installed Windows or Linux-native game, Proton tool, or unmounted drive app!)
            var protectedGameIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var protectedSteamAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0" };
            var protectedInstallDirs = new HashSet<string>(StringComparer.Ordinal);
            var protectedPrefixDirs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var g in installedGames)
            {
                protectedGameIds.Add(g.Id);
                protectedGameIds.Add(g.RawId);
                protectedGameIds.Add(SanitizeDirId(g.Id));
                if (g.Source == GameSource.Steam)
                {
                    protectedSteamAppIds.Add(g.RawId);
                    protectedSteamAppIds.Add($"flatpak_{g.RawId}");
                }
                if (!string.IsNullOrWhiteSpace(g.InstallPath))
                    protectedInstallDirs.Add(AppPaths.GetCanonicalPath(g.InstallPath));
                if (!string.IsNullOrWhiteSpace(g.PrefixPath))
                    protectedPrefixDirs.Add(AppPaths.GetCanonicalPath(g.PrefixPath));
            }

            var steamRoots = ProtonRunner.GetAllSteamRoots(home, xdgData);
            var mountedSteamLibraries = new List<(string LibPath, bool IsFlatpak)>();
            var seenSteamLibs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var sr in steamRoots)
            {
                bool isFlatpak = sr.Contains("/.var/app/", StringComparison.Ordinal);
                void RegisterLibrary(string libPath)
                {
                    if (string.IsNullOrWhiteSpace(libPath) || !Directory.Exists(libPath)) return;
                    string canon = AppPaths.GetCanonicalPath(libPath);
                    if (seenSteamLibs.Add(canon))
                        mountedSteamLibraries.Add((libPath, isFlatpak));
                }

                RegisterLibrary(sr);

                foreach (var vdfPath in new[]
                {
                    Path.Combine(sr, "steamapps", "libraryfolders.vdf"),
                    Path.Combine(sr, "config", "libraryfolders.vdf")
                })
                {
                    if (!File.Exists(vdfPath)) continue;
                    foreach (var (libPath, unmountedAppIds) in ParseSteamLibraryFoldersVdf(vdfPath))
                    {
                        if (Directory.Exists(libPath))
                        {
                            RegisterLibrary(libPath);
                        }
                        else
                        {
                            // Unmounted drive: protect EVERY AppID Steam knows lives on it!
                            foreach (var appId in unmountedAppIds)
                            {
                                protectedSteamAppIds.Add(appId);
                                protectedSteamAppIds.Add($"flatpak_{appId}");
                                protectedGameIds.Add(appId);
                                protectedGameIds.Add($"flatpak_{appId}");
                            }
                        }
                    }
                }
            }

            foreach (var (libPath, isFlatpak) in mountedSteamLibraries)
            {
                string steamapps = Path.Combine(libPath, "steamapps");
                if (!Directory.Exists(steamapps)) continue;

                try
                {
                    foreach (var manifest in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                    {
                        try
                        {
                            string text = File.ReadAllText(manifest);
                            string appId = Regex.Match(text, @"""appid""\s+""([^""]+)""").Groups[1].Value.Trim();
                            string installDir = Regex.Match(text, @"""installdir""\s+""([^""]+)""").Groups[1].Value.Trim();
                            if (!string.IsNullOrEmpty(appId))
                            {
                                protectedSteamAppIds.Add(appId);
                                protectedSteamAppIds.Add($"flatpak_{appId}");
                                protectedGameIds.Add(appId);
                                protectedGameIds.Add($"flatpak_{appId}");
                            }
                            if (!string.IsNullOrEmpty(installDir))
                            {
                                protectedInstallDirs.Add(AppPaths.GetCanonicalPath(Path.Combine(steamapps, "common", installDir)));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // 2. Load known names & historical install paths from Shaderless metadata and launcher caches
            var namesById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sourceById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var readinessByInstallDir = new Dictionary<string, string>(StringComparer.Ordinal);
            var historicalInstallPathsById = new Dictionary<string, (string InstallPath, string ExePath)>(StringComparer.OrdinalIgnoreCase);

            var stateKeys = new HashSet<string>(StringComparer.Ordinal);
            var countsKeys = new HashSet<string>(StringComparer.Ordinal);
            var readinessIds = new HashSet<string>(StringComparer.Ordinal);

            LoadKnownMetadata(
                dataDir,
                home,
                xdgData,
                xdgConfig,
                namesById,
                sourceById,
                readinessByInstallDir,
                historicalInstallPathsById,
                stateKeys,
                countsKeys,
                readinessIds);

            // 3. Accumulate orphaned entries keyed by normalized gameId
            var builders = new Dictionary<string, OrphanBuilder>(StringComparer.OrdinalIgnoreCase);
            (string Key, string? ForcedSource) NormalizeOrphanKey(string id)
            {
                string raw = ProtonRunner.GetRawGameId(id);
                if (!raw.All(char.IsDigit))
                {
                    bool knownHeroic =
                        (sourceById.TryGetValue(raw, out var s1) && string.Equals(s1, "Heroic", StringComparison.OrdinalIgnoreCase)) ||
                        (sourceById.TryGetValue(id, out var s2) && string.Equals(s2, "Heroic", StringComparison.OrdinalIgnoreCase)) ||
                        (raw.Length >= 20 && raw.All(char.IsLetterOrDigit) && !IsDevTestEntryId(raw));
                    if (knownHeroic)
                        return (raw, "Heroic");
                }
                return (id, null);
            }

            OrphanBuilder GetOrCreate(string id, string? defaultSource = null)
            {
                var (normId, forcedSource) = NormalizeOrphanKey(id);
                string? effectiveSource = forcedSource ?? defaultSource;
                if (!builders.TryGetValue(normId, out var b))
                {
                    b = new OrphanBuilder(normId, effectiveSource);
                    builders[normId] = b;
                }
                else if (forcedSource != null)
                {
                    b.SourceHint = forcedSource;
                }
                else if (b.SourceHint == null && effectiveSource != null)
                {
                    b.SourceHint = effectiveSource;
                }
                b.RelatedStateIds.Add(id);
                if (!string.Equals(normId, id, StringComparison.Ordinal))
                    b.RelatedStateIds.Add(normId);
                return b;
            }

            bool IsProtectedId(string id) =>
                protectedGameIds.Contains(id) ||
                protectedSteamAppIds.Contains(id) ||
                protectedGameIds.Contains(ProtonRunner.GetRawGameId(id)) ||
                protectedSteamAppIds.Contains(ProtonRunner.GetRawGameId(id));

            var allOrphanMetadataIds = new HashSet<string>(StringComparer.Ordinal);

            // 3a. ~/.local/share/shaderless/games/<id>, work/<id>, prefixes/<id>
            foreach (var subName in new[] { "games", "work", "prefixes" })
            {
                string root = Path.Combine(dataDir, subName);
                if (!Directory.Exists(root)) continue;

                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root))
                    {
                        string id = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(id) || IsProtectedId(id) || IsDevTestEntryId(id))
                            continue;

                        if (MeasureDirectoryBytes(dir) <= 0)
                            continue;

                        var b = GetOrCreate(id);
                        b.ShaderlessDataDirs.Add(dir);
                        b.HasShaderlessStateOrData = true;
                    }
                }
                catch { }
            }

            // 3b. Orphaned metadata keys: stateKeys & countsKeys prove Shaderless compiled/recorded the game;
            // passive scan-readiness.json keys alone are queued for silent pruning instead of creating visible rows.
            foreach (var id in stateKeys.Concat(countsKeys))
            {
                if (string.IsNullOrWhiteSpace(id) || IsProtectedId(id))
                    continue;
                allOrphanMetadataIds.Add(id);
                if (IsDevTestEntryId(id))
                    continue;

                var b = GetOrCreate(id);
                b.HasStateEntries = true;
                b.HasShaderlessStateOrData = true;
            }
            foreach (var id in readinessIds)
            {
                if (string.IsNullOrWhiteSpace(id) || IsProtectedId(id))
                    continue;
                allOrphanMetadataIds.Add(id);
            }

            // 3c. Orphaned Steam shadercache/<dirName> and optional compatdata/<dirName>
            foreach (var (libPath, isFlatpak) in mountedSteamLibraries)
            {
                string steamapps = Path.Combine(libPath, "steamapps");

                string scRoot = Path.Combine(steamapps, "shadercache");
                if (Directory.Exists(scRoot))
                {
                    try
                    {
                        foreach (var dir in Directory.EnumerateDirectories(scRoot))
                        {
                            string dirId = Path.GetFileName(dir);
                            if (string.IsNullOrWhiteSpace(dirId) || IsDevTestEntryId(dirId)) continue;
                            string fullId = isFlatpak ? $"flatpak_{dirId}" : dirId;
                            if (IsProtectedId(dirId) || IsProtectedId(fullId)) continue;

                            var b = GetOrCreate(fullId, isFlatpak ? "Steam (FP)" : "Steam");
                            b.ShaderCacheDirs.Add(dir);
                        }
                    }
                    catch { }
                }

                string compatRoot = Path.Combine(steamapps, "compatdata");
                if (Directory.Exists(compatRoot))
                {
                    try
                    {
                        foreach (var dir in Directory.EnumerateDirectories(compatRoot))
                        {
                            string dirId = Path.GetFileName(dir);
                            if (string.IsNullOrWhiteSpace(dirId) || !dirId.All(char.IsDigit)) continue;
                            string fullId = isFlatpak ? $"flatpak_{dirId}" : dirId;
                            if (IsProtectedId(dirId) || IsProtectedId(fullId)) continue;

                            var b = GetOrCreate(fullId, isFlatpak ? "Steam (FP)" : "Steam");
                            b.CompatDataDirs.Add(dir);
                        }
                    }
                    catch { }
                }

                // 3d. Uninstalled steamapps/common/<folder>: ONLY allowlisted Shaderless / vkd3d-proton.cache files!
                string commonRoot = Path.Combine(steamapps, "common");
                if (Directory.Exists(commonRoot))
                {
                    try
                    {
                        foreach (var gameDir in Directory.EnumerateDirectories(commonRoot))
                        {
                            string folderName = Path.GetFileName(gameDir);
                            if (string.IsNullOrWhiteSpace(folderName) || IsSteamRuntimeFolderName(folderName))
                                continue;

                            string canonDir = AppPaths.GetCanonicalPath(gameDir);
                            if (protectedInstallDirs.Contains(canonDir))
                                continue;

                            var residueFiles = CollectAllowlistedResidueFiles(gameDir);
                            if (residueFiles.Count == 0)
                                continue;

                            string? mappedId = null;
                            if (readinessByInstallDir.TryGetValue(canonDir, out var knownId) && !IsProtectedId(knownId))
                            {
                                mappedId = knownId;
                            }
                            else
                            {
                                mappedId = TryCorrelateCommonFolderToSteamId(folderName, residueFiles, builders, dataDir);
                            }

                            string targetId = mappedId ?? $"common:{folderName}";
                            var b = GetOrCreate(targetId, isFlatpak ? "Steam (FP)" : "Steam");
                            if (!namesById.ContainsKey(targetId))
                                namesById[targetId] = folderName;
                            b.GameFolderResidueFiles.AddRange(residueFiles);
                            b.PruneEmptyRoots.Add(gameDir);
                        }
                    }
                    catch { }
                }
            }

            // 3e. Uninstalled non-Steam historical install dirs from scan-readiness.json whose recorded exe is gone
            foreach (var (id, (installPath, exePath)) in historicalInstallPathsById)
            {
                if (IsProtectedId(id) || IsDevTestEntryId(id)) continue;
                if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;

                string canonInstall = AppPaths.GetCanonicalPath(installPath);
                if (protectedInstallDirs.Contains(canonInstall)) continue;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)) continue;

                var residueFiles = CollectAllowlistedResidueFiles(installPath);
                if (residueFiles.Count == 0) continue;

                var b = GetOrCreate(id);
                b.GameFolderResidueFiles.AddRange(residueFiles);
                b.PruneEmptyRoots.Add(installPath);
            }

            // 3f. Orphaned non-Steam <prefix>/shadercache/<gameId> inside Heroic prefix roots
            foreach (var prefixesRoot in GetHeroicPrefixRoots(home, xdgConfig))
            {
                if (!Directory.Exists(prefixesRoot)) continue;
                try
                {
                    foreach (var pfxDir in Directory.EnumerateDirectories(prefixesRoot))
                    {
                        string scDir = Path.Combine(pfxDir, "shadercache");
                        if (!Directory.Exists(scDir)) continue;

                        foreach (var sub in Directory.EnumerateDirectories(scDir))
                        {
                            string subId = Path.GetFileName(sub);
                            if (string.IsNullOrWhiteSpace(subId) ||
                                DriverShaderCacheSubDirs.Contains(subId) ||
                                IsProtectedId(subId) ||
                                IsDevTestEntryId(subId))
                            {
                                continue;
                            }

                            var b = GetOrCreate(subId, "Heroic");
                            b.ShaderCacheDirs.Add(sub);
                            b.NonSteamPrefixCaches.Add((pfxDir, subId));
                            b.HasShaderlessStateOrData = true;
                        }
                    }
                }
                catch { }
            }

            // 4. Finalize sized OrphanedGameEntry list: strictly Shaderless-managed uninstalled games with > 0 B on disk!
            var entries = new List<OrphanedGameEntry>();
            var includedStateIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in builders.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (IsDevTestEntryId(b.GameId))
                    continue;

                var uniqueShaderDirs = b.ShaderCacheDirs.Distinct(StringComparer.Ordinal).ToList();
                var uniqueCompatDirs = b.CompatDataDirs.Distinct(StringComparer.Ordinal).ToList();
                var uniqueDataDirs = b.ShaderlessDataDirs.Distinct(StringComparer.Ordinal).ToList();
                var uniqueResidueFiles = b.GameFolderResidueFiles.Distinct(StringComparer.Ordinal).ToList();
                var uniquePruneRoots = b.PruneEmptyRoots.Distinct(StringComparer.Ordinal).ToList();
                var uniquePrefixRemovals = b.NonSteamPrefixCaches.Distinct().ToList();

                bool isShaderlessManaged =
                    b.HasShaderlessStateOrData ||
                    uniqueShaderDirs.Any(HasShaderlessCacheMarker) ||
                    HasShaderlessResidueMarker(uniqueResidueFiles);

                if (!isShaderlessManaged)
                    continue;

                long shaderBytes = MeasureDirectoriesBytes(uniqueShaderDirs);
                long dataBytes = MeasureDirectoriesBytes(uniqueDataDirs);
                long residueBytes = ProtonRunner.SumUniqueFileBytes(uniqueResidueFiles).Bytes;
                long compatBytes = MeasureDirectoriesBytes(uniqueCompatDirs);

                var fullDirs = uniqueShaderDirs.Concat(uniqueDataDirs).Distinct(StringComparer.Ordinal).ToList();
                string displayName = ResolveDisplayName(b.GameId, namesById, uniqueShaderDirs);
                string sourceLabel = ResolveSourceLabel(b.GameId, b.SourceHint, sourceById);

                var entry = new OrphanedGameEntry(
                    GameId: b.GameId,
                    DisplayName: displayName,
                    SourceLabel: sourceLabel,
                    ShaderCacheBytes: shaderBytes,
                    GameFolderResidueBytes: residueBytes,
                    ShaderlessDataBytes: dataBytes,
                    CompatDataBytes: compatBytes,
                    FullDirsToDelete: fullDirs,
                    CompatDataDirsToDelete: uniqueCompatDirs,
                    ExactFilesToDelete: uniqueResidueFiles,
                    PruneEmptyRoots: uniquePruneRoots,
                    NonSteamPrefixCachesToRemove: uniquePrefixRemovals,
                    HasStateEntries: b.HasStateEntries);

                if (entry.TotalBytes(includeCompatData) > 0)
                {
                    entries.Add(entry);
                    foreach (var sid in b.RelatedStateIds)
                        includedStateIds.Add(sid);
                }
            }

            var silentPruneIds = allOrphanMetadataIds
                .Where(id => !includedStateIds.Contains(id))
                .Concat(includedStateIds.Where(id => !entries.Any(e => string.Equals(e.GameId, id, StringComparison.Ordinal))))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var ordered = entries
                .OrderByDescending(e => e.TotalBytes(includeCompatData))
                .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new OrphanedCleanupPlan(ordered, includeCompatData, silentPruneIds);
        }, cancellationToken);
    }

    public static async Task<(int CleanedEntries, long FreedBytes)> CleanOrphanedGamesAsync(
        OrphanedCleanupPlan plan,
        bool includeCompatData = false,
        string? dataDirOverride = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            long freedBytes = 0;
            int cleaned = 0;
            var stateIdsToRemove = new List<string>();

            foreach (var entry in plan.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.HasAnyWork(includeCompatData))
                    continue;

                long entryBytes = entry.TotalBytes(includeCompatData);

                foreach (var (prefixPath, gameId) in entry.NonSteamPrefixCachesToRemove)
                {
                    try { ProtonRunner.RemoveInstalledCaches(prefixPath, gameId); } catch { }
                }

                foreach (var dir in entry.FullDirsToDelete)
                {
                    try
                    {
                        if (Directory.Exists(dir))
                            Directory.Delete(dir, recursive: true);
                    }
                    catch { }
                }

                if (includeCompatData)
                {
                    foreach (var compatDir in entry.CompatDataDirsToDelete)
                    {
                        try
                        {
                            if (Directory.Exists(compatDir))
                                Directory.Delete(compatDir, recursive: true);
                        }
                        catch { }
                    }
                }

                var deletedParents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in entry.ExactFilesToDelete)
                {
                    // Double safety lock right before deletion: never delete anything outside our strict allowlist
                    if (!IsAllowlistedResidueFile(file))
                        continue;

                    try
                    {
                        File.Delete(file);
                        string? parent = Path.GetDirectoryName(file);
                        if (!string.IsNullOrEmpty(parent))
                            deletedParents.Add(parent);
                    }
                    catch { }
                }

                // Prune directories upward up to PruneEmptyRoots ONLY when 100% empty
                var canonicalRoots = entry.PruneEmptyRoots
                    .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
                    .ToList();

                foreach (var leaf in deletedParents.OrderByDescending(d => d.Length))
                {
                    string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(leaf));
                    while (!string.IsNullOrEmpty(current))
                    {
                        bool insideRoot = canonicalRoots.Any(r =>
                            string.Equals(current, r, StringComparison.Ordinal) ||
                            current.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                        if (!insideRoot)
                            break;

                        try
                        {
                            if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                                break;
                            Directory.Delete(current, recursive: false);
                        }
                        catch
                        {
                            break;
                        }

                        if (canonicalRoots.Contains(current, StringComparer.Ordinal))
                            break;

                        current = Path.GetDirectoryName(current);
                    }
                }

                if (!entry.GameId.StartsWith("common:", StringComparison.Ordinal))
                {
                    stateIdsToRemove.Add(entry.GameId);
                    if (!entry.GameId.StartsWith("flatpak_", StringComparison.OrdinalIgnoreCase) &&
                        !entry.GameId.All(char.IsDigit))
                    {
                        stateIdsToRemove.Add($"flatpak_{entry.GameId}");
                    }
                }

                freedBytes += entryBytes;
                cleaned++;
            }

            if (plan.SilentPruneStateIds != null)
            {
                stateIdsToRemove.AddRange(plan.SilentPruneStateIds);
            }

            var uniqueStateIds = stateIdsToRemove
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (uniqueStateIds.Count > 0)
            {
                if (!string.IsNullOrEmpty(dataDirOverride))
                {
                    PruneJsonStateFilesAt(dataDirOverride, uniqueStateIds);
                }
                else
                {
                    new GameManager().RemoveGameStates(uniqueStateIds);
                    RecorderManager.RemoveCountsCacheKeys(uniqueStateIds);
                    ShaderCompilerCoordinator.RemoveReadinessEntriesForGames(uniqueStateIds);
                }
            }

            return (cleaned, freedBytes);
        }, cancellationToken);
    }

    private sealed class OrphanBuilder
    {
        public string GameId { get; }
        public string? SourceHint { get; set; }
        public bool HasStateEntries { get; set; }
        public bool HasShaderlessStateOrData { get; set; }
        public HashSet<string> RelatedStateIds { get; } = new(StringComparer.Ordinal);
        public List<string> ShaderCacheDirs { get; } = new();
        public List<string> CompatDataDirs { get; } = new();
        public List<string> ShaderlessDataDirs { get; } = new();
        public List<string> GameFolderResidueFiles { get; } = new();
        public List<string> PruneEmptyRoots { get; } = new();
        public List<(string PrefixPath, string GameId)> NonSteamPrefixCaches { get; } = new();

        public OrphanBuilder(string gameId, string? sourceHint)
        {
            GameId = gameId;
            SourceHint = sourceHint;
        }
    }

    private static IReadOnlyList<string> GetHeroicPrefixRoots(string home, string xdgConfig) =>
        new[]
        {
            Path.Combine(home, "Games", "Heroic", "Prefixes"),
            Path.Combine(xdgConfig, "heroic", "Prefixes"),
            Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic", "Prefixes")
        }.Distinct(StringComparer.Ordinal).ToList();

    private static string NormalizeAlnum(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string? ExtractHumanNameFromVkd3dDirs(IEnumerable<string> shaderCacheDirs)
    {
        foreach (var scDir in shaderCacheDirs)
        {
            string vkd3dDir = Path.Combine(scDir, "VKD3D_shader_cache");
            if (!Directory.Exists(vkd3dDir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(vkd3dDir, "vkd3d-proton.*.cache"))
                {
                    string fn = Path.GetFileName(file);
                    if (!fn.StartsWith("vkd3d-proton.", StringComparison.OrdinalIgnoreCase)) continue;
                    string stem = fn["vkd3d-proton.".Length..];
                    if (stem.EndsWith(".exe.cache", StringComparison.OrdinalIgnoreCase))
                        stem = stem[..^".exe.cache".Length];
                    else if (stem.EndsWith(".cache", StringComparison.OrdinalIgnoreCase))
                        stem = stem[..^".cache".Length];

                    foreach (var suffix in new[] { "-Win64-Shipping", "-WinGDK-Shipping", "_Win64_Shipping", "-Shipping", "_Shipping" })
                    {
                        if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            stem = stem[..^suffix.Length];
                            break;
                        }
                    }

                    stem = stem.Trim('_', '-', ' ');
                    if (stem.Length >= 3 &&
                        !stem.Equals("game", StringComparison.OrdinalIgnoreCase) &&
                        !stem.Equals("shipping", StringComparison.OrdinalIgnoreCase) &&
                        !stem.Equals("unreal", StringComparison.OrdinalIgnoreCase))
                    {
                        return stem;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static string? TryCorrelateCommonFolderToSteamId(
        string folderName,
        IReadOnlyList<string> residueFiles,
        Dictionary<string, OrphanBuilder> builders,
        string dataDir)
    {
        // 1. Exact shaderless.warmed binary snapshot match against games/<appId>/shaderless.warmed
        string? folderWarmed = residueFiles.FirstOrDefault(f =>
            Path.GetFileName(f).Equals("shaderless.warmed", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(f).Equals("scskiller.warmed", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(folderWarmed) && File.Exists(folderWarmed))
        {
            try
            {
                long len = new FileInfo(folderWarmed).Length;
                if (len > 12)
                {
                    byte[] folderBytes = File.ReadAllBytes(folderWarmed);
                    string? matched = null;
                    foreach (var kv in builders)
                    {
                        string raw = ProtonRunner.GetRawGameId(kv.Key);
                        if (!raw.All(char.IsDigit)) continue;
                        string candidateWarmed = Path.Combine(dataDir, "games", SanitizeDirId(kv.Key), "shaderless.warmed");
                        if (!File.Exists(candidateWarmed)) continue;
                        if (new FileInfo(candidateWarmed).Length != len) continue;
                        if (File.ReadAllBytes(candidateWarmed).AsSpan().SequenceEqual(folderBytes))
                        {
                            if (matched != null) { matched = null; break; }
                            matched = kv.Key;
                        }
                    }
                    if (matched != null)
                        return matched;
                }
            }
            catch { }
        }

        // 2. Alphanumeric match between folderName and VKD3D .exe.cache stem in orphaned shadercache/<appId>
        string normFolder = NormalizeAlnum(folderName);
        if (normFolder.Length >= 4)
        {
            string? matched = null;
            foreach (var kv in builders)
            {
                string raw = ProtonRunner.GetRawGameId(kv.Key);
                if (!raw.All(char.IsDigit) || kv.Value.ShaderCacheDirs.Count == 0) continue;
                string? stem = ExtractHumanNameFromVkd3dDirs(kv.Value.ShaderCacheDirs);
                if (string.IsNullOrEmpty(stem)) continue;
                string normStem = NormalizeAlnum(stem);
                if (normStem.Length < 4) continue;
                bool isMatch = string.Equals(normStem, normFolder, StringComparison.Ordinal) ||
                    (normStem.Length >= 6 && normFolder.Length >= 6 &&
                     (normStem.StartsWith(normFolder, StringComparison.Ordinal) ||
                      normFolder.StartsWith(normStem, StringComparison.Ordinal)));
                if (isMatch)
                {
                    if (matched != null) { matched = null; break; }
                    matched = kv.Key;
                }
            }
            if (matched != null)
                return matched;
        }

        return null;
    }

    private static List<string> CollectAllowlistedResidueFiles(string folderRoot)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(folderRoot) || !Directory.Exists(folderRoot))
            return found;

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((folderRoot, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            DirectoryInfo di;
            try
            {
                di = new DirectoryInfo(dir);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
            }
            catch { continue; }

            try
            {
                foreach (var f in di.EnumerateFiles())
                {
                    if (f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    if (IsAllowlistedResidueFile(f.FullName))
                        found.Add(f.FullName);
                }
            }
            catch { }

            if (depth >= 5)
                continue;

            try
            {
                foreach (var sub in di.EnumerateDirectories())
                {
                    if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        stack.Push((sub.FullName, depth + 1));
                }
            }
            catch { }
        }

        return found;
    }

    private static IReadOnlyList<(string Path, IReadOnlyList<string> AppIds)> ParseSteamLibraryFoldersVdf(string vdfPath)
    {
        var results = new List<(string, IReadOnlyList<string>)>();
        try
        {
            string text = File.ReadAllText(vdfPath);
            // Parse each library block containing "path" and optional "apps" { "<id>" "..." }
            int pos = 0;
            while (pos < text.Length)
            {
                var pathMatch = Regex.Match(text[pos..], @"""path""\s+""([^""]+)""");
                if (!pathMatch.Success) break;

                string libPath = pathMatch.Groups[1].Value.Replace(@"\\", "/");
                int afterPath = pos + pathMatch.Index + pathMatch.Length;
                int nextPathIdx = text.IndexOf("\"path\"", afterPath, StringComparison.OrdinalIgnoreCase);
                string blockSlice = nextPathIdx > afterPath ? text[afterPath..nextPathIdx] : text[afterPath..];

                var appIds = new List<string>();
                var appsMatch = Regex.Match(blockSlice, @"""apps""\s*\{([^}]*)\}", RegexOptions.Singleline);
                if (appsMatch.Success)
                {
                    foreach (Match m in Regex.Matches(appsMatch.Groups[1].Value, @"""(\d+)""\s+""[^""]*"""))
                    {
                        appIds.Add(m.Groups[1].Value);
                    }
                }

                results.Add((libPath, appIds));
                pos = afterPath;
            }
        }
        catch { }
        return results;
    }

    private static void LoadKnownMetadata(
        string dataDir,
        string home,
        string xdgData,
        string xdgConfig,
        Dictionary<string, string> namesById,
        Dictionary<string, string> sourceById,
        Dictionary<string, string> readinessByInstallDir,
        Dictionary<string, (string InstallPath, string ExePath)> historicalInstallPathsById,
        HashSet<string> stateKeys,
        HashSet<string> countsKeys,
        HashSet<string> readinessIds)
    {
        // 1. games-cache-state.json
        string stateFile = Path.Combine(dataDir, "games-cache-state.json");
        if (File.Exists(stateFile))
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, GameManager.GameStateRecord>>(File.ReadAllText(stateFile));
                if (dict != null)
                {
                    foreach (var kv in dict)
                    {
                        stateKeys.Add(kv.Key);
                        if (!string.IsNullOrWhiteSpace(kv.Value.GameName))
                            namesById.TryAdd(kv.Key, kv.Value.GameName);
                    }
                }
            }
            catch { }
        }

        // 2. recorder-counts.json
        string countsFile = Path.Combine(dataDir, "recorder-counts.json");
        if (File.Exists(countsFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(countsFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                        countsKeys.Add(prop.Name);
                }
            }
            catch { }
        }

        // 3. scan-readiness.json (format: "<id>|<installPath>|<exePath>|...")
        string readinessFile = Path.Combine(dataDir, "scan-readiness.json");
        if (File.Exists(readinessFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(readinessFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var parts = prop.Name.Split('|');
                        if (parts.Length < 1 || string.IsNullOrWhiteSpace(parts[0])) continue;
                        string id = parts[0];
                        readinessIds.Add(id);

                        if (parts.Length >= 3)
                        {
                            string installPath = parts[1];
                            string exePath = parts[2];
                            if (!string.IsNullOrWhiteSpace(installPath))
                            {
                                string canon = AppPaths.GetCanonicalPath(installPath);
                                readinessByInstallDir.TryAdd(canon, id);
                                historicalInstallPathsById[id] = (installPath, exePath);

                                string folderName = Path.GetFileName(installPath.TrimEnd('/', '\\'));
                                string exeStem = Path.GetFileNameWithoutExtension(exePath);
                                if (!string.IsNullOrWhiteSpace(folderName))
                                {
                                    string best = folderName;
                                    if (!string.IsNullOrWhiteSpace(exeStem) &&
                                        !exeStem.Contains("Shipping", StringComparison.OrdinalIgnoreCase) &&
                                        !exeStem.Equals("Launcher", StringComparison.OrdinalIgnoreCase) &&
                                        folderName.Length <= 8 &&
                                        exeStem.Length > folderName.Length)
                                    {
                                        best = exeStem;
                                    }
                                    namesById.TryAdd(id, best);
                                }

                                if (installPath.Contains("/Steam/", StringComparison.OrdinalIgnoreCase))
                                    sourceById.TryAdd(id, installPath.Contains("/.var/app/", StringComparison.Ordinal) ? "Steam (FP)" : "Steam");
                                else if (installPath.Contains("/Heroic/", StringComparison.OrdinalIgnoreCase))
                                    sourceById.TryAdd(id, "Heroic");
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 4. Heroic store_cache library titles (Epic / GOG / Sideload titles remain cached even after uninstall!)
        foreach (var heroicDir in new[]
        {
            Path.Combine(xdgConfig, "heroic"),
            Path.Combine(home, ".config", "heroic"),
            Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic")
        }.Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(heroicDir)) continue;
            string storeCache = Path.Combine(heroicDir, "store_cache");
            if (Directory.Exists(storeCache))
            {
                foreach (var libFile in new[] { "legendary_library.json", "gog_library.json", "nile_library.json" })
                {
                    string path = Path.Combine(storeCache, libFile);
                    if (!File.Exists(path)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        if (doc.RootElement.TryGetProperty("library", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in arr.EnumerateArray())
                            {
                                string? appName = item.TryGetProperty("app_name", out var a) ? a.GetString() : null;
                                string? title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(appName) && !string.IsNullOrWhiteSpace(title))
                                {
                                    namesById[appName] = title;
                                    namesById[$"flatpak_{appName}"] = title;
                                    sourceById.TryAdd(appName, "Heroic");
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        // 4b. Heroic Prefixes/<Game Title>/installed_games (retains game title even if Heroic store_cache was cleared!)
        foreach (var prefixesRoot in GetHeroicPrefixRoots(home, xdgConfig))
        {
            if (!Directory.Exists(prefixesRoot)) continue;
            try
            {
                foreach (var pfxDir in Directory.EnumerateDirectories(prefixesRoot))
                {
                    string folderTitle = Path.GetFileName(pfxDir);
                    if (string.IsNullOrWhiteSpace(folderTitle) || folderTitle.Equals("default", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string installedGamesFile = Path.Combine(pfxDir, "installed_games");
                    if (!File.Exists(installedGamesFile)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(installedGamesFile));
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in doc.RootElement.EnumerateArray())
                            {
                                string? appId = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(appId))
                                {
                                    namesById.TryAdd(appId, folderTitle);
                                    namesById.TryAdd($"flatpak_{appId}", folderTitle);
                                    sourceById.TryAdd(appId, "Heroic");
                                    sourceById.TryAdd($"flatpak_{appId}", "Heroic");
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 5. Lutris pga.db uninstalled games (installed = 0)
        foreach (var inst in LutrisLinuxSource.GetCandidateInstances(home, xdgData, xdgConfig))
        {
            string dbPath = Path.Combine(inst.DataDir, "pga.db");
            if (!File.Exists(dbPath)) continue;
            try
            {
                using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, name FROM games";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    string id = rdr.GetInt64(0).ToString();
                    string? name = rdr.IsDBNull(1) ? null : rdr.GetString(1);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        string key = inst.IsFlatpak ? $"flatpak_{id}" : id;
                        namesById.TryAdd(key, name);
                        sourceById.TryAdd(key, inst.IsFlatpak ? "Lutris (FP)" : "Lutris");
                    }
                }
            }
            catch { }
        }
    }

    private static string ResolveDisplayName(string gameId, Dictionary<string, string> namesById, IReadOnlyList<string>? shaderCacheDirs = null)
    {
        if (namesById.TryGetValue(gameId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        string raw = ProtonRunner.GetRawGameId(gameId);
        if (namesById.TryGetValue(raw, out var rawName) && !string.IsNullOrWhiteSpace(rawName))
            return rawName;

        if (gameId.StartsWith("common:", StringComparison.Ordinal))
            return gameId["common:".Length..];
        if (shaderCacheDirs is { Count: > 0 })
        {
            string? vkd3dName = ExtractHumanNameFromVkd3dDirs(shaderCacheDirs);
            if (!string.IsNullOrEmpty(vkd3dName))
                return vkd3dName;
        }
        if (raw.StartsWith("test_", StringComparison.OrdinalIgnoreCase) || raw.Contains("_e2e_", StringComparison.OrdinalIgnoreCase))
            return $"Test Entry ({raw})";
        if (raw.All(char.IsDigit))
            return $"Steam App {raw}";
        return raw.Length > 18 ? $"Uninstalled App ({raw[..12]}…)" : raw;
    }

    private static string ResolveSourceLabel(string gameId, string? sourceHint, Dictionary<string, string> sourceById)
    {
        if (!string.IsNullOrWhiteSpace(sourceHint))
            return sourceHint;
        if (sourceById.TryGetValue(gameId, out var src))
            return src;
        string raw = ProtonRunner.GetRawGameId(gameId);
        if (raw.StartsWith("test_", StringComparison.OrdinalIgnoreCase) || raw.Contains("_e2e_", StringComparison.OrdinalIgnoreCase))
            return "Test / Stale";
        if (raw.All(char.IsDigit))
            return gameId.StartsWith("flatpak_", StringComparison.OrdinalIgnoreCase) ? "Steam (FP)" : "Steam";
        if (raw.Contains("_ubisoft_", StringComparison.OrdinalIgnoreCase))
            return "Lutris";
        if (raw.Length >= 20 && raw.All(c => char.IsLetterOrDigit(c)))
            return "Heroic";
        return "Local";
    }

    private static bool IsSteamRuntimeFolderName(string folderName) =>
        folderName.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) ||
        folderName.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Steamworks Shared", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Steam Controller Configs", StringComparison.OrdinalIgnoreCase);

    private static long MeasureDirectoriesBytes(IEnumerable<string> dirs)
    {
        var files = new List<string>();
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                files.AddRange(Directory.EnumerateFiles(dir, "*", opts));
            }
            catch { }
        }
        return ProtonRunner.SumUniqueFileBytes(files).Bytes;
    }

    private static long MeasureDirectoryBytes(string dir) => MeasureDirectoriesBytes(new[] { dir });

    private static string SanitizeDirId(string id) =>
        string.Concat(id.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));

    private static void PruneJsonStateFilesAt(string dataDir, IReadOnlyCollection<string> idsToRemove)
    {
        var idSet = new HashSet<string>(idsToRemove, StringComparer.Ordinal);

        string stateFile = Path.Combine(dataDir, "games-cache-state.json");
        if (File.Exists(stateFile))
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(stateFile));
                if (dict != null)
                {
                    bool changed = false;
                    foreach (var id in idsToRemove)
                    {
                        if (dict.Remove(id)) changed = true;
                    }
                    if (changed)
                        File.WriteAllText(stateFile, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch { }
        }

        string countsFile = Path.Combine(dataDir, "recorder-counts.json");
        if (File.Exists(countsFile))
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(countsFile));
                if (dict != null)
                {
                    bool changed = false;
                    foreach (var id in idsToRemove)
                    {
                        if (dict.Remove(id)) changed = true;
                    }
                    if (changed)
                        File.WriteAllText(countsFile, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch { }
        }

        string readinessFile = Path.Combine(dataDir, "scan-readiness.json");
        if (File.Exists(readinessFile))
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(readinessFile));
                if (dict != null)
                {
                    bool changed = false;
                    foreach (var k in dict.Keys.ToList())
                    {
                        int pipe = k.IndexOf('|');
                        string entryId = pipe > 0 ? k[..pipe] : k;
                        if (idSet.Contains(entryId))
                        {
                            dict.Remove(k);
                            changed = true;
                        }
                    }
                    if (changed)
                        File.WriteAllText(readinessFile, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch { }
        }
    }
}
