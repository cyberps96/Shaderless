using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;

namespace Shaderless.Cli;

class Program
{
    static async Task<int> Main(string[] args)
    {
        Shaderless.Core.CrashLogger.RegisterGlobalHandlers("shaderless-cli");
        try
        {
            return await RunCliAsync(args);
        }
        catch (Exception ex)
        {
            Shaderless.Core.CrashLogger.LogException(ex, "shaderless-cli Fatal");
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"\nFatal error: {ex.Message}");
            Console.Error.WriteLine($"Full diagnostics saved to: {Shaderless.Core.CrashLogger.CrashLogPath}");
            Console.ResetColor();
            return 1;
        }
    }

    static async Task<int> RunCliAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length > 0 && (args[0] is "--version" or "-v" or "version"))
        {
            Console.WriteLine($"Shaderless {Shaderless.Core.AppPaths.Version}");
            return 0;
        }
        PrintHeader();

        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        if (command is "logs" or "crash-log")
        {
            return ShowCrashLog();
        }
        if (command is "status" or "driver" or "list" or "scan" or "games" or "compile" or "compile-all" or "compile-stale" or "cleanup" or "clean-uninstalled" or "reset")
        {
            try { ProtonRunner.CleanupStaleWorkTempFiles(); } catch { }
        }
        if (command is "compile" or "compile-all" or "compile-stale" or "play" or "launch")
        {
            try { ProtonRunner.RefreshInstalledProtonShaderCacheSettings(); } catch { }
        }

        var driverBackend = await DriverDetector.DetectActiveBackendAsync();
        var gameManager = new GameManager();

        switch (command)
        {
            case "status":
            case "driver":
                return await ShowDriverStatusAsync(driverBackend, gameManager);

            case "list":
            case "scan":
            case "games":
                return await ListGamesAsync(gameManager, driverBackend, args.Skip(1).ToArray());

            case "diagnose":
            case "diag":
                return await ShowDiagnosticsAsync(gameManager, driverBackend);

            case "settings":
                return HandleSettingsCommand(args);

            case "compile":
            {
                if (args.Skip(1).Any(a => a.Equals("--all-stale", StringComparison.OrdinalIgnoreCase) ||
                                          a.Equals("--stale", StringComparison.OrdinalIgnoreCase)))
                {
                    return await CompileAllGamesAsync(gameManager, driverBackend, staleOnly: true);
                }

                bool recordedOnly = args.Skip(1).Any(a =>
                    a.Equals("--recorded-only", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("-r", StringComparison.OrdinalIgnoreCase));
                var queryParts = args.Skip(1)
                    .Where(a => !a.Equals("--recorded-only", StringComparison.OrdinalIgnoreCase) &&
                                !a.Equals("-r", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (queryParts.Length == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh compile <game-id-or-name> [--recorded-only]");
                    Console.WriteLine("   or: ./run-cli.sh compile --all-stale");
                    Console.ResetColor();
                    return 1;
                }
                return await CompileGameAsync(gameManager, driverBackend, string.Join(' ', queryParts), recordedOnly);
            }

            case "play":
            case "launch":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh play <game-id-or-name>");
                    Console.ResetColor();
                    return 1;
                }
                return await PlayGameAsync(gameManager, driverBackend, string.Join(' ', args.Skip(1)));

            case "record":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh record <game-id-or-name> [on|off]");
                    Console.ResetColor();
                    return 1;
                }
                return await RecordGameAsync(gameManager, driverBackend, args.Skip(1).ToArray());

            case "compile-all":
                return await CompileAllGamesAsync(gameManager, driverBackend, staleOnly: false);

            case "compile-stale":
                return await CompileAllGamesAsync(gameManager, driverBackend, staleOnly: true);

            case "clear":
            case "clear-game":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh clear <game-id-or-name>");
                    Console.WriteLine("Example: ./run-cli.sh clear cyberpunk");
                    Console.ResetColor();
                    return 1;
                }
                return await ClearGameCacheAsync(gameManager, driverBackend, string.Join(' ', args.Skip(1)));

            case "clear-all":
                return await ClearAllCachesAsync(gameManager, driverBackend);

            case "clear-cache":
                if (args.Length > 1)
                {
                    if (args[1].Equals("--all", StringComparison.OrdinalIgnoreCase) || args[1].Equals("-a", StringComparison.OrdinalIgnoreCase) || args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        return await ClearAllCachesAsync(gameManager, driverBackend);
                    }
                    return await ClearGameCacheAsync(gameManager, driverBackend, string.Join(' ', args.Skip(1)));
                }
                return await ClearCacheInteractiveAsync(gameManager, driverBackend);

            case "reset":
            {
                bool autoYes = args.Skip(1).Any(a =>
                    a.Equals("--yes", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("-y", StringComparison.OrdinalIgnoreCase));
                var queryParts = args.Skip(1)
                    .Where(a => !a.Equals("--yes", StringComparison.OrdinalIgnoreCase) &&
                                !a.Equals("-y", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (queryParts.Length == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh reset <game-id-or-name> [--yes]");
                    Console.ResetColor();
                    return 1;
                }
                return await ResetGameCommandAsync(gameManager, driverBackend, string.Join(' ', queryParts), autoYes);
            }

            case "cleanup":
            case "clean-uninstalled":
                return await CleanupUninstalledCommandAsync(gameManager, driverBackend, args.Skip(1).ToArray());

            case "help":
            default:
                PrintUsage();
                return 0;
        }
    }

    static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(@"
╔═══════════════════════════════════════════════════════════════╗
║      Shaderless — Shader Compilation Stutter Killer           ║
║        Kills shader stutter before you play (AMD/NVIDIA)      ║
╚═══════════════════════════════════════════════════════════════╝");
        Console.WriteLine($"  v{Shaderless.Core.AppPaths.Version} — Linux Proton Shader Compiler");
        Console.ResetColor();
    }

    static void PrintUsage()
    {
        Console.WriteLine("Available commands:");
        Console.WriteLine("  ./run-cli.sh status              Show GPU driver and shader cache stats");
        Console.WriteLine("  ./run-cli.sh list                List detected games across Steam, Heroic & Lutris (Native + Flatpak)");
        Console.WriteLine("  ./run-cli.sh diagnose            Inspect all checked library paths, discovered games, and skipped entries");
        Console.WriteLine("  ./run-cli.sh logs                Show data/logs folder path and recent crash.log entries (if any)");
        Console.WriteLine("  ./run-cli.sh settings            Show or update automation & max cache size settings");
        Console.WriteLine("  ./run-cli.sh play <id|name>      Launch a game directly via Steam, Heroic, Lutris, or Proton");
        Console.WriteLine("  ./run-cli.sh record <id|name> [on|off] Enable or disable PSO recorder for a DX12 game");
        Console.WriteLine("  ./run-cli.sh compile <id|name> [--recorded-only] Pre-compile shaders (or only recorded pipelines)");
        Console.WriteLine("  ./run-cli.sh compile --all-stale Re-compile all stale games (e.g. after a GPU driver update)");
        Console.WriteLine("  ./run-cli.sh compile-all         Pre-compile shaders for all uncompiled & stale games");
        Console.WriteLine("  ./run-cli.sh clear <id|name>     Delete compiled shader cache for a game (keeps recording)");
        Console.WriteLine("  ./run-cli.sh reset <id|name> [--yes] Clean start: delete cache, recording, work plan & notes (keeps Recorder armed/off)");
        Console.WriteLine("  ./run-cli.sh cleanup [--dry-run] [--yes] [--include-compatdata] Clean shader cache & Shaderless leftovers from uninstalled games");
        Console.WriteLine("  ./run-cli.sh clear-all           Purge ALL GPU driver and game shader caches (keeps recordings)");
        Console.WriteLine("  ./run-cli.sh clear-cache         Interactive cache clearing menu");
        Console.WriteLine();
    }

    static int HandleSettingsCommand(string[] args)
    {
        var settings = Shaderless.Core.SettingsManager.Load();
        bool modified = false;

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].Equals("--auto-record", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                bool val = args[++i] is "on" or "true" or "1";
                settings = settings with { AutoRecordAllGames = val };
                modified = true;
            }
            else if (args[i].Equals("--auto-compile", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                bool val = args[++i] is "on" or "true" or "1";
                settings = settings with { AutoCompileOnExit = val };
                modified = true;
            }
            else if ((args[i].Equals("--max-cache-gb", StringComparison.OrdinalIgnoreCase) ||
                      args[i].Equals("--max-cache", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                string rawVal = args[++i].TrimEnd('g', 'G', 'b', 'B');
                if (int.TryParse(rawVal, out int gb))
                {
                    settings = settings with { MaxCacheSizeGb = AppSettings.ClampMaxCacheSizeGb(gb) };
                    modified = true;
                }
            }
        }

        if (modified)
        {
            Shaderless.Core.SettingsManager.Save(settings);
            ProtonRunner.RefreshInstalledProtonShaderCacheSettings(settings);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("Updated settings saved.\n");
            Console.ResetColor();
        }

        Console.WriteLine($"Settings file: {Shaderless.Core.SettingsManager.DefaultSettingsFilePath}");
        Console.WriteLine($"  Auto-Record All Games:          {(settings.AutoRecordAllGames ? "ON" : "OFF")}");
        Console.WriteLine($"  Auto-Compile After Game Closes: {(settings.AutoCompileOnExit ? "ON" : "OFF")}");
        Console.WriteLine($"  Max Shader Cache Size:          {settings.EffectiveMaxCacheSizeGb} GB (5-500 GB)");
        Console.WriteLine("\nUsage: ./run-cli.sh settings [--auto-record on|off] [--auto-compile on|off] [--max-cache-gb <5..500>]\n");
        return 0;
    }

    static async Task<int> ShowDriverStatusAsync(IDriverBackend backend, GameManager manager)
    {
        Console.WriteLine("Detecting GPU and driver caching configuration...\n");
        var info = await backend.GetDriverInfoAsync();
        var games = await manager.ScanAllGamesAsync(backend, preloadedDriverInfo: info);
        long dedupTotalBytes = ProtonRunner.ComputeTotalGpuCacheBytes(info, games);
        long nonSteamCacheBytes = games.Where(g => g.Source != GameSource.Steam).Sum(g => g.CacheSizeBytes);
        var orphanPlan = await GameDataCleaner.ScanOrphanedGamesAsync(games, includeCompatData: false);

        Console.WriteLine($"GPU Device:           {info.DeviceName}");
        Console.WriteLine($"Driver Stack:         {info.DriverName} (v{info.DriverVersion})");
        Console.WriteLine($"Vendor:               {info.Vendor}");
        Console.WriteLine($"Global Cache Path:    {info.ShaderCachePath}");
        Console.WriteLine($"Global Cached Files:  {info.CachedFilesCount:N0} entries ({FormatBytes(info.CacheSizeBytes)})");
        if (info.SteamShaderCacheSizeBytes > 0)
        {
            Console.WriteLine($"Steam Shader Caches:  {info.SteamShaderCacheFilesCount:N0} entries ({FormatBytes(info.SteamShaderCacheSizeBytes)})");
        }
        if (nonSteamCacheBytes > 0)
        {
            Console.WriteLine($"Non-Steam Caches:     {FormatBytes(nonSteamCacheBytes)}");
        }
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"Total Cache on Disk:  {FormatBytes(dedupTotalBytes)}");
        Console.ResetColor();
        if (orphanPlan.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Uninstalled Leftovers:{orphanPlan.Count} {(orphanPlan.Count == 1 ? "entry" : "entries")} ({FormatBytes(orphanPlan.TotalBytes)} reclaimable — run './run-cli.sh cleanup --dry-run')");
            Console.ResetColor();
        }
        Console.WriteLine($"Max Cache Cap:        {Shaderless.Core.SettingsManager.Load().EffectiveMaxCacheSizeGb} GB (configurable via './run-cli.sh settings --max-cache-gb <GB>')");

        Console.WriteLine($"Status:               {info.Status} {(info.StatusMessage != null ? $"({info.StatusMessage})" : "")}");
        if (info.RebootRequired)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[REBOOT REQUIRED] {info.RebootReason ?? "GPU driver updated on disk — reboot Linux before compiling shaders."}");
            Console.ResetColor();
        }

        string? replayer = FossilizeLocator.FindFossilizeReplay();
        Console.WriteLine($"Pipeline Replayer:    {(replayer != null ? $"Found ({replayer})" : "Not found in system")}");

        Shaderless.Core.Codecs.NativeCodecs.EnsureInitialized();
        Console.WriteLine($"Native Codecs:        {Shaderless.Core.Codecs.NativeCodecs.GetStatusSummary()}");

        Console.WriteLine("\nRecommended Environment Variables:");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(backend.GetRecommendedEnvironmentVariables());
        Console.ResetColor();

        return 0;
    }

    static async Task<int> ListGamesAsync(GameManager manager, IDriverBackend backend, string[] filterArgs)
    {
        GameSource? sourceFilter = null;
        bool onlyNeedsCompile = false;
        var searchParts = new List<string>();

        for (int i = 0; i < filterArgs.Length; i++)
        {
            string arg = filterArgs[i];
            if ((arg.Equals("--source", StringComparison.OrdinalIgnoreCase) || arg.Equals("-s", StringComparison.OrdinalIgnoreCase)) && i + 1 < filterArgs.Length)
            {
                string val = filterArgs[++i];
                if (Enum.TryParse<GameSource>(val, ignoreCase: true, out var parsedSource))
                    sourceFilter = parsedSource;
            }
            else if (arg.Equals("--needs-compile", StringComparison.OrdinalIgnoreCase) || arg.Equals("--uncompiled", StringComparison.OrdinalIgnoreCase))
            {
                onlyNeedsCompile = true;
            }
            else if (!int.TryParse(arg, out _) &&
                     Enum.TryParse<GameSource>(arg, ignoreCase: true, out var directSource) &&
                     Enum.IsDefined(directSource) &&
                     searchParts.Count == 0 &&
                     !sourceFilter.HasValue)
            {
                sourceFilter = directSource;
            }
            else
            {
                searchParts.Add(arg);
            }
        }

        string? searchQuery = searchParts.Count > 0 ? string.Join(' ', searchParts) : null;

        Console.WriteLine("Scanning game libraries (Steam, Heroic, Lutris — Native & Flatpak)...");
        var driverInfo = await backend.GetDriverInfoAsync();
        var allGames = await manager.ScanAllGamesAsync(backend, preloadedDriverInfo: driverInfo);

        if (driverInfo.RebootRequired)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[REBOOT REQUIRED] {driverInfo.RebootReason ?? "GPU driver updated on disk — reboot Linux before compiling shaders."}");
            Console.ResetColor();
        }
        else
        {
            var driverStaleGames = allGames
                .Where(g => g.State == CacheState.Outdated && DriverFingerprint.IsDriverOrGpuStaleReason(g.StaleReason))
                .ToList();
            if (driverStaleGames.Count > 0)
            {
                var prevVers = driverStaleGames
                    .Where(g => !string.IsNullOrWhiteSpace(g.CompiledDriverVersion))
                    .Select(g => g.CompiledDriverVersion!)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(v => v, StringComparer.Ordinal)
                    .ToList();
                string vendor = driverInfo.DriverName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                    ? "NVIDIA driver"
                    : (driverInfo.DriverName.Contains("Mesa", StringComparison.OrdinalIgnoreCase) ? "Mesa driver" : "GPU driver");
                string trans = prevVers.Count == 1 && prevVers[0] != driverInfo.DriverVersion
                    ? $" {prevVers[0]} -> {driverInfo.DriverVersion}"
                    : $" to {driverInfo.DriverVersion}";
                string word = driverStaleGames.Count == 1 ? "1 compiled game needs" : $"{driverStaleGames.Count} compiled games need";

                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"\n[DRIVER UPDATED] {vendor} updated{trans} — {word} a rebuild. Run './run-cli.sh compile --all-stale'");
                Console.ResetColor();
            }
        }

        if (allGames.Count == 0)
        {
            Console.WriteLine("No games discovered in Steam, Heroic, or Lutris libraries.");
            Console.WriteLine("Tip: Run './run-cli.sh diagnose' to see all checked paths and why entries were skipped.");
            return 0;
        }

        var games = GameManager.FilterGames(allGames, sourceFilter, searchQuery, onlyNeedsCompile);
        if (games.Count == 0)
        {
            Console.WriteLine($"\n0 of {allGames.Count} installed games matched your filter.");
            Console.WriteLine("Usage: ./run-cli.sh list [--source steam|heroic|lutris] [--needs-compile] [<search>]\n");
            return 0;
        }

        string headerCount = games.Count == allGames.Count
            ? $"Found {games.Count} installed games:"
            : $"Showing {games.Count} of {allGames.Count} installed games:";
        Console.WriteLine($"\n{headerCount}\n");
        Console.WriteLine(string.Format("{0,-15} {1,-28} {2,-14} {3,-22} {4,-10} {5,-10} {6,-12}", "Source", "Name", "Engine", "Status", "Recorded", "Shaders", "Disk Cache"));
        Console.WriteLine(new string('-', 118));

        foreach (var g in games)
        {
            bool isPartialCached = g.State == CacheState.Cached && !string.IsNullOrEmpty(g.CompileNote);
            var color = (g.State == CacheState.Cached && !isPartialCached && !g.IsStoppedPartial) ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.ForegroundColor = color;
            string cacheStr = g.CacheSizeBytes > 0 ? FormatBytes(g.CacheSizeBytes) : "0 B";
            string srcLabel = g.IsFlatpak ? $"{g.Source} (FP)" : g.Source.ToString();
            int knownTotal = g.PlannedShadersCount > 0 ? g.PlannedShadersCount : g.TotalShadersEstimated;
            string statusLabel = g.IsStoppedPartial
                ? (knownTotal > 0 ? $"Stopped ({g.CompiledShadersCount:N0}/{knownTotal:N0})" : "Stopped (Partial)")
                : g.State == CacheState.Outdated
                    ? (!string.IsNullOrEmpty(g.StaleReason) ? $"Stale ({g.StaleReason})" : "Stale")
                    : (g.State == CacheState.NeedsCompilation && g.NeedsRecordingFirst)
                        ? "Needs Recording"
                        : isPartialCached
                            ? "Cached (Partial)"
                            : g.State.ToString();
            string recLabel = g.RecordedPsos > 0 ? g.RecordedPsos.ToString("N0") : "-";
            string shadersLabel = g.PlannedShadersCount > 0
                ? g.PlannedShadersCount.ToString("N0")
                : (g.State == CacheState.Cached && g.CompiledShadersCount > 0
                    ? g.CompiledShadersCount.ToString("N0")
                    : $"~{g.TotalShadersEstimated:N0}");
            Console.WriteLine(string.Format("{0,-15} {1,-28} {2,-14} {3,-22} {4,-10} {5,-10} {6,-12}",
                srcLabel,
                Truncate(g.Name, 26),
                g.Engine,
                Truncate(statusLabel, 21),
                recLabel,
                shadersLabel,
                cacheStr));
            Console.ResetColor();
        }

        Console.WriteLine("\nFilter tip: './run-cli.sh list steam', './run-cli.sh list --needs-compile', or './run-cli.sh list <name>'.");
        Console.WriteLine("Run './run-cli.sh compile <id|name>' to pre-compile shaders ahead of time.\n");
        return 0;
    }

    static async Task<int> ShowDiagnosticsAsync(GameManager manager, IDriverBackend backend)
    {
        Console.WriteLine("Running full library discovery diagnostics (Native, XDG, and Flatpak)...\n");
        var report = await manager.DiagnoseAsync(backend);

        Console.WriteLine($"Driver:         {report.ActiveDriverSummary}");
        Console.WriteLine($"Default Proton: {report.DefaultProtonBinary ?? "Not found"}");
        Console.WriteLine($"Data / Logs:    {report.DataDirectory ?? Shaderless.Core.AppPaths.DataDir}");
        Console.WriteLine($"Crash Log:      {(report.CrashLogExists ? $"{report.CrashLogPath} ({FormatBytes(report.CrashLogSizeBytes)})" : "None (no crashes recorded)")}");
        Console.WriteLine($"XDG_DATA_HOME:  {Shaderless.Core.AppPaths.GetXdgDataHome()}");
        Console.WriteLine($"XDG_CONFIG_HOME:{Shaderless.Core.AppPaths.GetXdgConfigHome()}");
        Console.WriteLine($"XDG_CACHE_HOME: {Shaderless.Core.AppPaths.GetXdgCacheHome()}");

        foreach (var src in report.Sources)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"=== {src.Source.ToString().ToUpperInvariant()} ===");
            Console.ResetColor();

            if (!string.IsNullOrEmpty(src.Error))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  Source Error: {src.Error}");
                Console.ResetColor();
            }

            Console.WriteLine($"  Checked Paths ({src.CheckedPaths.Count}):");
            foreach (var p in src.CheckedPaths)
            {
                Console.ForegroundColor = p.Exists ? ConsoleColor.Green : ConsoleColor.DarkGray;
                string status = p.Exists ? "[FOUND]  " : "[MISSING]";
                Console.WriteLine($"    {status} {p.Description}: {p.Path}");
                Console.ResetColor();
            }

            Console.WriteLine($"  Discovered Games ({src.DiscoveredGames.Count}):");
            if (src.DiscoveredGames.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("    (none)");
                Console.ResetColor();
            }
            else
            {
                foreach (var g in src.DiscoveredGames)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"    + {g.Name} [ID: {g.Id}, Source: {g.SourceLabel}, Engine: {g.Engine}]");
                    Console.ResetColor();
                    Console.WriteLine($"      Install: {g.InstallPath}");
                    Console.WriteLine($"      Exe:     {g.ExecutablePath}");
                    Console.WriteLine($"      Prefix:  {g.PrefixPath ?? "(default/shared)"}");
                    Console.WriteLine($"      Cache:   {FormatBytes(g.CacheSizeBytes)} ({g.State})");
                    string? note = g.State is CacheState.Cached or CacheState.Outdated ? g.CompileNote : g.ReadinessNote;
                    if (!string.IsNullOrEmpty(note))
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine($"      Note:    ⚠ {note}");
                        Console.ResetColor();
                    }
                }
            }

            Console.WriteLine($"  Skipped Entries ({src.SkippedItems.Count}):");
            if (src.SkippedItems.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("    (none)");
                Console.ResetColor();
            }
            else
            {
                foreach (var s in src.SkippedItems)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    string fpTag = s.IsFlatpak ? " [Flatpak]" : "";
                    Console.WriteLine($"    - {s.NameOrId}{fpTag}: {s.Reason}");
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine($"      Path: {s.Path}");
                    Console.ResetColor();
                }
            }
        }

        Console.WriteLine();
        return 0;
    }

    static GameInfo? MatchGame(IReadOnlyList<GameInfo> games, string targetQuery) =>
        games.FirstOrDefault(g => g.Id.Equals(targetQuery, StringComparison.OrdinalIgnoreCase)) ??
        games.FirstOrDefault(g => g.RawId.Equals(targetQuery, StringComparison.OrdinalIgnoreCase)) ??
        games.FirstOrDefault(g => g.Name.Contains(targetQuery, StringComparison.OrdinalIgnoreCase));

    static async Task<int> PlayGameAsync(GameManager manager, IDriverBackend backend, string targetQuery)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        var result = GameLauncher.Launch(game);
        if (!result.Ok)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {result.Message}");
            Console.ResetColor();
            return 1;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"▶ {result.Message}");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> RecordGameAsync(GameManager manager, IDriverBackend backend, string[] recArgs)
    {
        bool? targetState = null;
        string targetQuery;
        if (recArgs.Length >= 2 && (recArgs[^1].Equals("on", StringComparison.OrdinalIgnoreCase) || recArgs[^1].Equals("off", StringComparison.OrdinalIgnoreCase)))
        {
            targetState = recArgs[^1].Equals("on", StringComparison.OrdinalIgnoreCase);
            targetQuery = string.Join(' ', recArgs.Take(recArgs.Length - 1));
        }
        else
        {
            targetQuery = string.Join(' ', recArgs);
        }

        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);
        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        bool enable = targetState ?? !RecorderManager.IsInstalled(game);
        try
        {
            if (enable)
            {
                RecorderManager.Install(game);
                Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: false);
                bool hasCompanion = RecorderManager.NeedsStreamlineCompanion(game);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"● Recorder enabled for '{game.Name}' ({(hasCompanion ? "d3d12.dll + Streamline companion dxgi.dll installed" : "d3d12.dll installed")}).");
                Console.ResetColor();
            }
            else
            {
                RecorderManager.Uninstall(game);
                Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: true);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"○ Recorder disabled for '{game.Name}'.");
                Console.ResetColor();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    static async Task<int> CompileGameAsync(GameManager manager, IDriverBackend backend, string targetQuery, bool recordedOnly = false)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        string shaderSummary = game.PlannedShadersCount > 0
            ? $"Planned Shaders: {game.PlannedShadersCount:N0}"
            : $"Estimated Shaders: ~{game.TotalShadersEstimated:N0}";
        Console.WriteLine($"Preparing pre-compilation for: {game.Name} ({game.SourceLabel}, ID: {game.Id}){(recordedOnly ? " [Recorded Only]" : "")}");
        Console.WriteLine($"Engine: {game.Engine} | {shaderSummary} | Recorded PSOs: {game.RecordedPsos:N0}");
        Console.WriteLine($"Game Directory: {game.InstallPath}\n");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\nStopping compilation cleanly and saving completed batches…");
            try { cts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += cancelHandler;

        var coordinator = new ShaderCompilerCoordinator(manager, backend);
        CompilationProgress? lastProgress = null;

        try
        {
            await foreach (var progress in coordinator.CompileGameShadersAsync(game, cts.Token, recordedOnly: recordedOnly))
            {
                lastProgress = progress;
                RenderProgressBar(progress.Percentage, progress.ProcessedShaders, progress.TotalShaders, progress.CurrentAction);
            }
        }
        catch (OperationCanceledException)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"\n\nStopped compilation for '{game.Name}'. Completed shader batches were saved — run './run-cli.sh compile {game.Id}' to resume.\n");
            Console.ResetColor();
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        if (lastProgress?.Failed == true)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n\nERROR: {lastProgress.ErrorMessage ?? lastProgress.CurrentAction}\n");
            Console.ResetColor();
            return 1;
        }

        if (lastProgress != null && !lastProgress.CacheVerified)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"\n\nWARNING: {lastProgress.CurrentAction}\n");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n\n{lastProgress?.CurrentAction ?? $"Cache ready for '{game.Name}'."}");
        Console.WriteLine("Shader cache is installed and ready.\n");
        Console.ResetColor();

        return 0;
    }

    static async Task<int> CompileAllGamesAsync(GameManager manager, IDriverBackend backend, bool staleOnly = false, CancellationToken cancellationToken = default)
    {
        var driverInfo = await backend.GetDriverInfoAsync(cancellationToken);
        if (driverInfo.RebootRequired)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {driverInfo.RebootReason ?? "GPU driver updated on disk — reboot Linux before compiling shaders."}");
            Console.ResetColor();
            return 1;
        }

        var games = await manager.ScanAllGamesAsync(backend, cancellationToken, preloadedDriverInfo: driverInfo);
        if (staleOnly)
        {
            var staleGames = games
                .Where(g => g.State == CacheState.Outdated && !g.NeedsRecordingFirst)
                .ToList();

            if (staleGames.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("No stale games found — all compiled caches match your current GPU driver and Proton runtime.");
                Console.ResetColor();
                return 0;
            }

            Console.WriteLine($"Starting rebuild for {staleGames.Count} stale game(s)...\n");
            foreach (var game in staleGames)
            {
                int rc = await CompileGameAsync(manager, backend, game.Id);
                if (rc != 0) return rc;
            }
            return 0;
        }

        var needsRec = games.Where(g => g.State == CacheState.NeedsCompilation && g.NeedsRecordingFirst).ToList();
        var uncompiled = games
            .Where(g => (g.State != CacheState.Cached || g.IsStoppedPartial || g.NewRecordedPsos > 0) && !g.NeedsRecordingFirst)
            .ToList();

        if (needsRec.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Skipping {needsRec.Count} game(s) that require ● Record + ~5 min gameplay first: {string.Join(", ", needsRec.Select(g => g.Name))}\n");
            Console.ResetColor();
        }

        if (uncompiled.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("All compilable games are already cached and up to date!");
            Console.ResetColor();
            return 0;
        }

        Console.WriteLine($"Starting batch compilation for {uncompiled.Count} games...\n");
        foreach (var game in uncompiled)
        {
            await CompileGameAsync(manager, backend, game.Id);
        }

        return 0;
    }

    static async Task<int> ClearGameCacheAsync(GameManager manager, IDriverBackend backend, string targetQuery)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        var (bytes, files, cachePath) = await backend.GetGameCacheStatsAsync(game.Id, game.Source, game.PrefixPath, game.InstallPath);
        var (exeVkd3dBytes, exeVkd3dCount) = ProtonRunner.GetGameWorkingDirVkd3dCacheStats(game);
        long totalBytes = bytes + exeVkd3dBytes;

        Console.WriteLine($"Target game:         {game.Name} ({game.SourceLabel}, ID: {game.Id})");
        Console.WriteLine($"Cache location:      {(string.IsNullOrEmpty(cachePath) ? "N/A" : cachePath)}");
        Console.WriteLine($"Current cache size:  {FormatBytes(totalBytes)} ({files + exeVkd3dCount:N0} files)");
        Console.WriteLine("Gameplay recording:  Preserved (use './run-cli.sh reset <id|name>' for a full clean start)");

        if (totalBytes == 0 && game.State == CacheState.NeedsCompilation && !game.IsStoppedPartial && string.IsNullOrEmpty(game.CompileNote))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Shader cache is already 0 B (empty). Nothing to clean.");
            Console.ResetColor();
            return 0;
        }

        Console.Write($"\nAre you sure you want to delete compiled shader cache for '{game.Name}' (keeping recording)? (y/N): ");
        string? confirm = Console.ReadLine();
        if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
        {
            Console.WriteLine("Operation cancelled.");
            return 0;
        }

        Console.WriteLine("Deleting compiled shader cache...");
        await backend.ClearGameCacheAsync(game.Id, game.Source, game.PrefixPath, installPath: game.InstallPath);
        ProtonRunner.RemoveGameWorkingDirVkd3dCaches(game);

        // Verify on disk
        var (afterBytes, _, _) = await backend.GetGameCacheStatsAsync(game.Id, game.Source, game.PrefixPath, game.InstallPath);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: Compiled shader cache for '{game.Name}' has been deleted (gameplay recording preserved)!");
        Console.WriteLine($"Space freed: {FormatBytes(totalBytes)}");
        Console.WriteLine($"New state:   NeedsCompilation ({FormatBytes(afterBytes)})");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> ClearAllCachesAsync(GameManager manager, IDriverBackend backend)
    {
        var info = await backend.GetDriverInfoAsync();
        var games = await manager.ScanAllGamesAsync(backend, preloadedDriverInfo: info);
        long dedupTotal = ProtonRunner.ComputeTotalGpuCacheBytes(info, games);
        Console.WriteLine($"Total cache detected on disk: {FormatBytes(dedupTotal)}");
        Console.WriteLine($"  - Global Driver Cache:      {FormatBytes(info.CacheSizeBytes)} ({info.ShaderCachePath})");
        if (info.SteamShaderCacheSizeBytes > 0)
        {
            Console.WriteLine($"  - Steam Game Shader Caches: {FormatBytes(info.SteamShaderCacheSizeBytes)}");
        }
        Console.WriteLine("  - Gameplay Recordings:      Preserved");

        Console.Write("\nAre you sure you want to purge ALL GPU driver and game shader caches (recordings are kept)? (y/N): ");
        string? confirm = Console.ReadLine();
        if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
        {
            Console.WriteLine("Operation cancelled.");
            return 0;
        }

        Console.WriteLine("Purging all driver and game shader caches from disk...");
        foreach (var g in games)
        {
            if (g.Source != GameSource.Steam)
            {
                try { await backend.ClearGameCacheAsync(g.Id, g.Source, g.PrefixPath, installPath: g.InstallPath); } catch { }
            }
            ProtonRunner.RemoveGameWorkingDirVkd3dCaches(g);
        }
        await backend.ClearAllCachesAsync();

        var afterInfo = await backend.GetDriverInfoAsync();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: All compiled shader caches purged from disk (gameplay recordings preserved)!");
        Console.WriteLine($"Remaining cache size: {FormatBytes(afterInfo.TotalCacheSizeBytes)}");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> ResetGameCommandAsync(GameManager manager, IDriverBackend backend, string targetQuery, bool autoYes)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        if (ProtonRunner.IsGameRunning(game))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: '{game.Name}' is currently running. Close the game before resetting its Shaderless data.");
            Console.ResetColor();
            return 1;
        }

        var inspection = await GameDataCleaner.InspectResetGameAsync(game, backend);
        Console.WriteLine($"Reset Game (Clean Start): {game.Name} ({game.SourceLabel}, ID: {game.Id})");
        Console.WriteLine($"  Compiled shader cache: {FormatBytes(inspection.CompiledCacheBytes)}");
        Console.WriteLine($"  Gameplay recording:    {FormatBytes(inspection.RecordingBytes)} ({inspection.RecordedPsos:N0} recorded PSOs)");
        Console.WriteLine($"  Working plan/temp dir: {FormatBytes(inspection.WorkDirBytes)}");
        Console.WriteLine($"  Metadata & notes:      {FormatBytes(inspection.MetadataBytes)}");
        Console.WriteLine($"  Recorder status:       Kept as {(inspection.RecorderArmed ? "Armed (d3d12.dll stays installed)" : "Off")}");
        Console.WriteLine($"  Total to reclaim:      {FormatBytes(inspection.TotalBytes)}");

        if (!autoYes)
        {
            Console.Write($"\nReset all Shaderless data for '{game.Name}' (cache + recording + work plan)? (y/N): ");
            string? confirm = Console.ReadLine();
            if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
            {
                Console.WriteLine("Operation cancelled.");
                return 0;
            }
        }

        Console.WriteLine("Resetting game data...");
        var cleared = await GameDataCleaner.ResetGameAsync(game, backend);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: '{game.Name}' reset cleanly (reclaimed {FormatBytes(cleared.TotalBytes)}).");
        Console.WriteLine($"Recorder remains {(cleared.RecorderArmed ? "Armed" : "Off")}.");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> CleanupUninstalledCommandAsync(GameManager manager, IDriverBackend backend, string[] subArgs)
    {
        bool dryRun = subArgs.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase) || a.Equals("-n", StringComparison.OrdinalIgnoreCase));
        bool autoYes = subArgs.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase) || a.Equals("-y", StringComparison.OrdinalIgnoreCase));
        bool includeCompatData = subArgs.Any(a => a.Equals("--include-compatdata", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine("Scanning installed libraries and orphaned uninstalled game directories...");
        var games = await manager.ScanAllGamesAsync(backend);
        var plan = await GameDataCleaner.ScanOrphanedGamesAsync(games, includeCompatData: includeCompatData);

        if (plan.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\nNo uninstalled game shader caches or Shaderless leftovers found (0 B reclaimable).\n");
            Console.ResetColor();
            return 0;
        }

        Console.WriteLine($"\nFound {plan.Count} uninstalled game {(plan.Count == 1 ? "entry" : "entries")} ({FormatBytes(plan.TotalBytes)} reclaimable):\n");
        if (includeCompatData)
        {
            Console.WriteLine(string.Format("{0,-28} {1,-10} {2,12} {3,12} {4,12} {5,12} {6,12}",
                "Game", "Source", "ShaderCache", "GameFolder", "Shaderless", "Compatdata", "Total"));
            Console.WriteLine(new string('-', 104));
        }
        else
        {
            Console.WriteLine(string.Format("{0,-30} {1,-10} {2,12} {3,12} {4,12} {5,12}",
                "Game", "Source", "ShaderCache", "GameFolder", "Shaderless", "Total"));
            Console.WriteLine(new string('-', 94));
        }

        foreach (var e in plan.Entries)
        {
            long total = e.TotalBytes(includeCompatData);
            if (includeCompatData)
            {
                Console.WriteLine(string.Format("{0,-28} {1,-10} {2,12} {3,12} {4,12} {5,12} {6,12}",
                    Truncate(e.DisplayName, 27),
                    Truncate(e.SourceLabel, 9),
                    e.ShaderCacheBytes > 0 ? FormatBytes(e.ShaderCacheBytes) : "-",
                    e.GameFolderResidueBytes > 0 ? FormatBytes(e.GameFolderResidueBytes) : "-",
                    e.ShaderlessDataBytes > 0 ? FormatBytes(e.ShaderlessDataBytes) : "-",
                    e.CompatDataBytes > 0 ? FormatBytes(e.CompatDataBytes) : "-",
                    FormatBytes(total)));
            }
            else
            {
                Console.WriteLine(string.Format("{0,-30} {1,-10} {2,12} {3,12} {4,12} {5,12}",
                    Truncate(e.DisplayName, 29),
                    Truncate(e.SourceLabel, 9),
                    e.ShaderCacheBytes > 0 ? FormatBytes(e.ShaderCacheBytes) : "-",
                    e.GameFolderResidueBytes > 0 ? FormatBytes(e.GameFolderResidueBytes) : "-",
                    e.ShaderlessDataBytes > 0 ? FormatBytes(e.ShaderlessDataBytes) : "-",
                    FormatBytes(total)));
            }
        }

        Console.WriteLine();
        if (!includeCompatData)
        {
            long skippedCompat = plan.Entries.Sum(e => e.CompatDataBytes);
            if (skippedCompat > 0)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"Note: {FormatBytes(skippedCompat)} of orphaned Steam compatdata prefixes are excluded by default to protect local save files.");
                Console.WriteLine("      Pass '--include-compatdata' only if you are certain no local saves remain there.");
                Console.ResetColor();
            }
        }

        if (dryRun)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"Dry run complete — no files were deleted. Total reclaimable: {FormatBytes(plan.TotalBytes)}.");
            Console.WriteLine("Run './run-cli.sh cleanup' (or Settings -> Clean Up in the GUI) to delete these leftovers.\n");
            Console.ResetColor();
            return 0;
        }

        if (includeCompatData)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("WARNING: --include-compatdata is enabled. Orphaned Steam Wine/Proton prefixes may contain non-cloud local save files!");
            Console.ResetColor();
        }

        if (!autoYes)
        {
            Console.Write($"Delete uninstalled game leftovers ({plan.Count} entries, {FormatBytes(plan.TotalBytes)})? (y/N): ");
            string? confirm = Console.ReadLine();
            if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
            {
                Console.WriteLine("Operation cancelled.");
                return 0;
            }
        }

        Console.WriteLine("Cleaning uninstalled game leftovers...");
        var (cleaned, freed) = await GameDataCleaner.CleanOrphanedGamesAsync(plan, includeCompatData: includeCompatData);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: Cleaned {cleaned} uninstalled game {(cleaned == 1 ? "entry" : "entries")} and reclaimed {FormatBytes(freed)}.\n");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> ClearCacheInteractiveAsync(GameManager manager, IDriverBackend backend)
    {
        Console.WriteLine("Select cache purge option:");
        Console.WriteLine("  1) Clear ALL GPU driver and game shader caches (keeps recordings)");
        Console.WriteLine("  2) Clear shader cache for a specific game (keeps recording)");
        Console.WriteLine("  3) Clear only global driver cache");
        Console.WriteLine("  q) Cancel");
        Console.Write("\nEnter choice (1-3, q): ");
        string? choice = Console.ReadLine()?.Trim();

        switch (choice)
        {
            case "1":
                return await ClearAllCachesAsync(manager, backend);
            case "2":
                Console.Write("Enter game name or App ID: ");
                string? query = Console.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(query))
                {
                    Console.WriteLine("No game specified. Cancelled.");
                    return 0;
                }
                return await ClearGameCacheAsync(manager, backend, query);
            case "3":
                Console.WriteLine("Purging global driver cache...");
                await backend.ClearCacheAsync();
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("Global driver cache cleared.");
                Console.ResetColor();
                return 0;
            default:
                Console.WriteLine("Cancelled.");
                return 0;
        }
    }

    static void RenderProgressBar(double percentage, int current, int total, string action)
    {
        int barWidth = 30;
        int filled = (int)Math.Round((percentage / 100.0) * barWidth);
        string bar = new string('█', Math.Min(barWidth, filled)) + new string('░', Math.Max(0, barWidth - filled));

        Console.Write($"\r[{bar}] {percentage,5:F1}% ({current}/{total}) — {Truncate(action, 45)}");
    }

    static string FormatBytes(long bytes)
    {
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double d = bytes;
        while (d >= 1024 && i < suffixes.Length - 1)
        {
            d /= 1024;
            i++;
        }
        return $"{d:0.##} {suffixes[i]}";
    }

    static int ShowCrashLog()
    {
        var status = Shaderless.Core.CrashLogger.GetStatus();
        Console.WriteLine($"Data / Logs Directory: {status.DataDir}");
        Console.WriteLine($"Crash Log File:        {status.CrashLogPath}");
        if (!status.Exists)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\nNo crashes recorded (crash.log does not exist).");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"Size: {FormatBytes(status.SizeBytes)} • Last modified: {status.LastModifiedUtc:u}\n");
        Console.ResetColor();

        string? tail = Shaderless.Core.CrashLogger.ReadRecentTail();
        if (!string.IsNullOrEmpty(tail))
        {
            Console.WriteLine(tail);
        }
        return 0;
    }

    static string Truncate(string val, int maxLen)
    {
        if (string.IsNullOrEmpty(val)) return string.Empty;
        return val.Length <= maxLen ? val : val.Substring(0, maxLen - 3) + "...";
    }
}
