using CUE4Parse.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shaderless.Core.Codecs;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using System.IO.Compression;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;

namespace Shaderless.Tests;

[TestClass]
public class ComprehensiveCoreTests
{
    private string? _testDataDir;

    [TestInitialize]
    public void InitTestDataDir()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "shaderless-comp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);
        Shaderless.Core.AppPaths.TestDataDirOverride = _testDataDir;
    }

    [TestCleanup]
    public void CleanupTestDataDir()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        if (!string.IsNullOrEmpty(_testDataDir) && Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
        _testDataDir = null;
    }

    [TestMethod]
    public async Task Test_DriverDetector_DetectsHardware()
    {
        var backend = await DriverDetector.DetectActiveBackendAsync();
        Assert.IsNotNull(backend, "Driver backend must not be null.");

        var info = await backend.GetDriverInfoAsync();
        Assert.IsNotNull(info, "DriverInfo must not be null.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(info.DeviceName), "DeviceName must not be empty.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(info.DriverVersion), "DriverVersion must not be empty.");
        Assert.IsTrue(Directory.Exists(info.ShaderCachePath), $"Shader cache directory should exist at: {info.ShaderCachePath}");
        Assert.IsTrue(info.CachedFilesCount >= 0, "Cached file count must be non-negative.");

        var envs = backend.GetRecommendedEnvironmentVariables();
        Assert.IsTrue(envs.Contains("SHADER_DISK_CACHE") || envs.Contains("MESA"), "Recommended environment variables must be populated.");
    }

    [TestMethod]
    public async Task Test_GameDiscovery_SteamSource()
    {
        var source = new SteamLinuxSource();
        var games = await source.DiscoverGamesAsync();

        Assert.IsNotNull(games);
        Assert.IsTrue(games.Count > 0, "Steam should discover installed games on this machine.");

        foreach (var game in games)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(game.Id), "Game Id must not be empty.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(game.Name), "Game Name must not be empty.");
            Assert.IsTrue(Directory.Exists(game.InstallPath), $"InstallPath must exist: {game.InstallPath}");
            Assert.AreEqual(GameSource.Steam, game.Source);
        }
    }

    [TestMethod]
    public async Task Test_GameDiscovery_HeroicSource()
    {
        var source = new HeroicLinuxSource();
        var games = await source.DiscoverGamesAsync();

        Assert.IsNotNull(games);
        if (games.Count == 0)
        {
            Assert.Inconclusive("No Heroic games are currently installed on this host.");
            return;
        }
        foreach (var g in games)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(g.Name), "Heroic game Name must not be empty.");
            Assert.IsTrue(Directory.Exists(g.InstallPath), $"Install path for {g.Name} must exist.");
        }
    }

    [TestMethod]
    public async Task Test_GameDiscovery_LutrisSource_DoesNotCrash()
    {
        var source = new LutrisLinuxSource();
        var games = await source.DiscoverGamesAsync();
        Assert.IsNotNull(games);
    }

    [TestMethod]
    public async Task Test_GameManager_StrictPhysicalDiskTruth()
    {
        var backend = await DriverDetector.DetectActiveBackendAsync();
        var manager = new GameManager();
        var games = await manager.ScanAllGamesAsync(backend);

        Assert.IsNotNull(games);
        Assert.IsTrue(games.Count > 0, $"Expected installed games on host, found {games.Count}");

        foreach (var g in games)
        {
            if (g.CacheSizeBytes > 0 && ProtonRunner.HasShaderlessCompiledArtifacts(g))
            {
                Assert.IsTrue(
                    g.State == CacheState.Cached || g.State == CacheState.Outdated,
                    $"Game {g.Name} with {g.CacheSizeBytes} bytes and Shaderless artifacts must be Cached or Outdated.");
            }
            else
            {
                Assert.AreEqual(
                    CacheState.NeedsCompilation,
                    g.State,
                    $"Game {g.Name} without Shaderless compilation artifacts (or 0 bytes) must be NeedsCompilation.");
            }
        }
    }

    [TestMethod]
    public void Test_GameEngineDetector_EdgeCases()
    {
        // Nonexistent path
        var (eng1, count1) = GameEngineDetector.Detect("/nonexistent/path/123");
        Assert.AreEqual(GameEngine.Unknown, eng1);
        Assert.AreEqual(0, count1);

        // Null/empty path for executable
        var exe = GameEngineDetector.FindExecutable("/nonexistent/path/123");
        Assert.IsNull(exe);

        // Real Cyberpunk directory test
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string cpPath = Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "Cyberpunk 2077");
        if (File.Exists(Path.Combine(cpPath, "bin", "x64", "Cyberpunk2077.exe")))
        {
            var (cpEng, cpCount) = GameEngineDetector.Detect(cpPath);
            Assert.AreEqual(GameEngine.RedEngine, cpEng);
            Assert.IsTrue(cpCount > 5000);
        }
    }

    [TestMethod]
    public async Task Test_ShaderCompilerCoordinator_RunsEndToEnd()
    {
        string tempDataDir = Path.Combine(Path.GetTempPath(), "shaderless_e2e_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataDir);
        Shaderless.Core.AppPaths.TestDataDirOverride = tempDataDir;

        try
        {
            var manager = new GameManager();
            var backend = await DriverDetector.DetectActiveBackendAsync();
            var liveDriverInfo = await backend.GetDriverInfoAsync();
            if (liveDriverInfo.RebootRequired)
            {
                Assert.Inconclusive($"[E2E] Skipping live Proton warmer run (host GPU driver pending reboot: {liveDriverInfo.RebootReason}).");
                return;
            }
            var coordinator = new ShaderCompilerCoordinator(manager, backend);

            string workDir = Path.Combine(Shaderless.Core.AppPaths.DataDir, "work", "test_verification_game");
            Directory.CreateDirectory(workDir);
            string recDb = Path.Combine(workDir, "shaderless.db");
            await File.WriteAllBytesAsync(recDb, new byte[] { (byte)'S', (byte)'C', (byte)'S', (byte)'K', 2, 0, 0, 0 });

            string testPrefix = Path.Combine(tempDataDir, "pfx");
            Directory.CreateDirectory(testPrefix);

            var testGame = new GameInfo(
                Id: "test_verification_game",
                Name: "Test Verification Game",
                Source: GameSource.Manual,
                InstallPath: "/tmp",
                ExecutablePath: "/bin/sh",
                PrefixPath: testPrefix,
                BannerPath: null,
                Engine: GameEngine.DirectX12,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 100,
                CompiledShadersCount: 0,
                LastCompiledAt: null
            );

            var progressSteps = new List<CompilationProgress>();
            await foreach (var step in coordinator.CompileGameShadersAsync(testGame))
            {
                progressSteps.Add(step);
                Assert.IsFalse(step.Failed, $"Step failed with: {step.ErrorMessage}");
            }

            Assert.IsTrue(progressSteps.Count > 0, "Coordinator must emit progress steps.");
            var last = progressSteps.Last();
            Assert.IsTrue(last.IsComplete, "Final progress step must be marked complete.");
            Assert.AreEqual(100.0, last.Percentage, "Final percentage must be 100%.");
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = null;
            try { if (Directory.Exists(tempDataDir)) Directory.Delete(tempDataDir, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_FossilizeLocator_FindsReplayer()
    {
        string? path = FossilizeLocator.FindFossilizeReplay();
        Assert.IsNotNull(path, "fossilize_replay must be found on this system.");
        Assert.IsTrue(File.Exists(path), $"Path reported by locator must exist: {path}");
    }

    [TestMethod]
    public async Task Test_DriverBackend_ClearGameCache_RemovesTargetCache()
    {
        var backend = await DriverDetector.DetectActiveBackendAsync();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string fakeAppId = "9999999";
        string fakeCacheDir = Path.Combine(home, ".local", "share", "Steam", "steamapps", "shadercache", fakeAppId, "nvidiav1");
        Directory.CreateDirectory(fakeCacheDir);
        string fakeFile = Path.Combine(fakeCacheDir, "test_shader.bin");
        await File.WriteAllBytesAsync(fakeFile, new byte[1024 * 64]);

        try
        {
            // Verify stats before
            var (bytesBefore, filesBefore, _) = await backend.GetGameCacheStatsAsync(fakeAppId, GameSource.Steam);
            Assert.AreEqual(64 * 1024, bytesBefore);
            Assert.AreEqual(1, filesBefore);

            // Clear cache
            await backend.ClearGameCacheAsync(fakeAppId, GameSource.Steam);

            // Verify stats after
            var (bytesAfter, filesAfter, _) = await backend.GetGameCacheStatsAsync(fakeAppId, GameSource.Steam);
            Assert.AreEqual(0L, bytesAfter);
            Assert.AreEqual(0, filesAfter);
        }
        finally
        {
            string rootAppDir = Path.Combine(home, ".local", "share", "Steam", "steamapps", "shadercache", fakeAppId);
            if (Directory.Exists(rootAppDir))
            {
                try { Directory.Delete(rootAppDir, true); } catch { }
            }
        }
    }

    [TestMethod]
    public void Test_UnrealReader_DetectDawnwalker()
    {
        string dawnwalkerDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "Steam", "steamapps", "common", "The Blood of Dawnwalker");
        string exePath = Path.Combine(dawnwalkerDir, "Dawnwalker", "Binaries", "Win64", "Dawnwalker.exe");
        if (!File.Exists(exePath)) return;

        var game = new Shaderless.Engine.Game("3751260", "The Blood of Dawnwalker", Shaderless.Engine.Store.Steam, dawnwalkerDir, exePath);

        var reader = new Shaderless.Engine.Unreal.UnrealReader(_testDataDir);
        var engine = reader.Detect(game, out string notes);

        Assert.IsNotNull(engine, $"UnrealReader should detect Dawnwalker! Notes: {notes}");
        Console.WriteLine($"Dawnwalker Detected: Family={engine.Family}, Version={engine.Version}, Fork={engine.Fork}, Api={engine.GraphicsApi}, Notes={notes}");
    }

    [TestMethod]
    public void Test_Dawnwalker_FullPipeline_PlanAndMaterialize()
    {
        string dawnwalkerDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "Steam", "steamapps", "common", "The Blood of Dawnwalker");
        string exePath = Path.Combine(dawnwalkerDir, "Dawnwalker", "Binaries", "Win64", "Dawnwalker.exe");
        if (!File.Exists(exePath)) return;

        var game = new Shaderless.Engine.Game("3751260", "The Blood of Dawnwalker", Shaderless.Engine.Store.Steam, dawnwalkerDir, exePath);

        var reader = new Shaderless.Engine.Unreal.UnrealReader(_testDataDir);
        var engine = reader.Detect(game, out string notes);
        Assert.IsNotNull(engine);

        var progress = new Progress<string>(s => Console.WriteLine($"[Index] {s}"));
        var index = reader.Index(game, engine, progress, CancellationToken.None);
        Console.WriteLine($"[Index] Done. Unique shaders: {index.Shaders.Count}, Shader maps: {index.Maps.Count}");

        var caps = new Shaderless.Engine.VendorCaps(
            "nvidia-1",
            CacheKeyedByExeName: true,
            StateIndependentCache: true,
            CacheSizeConfigurable: true,
            PerStageCache: true,
            RtCacheGranularity: Shaderless.Engine.RtCacheGranularity.Collection,
            PackageKeyed: true);
        string workDir = Path.Combine(Path.GetTempPath(), "shaderless_dawnwalker_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string genDb = Path.Combine(workDir, "shaderless_gen.db");

        try
        {
            var planner = new Shaderless.Engine.Planning.Planner();
            var plan = planner.Build(game, engine, index, null, caps, workDir, progress, CancellationToken.None);
            Console.WriteLine($"[Plan] Done. Plan file: {plan.FilePath}, Generated PSOs (PerStageCache=true): {plan.Stats.Generated}, RootSigs: {plan.Stats.RootSignatures}");

            planner.Materialize(plan, game, engine, reader, null, workDir, CancellationToken.None);
            Assert.IsTrue(File.Exists(genDb), "shaderless_gen.db must be generated by Materialize!");
            var fi = new FileInfo(genDb);
            Console.WriteLine($"[Materialize] Done. shaderless_gen.db size: {fi.Length:N0} bytes");
            Assert.IsTrue(fi.Length > 0, "shaderless_gen.db must not be empty!");
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_ProtonRunner_FinalizeDriverCaches_PromotesReadOnlyBuckets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_test_cache_" + Guid.NewGuid().ToString("N"));
        string vkd3dDir = Path.Combine(tempRoot, "VKD3D_shader_cache");
        string glCacheDir = Path.Combine(tempRoot, "nvidiav1", "GLCache");
        string leafDir = Path.Combine(glCacheDir, "ee579c6f9b8441af518e5e98be76e16b", "ca212eac8b1e670f");
        Directory.CreateDirectory(vkd3dDir);
        Directory.CreateDirectory(leafDir);

        try
        {
            // Simulate explorer.exe 32-byte stub in bucket 0, warmer 1MB cache in bucket 1, and game 256KB cache in bucket 2
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache0.bin"), new byte[32]);
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache0.toc"), new byte[32]);
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache1.bin"), new byte[1024 * 1024]);
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache1.toc"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache2.bin"), new byte[256 * 1024]);
            File.WriteAllBytes(Path.Combine(leafDir, "steamapp_shader_cache2.toc"), new byte[1024]);

            File.WriteAllBytes(Path.Combine(vkd3dDir, "vkd3d-proton.game.exe.cache.write"), new byte[8192]);

            ProtonRunner.FinalizeDriverCaches(tempRoot, vkd3dDir, glCacheDir);

            Assert.IsFalse(File.Exists(Path.Combine(leafDir, "steamapp_shader_cache0.bin")), "32-byte stub bucket 0 should be deleted");
            Assert.IsTrue(File.Exists(Path.Combine(leafDir, "steamapp_merged_shader_cache.bin")), "Largest bucket should be promoted to steamapp_merged_shader_cache.bin");
            Assert.AreEqual(1024 * 1024, new FileInfo(Path.Combine(leafDir, "steamapp_merged_shader_cache.bin")).Length);
            Assert.IsTrue(File.Exists(Path.Combine(leafDir, "steam_shader_cache.bin")), "Second bucket should be promoted to steam_shader_cache.bin");
            Assert.AreEqual(256 * 1024, new FileInfo(Path.Combine(leafDir, "steam_shader_cache.bin")).Length);
            Assert.IsTrue(File.Exists(Path.Combine(vkd3dDir, "vkd3d-proton.game.exe.cache")), "VKD3D .cache.write should be promoted to .cache");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_Sfi0_HeapIndexing_And_RootSig_Uncovered()
    {
        static byte[] BuildDxilContainer(ulong sfiFlags)
        {
            // Header (32 bytes) + 2 chunk offsets (8 bytes) + DXIL chunk (8+4=12 bytes) + SFI0 chunk (8+8=16 bytes) = 68 bytes
            var buf = new byte[68];
            "DXBC"u8.CopyTo(buf.AsSpan(0, 4));
            BitConverter.TryWriteBytes(buf.AsSpan(20, 4), 1u);   // version = 1
            BitConverter.TryWriteBytes(buf.AsSpan(24, 4), 68u);  // total size
            BitConverter.TryWriteBytes(buf.AsSpan(28, 4), 2u);   // chunk count = 2
            BitConverter.TryWriteBytes(buf.AsSpan(32, 4), 40u);  // chunk 0 offset (DXIL)
            BitConverter.TryWriteBytes(buf.AsSpan(36, 4), 52u);  // chunk 1 offset (SFI0)

            "DXIL"u8.CopyTo(buf.AsSpan(40, 4));
            BitConverter.TryWriteBytes(buf.AsSpan(44, 4), 4u);
            BitConverter.TryWriteBytes(buf.AsSpan(48, 4), 0x00000066u); // kind 0 (Pixel), SM 6.6

            "SFI0"u8.CopyTo(buf.AsSpan(52, 4));
            BitConverter.TryWriteBytes(buf.AsSpan(56, 4), 8u);
            BitConverter.TryWriteBytes(buf.AsSpan(60, 8), sfiFlags);
            return buf;
        }

        var plainShader = Shaderless.Engine.Unreal.ShaderContainer.Parse(
            BuildDxilContainer(0),
            "0000000000000000000000000000000000000001",
            new Shaderless.Engine.ResourceCounts(0, 0, 0, 0));
        Assert.IsNotNull(plainShader);
        Assert.IsFalse(plainShader.ResourceHeapIndexing);
        Assert.IsFalse(plainShader.SamplerHeapIndexing);

        var resHeapShader = Shaderless.Engine.Unreal.ShaderContainer.Parse(
            BuildDxilContainer(0x02000000UL),
            "0000000000000000000000000000000000000002",
            new Shaderless.Engine.ResourceCounts(0, 0, 0, 0));
        Assert.IsNotNull(resHeapShader);
        Assert.IsTrue(resHeapShader.ResourceHeapIndexing);
        Assert.IsFalse(resHeapShader.SamplerHeapIndexing);

        var sampHeapShader = Shaderless.Engine.Unreal.ShaderContainer.Parse(
            BuildDxilContainer(0x04000000UL),
            "0000000000000000000000000000000000000003",
            new Shaderless.Engine.ResourceCounts(0, 0, 0, 0));
        Assert.IsNotNull(sampHeapShader);
        Assert.IsFalse(sampHeapShader.ResourceHeapIndexing);
        Assert.IsTrue(sampHeapShader.SamplerHeapIndexing);

        var nonBindlessRs = new Shaderless.Engine.Planning.RootSig.Ranges(0x3eu, []);
        var resBindlessRs = new Shaderless.Engine.Planning.RootSig.Ranges(0x43eu, []);
        var sampBindlessRs = new Shaderless.Engine.Planning.RootSig.Ranges(0x83eu, []);

        Assert.IsNull(Shaderless.Engine.Planning.RootSig.Uncovered(nonBindlessRs, Shaderless.Engine.Stage.Pixel, plainShader));
        Assert.AreEqual("Pixel resource heap indexing",
            Shaderless.Engine.Planning.RootSig.Uncovered(nonBindlessRs, Shaderless.Engine.Stage.Pixel, resHeapShader));
        Assert.IsNull(Shaderless.Engine.Planning.RootSig.Uncovered(resBindlessRs, Shaderless.Engine.Stage.Pixel, resHeapShader));

        Assert.AreEqual("Pixel sampler heap indexing",
            Shaderless.Engine.Planning.RootSig.Uncovered(nonBindlessRs, Shaderless.Engine.Stage.Pixel, sampHeapShader));
        Assert.IsNull(Shaderless.Engine.Planning.RootSig.Uncovered(sampBindlessRs, Shaderless.Engine.Stage.Pixel, sampHeapShader));
    }

    [TestMethod]
    public void Test_RecorderCountsCache_HitsAndInvalidatesOnFileChanges()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_counts_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installDir);
        string exePath = Path.Combine(installDir, "FastScanTest.exe");
        File.WriteAllBytes(exePath, new byte[128]);

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var game = new GameInfo(
                Id: "fast_scan_game",
                Name: "Fast Scan Game",
                Source: GameSource.Steam,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: null,
                BannerPath: null,
                Engine: GameEngine.DirectX12,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 1000,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            Assert.AreEqual((0, 0), RecorderManager.GetRecordedAndUnwarmedCounts(game));

            string recPath = RecorderManager.RecordingPath(game.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(recPath)!);
            using (var fs = File.Create(recPath))
            {
                Shaderless.Engine.Planning.PsoDb.Write(fs, 'C', new byte[] { 1, 2, 3, 4 });
                Shaderless.Engine.Planning.PsoDb.Write(fs, 'C', new byte[] { 5, 6, 7, 8 });
            }

            var firstKey = Shaderless.Engine.Planning.PsoDb.Read(recPath).First().Key;
            Assert.AreEqual((2, 0), RecorderManager.GetRecordedAndUnwarmedCounts(game));
            Assert.IsTrue(File.Exists(Path.Combine(dataDir, "recorder-counts.json")));

            // Save 1 warmed key -> cache invalidates and Unwarmed becomes 1
            RecorderManager.SaveWarmedKeys(game, new[] { firstKey }, "615.78.08|proton-test");
            Assert.AreEqual((2, 1), RecorderManager.GetRecordedAndUnwarmedCounts(game));

            // Mutating returned HashSet from LoadWarmedKeys must not corrupt the internal cache
            var loadedWarmed = RecorderManager.LoadWarmedKeys(game.Id);
            Assert.AreEqual(1, loadedWarmed.Count);
            loadedWarmed.Add("ffffffffffffffffffffffffffffffffffffffff");
            Assert.AreEqual(1, RecorderManager.LoadWarmedKeys(game.Id).Count);

            // Adding an inbox shaderless.db record invalidates the stamp and bumps counts to (3, 2)
            string inboxPath = Path.Combine(installDir, "shaderless.db");
            using (var fs = File.Create(inboxPath))
            {
                Shaderless.Engine.Planning.PsoDb.Write(fs, 'C', new byte[] { 9, 10, 11, 12 });
            }
            Assert.AreEqual((3, 2), RecorderManager.GetRecordedAndUnwarmedCounts(game));

            // Clearing warmed keys drops Unwarmed back to 0 while Recorded stays 3
            RecorderManager.ClearWarmedKeys(game.Id, game);
            Assert.AreEqual((3, 0), RecorderManager.GetRecordedAndUnwarmedCounts(game));
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_CaptureRunningExeNames_SnapshotAndWarmerExclusion()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_proc_" + Guid.NewGuid().ToString("N"));
        string procDir = Path.Combine(tempRoot, "proc");
        string gameDir = Path.Combine(tempRoot, "Onimusha");
        Directory.CreateDirectory(procDir);
        Directory.CreateDirectory(gameDir);
        string exePath = Path.Combine(gameDir, "Onimusha.exe");
        File.WriteAllBytes(exePath, new byte[64]);

        try
        {
            Directory.CreateDirectory(Path.Combine(procDir, "1001"));
            File.WriteAllText(Path.Combine(procDir, "1001", "cmdline"), "Z:\\Games\\Onimusha\\Onimusha.exe\0-dx12\0");

            Directory.CreateDirectory(Path.Combine(procDir, "1002"));
            File.WriteAllText(Path.Combine(procDir, "1002", "cmdline"), "/home/user/.local/share/shaderless/work/2638890/shaderless_warm.exe\0");

            Directory.CreateDirectory(Path.Combine(procDir, "1003"));
            File.WriteAllText(Path.Combine(procDir, "1003", "cmdline"), "/usr/bin/bash\0-l\0");

            var snapshot = ProtonRunner.CaptureRunningExeNames(procDir);
            Assert.IsTrue(snapshot.Contains("onimusha.exe"));
            Assert.IsFalse(snapshot.Contains("shaderless_warm.exe"));

            var runningGame = new GameInfo("2638890", "Onimusha", GameSource.Steam, gameDir, exePath, null, null, GameEngine.ReEngine, CacheState.Cached, 7200, 7200, null);
            var idleGame = new GameInfo("999999", "IdleGame", GameSource.Steam, Path.Combine(tempRoot, "Idle"), Path.Combine(tempRoot, "Idle", "Idle.exe"), null, null, GameEngine.Unity, CacheState.NeedsCompilation, 4500, 0, null);

            Assert.IsTrue(ProtonRunner.IsGameRunning(runningGame, snapshot, procDir));
            Assert.IsFalse(ProtonRunner.IsGameRunning(idleGame, snapshot, procDir));
            Assert.IsFalse(ProtonRunner.IsGameRunning(runningGame, new HashSet<string>(StringComparer.OrdinalIgnoreCase), procDir));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_GameEngineDetector_FastUnityAndBoundedUnrealDetection()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_det_" + Guid.NewGuid().ToString("N"));
        try
        {
            string unityDir = Path.Combine(tempRoot, "UnityGame");
            Directory.CreateDirectory(Path.Combine(unityDir, "UnityGame_Data", "StreamingAssets"));
            string unityExe = Path.Combine(unityDir, "UnityGame.exe");
            File.WriteAllBytes(unityExe, new byte[128]);
            File.WriteAllBytes(Path.Combine(unityDir, "UnityPlayer.dll"), new byte[64]);

            Assert.AreEqual(GameEngine.Unity, GameEngineDetector.Detect(unityDir).Engine);
            Assert.AreEqual(unityExe, GameEngineDetector.FindExecutable(unityDir));

            string ue5Dir = Path.Combine(tempRoot, "UE5Game");
            Directory.CreateDirectory(Path.Combine(ue5Dir, "Engine", "Binaries"));
            string paksDir = Path.Combine(ue5Dir, "Project", "Content", "Paks");
            Directory.CreateDirectory(paksDir);
            File.WriteAllBytes(Path.Combine(paksDir, "pakchunk0-Windows.ucas"), new byte[64]);

            Assert.AreEqual(GameEngine.UnrealEngine5, GameEngineDetector.Detect(ue5Dir).Engine);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static (string BlobHex, byte[] RawBytes, Shaderless.Engine.Planning.PsoDb.Rec BlobRec) MakeTestShaderBlob(byte seed)
    {
        byte[] raw = new byte[64];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(seed * 31 + i * 17 + 3);
        byte[] sha = System.Security.Cryptography.SHA1.HashData(raw);
        string hex = Shaderless.Engine.Planning.PsoDb.Hex(sha);
        byte[] payload = new byte[20 + raw.Length];
        sha.CopyTo(payload, 0);
        raw.CopyTo(payload, 20);
        return (hex, raw, new Shaderless.Engine.Planning.PsoDb.Rec('B', payload));
    }

    private static Shaderless.Engine.Planning.PsoDb.Rec MakeTestComputePso(string rsHex, string csHex, uint flags = 0)
    {
        byte[] payload = new byte[48];
        Convert.FromHexString(rsHex).CopyTo(payload, 0);
        Convert.FromHexString(csHex).CopyTo(payload, 20);
        BitConverter.TryWriteBytes(payload.AsSpan(44, 4), flags);
        return new Shaderless.Engine.Planning.PsoDb.Rec('C', payload);
    }

    [TestMethod]
    public void Test_MergeWarmedSnapshots_MatchesCombinedRecordingsWarmedByteForByte()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_merge_warm_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installDir);
        string exePath = Path.Combine(installDir, "Game.exe");
        File.WriteAllBytes(exePath, new byte[64]);

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var (rsHex, _, rsBlob) = MakeTestShaderBlob(1);
            var (cs1Hex, _, cs1Blob) = MakeTestShaderBlob(2);
            var (cs2Hex, _, cs2Blob) = MakeTestShaderBlob(3);
            var (cs3Hex, _, cs3Blob) = MakeTestShaderBlob(4);
            var (cs4Hex, _, cs4Blob) = MakeTestShaderBlob(5);

            var pso1 = MakeTestComputePso(rsHex, cs1Hex);
            var pso2 = MakeTestComputePso(rsHex, cs2Hex);
            var pso3 = MakeTestComputePso(rsHex, cs3Hex);
            var pso4 = MakeTestComputePso(rsHex, cs4Hex);

            string db1 = Path.Combine(tempRoot, "db1.db");
            string db2 = Path.Combine(tempRoot, "db2.db");
            string dbCombined = Path.Combine(tempRoot, "combined.db");

            using (var fs = File.Create(db1))
            {
                foreach (var b in new[] { rsBlob, cs1Blob, cs2Blob, cs3Blob })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, 'B', b.Payload);
                foreach (var p in new[] { pso1, pso2, pso3 })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, p.Tag, p.Payload);
            }

            // db2 overlaps on pso2 and adds pso4
            using (var fs = File.Create(db2))
            {
                foreach (var b in new[] { rsBlob, cs2Blob, cs4Blob })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, 'B', b.Payload);
                foreach (var p in new[] { pso2, pso4 })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, p.Tag, p.Payload);
            }

            using (var fs = File.Create(dbCombined))
            {
                foreach (var b in new[] { rsBlob, cs1Blob, cs2Blob, cs3Blob, cs4Blob })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, 'B', b.Payload);
                foreach (var p in new[] { pso1, pso2, pso3, pso4 })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, p.Tag, p.Payload);
            }

            byte[] snap1 = Shaderless.Engine.App.Recordings.Warmed([db1], []);
            byte[] snap2 = Shaderless.Engine.App.Recordings.Warmed([db2], []);
            byte[] expected = Shaderless.Engine.App.Recordings.Warmed([dbCombined], []);

            byte[] merged = RecorderManager.MergeWarmedSnapshots(snap1, snap2);
            CollectionAssert.AreEqual(expected, merged, "Merged SCSKWRM1 snapshot must match Recordings.Warmed on combined DBs byte-for-byte.");

            var game = new GameInfo("merge_game", "Merge Game", GameSource.Steam, installDir, exePath, null, null, GameEngine.UnrealEngine5, CacheState.Cached, 100, 100, null);
            RecorderManager.SaveWarmedKeys(game, [pso1.Key, pso2.Key, pso3.Key], "drv1|proton1", prebuiltWarmedSnapshot: snap1);
            RecorderManager.SaveWarmedKeys(game, [pso4.Key], "drv1|proton1", prebuiltWarmedSnapshot: snap2, mergeWithExistingWarmedSnapshot: true);

            var savedKeys = RecorderManager.LoadWarmedKeys(game.Id, "drv1|proton1");
            Assert.HasCount(4, savedKeys);
            byte[] onDiskWarmed = File.ReadAllBytes(Path.Combine(RecorderManager.GameDir(game.Id), Shaderless.Engine.App.Recordings.WarmedFile));
            CollectionAssert.AreEqual(expected, onDiskWarmed);
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_FilterDatabasesToUnwarmed_PrunesUnreferencedBlobsAndKeepsCrossDbTemplates()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_filter_blobs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var (rsSharedHex, _, rsSharedBlob) = MakeTestShaderBlob(10);
            var (csWarmed1Hex, _, csWarmed1Blob) = MakeTestShaderBlob(11);
            var (csWarmed2Hex, _, csWarmed2Blob) = MakeTestShaderBlob(12);
            var (csTemplateHex, _, csTemplateBlob) = MakeTestShaderBlob(13);
            var (csNewItemHex, _, csNewItemBlob) = MakeTestShaderBlob(14);

            var warmedPso1 = MakeTestComputePso(rsSharedHex, csWarmed1Hex);
            var warmedPso2 = MakeTestComputePso(rsSharedHex, csWarmed2Hex);
            var templatePso = MakeTestComputePso(rsSharedHex, csTemplateHex);

            // Build a 'P' plan item in genDb referencing templatePso (in recDb), rsShared (in recDb), and csNewItem (in genDb)
            byte[] planItemPayload = new byte[44 + 24];
            Convert.FromHexString(templatePso.Key).CopyTo(planItemPayload, 0);
            Convert.FromHexString(rsSharedHex).CopyTo(planItemPayload, 20);
            BitConverter.TryWriteBytes(planItemPayload.AsSpan(40, 4), 1u); // 1 stage override
            BitConverter.TryWriteBytes(planItemPayload.AsSpan(44, 4), 6u); // CS stage
            Convert.FromHexString(csNewItemHex).CopyTo(planItemPayload, 48);
            var newPlanItem = new Shaderless.Engine.Planning.PsoDb.Rec('P', planItemPayload);
            var layerRec = new Shaderless.Engine.Planning.PsoDb.Rec('W', new byte[40]);

            string recDb = Path.Combine(tempRoot, "shaderless.db");
            string genDb = Path.Combine(tempRoot, "shaderless_gen.db");

            using (var fs = File.Create(recDb))
            {
                foreach (var b in new[] { rsSharedBlob, csWarmed1Blob, csWarmed2Blob, csTemplateBlob })
                    Shaderless.Engine.Planning.PsoDb.Write(fs, 'B', b.Payload);
                Shaderless.Engine.Planning.PsoDb.Write(fs, warmedPso1.Tag, warmedPso1.Payload);
                Shaderless.Engine.Planning.PsoDb.Write(fs, warmedPso2.Tag, warmedPso2.Payload);
                Shaderless.Engine.Planning.PsoDb.Write(fs, templatePso.Tag, templatePso.Payload);
                Shaderless.Engine.Planning.PsoDb.Write(fs, layerRec.Tag, layerRec.Payload);
            }

            using (var fs = File.Create(genDb))
            {
                Shaderless.Engine.Planning.PsoDb.Write(fs, 'B', csNewItemBlob.Payload);
                Shaderless.Engine.Planning.PsoDb.Write(fs, newPlanItem.Tag, newPlanItem.Payload);
            }

            var warmedSet = new HashSet<string>(StringComparer.Ordinal)
            {
                warmedPso1.Key,
                warmedPso2.Key,
                templatePso.Key
            };

            var (allKeys, keptExec, alreadyWarmed) = RecorderManager.FilterDatabasesToUnwarmed(recDb, genDb, warmedSet);
            Assert.HasCount(4, allKeys);
            Assert.AreEqual(3, alreadyWarmed);
            Assert.AreEqual(2, keptExec, "Expected unwarmed 'P' item + its required 'C' template.");

            var recAfter = Shaderless.Engine.Planning.PsoDb.Read(recDb).ToList();
            var recBlobHashes = recAfter
                .Where(r => r.Tag == 'B')
                .Select(r => Shaderless.Engine.Planning.PsoDb.Hex(r.Payload.AsSpan(0, 20)))
                .ToHashSet(StringComparer.Ordinal);

            Assert.DoesNotContain(csWarmed1Hex, recBlobHashes, "Unreferenced warmed blob 1 must be pruned.");
            Assert.DoesNotContain(csWarmed2Hex, recBlobHashes, "Unreferenced warmed blob 2 must be pruned.");
            Assert.Contains(rsSharedHex, recBlobHashes, "Shared root signature referenced by genDb item must stay.");
            Assert.Contains(csTemplateHex, recBlobHashes, "Template shader blob must stay.");
            Assert.IsTrue(recAfter.Any(r => r.Tag == 'W'), "Layer metadata 'W' record must be preserved.");
            Assert.IsTrue(recAfter.Any(r => r.Tag == 'C' && r.Key == templatePso.Key), "Required template PSO must be preserved.");
            Assert.IsFalse(recAfter.Any(r => r.Tag == 'C' && r.Key == warmedPso1.Key), "Warmed non-template PSO must be removed.");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_MaterializeRecordedPipelines_ExtractsOnlyUnwarmedDeltaAndPrunesBlobs()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_mat_rec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var (rsHex, _, rsBlob) = MakeTestShaderBlob(20);
            var csBlobs = Enumerable.Range(21, 5).Select(i => MakeTestShaderBlob((byte)i)).ToList();
            var psos = csBlobs.Select(b => MakeTestComputePso(rsHex, b.BlobHex)).ToList();

            string storePath = Path.Combine(tempRoot, "recording.db");
            var storeRecs = new List<Shaderless.Engine.Planning.PsoDb.Rec> { rsBlob };
            storeRecs.AddRange(csBlobs.Select(b => b.BlobRec));
            storeRecs.AddRange(psos);
            storeRecs.Add(new Shaderless.Engine.Planning.PsoDb.Rec('W', new byte[40]));
            Shaderless.Engine.Planning.PsoDb.WriteCompact(storePath, storeRecs);

            var scsGame = new Shaderless.Engine.Game("bl4", "Borderlands 4", Shaderless.Engine.Store.Epic, tempRoot, Path.Combine(tempRoot, "Borderlands4.exe"));
            string outDb = Path.Combine(tempRoot, "out", "shaderless.db");

            int readerCalls = 0;
            (Shaderless.Engine.IEngineReader, Shaderless.Engine.EngineInfo?) FailIfCalledReader()
            {
                readerCalls++;
                throw new InvalidOperationException("Archive reader should not be invoked when recording.db already has all blobs!");
            }

            // 1. Fresh Recorded-Only run (0 warmed keys) -> materializes all 5 recorded PSOs
            var fresh = RecorderManager.MaterializeRecordedPipelines(
                storePath,
                scsGame,
                outDb,
                new HashSet<string>(StringComparer.Ordinal),
                FailIfCalledReader);

            Assert.HasCount(5, fresh.AllRecordedKeys);
            Assert.HasCount(5, fresh.NewlyPlannedKeys);
            Assert.AreEqual(5, fresh.KeptExecutableCount);
            Assert.AreEqual(0, fresh.AlreadyWarmedCount);
            Assert.AreEqual(0, readerCalls);
            Assert.IsTrue(File.Exists(outDb));

            // 2. Incremental Delta run (4 warmed keys, +1 new PSO) -> writes ONLY the 1 new PSO and its 2 needed blobs (rs + cs[4])
            File.Delete(outDb);
            var warmedFour = psos.Take(4).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var delta = RecorderManager.MaterializeRecordedPipelines(
                storePath,
                scsGame,
                outDb,
                warmedFour,
                FailIfCalledReader);

            Assert.HasCount(5, delta.AllRecordedKeys);
            Assert.HasCount(1, delta.NewlyPlannedKeys);
            Assert.Contains(psos[4].Key, delta.NewlyPlannedKeys);
            Assert.AreEqual(1, delta.KeptExecutableCount);
            Assert.AreEqual(4, delta.AlreadyWarmedCount);
            Assert.AreEqual(0, readerCalls);

            var deltaOutRecs = Shaderless.Engine.Planning.PsoDb.Read(outDb).ToList();
            Assert.AreEqual(2, deltaOutRecs.Count(r => r.Tag == 'B'), "Only rsBlob + the 1 new CS blob should be written.");
            Assert.AreEqual(1, deltaOutRecs.Count(r => r.Tag == 'C'), "Only the 1 unwarmed compute PSO should be written.");

            // 3. Up-to-date run (all 5 warmed) -> immediate 0-work return, no outDb created
            File.Delete(outDb);
            var warmedAll = psos.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var none = RecorderManager.MaterializeRecordedPipelines(
                storePath,
                scsGame,
                outDb,
                warmedAll,
                FailIfCalledReader);

            Assert.AreEqual(0, none.KeptExecutableCount);
            Assert.AreEqual(5, none.AlreadyWarmedCount);
            Assert.IsFalse(File.Exists(outDb));
            Assert.AreEqual(0, readerCalls);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_GameManager_IncrementalRecordedDeltaAndRecordedOnlyStateTransitions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_gm_delta_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var gm = new GameManager();
            string gameId = "ea5f9a88243c48908d0205c245fddea0";
            string drv = "595.58.03";
            string proton = "GE-Proton10-32";
            string build = "exe:1000:12345|pak:99999:67890";
            int plannerVer = Shaderless.Engine.Planning.Planner.Version;

            Assert.IsFalse(gm.IsSavedAsRecordedOnly(gameId));
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build, plannerVer));

            // 1. Saved via Recorded Only -> IsSavedAsRecordedOnly is true, CanUseIncrementalRecordedDelta is false (so normal Re-Compile upgrades to full plan)
            gm.SaveGameCompiled(gameId, 40117, drv, proton, build, plannerVer, recordedOnly: true);
            Assert.IsTrue(gm.IsSavedAsRecordedOnly(gameId));
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build, plannerVer));

            // 2. Legacy full compile state (PlannerVersion = null, RecordedOnly = false) -> CanUseIncrementalRecordedDelta is true!
            gm.SaveGameCompiled(gameId, 677933, drv, proton, build, plannerVersion: null, recordedOnly: false);
            Assert.IsFalse(gm.IsSavedAsRecordedOnly(gameId));
            Assert.IsTrue(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build, plannerVer));

            // 3. Full compile with current Planner.Version -> true when stamps match, false when game patched or planner bumped
            gm.SaveGameCompiled(gameId, 679414, drv, proton, build, plannerVer, recordedOnly: false);
            Assert.IsTrue(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build, plannerVer));
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build + "_patched", plannerVer));
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(gameId, drv, proton, build, plannerVer + 1));
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(gameId, "599.00.00", proton, build, plannerVer));
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class StubDriverBackend : IDriverBackend
    {
        public GpuVendor Vendor { get; set; } = GpuVendor.Nvidia;
        public string DriverVersion { get; set; } = "595.58.03";
        public long FakeCacheBytes { get; set; } = 10_000_000L;

        public Task<DriverInfo> GetDriverInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverInfo(Vendor, "Test GPU", Vendor.ToString(), DriverVersion, "/tmp", FakeCacheBytes, 4, 0, 0, FakeCacheBytes, DriverCacheStatus.Healthy, null));

        public Task ClearCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearAllCachesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearGameCacheAsync(string gameId, GameSource source, string? prefixPath = null, CancellationToken cancellationToken = default, string? installPath = null) => Task.CompletedTask;

        public string GetRecommendedEnvironmentVariables() => "";

        public Task<(long Bytes, int Files, string Path)> GetGameCacheStatsAsync(string gameId, GameSource source, string? prefixPath = null, string? installPath = null) =>
            Task.FromResult((FakeCacheBytes, 4, prefixPath ?? ""));
    }

    [TestMethod]
    public async Task Test_CompileGameShadersAsync_RecordedOnlyNoRecordingAndFastIncrementalZeroNew()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_coord_fast_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "Borderlands4");
        string prefixDir = Path.Combine(tempRoot, "pfx");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(prefixDir);
        string exePath = Path.Combine(installDir, "ShaderlessFakeTestGame.exe");
        File.WriteAllBytes(exePath, new byte[1024]);

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var realBackend = await DriverDetector.DetectActiveBackendAsync();
            var realDrvInfo = await realBackend.GetDriverInfoAsync();
            string drvVersion = realDrvInfo.DriverVersion;

            var gm = new GameManager();
            var backend = new StubDriverBackend { Vendor = realBackend.Vendor, DriverVersion = drvVersion, FakeCacheBytes = 0 };
            var coord = new ShaderCompilerCoordinator(gm, backend);

            string gameId = "bl4_fast_test";
            var uncompiledGame = new GameInfo(
                Id: gameId,
                Name: "Borderlands 4",
                Source: GameSource.Heroic,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: prefixDir,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 14000,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            // Part A: Recorded Only with 0 recorded PSOs fails cleanly & immediately without scanning archives
            var noRecSteps = new List<CompilationProgress>();
            await foreach (var p in coord.CompileGameShadersAsync(uncompiledGame, recordedOnly: true))
                noRecSteps.Add(p);

            var lastNoRec = noRecSteps.Last();
            Assert.IsTrue(lastNoRec.IsComplete);
            Assert.IsTrue(lastNoRec.Failed);
            StringAssert.Contains(lastNoRec.CurrentAction, "No recorded pipelines found yet");

            // Part B: Verified cache + full baseline + all recorded PSOs already warmed -> skips archive scan and finishes at 100%
            backend.FakeCacheBytes = 128 * 1024;
            string cacheDir = ProtonRunner.GetNonSteamShaderCachePath(gameId, prefixDir);
            string leafDir = Path.Combine(cacheDir, "nvidiav1", "GLCache", "deadbeef");
            Directory.CreateDirectory(leafDir);

            // Write a valid 32-byte CDVN header + 1 TOC entry so VerifyCacheInstalled passes strictly
            byte[] binBytes = new byte[64];
            "CDVN"u8.CopyTo(binBytes.AsSpan(0, 4));
            binBytes[4] = 2;
            byte[] tocBytes = new byte[56];
            "CDVN"u8.CopyTo(tocBytes.AsSpan(0, 4));
            tocBytes[4] = 2;
            string binPath = Path.Combine(leafDir, "shaderless.bin");
            string tocPath = Path.Combine(leafDir, "shaderless.toc");
            File.WriteAllBytes(binPath, binBytes);
            File.WriteAllBytes(tocPath, tocBytes);
            File.WriteAllLines(Path.Combine(cacheDir, "installed-files.txt"), [binPath, tocPath]);
            File.WriteAllText(Path.Combine(tempRoot, "user_settings.py"), "user_settings = {}\n");

            string protonStamp = ProtonRunner.GetProtonStamp(uncompiledGame);
            string buildStamp = ProtonRunner.GetGameBuildStamp(uncompiledGame);
            Assert.IsTrue(ProtonRunner.VerifyCacheInstalled(uncompiledGame).Verified, "Test fixture cache must pass VerifyCacheInstalled.");
            Assert.IsTrue(ProtonRunner.IsRuntimeCacheStampValid(uncompiledGame), "Test fixture runtime stamp must be valid.");

            var (rsHex, _, rsBlob) = MakeTestShaderBlob(40);
            var (csHex, _, csBlob) = MakeTestShaderBlob(41);
            var recPso = MakeTestComputePso(rsHex, csHex);

            string storePath = RecorderManager.RecordingPath(gameId);
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            Shaderless.Engine.Planning.PsoDb.WriteCompact(storePath, [rsBlob, csBlob, recPso]);

            RecorderManager.SaveWarmedKeys(uncompiledGame, [recPso.Key, "1111111111111111111111111111111111111111"], $"{drvVersion}|{protonStamp}");
            gm.SaveGameCompiled(gameId, 2, drvVersion, protonStamp, buildStamp, Shaderless.Engine.Planning.Planner.Version, recordedOnly: false);

            var cachedGame = uncompiledGame with { State = CacheState.Cached, CacheSizeBytes = backend.FakeCacheBytes, CompiledShadersCount = 2 };
            var fastSteps = new List<CompilationProgress>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var p in coord.CompileGameShadersAsync(cachedGame, recordedOnly: false))
                fastSteps.Add(p);
            sw.Stop();

            Assert.IsTrue(fastSteps.Any(s => s.CurrentAction.Contains("skipping full archive scan", StringComparison.OrdinalIgnoreCase)),
                "Expected Fast Incremental Recorded-Delta status message.");
            Assert.IsFalse(fastSteps.Any(s => s.CurrentAction.Contains("Scanning game archives across all supported engines", StringComparison.OrdinalIgnoreCase)),
                "Must NOT enter full static archive scan when GameBuildStamp and Planner.Version match.");

            var finalFast = fastSteps.Last();
            Assert.IsTrue(finalFast.IsComplete);
            Assert.IsFalse(finalFast.Failed);
            Assert.AreEqual(100.0, finalFast.Percentage);
            StringAssert.Contains(finalFast.CurrentAction, "0 new pipelines");
            Assert.IsLessThan(2000L, sw.ElapsedMilliseconds, "Zero-delta incremental check should finish well under 2 seconds.");
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string CreateFakeProtonWithDualLatencyDlls(string rootDir, string folderName = "proton-cachyos-slr")
    {
        string protonDir = Path.Combine(rootDir, folderName);
        string protonBin = Path.Combine(protonDir, "proton");
        string wineLib = Path.Combine(protonDir, "files", "lib", "wine");

        string vkd3dStd = Path.Combine(wineLib, "vkd3d-proton", "x86_64-windows");
        string vkd3dLl = Path.Combine(wineLib, "vkd3d-low-latency", "x86_64-windows");
        string dxvkStd = Path.Combine(wineLib, "dxvk", "x86_64-windows");
        string dxvkLl = Path.Combine(wineLib, "dxvk-low-latency", "x86_64-windows");

        Directory.CreateDirectory(vkd3dStd);
        Directory.CreateDirectory(vkd3dLl);
        Directory.CreateDirectory(dxvkStd);
        Directory.CreateDirectory(dxvkLl);

        File.WriteAllText(protonBin, "#!/usr/bin/env python3\n");
        File.WriteAllBytes(Path.Combine(vkd3dStd, "d3d12.dll"), new byte[70_000]);
        File.WriteAllBytes(Path.Combine(vkd3dStd, "d3d12core.dll"), new byte[100_000]);
        File.WriteAllBytes(Path.Combine(vkd3dLl, "d3d12.dll"), new byte[72_000]);
        File.WriteAllBytes(Path.Combine(vkd3dLl, "d3d12core.dll"), new byte[120_000]);

        File.WriteAllBytes(Path.Combine(dxvkStd, "dxgi.dll"), new byte[75_000]);
        File.WriteAllBytes(Path.Combine(dxvkStd, "d3d11.dll"), new byte[80_000]);
        File.WriteAllBytes(Path.Combine(dxvkLl, "dxgi.dll"), new byte[78_000]);
        File.WriteAllBytes(Path.Combine(dxvkLl, "d3d11.dll"), new byte[90_000]);

        return protonBin;
    }

    [TestMethod]
    public void Test_HeroicLaunchEnv_IgnoresGlobalBgmodWhenNotConfigured_AndResolvesVkd3dCodegenEnv()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_heroic_env_" + Guid.NewGuid().ToString("N"));
        string home = Path.Combine(tempRoot, "home");
        string xdgData = Path.Combine(home, ".local", "share");
        string xdgConfig = Path.Combine(home, ".config");
        try
        {
            string protonBin = CreateFakeProtonWithDualLatencyDlls(tempRoot);

            // Global Goverlay bgmod.conf has LOWLATENCY=1, which MUST be ignored for Heroic games that don't invoke bgmod!
            string globalBgDir = Path.Combine(xdgData, "goverlay", "gameconfig", "global");
            Directory.CreateDirectory(globalBgDir);
            File.WriteAllText(Path.Combine(globalBgDir, "bgmod.conf"), """
                [Config]
                mangohud=1
                [Env]
                =game-performance
                PROTON_VKD3D_LOWLATENCY=1
                PROTON_DXVK_LOWLATENCY=1
                """);

            string heroicDir = Path.Combine(xdgConfig, "heroic");
            string gamesCfgDir = Path.Combine(heroicDir, "GamesConfig");
            Directory.CreateDirectory(gamesCfgDir);

            File.WriteAllText(Path.Combine(heroicDir, "config.json"), $$"""
                {
                  "defaultSettings": {
                    "wineVersion": { "type": "proton", "bin": "{{protonBin}}" },
                    "enviromentOptions": [
                      { "key": "DXVK_CONFIG", "value": "dxvk.hud = compiler" },
                      { "key": "VKD3D_CONFIG", "value": "dxr" }
                    ]
                  }
                }
                """);

            string bl4Id = "ea5f9a88243c48908d0205c245fddea0";
            string bl4Prefix = Path.Combine(tempRoot, "Prefixes", "Borderlands4");
            string bl4Sys32 = Path.Combine(bl4Prefix, "pfx", "drive_c", "windows", "system32");
            Directory.CreateDirectory(bl4Sys32);
            File.WriteAllText(Path.Combine(bl4Prefix, "config_info"), $"{Path.GetDirectoryName(protonBin)}/files/\n");
            // Leave a stale 120,000-byte low-latency d3d12core.dll in system32 to verify StageProtonRuntimeDlls prefers standard vkd3d-proton!
            File.WriteAllBytes(Path.Combine(bl4Sys32, "d3d12core.dll"), new byte[120_000]);

            File.WriteAllText(Path.Combine(gamesCfgDir, $"{bl4Id}.json"), $$"""
                {
                  "{{bl4Id}}": {
                    "wineVersion": { "type": "proton", "bin": "{{protonBin}}" },
                    "winePrefix": "{{bl4Prefix}}",
                    "wrapperOptions": [
                      { "exe": "game-performance", "args": "" }
                    ],
                    "enviromentOptions": [
                      { "key": "VKD3D_DISABLE_EXTENSIONS", "value": "VK_NV_raw_access_chains,VK_EXT_device_generated_commands" },
                      { "key": "VKD3D_CONFIG", "value": "nodxr,single_queue,vk_debug" },
                      { "key": "DXVK_CONFIG", "value": "" }
                    ]
                  }
                }
                """);

            var bl4 = new GameInfo(
                Id: bl4Id,
                Name: "Borderlands®4",
                Source: GameSource.Heroic,
                InstallPath: Path.Combine(tempRoot, "Venus"),
                ExecutablePath: Path.Combine(tempRoot, "Venus", "Borderlands4.exe"),
                PrefixPath: bl4Prefix,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 100,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(bl4, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(bl4, "PROTON_DXVK_LOWLATENCY", home, xdgData, xdgConfig));

            var bl4Env = ProtonRunner.GetEffectiveGameLauncherEnvironment(bl4, home, xdgData, xdgConfig);
            Assert.AreEqual("VK_NV_raw_access_chains,VK_EXT_device_generated_commands", bl4Env["VKD3D_DISABLE_EXTENSIONS"]);
            Assert.AreEqual("nodxr,single_queue,vk_debug", bl4Env["VKD3D_CONFIG"]);
            Assert.IsFalse(bl4Env.ContainsKey("DXVK_CONFIG"), "Per-game empty DXVK_CONFIG must clear defaultSettings DXVK_CONFIG.");

            string expectedBl4Stamp =
                $"{protonBin}|100000|80000|env=VKD3D_CONFIG=nodxr;VKD3D_DISABLE_EXTENSIONS=VK_EXT_device_generated_commands,VK_NV_raw_access_chains";
            Assert.AreEqual(expectedBl4Stamp, ProtonRunner.GetProtonStamp(bl4, home, xdgData, xdgConfig));

            string workDir = Path.Combine(tempRoot, "work_bl4");
            Directory.CreateDirectory(workDir);
            ProtonRunner.StageProtonRuntimeDlls(bl4, protonBin, bl4Prefix, bl4Prefix, workDir, bl4Env);
            Assert.AreEqual(100_000L, new FileInfo(Path.Combine(workDir, "d3d12core.dll")).Length,
                "StageProtonRuntimeDlls must stage standard vkd3d-proton d3d12core.dll (100,000 bytes), not stale gameSys32 low-latency DLL.");

            // A second Heroic game that explicitly wraps with bgmod MUST pick up global/bgmod.conf LOWLATENCY=1
            string bgGameId = "heroic_bgmod_game";
            File.WriteAllText(Path.Combine(gamesCfgDir, $"{bgGameId}.json"), $$"""
                {
                  "{{bgGameId}}": {
                    "wineVersion": { "type": "proton", "bin": "{{protonBin}}" },
                    "wrapperOptions": [
                      { "exe": "{{Path.Combine(globalBgDir, "bgmod")}}", "args": "--" }
                    ]
                  }
                }
                """);

            var bgGame = bl4 with { Id = bgGameId, Name = "Bgmod Heroic Game" };
            Assert.IsTrue(ProtonRunner.IsLowLatencyConfigured(bgGame, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.IsTrue(ProtonRunner.IsLowLatencyConfigured(bgGame, "PROTON_DXVK_LOWLATENCY", home, xdgData, xdgConfig));
            StringAssert.StartsWith(ProtonRunner.GetProtonStamp(bgGame, home, xdgData, xdgConfig), $"{protonBin}|120000|90000|env=");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_SteamLocalConfigVdf_ResolvesBgmodWithSanitizedColonPath_InlineEnvOverrides_AndIgnoresGameArgsWithoutPercentCommand()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_steam_vdf_" + Guid.NewGuid().ToString("N"));
        string home = Path.Combine(tempRoot, "home");
        string xdgData = Path.Combine(home, ".local", "share");
        string xdgConfig = Path.Combine(home, ".config");
        try
        {
            string steamRoot = Path.Combine(xdgData, "Steam");
            string compatToolDir = Path.Combine(steamRoot, "compatibilitytools.d");
            Directory.CreateDirectory(compatToolDir);
            string protonBin = CreateFakeProtonWithDualLatencyDlls(compatToolDir, "proton-cachyos-slr");

            Directory.CreateDirectory(Path.Combine(steamRoot, "config"));
            File.WriteAllText(Path.Combine(steamRoot, "config", "config.vdf"), """
                "InstallConfigStore"
                {
                    "Software"
                    {
                        "Valve"
                        {
                            "Steam"
                            {
                                "CompatToolMapping"
                                {
                                    "0"
                                    {
                                        "name" "proton-cachyos-slr"
                                    }
                                }
                            }
                        }
                    }
                }
                """);

            // Global bgmod.conf AND per-game "Cronos_ The New Dawn/bgmod.conf" (colon replaced by underscore, matching Goverlay)
            string globalBgDir = Path.Combine(xdgData, "goverlay", "gameconfig", "global");
            string cronosBgDir = Path.Combine(xdgData, "goverlay", "gameconfig", "Cronos_ The New Dawn");
            Directory.CreateDirectory(globalBgDir);
            Directory.CreateDirectory(cronosBgDir);

            File.WriteAllText(Path.Combine(globalBgDir, "bgmod.conf"), """
                [Env]
                PROTON_VKD3D_LOWLATENCY=1
                PROTON_DXVK_LOWLATENCY=1
                """);
            File.WriteAllText(Path.Combine(cronosBgDir, "bgmod.conf"), """
                [Env]
                PROTON_VKD3D_LOWLATENCY=1
                PROTON_DXVK_LOWLATENCY=0
                VKD3D_CONFIG=dxr
                """);
            File.WriteAllText(Path.Combine(cronosBgDir, "bgmod"), "#!/bin/sh\n");

            string cronosBgBin = Path.Combine(cronosBgDir, "bgmod");
            string userCfgDir = Path.Combine(steamRoot, "userdata", "98765432", "config");
            Directory.CreateDirectory(userCfgDir);
            string localConfigPath = Path.Combine(userCfgDir, "localconfig.vdf");

            // Include root-level "apps" decoy block, escaped JSON quotes, and trailing escaped backslashes ("C:\\Games\\")
            File.WriteAllText(localConfigPath, $$"""
                "UserLocalConfigStore"
                {
                    "apps"
                    {
                        "2101960"
                        {
                            "LaunchOptions" "PROTON_VKD3D_LOWLATENCY=0 %command%"
                        }
                    }
                    "Software"
                    {
                        "Valve"
                        {
                            "Steam"
                            {
                                "LastInstallFolder" "C:\\Games\\"
                                "apps"
                                {
                                    "2101960"
                                    {
                                        "cloud"
                                        {
                                            "meta" "{\"version\":2,\"path\":\"C:\\\\save\\\\\"}"
                                        }
                                        "LaunchOptions" "\"{{cronosBgBin}}\" -- env VKD3D_CONFIG=\"no_upload_hvv\" gamemoderun %command% -dx12"
                                    }
                                    "292030"
                                    {
                                        "LaunchOptions" "PROTON_VKD3D_LOWLATENCY=1 %command%"
                                    }
                                    "1091500"
                                    {
                                        "LaunchOptions" "gamemoderun %command% VKD3D_CONFIG=force_static_cbv"
                                    }
                                    "570"
                                    {
                                        "LaunchOptions" "-novid PROTON_VKD3D_LOWLATENCY=1 VKD3D_CONFIG=nodxr"
                                    }
                                }
                            }
                        }
                    }
                }
                """);

            GameInfo MakeSteamGame(string appId, string name) => new(
                Id: appId,
                Name: name,
                Source: GameSource.Steam,
                InstallPath: Path.Combine(steamRoot, "steamapps", "common", name),
                ExecutablePath: Path.Combine(steamRoot, "steamapps", "common", name, "Game.exe"),
                PrefixPath: null,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 10,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            var cronos = MakeSteamGame("2101960", "Cronos: The New Dawn");
            var witcher3 = MakeSteamGame("292030", "The Witcher 3: Wild Hunt");
            var cyberpunk = MakeSteamGame("1091500", "Cyberpunk 2077");
            var dota2 = MakeSteamGame("570", "Dota 2");

            // 1. Cronos uses "Cronos_ The New Dawn/bgmod.conf" (VKD3D_LOWLATENCY=1, DXVK_LOWLATENCY=0) AND inline VKD3D_CONFIG="no_upload_hvv" overrides bgmod.conf's dxr (no_upload_hvv is runtime-only, and low-latency is encoded in 120000|80000 so legacy pre-|env= stamps stay 100% compatible!)
            Assert.IsTrue(ProtonRunner.IsLowLatencyConfigured(cronos, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(cronos, "PROTON_DXVK_LOWLATENCY", home, xdgData, xdgConfig));
            var cronosEnv = ProtonRunner.GetEffectiveGameLauncherEnvironment(cronos, home, xdgData, xdgConfig);
            Assert.AreEqual("no_upload_hvv", cronosEnv["VKD3D_CONFIG"]);
            Assert.AreEqual($"{protonBin}|120000|80000", ProtonRunner.GetProtonStamp(cronos, home, xdgData, xdgConfig));

            // 2. Witcher 3 sets PROTON_VKD3D_LOWLATENCY=1 directly in Steam LaunchOptions without bgmod
            Assert.IsTrue(ProtonRunner.IsLowLatencyConfigured(witcher3, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(witcher3, "PROTON_DXVK_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.AreEqual($"{protonBin}|120000|80000", ProtonRunner.GetProtonStamp(witcher3, home, xdgData, xdgConfig));

            // 3. Cyberpunk 2077 uses gamemoderun (NOT bgmod) and places VKD3D_CONFIG after %command% (game arg, not env var)
            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(cyberpunk, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.AreEqual($"{protonBin}|100000|80000", ProtonRunner.GetProtonStamp(cyberpunk, home, xdgData, xdgConfig));

            // 4. Dota 2 has no %command% -> Steam treats LaunchOptions purely as game arguments
            Assert.IsFalse(ProtonRunner.IsLowLatencyConfigured(dota2, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            Assert.AreEqual($"{protonBin}|100000|80000", ProtonRunner.GetProtonStamp(dota2, home, xdgData, xdgConfig));

            // 5. Editing localconfig.vdf or bgmod.conf immediately updates GetLauncherProtonConfigSignature
            string sig1 = ProtonRunner.GetLauncherProtonConfigSignature(home, xdgData, xdgConfig);
            File.AppendAllText(localConfigPath, "\n// user edited LaunchOptions\n");
            string sig2 = ProtonRunner.GetLauncherProtonConfigSignature(home, xdgData, xdgConfig);
            Assert.AreNotEqual(sig1, sig2, "GetLauncherProtonConfigSignature must detect Steam localconfig.vdf edits.");

            File.AppendAllText(Path.Combine(cronosBgDir, "bgmod.conf"), "\nVKD3D_FEATURE_LEVEL=12_2\n");
            string sig3 = ProtonRunner.GetLauncherProtonConfigSignature(home, xdgData, xdgConfig);
            Assert.AreNotEqual(sig2, sig3, "GetLauncherProtonConfigSignature must detect Goverlay bgmod.conf edits.");
            Assert.AreEqual("12_2", ProtonRunner.GetEffectiveGameLauncherEnvironment(cronos, home, xdgData, xdgConfig)["VKD3D_FEATURE_LEVEL"]);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_LutrisPrefixCommandBgmod_AndRuntimeStampDetectsShaderCodegenEnvChanges()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_lutris_stamp_" + Guid.NewGuid().ToString("N"));
        string home = Path.Combine(tempRoot, "home");
        string xdgData = Path.Combine(home, ".local", "share");
        string xdgConfig = Path.Combine(home, ".config");
        try
        {
            string protonBin = CreateFakeProtonWithDualLatencyDlls(tempRoot);

            string globalBgDir = Path.Combine(xdgData, "goverlay", "gameconfig", "global");
            Directory.CreateDirectory(globalBgDir);
            File.WriteAllText(Path.Combine(globalBgDir, "bgmod.conf"), """
                [Env]
                PROTON_VKD3D_LOWLATENCY=1
                VKD3D_CONFIG=dxr
                """);
            File.WriteAllText(Path.Combine(globalBgDir, "bgmod"), "#!/bin/sh\n");

            string lutrisData = Path.Combine(xdgData, "lutris");
            string lutrisCfg = Path.Combine(xdgConfig, "lutris");
            Directory.CreateDirectory(Path.Combine(lutrisData, "runners", "proton"));
            Directory.CreateDirectory(Path.Combine(lutrisCfg, "games"));

            // Create minimal Lutris pga.db with row id=42 -> configpath="test-game-42"
            string dbPath = Path.Combine(lutrisData, "pga.db");
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE games (id INTEGER PRIMARY KEY, name TEXT, slug TEXT, runner TEXT, configpath TEXT, directory TEXT, installed INTEGER);
                    INSERT INTO games (id, name, slug, runner, configpath, directory, installed)
                    VALUES (42, 'Lutris Test Game', 'lutris-test-game', 'wine', 'test-game-42', '/tmp/game42', 1);
                    """;
                cmd.ExecuteNonQuery();
            }

            string gameYml = Path.Combine(lutrisCfg, "games", "test-game-42.yml");
            File.WriteAllText(gameYml, $$"""
                wine:
                  version: custom
                  custom_wine_path: {{protonBin}}
                system:
                  prefix_command: ~/.local/share/goverlay/gameconfig/global/bgmod
                  env:
                    VKD3D_CONFIG: nodxr
                """);

            string prefixDir = Path.Combine(tempRoot, "lutris_pfx");
            Directory.CreateDirectory(prefixDir);

            var lutrisGame = new GameInfo(
                Id: "42",
                Name: "Lutris Test Game",
                Source: GameSource.Lutris,
                InstallPath: Path.Combine(tempRoot, "game42"),
                ExecutablePath: Path.Combine(tempRoot, "game42", "Game42.exe"),
                PrefixPath: prefixDir,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 50,
                CompiledShadersCount: 50,
                LastCompiledAt: DateTime.UtcNow);

            var parsedCfg = LutrisLinuxSource.TryReadGameRunnerConfig("42", false, home, xdgData, xdgConfig);
            Assert.IsNotNull(parsedCfg);
            Assert.AreEqual("~/.local/share/goverlay/gameconfig/global/bgmod", parsedCfg!.PrefixCommand);

            // bgmod enables PROTON_VKD3D_LOWLATENCY=1, while Lutris system.env overrides VKD3D_CONFIG to nodxr
            Assert.IsTrue(ProtonRunner.IsLowLatencyConfigured(lutrisGame, "PROTON_VKD3D_LOWLATENCY", home, xdgData, xdgConfig));
            var env1 = ProtonRunner.GetEffectiveGameLauncherEnvironment(lutrisGame, home, xdgData, xdgConfig);
            Assert.AreEqual("nodxr", env1["VKD3D_CONFIG"]);

            string cachePath = ProtonRunner.GetNonSteamShaderCachePath(lutrisGame.Id, prefixDir);
            string vkd3dCache = Path.Combine(cachePath, "VKD3D_shader_cache");
            string glCache = Path.Combine(cachePath, "nvidiav1", "GLCache");
            string workDir = Path.Combine(tempRoot, "work42");
            Directory.CreateDirectory(vkd3dCache);
            Directory.CreateDirectory(glCache);
            Directory.CreateDirectory(workDir);

            ProtonRunner.StageProtonRuntimeDlls(lutrisGame, protonBin, prefixDir, prefixDir, workDir, env1);
            string suffix1 = ProtonRunner.BuildShaderCodegenEnvStampSuffix(env1);
            Assert.AreEqual("|env=VKD3D_CONFIG=nodxr", suffix1);

            ProtonRunner.PrepareDriverCachesForWarmer(
                cachePath,
                vkd3dCache,
                glCache,
                protonBin,
                workDir,
                isIncrementalRun: false,
                shaderCodegenEnvSuffix: suffix1);

            // Runtime stamp matches current Lutris env + bgmod low-latency DLL (120000)
            Assert.IsNull(ProtonRunner.GetRuntimeCacheStampMismatchReason(lutrisGame, home, xdgData, xdgConfig));

            // User adds runtime-only single_queue, log_memory_budget, and FPS cap -> cache MUST remain valid (null mismatch)!
            File.WriteAllText(gameYml, $$"""
                wine:
                  version: custom
                  custom_wine_path: {{protonBin}}
                system:
                  prefix_command: ~/.local/share/goverlay/gameconfig/global/bgmod
                  env:
                    VKD3D_CONFIG: single_queue,nodxr,log_memory_budget,no_upload_hvv
                    DXVK_CONFIG: dxgi.maxFrameRate=120;dxvk.hud=fps;dxvk.numCompilerThreads=8
                    RADV_DEBUG: info,spirv,hang
                    PROTON_ENABLE_NVAPI: 1
                """);
            Assert.IsNull(ProtonRunner.GetRuntimeCacheStampMismatchReason(lutrisGame, home, xdgData, xdgConfig));

            // User adds VKD3D_DISABLE_EXTENSIONS in Lutris -> GetRuntimeCacheStampMismatchReason immediately flags "launch options changed"
            File.WriteAllText(gameYml, $$"""
                wine:
                  version: custom
                  custom_wine_path: {{protonBin}}
                system:
                  prefix_command: ~/.local/share/goverlay/gameconfig/global/bgmod
                  env:
                    VKD3D_CONFIG: nodxr
                    VKD3D_DISABLE_EXTENSIONS: VK_NV_raw_access_chains
                """);

            Assert.AreEqual("launch options changed", ProtonRunner.GetRuntimeCacheStampMismatchReason(lutrisGame, home, xdgData, xdgConfig));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_SmartLaunchOptionsClassifier_DistinguishesProtonUpdate_FromLaunchOptionsChanged_AndRetroactivelyIgnoresRuntimeFlags()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_smart_cls_" + Guid.NewGuid().ToString("N"));
        try
        {
            string protonA = CreateFakeProtonWithDualLatencyDlls(tempRoot);
            const string protonB = "/home/user/.local/share/Steam/compatibilitytools.d/GE-Proton11-12/proton";

            // 1. Legacy stamp saved with runtime-only single_queue + unsorted extensions matches clean normalized stamp -> NOT stale
            string savedLegacy =
                $"{protonA}|100000|80000|env=VKD3D_CONFIG=nodxr,single_queue;VKD3D_DISABLE_EXTENSIONS=VK_NV_raw_access_chains,VK_EXT_device_generated_commands";
            string currentReordered =
                $"{protonA}|100000|80000|env=VKD3D_CONFIG=nodxr;VKD3D_DISABLE_EXTENSIONS=VK_EXT_device_generated_commands,VK_NV_raw_access_chains";

            Assert.IsNull(GameManager.EvaluateStaleReason("615.78.08", savedLegacy, "build1", "615.78.08", currentReordered, "build1"));
            Assert.IsTrue(ProtonRunner.AreDriverAndProtonStampsEquivalent($"615.78.08|{savedLegacy}", $"615.78.08|{currentReordered}"));

            // 2. Removing VK_EXT_device_generated_commands (same Proton binary) -> "launch options changed"
            string currentExtChanged =
                $"{protonA}|100000|80000|env=VKD3D_CONFIG=nodxr;VKD3D_DISABLE_EXTENSIONS=VK_NV_raw_access_chains";
            Assert.AreEqual(
                "launch options changed",
                GameManager.EvaluateStaleReason("615.78.08", savedLegacy, "build1", "615.78.08", currentExtChanged, "build1"));
            Assert.IsFalse(ProtonRunner.AreDriverAndProtonStampsEquivalent($"615.78.08|{savedLegacy}", $"615.78.08|{currentExtChanged}"));
            Assert.IsFalse(Shaderless.Core.Pipelines.ShaderCompilerCoordinator.ShouldPreserveExistingCache(
                false,
                "launch options changed",
                1_000_000_000L,
                25_000_000_000L));

            // 3. Pure Goverlay Low-Latency DLL variant toggle on same Proton (100000|80000 <-> 120000|90000, no |env= needed) -> "launch options changed"
            string stdStamp = $"{protonA}|100000|80000";
            string pureLowLatStamp = $"{protonA}|120000|90000";
            Assert.AreEqual(
                "launch options changed",
                GameManager.EvaluateStaleReason("615.78.08", stdStamp, "build1", "615.78.08", pureLowLatStamp, "build1"));
            Assert.AreEqual(
                "launch options changed",
                ProtonRunner.CompareRuntimeCacheStamps($"{protonA}|100000|615.78.08", $"{protonA}|120000|615.78.08"));

            // 4. STEAM_COMPAT_CONFIG + DXVK_CONFIG + RADV_PERFTEST + PROTON_VKD3D_HEAP canonicalization
            var sarekEnv = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["STEAM_COMPAT_CONFIG"] = "vkd3dlowlatency,dxvksarek,vkd3dheap",
                ["DXVK_CONFIG"] = "dxgi.maxFrameRate = 144 ; d3d11.invariantPosition = True",
                ["RADV_PERFTEST"] = "aco, nggc, cswave32, transfer_queue"
            };
            Assert.IsTrue(ProtonRunner.IsVkd3dLowLatencyEnabled(sarekEnv));
            Assert.IsTrue(ProtonRunner.IsDxvkSarekEnabled(sarekEnv));
            string sarekSuffix = ProtonRunner.BuildShaderCodegenEnvStampSuffix(sarekEnv);
            Assert.AreEqual(
                "|env=DXVK_CONFIG=d3d11.invariantposition=True;PROTON_VKD3D_HEAP=1;RADV_PERFTEST=cswave32,nggc",
                sarekSuffix);
            // Default/no-op RADV_PERFTEST=aco (e.g. from legacy wrapper scripts) must never mark existing stamps Stale
            Assert.IsNull(
                GameManager.EvaluateStaleReason("615.78.08", stdStamp, "build1", "615.78.08", $"{stdStamp}|env=RADV_PERFTEST=aco", "build1"));
            Assert.IsNull(
                GameManager.EvaluateStaleReason("615.78.08", $"{stdStamp}|env=RADV_PERFTEST=aco", "build1", "615.78.08", stdStamp, "build1"));
            Assert.AreEqual(
                "launch options changed",
                GameManager.EvaluateStaleReason("615.78.08", stdStamp, "build1", "615.78.08", $"{protonA}|120000|90000{sarekSuffix}", "build1"));

            // 5. Switching Proton build OR updating Proton DLLs in-place (999999 not in any variant folder) -> "Proton updated"
            string switchedProton = $"{protonB}|100000|80000";
            string updatedDllsInPlace = $"{protonA}|999999|80000";
            Assert.AreEqual(
                "Proton updated",
                GameManager.EvaluateStaleReason("615.78.08", stdStamp, "build1", "615.78.08", switchedProton, "build1"));
            Assert.AreEqual(
                "Proton updated",
                GameManager.EvaluateStaleReason("615.78.08", stdStamp, "build1", "615.78.08", updatedDllsInPlace, "build1"));
            Assert.AreEqual(
                "Proton updated",
                ProtonRunner.CompareRuntimeCacheStamps($"{protonA}|999999|615.78.08", $"{protonA}|100000|615.78.08"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_UpdateChecker_SemVerAndReleasesJson_HandlesPrereleasesDraftsAndDismissedTags()
    {
        Assert.IsGreaterThan(0, Shaderless.Core.UpdateChecker.CompareSemVer("0.3.0", "0.3.0-beta"));
        Assert.IsGreaterThan(0, Shaderless.Core.UpdateChecker.CompareSemVer("v0.3.1-beta", "0.3.0"));
        Assert.IsGreaterThan(0, Shaderless.Core.UpdateChecker.CompareSemVer("0.3.0-beta.2", "0.3.0-beta.1"));
        Assert.IsGreaterThan(0, Shaderless.Core.UpdateChecker.CompareSemVer("0.3.0-rc1", "0.3.0-beta2"));
        Assert.IsGreaterThan(0, Shaderless.Core.UpdateChecker.CompareSemVer("0.10.0", "0.9.0"));
        Assert.AreEqual(0, Shaderless.Core.UpdateChecker.CompareSemVer("Shaderless-v0.3.0-beta+abc123", "0.3.0-beta"));

        const string releasesJson = """
            [
              {
                "tag_name": "v0.4.0-beta",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.4.0-beta",
                "draft": true,
                "prerelease": true
              },
              {
                "tag_name": "v0.3.9-beta",
                "html_url": "https://evil.example.com/Shaderless/releases/tag/v0.3.9-beta",
                "draft": false,
                "prerelease": true
              },
              {
                "tag_name": "v0.3.2-beta",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.3.2-beta",
                "draft": false,
                "prerelease": true,
                "published_at": "2026-11-14T10:00:00Z"
              },
              {
                "tag_name": "v0.3.1-beta",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.3.1-beta",
                "draft": false,
                "prerelease": true
              },
              {
                "tag_name": "v0.2.3-beta",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.2.3-beta",
                "draft": false,
                "prerelease": true
              }
            ]
            """;

        // Picks v0.3.2-beta (skips draft v0.4.0-beta and non-GitHub URL v0.3.9-beta)
        var upd = Shaderless.Core.UpdateChecker.EvaluateReleasesJson(releasesJson, "0.3.0-beta");
        Assert.IsNotNull(upd);
        Assert.AreEqual("v0.3.2-beta", upd!.LatestTag);
        Assert.AreEqual("0.3.2-beta", upd.LatestVersion);
        Assert.IsTrue(upd.IsPrerelease);

        // Dismissed tag suppresses notification for that exact version (with or without leading 'v')
        Assert.IsNull(Shaderless.Core.UpdateChecker.EvaluateReleasesJson(releasesJson, "0.3.0-beta", dismissedTag: "v0.3.2-beta"));
        Assert.IsNull(Shaderless.Core.UpdateChecker.EvaluateReleasesJson(releasesJson, "0.3.0-beta", dismissedTag: "0.3.2-beta"));

        // Stable current build ignores pre-releases, notifies only on newer stable release
        Assert.IsNull(Shaderless.Core.UpdateChecker.EvaluateReleasesJson(releasesJson, "0.3.0"));
        const string withStableJson = """
            [
              {
                "tag_name": "v0.4.0-beta",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.4.0-beta",
                "draft": false,
                "prerelease": true
              },
              {
                "tag_name": "v0.3.1",
                "html_url": "https://github.com/cyberps96/Shaderless/releases/tag/v0.3.1",
                "draft": false,
                "prerelease": false
              }
            ]
            """;
        var stableUpd = Shaderless.Core.UpdateChecker.EvaluateReleasesJson(withStableJson, "0.3.0");
        Assert.IsNotNull(stableUpd);
        Assert.AreEqual("v0.3.1", stableUpd!.LatestTag);
        Assert.IsFalse(stableUpd.IsPrerelease);
    }

    [TestMethod]
    public void Test_CrashLogger_WritesDiagnostics_DeduplicatesSameException_AndRotatesOver1Mb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "shaderless_crashlog_" + Guid.NewGuid().ToString("N"));
        try
        {
            var initial = Shaderless.Core.CrashLogger.GetStatus(tempDir);
            Assert.IsFalse(initial.Exists);
            Assert.IsNull(Shaderless.Core.CrashLogger.ReadRecentTail(dataDirOverride: tempDir));

            Shaderless.Core.CrashLogger.SetActiveDriverSummary("Test GPU • TestDriver (v999.0)");
            var ex = new InvalidOperationException("Simulated test crash");
            Shaderless.Core.CrashLogger.LogException(ex, "UnitTestContext", dataDirOverride: tempDir);
            // Re-logging the exact same exception reference must be deduplicated
            Shaderless.Core.CrashLogger.LogException(ex, "UnitTestContextDuplicate", dataDirOverride: tempDir);

            var after = Shaderless.Core.CrashLogger.GetStatus(tempDir);
            Assert.IsTrue(after.Exists);
            Assert.IsGreaterThan(0L, after.SizeBytes);

            string? tail = Shaderless.Core.CrashLogger.ReadRecentTail(dataDirOverride: tempDir);
            Assert.IsNotNull(tail);
            StringAssert.Contains(tail!, "Simulated test crash");
            StringAssert.Contains(tail!, "UnitTestContext");
            Assert.DoesNotContain("UnitTestContextDuplicate", tail!);

            // Write > 1 MB and confirm next log rotates crash.log -> crash.old.log
            string crashPath = Path.Combine(tempDir, Shaderless.Core.CrashLogger.FileName);
            string oldCrashPath = Path.Combine(tempDir, Shaderless.Core.CrashLogger.OldFileName);
            File.WriteAllText(crashPath, new string('X', (int)Shaderless.Core.CrashLogger.MaxLogBytes + 2048));

            Shaderless.Core.CrashLogger.LogError("Post-rotation error entry", "RotationTest", dataDirOverride: tempDir);
            Assert.IsTrue(File.Exists(oldCrashPath), "Oversized crash.log must rotate to crash.old.log.");
            Assert.IsGreaterThan(Shaderless.Core.CrashLogger.MaxLogBytes, new FileInfo(oldCrashPath).Length);
            Assert.IsLessThan(16384L, new FileInfo(crashPath).Length);
            StringAssert.Contains(File.ReadAllText(crashPath), "Post-rotation error entry");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_SettingsManager_PersistsWelcomeAndDismissedUpdateTag_WithoutClobberingAutomationSettings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "shaderless_settings_b7_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string settingsPath = Path.Combine(tempDir, "settings.json");

            Shaderless.Core.SettingsManager.Save(
                new Shaderless.Core.Models.AppSettings(
                    AutoRecordAllGames: true,
                    AutoCompileOnExit: true,
                    DisabledAutoRecordGameIds: new[] { "12345" },
                    MaxCacheSizeGb: 50),
                settingsPath);

            Assert.IsFalse(Shaderless.Core.SettingsManager.Load(settingsPath).HasSeenWelcome);

            Shaderless.Core.SettingsManager.MarkWelcomeSeen(settingsPath);
            Shaderless.Core.SettingsManager.SetDismissedUpdateTag("v0.3.1-beta", settingsPath);

            var reloaded = Shaderless.Core.SettingsManager.Load(settingsPath);
            Assert.IsTrue(reloaded.HasSeenWelcome);
            Assert.AreEqual("v0.3.1-beta", reloaded.DismissedUpdateTag);
            Assert.IsTrue(reloaded.AutoRecordAllGames);
            Assert.IsTrue(reloaded.AutoCompileOnExit);
            Assert.AreEqual(50, reloaded.EffectiveMaxCacheSizeGb);
            Assert.IsTrue(reloaded.IsAutoRecordDisabledForGame("12345"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_UiMessageQueue_CoalescesLiveProgress_PreservesCausalOrder_AndHonorsWindowLifecycle()
    {
        var q = new Shaderless.Core.Pipelines.UiMessageQueue();

        // 1. Before MarkReady(), messages buffer safely without scheduling a GTK wakeup
        Assert.IsFalse(q.EnqueueOrdered("state-0"));
        Assert.IsFalse(q.EnqueueCoalescedProgress("prog-1"));
        Assert.IsFalse(q.EnqueueCoalescedProgress("prog-2"));
        Assert.IsFalse(q.TryDequeue(out _));

        // 2. MarkReady() triggers exactly one drain wakeup for buffered messages
        Assert.IsTrue(q.MarkReady());
        Assert.IsFalse(q.MarkReady());

        // While drain is already scheduled, 500 rapid progress updates + ordered state messages do not schedule duplicate wakeups
        for (int i = 3; i <= 500; i++)
        {
            Assert.IsFalse(q.EnqueueCoalescedProgress($"prog-{i}"));
        }
        Assert.IsFalse(q.EnqueueOrdered("complete-500"));
        Assert.IsFalse(q.EnqueueCoalescedProgress("prog-next-1"));
        Assert.IsFalse(q.EnqueueCoalescedProgress("prog-next-2"));

        // 3. Drain verifies strict causal ordering and live-progress coalescing:
        //    "state-0" -> latest pre-complete progress ("prog-500") -> "complete-500" -> latest post-complete ("prog-next-2")
        var drained = new List<string>();
        while (q.TryDequeue(out string? msg))
        {
            drained.Add(msg!);
        }

        CollectionAssert.AreEqual(
            new[] { "state-0", "prog-500", "complete-500", "prog-next-2" },
            drained);

        // 4. Queue is now empty & unscheduled: next enqueue schedules a fresh wakeup
        Assert.IsTrue(q.EnqueueCoalescedProgress("prog-after-idle"));

        // 5. MarkClosing() discards pending messages and blocks future wakeups
        q.MarkClosing();
        Assert.IsTrue(q.IsClosing);
        Assert.IsFalse(q.TryDequeue(out _));
        Assert.IsFalse(q.EnqueueOrdered("ignored-after-close"));
        Assert.IsFalse(q.EnqueueCoalescedProgress("ignored-progress-after-close"));
    }

    [TestMethod]
    public async Task Test_UiMessageQueue_ConcurrentProducersAndSingleConsumer_NeverDropsOrderedOrMissesWakeup()
    {
        var q = new Shaderless.Core.Pipelines.UiMessageQueue();
        Assert.IsTrue(!q.MarkReady()); // Empty at startup -> no wakeup needed yet

        var consumerQueue = System.Threading.Channels.Channel.CreateUnbounded<int>();
        var deliveredOrdered = new List<string>();
        int deliveredProgressCount = 0;

        void ScheduleSimulatedGtkIdle()
        {
            consumerQueue.Writer.TryWrite(1);
        }

        var consumerTask = Task.Run(async () =>
        {
            await foreach (var _ in consumerQueue.Reader.ReadAllAsync())
            {
                while (q.TryDequeue(out string? msg))
                {
                    if (msg!.StartsWith("ORD:", StringComparison.Ordinal))
                        deliveredOrdered.Add(msg);
                    else
                        deliveredProgressCount++;
                }
            }
        });

        const int workers = 4;
        const int iterationsPerWorker = 5_000;
        int expectedOrderedCount = 0;

        await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(() =>
        {
            for (int i = 1; i <= iterationsPerWorker; i++)
            {
                if (q.EnqueueCoalescedProgress($"PROG:{w}:{i}"))
                    ScheduleSimulatedGtkIdle();

                if (i % 25 == 0)
                {
                    Interlocked.Increment(ref expectedOrderedCount);
                    if (q.EnqueueOrdered($"ORD:{w}:{i}"))
                        ScheduleSimulatedGtkIdle();
                }
            }
        })));

        if (q.EnqueueOrdered("ORD:FINAL"))
            ScheduleSimulatedGtkIdle();
        Interlocked.Increment(ref expectedOrderedCount);

        consumerQueue.Writer.Complete();
        await consumerTask;

        // Every single ordered message must have been delivered without any missed wakeup
        Assert.AreEqual(expectedOrderedCount, deliveredOrdered.Count);
        Assert.AreEqual("ORD:FINAL", deliveredOrdered[^1]);
        // Coalescing must collapse the 20,000 rapid progress updates significantly
        Assert.IsLessThan(workers * iterationsPerWorker, deliveredProgressCount);
    }

    // -------------------------------------------------------------------------
    // D1: Global GPU Driver Change Notice, Fingerprinting & Reboot Guard Tests
    // -------------------------------------------------------------------------

    [TestMethod]
    public void Test_D1_NvidiaVersionMismatch_DetectsRebootRequired()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"sl_d1_nv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string sysVer = Path.Combine(tmp, "version");
            string libDir = Path.Combine(tmp, "lib");
            Directory.CreateDirectory(libDir);

            // Half-updated system: kernel module still 615.78.08, userspace updated to 620.70.06
            File.WriteAllText(sysVer, "615.78.08\n");
            string targetSo = Path.Combine(libDir, "libGLX_nvidia.so.620.70.06");
            File.WriteAllBytes(targetSo, [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            File.CreateSymbolicLink(Path.Combine(libDir, "libGLX_nvidia.so.0"), targetSo);

            var mismatch = DriverFingerprint.ProbeNvidiaVersions(sysVer, [libDir]);
            Assert.IsTrue(mismatch.RebootRequired);
            Assert.AreEqual("615.78.08", mismatch.KernelVersion);
            Assert.AreEqual("620.70.06", mismatch.UserspaceVersion);
            Assert.AreEqual("620.70.06", mismatch.EffectiveVersion);
            Assert.IsNotNull(mismatch.RebootReason);

            // Post-reboot (or kernel-only Linux update where driver version stays 620.70.06)
            File.WriteAllText(sysVer, "620.70.06\n");
            var healthy = DriverFingerprint.ProbeNvidiaVersions(sysVer, [libDir]);
            Assert.IsFalse(healthy.RebootRequired);
            Assert.IsNull(healthy.RebootReason);
            Assert.AreEqual("620.70.06", healthy.EffectiveVersion);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_D1_ElfBuildId_And_MesaRebuildDetection()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"sl_d1_elf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] buildIdA = Convert.FromHexString("11223344556677889900aabbccddeeff00112233");
            byte[] buildIdB = Convert.FromHexString("ffeeddccbbaa00998877665544332211ffeeddcc");
            string radvPath = Path.Combine(tmp, "libvulkan_radeon.so");

            WriteMinimalElf64WithBuildId(radvPath, buildIdA);
            string? fullHexA = DriverFingerprint.ReadElfBuildId(radvPath);
            Assert.AreEqual("11223344556677889900aabbccddeeff00112233", fullHexA);

            string? sigA = DriverFingerprint.ProbeMesaBuildSignature(GpuVendor.Amd, [tmp]);
            Assert.AreEqual("1122334455667788", sigA);

            WriteMinimalElf64WithBuildId(radvPath, buildIdB);
            string? sigB = DriverFingerprint.ProbeMesaBuildSignature(GpuVendor.Amd, [tmp]);
            Assert.AreEqual("ffeeddccbbaa0099", sigB);

            // Same Mesa version string ("Mesa 25.0.2"), rebuilt .so (new LLVM / pkgrel) -> caught!
            string stampA = DriverFingerprint.BuildStamp("Mesa 25.0.2", "AMD Radeon RX 7900 XTX", sigA);
            string stampB = DriverFingerprint.BuildStamp("Mesa 25.0.2", "AMD Radeon RX 7900 XTX", sigB);
            Assert.AreEqual("driver updated", DriverFingerprint.CompareStamps(stampA, stampB));
            Assert.IsNull(DriverFingerprint.CompareStamps(stampA, stampA));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_D1_DriverStamp_BackwardCompatibility_And_GpuSwap()
    {
        string d1Current = DriverFingerprint.BuildStamp("620.70.06", "NVIDIA GeForce RTX 3070");
        Assert.DoesNotContain('|', d1Current);
        Assert.AreEqual("620.70.06", DriverFingerprint.ExtractDisplayVersion(d1Current));

        // Pre-v0.4.0 bare version stamp on same driver must NOT be marked stale
        Assert.IsNull(DriverFingerprint.CompareStamps("620.70.06", d1Current));

        // Pre-v0.4.0 older driver stamp MUST be marked "driver updated"
        Assert.AreEqual("driver updated", DriverFingerprint.CompareStamps("615.78.08", d1Current));

        // Same driver version, swapped GPU -> "GPU changed"
        string swappedGpu = DriverFingerprint.BuildStamp("620.70.06", "NVIDIA GeForce RTX 5080");
        Assert.AreEqual("GPU changed", DriverFingerprint.CompareStamps(d1Current, swappedGpu));
    }

    [TestMethod]
    public async Task Test_D1_RebootRequired_BlocksCoordinatorCompile()
    {
        string tmpGameDir = Path.Combine(Path.GetTempPath(), $"sl_d1_game_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpGameDir);
        string fakeExe = Path.Combine(tmpGameDir, "FakeGame.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A]);
        try
        {
            var game = new GameInfo(
                Id: "d1_reboot_test",
                Name: "Reboot Guard Test Game",
                Source: GameSource.Manual,
                InstallPath: tmpGameDir,
                ExecutablePath: fakeExe,
                PrefixPath: null,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 1000,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            var backend = new RebootRequiredFakeBackend();
            var coordinator = new ShaderCompilerCoordinator(new GameManager(Array.Empty<IGameSource>()), backend);

            var updates = new List<CompilationProgress>();
            await foreach (var p in coordinator.CompileGameShadersAsync(game))
            {
                updates.Add(p);
            }

            Assert.IsNotEmpty(updates);
            var terminal = updates[^1];
            Assert.IsTrue(terminal.IsComplete);
            Assert.IsTrue(terminal.Failed);
            Assert.Contains("reboot", terminal.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tmpGameDir, true); } catch { }
        }
    }

    private static void WriteMinimalElf64WithBuildId(string path, ReadOnlySpan<byte> buildId)
    {
        // 64B ELF header + 56B Program Header (PT_NOTE at offset 120) + Note (12B hdr + 4B "GNU\0" + buildId)
        int alignedDesc = (buildId.Length + 3) & ~3;
        int noteLen = 12 + 4 + alignedDesc;
        byte[] buf = new byte[120 + noteLen];

        buf[0] = 0x7F; buf[1] = (byte)'E'; buf[2] = (byte)'L'; buf[3] = (byte)'F';
        buf[4] = 2; // ELF64
        buf[5] = 1; // Little-endian
        buf[6] = 1; // EV_CURRENT
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0x20, 8), 64); // e_phoff
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x36, 2), 56); // e_phentsize
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x38, 2), 1);  // e_phnum

        // Program header at 64: PT_NOTE = 4
        var ph = buf.AsSpan(64, 56);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ph[..4], 4);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(ph.Slice(0x08, 8), 120); // p_offset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(ph.Slice(0x20, 8), (ulong)noteLen); // p_filesz

        // Note at 120: namesz=4, descsz=buildId.Length, type=3 (NT_GNU_BUILD_ID), "GNU\0", buildId
        var note = buf.AsSpan(120, noteLen);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(note[..4], 4);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(note.Slice(4, 4), (uint)buildId.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(note.Slice(8, 4), 3);
        note[12] = (byte)'G'; note[13] = (byte)'N'; note[14] = (byte)'U'; note[15] = 0;
        buildId.CopyTo(note.Slice(16, buildId.Length));

        File.WriteAllBytes(path, buf);
    }

    private sealed class RebootRequiredFakeBackend : IDriverBackend
    {
        public GpuVendor Vendor => GpuVendor.Nvidia;

        public Task<DriverInfo> GetDriverInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverInfo(
                Vendor: GpuVendor.Nvidia,
                DeviceName: "NVIDIA GeForce RTX 3070",
                DriverName: "NVIDIA Proprietary Driver",
                DriverVersion: "620.70.06",
                ShaderCachePath: "/tmp",
                CacheSizeBytes: 0,
                CachedFilesCount: 0,
                SteamShaderCacheSizeBytes: 0,
                SteamShaderCacheFilesCount: 0,
                TotalCacheSizeBytes: 0,
                Status: DriverCacheStatus.RebootRequired,
                StatusMessage: "NVIDIA driver updated (615.78.08 -> 620.70.06) — reboot Linux before compiling shaders.",
                DriverFingerprint: "620.70.06@NVIDIA GeForce RTX 3070",
                RebootRequired: true,
                RebootReason: "NVIDIA driver updated (615.78.08 -> 620.70.06) — reboot Linux before compiling shaders.",
                KernelDriverVersion: "615.78.08",
                UserspaceDriverVersion: "620.70.06"));

        public Task ClearCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAllCachesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearGameCacheAsync(string gameId, GameSource source, string? prefixPath = null, CancellationToken cancellationToken = default, string? installPath = null) => Task.CompletedTask;
        public string GetRecommendedEnvironmentVariables() => string.Empty;
        public Task<(long Bytes, int Files, string Path)> GetGameCacheStatsAsync(string gameId, GameSource source, string? prefixPath = null, string? installPath = null) =>
            Task.FromResult((0L, 0, string.Empty));
    }

    // -------------------------------------------------------------------------
    // E1: Native Linux Oodle (& zlib-ng) Fast Archive Decompression Tests
    // -------------------------------------------------------------------------

    [TestMethod]
    public void Test_E1_Sha256Verification_DeletesCorruptBinary_AndRejectsTamperedArchive()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"sl_e1_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string corruptPath = Path.Combine(tmpDir, NativeCodecs.OodleSoFileName);
            File.WriteAllBytes(corruptPath, [0x7F, (byte)'E', (byte)'L', (byte)'F', 0xDE, 0xAD]);

            Assert.IsFalse(NativeCodecs.VerifyFileSha256(corruptPath, NativeCodecs.OodleSoSha256));

            Assert.ThrowsExactly<InvalidDataException>(() =>
                NativeCodecs.EnsurePinnedCodecFile(
                    tmpDir,
                    NativeCodecs.OodleSoFileName,
                    NativeCodecs.OodleSoSha256,
                    seedDir: tmpDir,
                    downloadAndInstall: () => throw new InvalidDataException("tampered download")));

            Assert.IsFalse(File.Exists(corruptPath), "Corrupt codec file must be deleted and never retained on disk.");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_E1_ZipAndGzipAtomicProvisioning_VerifiesHashesEndToEnd()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"sl_e1_prov_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] fakeOodleBytes = Encoding.UTF8.GetBytes("SHADERLESS_E1_FAKE_OODLE_SO_PAYLOAD_V1");
            string fakeOodleSha = Convert.ToHexStringLower(SHA256.HashData(fakeOodleBytes));
            byte[] zipBytes;
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = zip.CreateEntry(NativeCodecs.OodleZipEntryPath);
                    using var es = entry.Open();
                    es.Write(fakeOodleBytes);
                }
                zipBytes = ms.ToArray();
            }
            string zipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

            string oodleTarget = Path.Combine(tmpDir, NativeCodecs.OodleSoFileName);
            string installed = NativeCodecs.ExtractAndVerifyFromZipBytes(
                zipBytes,
                zipSha,
                NativeCodecs.OodleZipEntryPath,
                fakeOodleSha,
                oodleTarget);
            Assert.AreEqual(oodleTarget, installed);
            Assert.IsTrue(NativeCodecs.VerifyFileSha256(oodleTarget, fakeOodleSha));
            CollectionAssert.AreEqual(fakeOodleBytes, File.ReadAllBytes(oodleTarget));

            // Tampered expected inner hash must throw and must not write target file
            string badZipTarget = Path.Combine(tmpDir, "bad_oodle.so");
            Assert.ThrowsExactly<InvalidDataException>(() =>
                NativeCodecs.ExtractAndVerifyFromZipBytes(
                    zipBytes,
                    zipSha,
                    NativeCodecs.OodleZipEntryPath,
                    new string('0', 64),
                    badZipTarget));
            Assert.IsFalse(File.Exists(badZipTarget));

            // Gzip provisioning & tamper check
            byte[] fakeZlibBytes = Encoding.UTF8.GetBytes("SHADERLESS_E1_FAKE_ZLIBNG_SO_PAYLOAD_V1");
            string fakeZlibSha = Convert.ToHexStringLower(SHA256.HashData(fakeZlibBytes));
            byte[] gzBytes;
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                {
                    gz.Write(fakeZlibBytes);
                }
                gzBytes = ms.ToArray();
            }
            string gzSha = Convert.ToHexStringLower(SHA256.HashData(gzBytes));

            string zlibTarget = Path.Combine(tmpDir, NativeCodecs.ZlibNgSoFileName);
            string installedZlib = NativeCodecs.ExtractAndVerifyFromGzipBytes(gzBytes, gzSha, fakeZlibSha, zlibTarget);
            Assert.AreEqual(zlibTarget, installedZlib);
            Assert.IsTrue(NativeCodecs.VerifyFileSha256(zlibTarget, fakeZlibSha));
            CollectionAssert.AreEqual(fakeZlibBytes, File.ReadAllBytes(zlibTarget));

            string badGzTarget = Path.Combine(tmpDir, "bad_zlib.so");
            Assert.ThrowsExactly<InvalidDataException>(() =>
                NativeCodecs.ExtractAndVerifyFromGzipBytes(gzBytes, gzSha, new string('f', 64), badGzTarget));
            Assert.IsFalse(File.Exists(badGzTarget));
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [TestMethod]
    public void Test_E1_NativeOodle_DirectCAbi_KrakenAndLeviathan_AndCue4ParseIntegration()
    {
        NativeCodecs.EnsureInitialized();

        if (!OperatingSystem.IsLinux() || !Avx2.IsSupported || !Bmi2.X64.IsSupported)
        {
            Assert.Inconclusive("Native Linux x86_64 AVX2+BMI2 Oodle test requires a Linux x64 AVX2+BMI2 CPU.");
            return;
        }

        Assert.IsTrue(NativeCodecs.IsNativeOodleActive, $"Native Oodle should be active: {NativeCodecs.GetStatusSummary()}");
        Assert.IsNotNull(OodleHelper.Instance, "CUE4Parse OodleHelper.Instance must be wired to native Oodle.");

        byte[] expectedPlain = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("DXBC_SHADERLESS_OODLE_NATIVE_LINUX_TEST_BLOCK_0123456789ABCDEF_", 32)));
        Assert.HasCount(2016, expectedPlain);

        byte[] kraken = Convert.FromHexString(
            "8c0600006088005e445842435f53484100003f4445524c4553535f4f4f445f4e41544956455f4c494e55585f544553545f424c4f434b5f303132333435363738394142434445465f4458394142434445465f0000030303fc000001070000030829ff30d8a040");
        byte[] leviathan = Convert.FromHexString(
            "8c0c00006088005e445842435f534841000001070000030829ff00003f4445524c4553535f4f4f445f4e41544956455f4c494e55585f544553545f424c4f434b5f303132333435363738394142434445465f4458394142434445465f0000031818e730d9a040");

        Assert.IsTrue(NativeCodecs.IsLikelyOodleBlockHeader(kraken));
        Assert.IsTrue(NativeCodecs.IsLikelyOodleBlockHeader(leviathan));

        // 1. Direct C ABI span decompression (Kraken)
        byte[] krakenOut = new byte[expectedPlain.Length];
        int decodedKraken = NativeCodecs.TryDecompressOodleNative(kraken, krakenOut);
        Assert.AreEqual(expectedPlain.Length, decodedKraken);
        CollectionAssert.AreEqual(expectedPlain, krakenOut);

        // 2. Direct allocating helper with managed fallback disabled (Leviathan)
        byte[] leviathanOut = NativeCodecs.DecompressOodle(leviathan, expectedPlain.Length, allowManagedFallback: false);
        CollectionAssert.AreEqual(expectedPlain, leviathanOut);

        // 3. CUE4Parse global Compression.Decompress integration (Leviathan)
        byte[] cue4Out = Compression.Decompress(leviathan, expectedPlain.Length, CompressionMethod.Oodle);
        CollectionAssert.AreEqual(expectedPlain, cue4Out);

        // 4. Truncated/corrupt block must fail cleanly without crashing (fuzzSafe: true)
        byte[] corruptOut = new byte[expectedPlain.Length];
        Assert.AreEqual(-1, NativeCodecs.TryDecompressOodleNative(kraken.AsSpan(0, 12), corruptOut));
    }

    [TestMethod]
    public void Test_E1_NativeZlibNg_IntegratesWithCue4Parse()
    {
        NativeCodecs.EnsureInitialized();

        if (!NativeCodecs.IsNativeZlibNgPlatformSupported)
        {
            Assert.Inconclusive("Native Linux x86_64 zlib-ng test requires Linux x64.");
            return;
        }

        Assert.IsTrue(NativeCodecs.IsNativeZlibNgActive, $"Native zlib-ng should be active: {NativeCodecs.GetStatusSummary()}");
        Assert.IsNotNull(ZlibHelper.Instance, "CUE4Parse ZlibHelper.Instance must be wired to native zlib-ng.");

        byte[] original = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("SHADERLESS_ZLIBNG_NATIVE_LINUX_BLOCK_PAYLOAD_DATA_", 84)));
        Assert.IsGreaterThanOrEqualTo(4096, original.Length);

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zs.Write(original);
            }
            compressed = ms.ToArray();
        }

        byte[] decompressed = Compression.Decompress(compressed, original.Length, CompressionMethod.Zlib);
        CollectionAssert.AreEqual(original, decompressed);
    }

    [TestMethod]
    public async Task Test_FastIncrementalDelta_AfterFileOnlyPartialCompile_SkipsFullArchiveReplan_AndClearsPartialNote()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_delta_partial_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "GunsOfEschaton");
        string prefixDir = Path.Combine(tempRoot, "pfx");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(prefixDir);
        string exePath = Path.Combine(installDir, "GunsOfEschaton-Win64-Shipping.exe");
        File.WriteAllBytes(exePath, new byte[1024]);

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            const string gameId = "guns_of_eschaton_delta_test";
            const string drvVersion = "620.73.04";

            var gm = new GameManager();
            var backend = new StubDriverBackend
            {
                Vendor = GpuVendor.Nvidia,
                DriverVersion = drvVersion,
                FakeCacheBytes = 256 * 1024
            };
            var coord = new ShaderCompilerCoordinator(gm, backend);

            var game = new GameInfo(
                Id: gameId,
                Name: "Guns of Eschaton",
                Source: GameSource.Heroic,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: prefixDir,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 325088,
                CompiledShadersCount: 325088,
                LastCompiledAt: DateTime.UtcNow,
                CacheSizeBytes: backend.FakeCacheBytes);

            string cacheDir = ProtonRunner.GetNonSteamShaderCachePath(gameId, prefixDir);
            string leafDir = Path.Combine(cacheDir, "nvidiav1", "GLCache", "deadbeef");
            Directory.CreateDirectory(leafDir);

            byte[] binBytes = new byte[64];
            "CDVN"u8.CopyTo(binBytes.AsSpan(0, 4));
            binBytes[4] = 2;
            byte[] tocBytes = new byte[56];
            "CDVN"u8.CopyTo(tocBytes.AsSpan(0, 4));
            tocBytes[4] = 2;
            string binPath = Path.Combine(leafDir, "shaderless.bin");
            string tocPath = Path.Combine(leafDir, "shaderless.toc");
            File.WriteAllBytes(binPath, binBytes);
            File.WriteAllBytes(tocPath, tocBytes);
            File.WriteAllLines(Path.Combine(cacheDir, "installed-files.txt"), [binPath, tocPath]);
            File.WriteAllText(Path.Combine(tempRoot, "user_settings.py"), "user_settings = {}\n");

            string protonStamp = ProtonRunner.GetProtonStamp(game);
            string buildStamp = ProtonRunner.GetGameBuildStamp(game);
            Assert.IsTrue(ProtonRunner.VerifyCacheInstalled(game).Verified, "Test fixture cache must pass VerifyCacheInstalled.");
            Assert.IsTrue(ProtonRunner.IsRuntimeCacheStampValid(game), "Test fixture runtime stamp must be valid.");

            // Simulate completed file-only static compile (plan.bin with Recorded == 0 + "Partial:" compile-note.txt)
            string planBinPath = Path.Combine(dataDir, "work", gameId, "plan.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(planBinPath)!);
            var staticPlan = new Shaderless.Engine.Plan(
                GameId: gameId,
                IndexContentHash: "deadbeef",
                Platform: "PCD3D_SM6",
                VendorProfile: "nvidia-1",
                Stats: new Shaderless.Engine.PlanStats(
                    Recorded: 0,
                    Generated: 325088,
                    SynthesizedTemplates: 325088,
                    RootSignatures: 64,
                    RootSigRuleVerified: true,
                    StageSets: 325088),
                FilePath: planBinPath);
            Shaderless.Engine.Planning.PlanFile.Write(staticPlan, Array.Empty<Shaderless.Engine.Planning.PsoDb.Rec>());
            RecorderManager.SaveCompileNote(
                gameId,
                "Partial: compiled from the game's files only. Turn on ● Record, play once, then Re-Compile to improve it.");

            var (rsHex, _, rsBlob) = MakeTestShaderBlob(60);
            var (csHex1, _, csBlob1) = MakeTestShaderBlob(61);
            var (csHex2, _, csBlob2) = MakeTestShaderBlob(62);
            var recPso1 = MakeTestComputePso(rsHex, csHex1);
            _ = MakeTestComputePso(rsHex, csHex2);

            string storePath = RecorderManager.RecordingPath(gameId);
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            Shaderless.Engine.Planning.PsoDb.WriteCompact(storePath, [rsBlob, csBlob1, csBlob2, recPso1]);

            RecorderManager.SaveWarmedKeys(
                game,
                [recPso1.Key, "1111111111111111111111111111111111111111"],
                $"{drvVersion}|{protonStamp}");
            gm.SaveGameCompiled(
                gameId,
                325088,
                drvVersion,
                protonStamp,
                buildStamp,
                Shaderless.Engine.Planning.Planner.Version,
                recordedOnly: false);

            var steps = new List<CompilationProgress>();
            await foreach (var p in coord.CompileGameShadersAsync(game, recordedOnly: false))
                steps.Add(p);

            Assert.IsTrue(
                steps.Any(s => s.CurrentAction.Contains("skipping full archive scan", StringComparison.OrdinalIgnoreCase)),
                "Post-static-compile recording must use the fast incremental recorded-delta path instead of re-expanding static archives.");
            Assert.IsFalse(
                steps.Any(s => s.CurrentAction.Contains("Scanning game archives across all supported engines", StringComparison.OrdinalIgnoreCase)),
                "Must NOT re-enter full static archive planning when static DX12 shaders are already warmed.");

            var terminal = steps[^1];
            Assert.IsTrue(terminal.IsComplete);
            Assert.IsFalse(terminal.Failed, terminal.ErrorMessage ?? terminal.CurrentAction);
            Assert.IsNull(RecorderManager.LoadCompileNote(gameId), "Partial compile note must be cleared once recorded PSOs exist.");

            // Session #2 adds new unwarmed recorded PSOs while 6 are already warmed: old plan.bin (Recorded == 0) must NOT resurrect Partial note
            Assert.IsNull(
                ShaderCompilerCoordinator.InferRetroactiveCompileNote(
                    game with { RecordedPsos = 10, NewRecordedPsos = 4 },
                    GpuVendor.Nvidia));
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_CC1_SplitDatabasesIntoBatches_PopulatesExecutableKeys_AndCheckpointsResume()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_cc1_batch_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string workDir = Path.Combine(tempRoot, "work");
        string installDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(installDir);
        string exePath = Path.Combine(installDir, "Game.exe");
        File.WriteAllText(exePath, "fake");

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var (rsHex, _, rsBlob) = MakeTestShaderBlob(70);
            var records = new List<Shaderless.Engine.Planning.PsoDb.Rec> { rsBlob };
            var allKeys = new List<string>();
            for (int i = 0; i < 5; i++)
            {
                var (csHex, _, csBlob) = MakeTestShaderBlob((byte)(71 + i));
                records.Add(csBlob);
                var pso = MakeTestComputePso(rsHex, csHex);
                records.Add(pso);
                allKeys.Add(pso.Key);
            }

            string dbPath = Path.Combine(workDir, "shaderless.db");
            Shaderless.Engine.Planning.PsoDb.WriteCompact(dbPath, records);

            var batches = RecorderManager.SplitDatabasesIntoBatches(
                dbPath,
                "",
                Path.Combine(workDir, "_batches"),
                maxItemsPerBatch: 2);

            Assert.HasCount(3, batches, "5 pipelines split at max 2 per batch should yield 3 batches (2, 2, 1).");
            var unionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in batches)
            {
                Assert.IsNotNull(b.ExecutableKeys, "Each WarmerBatchSlice must populate ExecutableKeys for per-batch checkpointing.");
                Assert.AreEqual(b.ExecutableItemCount, b.ExecutableKeys.Count);
                foreach (var k in b.ExecutableKeys)
                    Assert.IsTrue(unionKeys.Add(k), $"Duplicate key {k} across batch slices.");
            }
            Assert.HasCount(5, unionKeys);

            // Simulate stopping after batch 1 completes: checkpoint batch 1 keys and save StoppedPartial state
            var game = new GameInfo(
                Id: "cc1_batch_game",
                Name: "Batch Resume Game",
                Source: GameSource.Heroic,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: Path.Combine(tempRoot, "pfx"),
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.NeedsCompilation,
                TotalShadersEstimated: 5,
                CompiledShadersCount: 0,
                LastCompiledAt: null);

            RecorderManager.SaveWarmedKeys(game, batches[0].ExecutableKeys!, "595.58|proton-test");
            var gm = new GameManager();
            gm.SaveGameStoppedPartial(game.Id, 2, 5, "595.58", "proton-test", "build-1", Shaderless.Engine.Planning.Planner.Version, recordedOnly: false, gameName: game.Name);

            // Stopped partial state must NEVER falsely short-circuit into incremental recorded-delta fast-path
            Assert.IsFalse(gm.CanUseIncrementalRecordedDelta(game.Id, "595.58", "proton-test", "build-1", Shaderless.Engine.Planning.Planner.Version));

            // Resuming filters out batch 1's 2 already-warmed keys, leaving exactly 3 remaining pipelines
            var (_, unwarmedCount, alreadyWarmedCount) = RecorderManager.FilterDatabasesToUnwarmed(
                dbPath,
                "",
                RecorderManager.LoadWarmedKeys(game.Id, "595.58|proton-test"));
            Assert.AreEqual(3, unwarmedCount);
            Assert.AreEqual(2, alreadyWarmedCount);
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Test_CC1_ClearCache_RemovesExeDirVkd3dCache_AndClearsCompileNote_WhileKeepingRecording()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_cc1_clear_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "game");
        string exeDir = Path.Combine(installDir, "Binaries", "Win64");
        string prefixDir = Path.Combine(tempRoot, "pfx");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(prefixDir);
        string exePath = Path.Combine(exeDir, "Game-Win64-Shipping.exe");
        File.WriteAllText(exePath, "fake");

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            string gameId = "cc1_clear_test";
            var game = new GameInfo(
                Id: gameId,
                Name: "Clear Cache Test",
                Source: GameSource.Heroic,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: prefixDir,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 100,
                CompiledShadersCount: 100,
                LastCompiledAt: DateTime.UtcNow);

            // Seed exe-dir & install-dir vkd3d-proton.cache + .write
            string exeCache = Path.Combine(exeDir, "vkd3d-proton.cache");
            string exeCacheWrite = exeCache + ".write";
            string rootCache = Path.Combine(installDir, "vkd3d-proton.cache");
            File.WriteAllBytes(exeCache, new byte[4096]);
            File.WriteAllBytes(exeCacheWrite, new byte[1024]);
            File.WriteAllBytes(rootCache, new byte[2048]);

            // Seed recording.db, compile-note.txt, warmed keys, and state record
            string recPath = RecorderManager.RecordingPath(gameId);
            Directory.CreateDirectory(Path.GetDirectoryName(recPath)!);
            File.WriteAllBytes(recPath, new byte[8192]);
            RecorderManager.SaveCompileNote(gameId, "Partial: test note");
            RecorderManager.SaveWarmedKeys(game, ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"], "595.58|proton");
            new GameManager().SaveGameCompiled(gameId, 100, "595.58", "proton", "build", 1, false, 100, game.Name);

            var backend = new NvidiaBackend();
            await backend.ClearGameCacheAsync(game.Id, game.Source, game.PrefixPath);
            ProtonRunner.RemoveGameWorkingDirVkd3dCaches(game);

            Assert.IsFalse(File.Exists(exeCache), "exe-dir vkd3d-proton.cache must be deleted by Clear Cache.");
            Assert.IsFalse(File.Exists(exeCacheWrite), "exe-dir vkd3d-proton.cache.write must be deleted by Clear Cache.");
            Assert.IsFalse(File.Exists(rootCache), "install-dir vkd3d-proton.cache must be deleted by Clear Cache.");
            Assert.IsNull(RecorderManager.LoadCompileNote(gameId), "compile-note.txt must be cleared by Clear Cache.");
            Assert.IsEmpty(RecorderManager.LoadWarmedKeys(game.Id, "595.58|proton"), "Warmed keys must be cleared.");
            Assert.IsFalse(new GameManager().LoadStatesSnapshot().ContainsKey(gameId), "games-cache-state.json entry must be removed.");
            Assert.IsTrue(File.Exists(recPath), "Clear Cache MUST preserve games/<id>/recording.db!");
            Assert.AreEqual(8192L, new FileInfo(recPath).Length);
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Test_CC1_ResetGame_DeletesCacheRecordingWorkAndNotes_WhilePreservingArmedRecorderAndAesKey()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_cc1_reset_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "game");
        string exeDir = Path.Combine(installDir, "Binaries", "Win64");
        string prefixDir = Path.Combine(tempRoot, "pfx");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(prefixDir);
        string exePath = Path.Combine(exeDir, "Game.exe");
        File.WriteAllText(exePath, "fake");

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            string gameId = "cc1_reset_test";
            var game = new GameInfo(
                Id: gameId,
                Name: "Reset Test Game",
                Source: GameSource.Heroic,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: prefixDir,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 200,
                CompiledShadersCount: 200,
                LastCompiledAt: DateTime.UtcNow);

            // Seed prefix cache + exe-dir vkd3d cache + armed recorder files + inbox files
            string nonSteamCache = ProtonRunner.GetNonSteamShaderCachePath(gameId, prefixDir);
            string nvLeaf = Path.Combine(nonSteamCache, "nvidiav1", "GLCache", "abc");
            Directory.CreateDirectory(nvLeaf);
            string binFile = Path.Combine(nvLeaf, "test.bin");
            File.WriteAllBytes(binFile, new byte[4096]);
            File.WriteAllLines(Path.Combine(nonSteamCache, "installed-files.txt"), [binFile]);

            string exeVkd3d = Path.Combine(exeDir, "vkd3d-proton.cache");
            string proxyDll = Path.Combine(exeDir, "d3d12.dll");
            string recorderIni = Path.Combine(exeDir, "shaderless.ini");
            string recorderArmed = Path.Combine(exeDir, "shaderless.armed");
            string inboxDb = Path.Combine(exeDir, "shaderless.db");
            string inboxKeys = Path.Combine(exeDir, "shaderless.keys");
            File.WriteAllBytes(exeVkd3d, new byte[2048]);
            File.WriteAllText(proxyDll, "proxy-bytes");
            File.WriteAllText(recorderIni, "enabled=1\n");
            File.WriteAllText(recorderArmed, "1");
            File.WriteAllBytes(inboxDb, new byte[1024]);
            File.WriteAllText(inboxKeys, "key1\n");

            // Seed games/<id>/ files including user aes.key
            string recPath = RecorderManager.RecordingPath(gameId);
            Directory.CreateDirectory(Path.GetDirectoryName(recPath)!);
            File.WriteAllBytes(recPath, new byte[8192]);
            string aesKeyPath = Path.Combine(RecorderManager.GameDir(gameId), "aes.key");
            File.WriteAllText(aesKeyPath, "0xDEADBEEF");
            RecorderManager.SaveCompileNote(gameId, "Stopped partial");
            RecorderManager.SavePlannedCount(gameId, 12345);

            // Seed work/<id>/plan.bin and state record
            string workDir = Path.Combine(dataDir, "work", gameId);
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(Path.Combine(workDir, "plan.bin"), new byte[3072]);
            new GameManager().SaveGameStoppedPartial(gameId, 50, 12345, "595.58", "proton", "build", 1, false, game.Name);

            var backend = new NvidiaBackend();
            var inspection = await GameDataCleaner.InspectResetGameAsync(game, backend);
            Assert.IsTrue(inspection.HasAnythingToReset);
            Assert.IsGreaterThan(0L, inspection.CompiledCacheBytes);
            Assert.IsGreaterThan(0L, inspection.RecordingBytes);
            Assert.IsGreaterThan(0L, inspection.WorkDirBytes);

            await GameDataCleaner.ResetGameAsync(game, backend);

            // Deleted items
            Assert.IsFalse(File.Exists(binFile), "Compiled driver cache must be deleted.");
            Assert.IsFalse(File.Exists(exeVkd3d), "exe-dir vkd3d-proton.cache must be deleted.");
            Assert.IsFalse(File.Exists(inboxDb), "exe-dir shaderless.db inbox must be deleted.");
            Assert.IsFalse(File.Exists(inboxKeys), "exe-dir shaderless.keys must be deleted.");
            Assert.IsFalse(File.Exists(recPath), "games/<id>/recording.db must be deleted by Reset.");
            Assert.IsNull(RecorderManager.LoadCompileNote(gameId));
            Assert.AreEqual(0, RecorderManager.LoadPlannedCount(gameId));
            Assert.IsFalse(Directory.Exists(workDir), "work/<id>/ must be deleted by Reset.");
            Assert.IsFalse(new GameManager().LoadStatesSnapshot().ContainsKey(gameId));

            // Preserved items
            Assert.IsTrue(File.Exists(proxyDll), "Reset must keep armed d3d12.dll.");
            Assert.IsTrue(File.Exists(recorderIni), "Reset must keep shaderless.ini.");
            Assert.IsTrue(File.Exists(recorderArmed), "Reset must keep shaderless.armed.");
            Assert.IsTrue(File.Exists(aesKeyPath), "Reset must preserve user aes.key.");
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task Test_CC1_UninstalledGameCleaner_CleansOrphanedDataAndProxyResidue_NeverTouchesInstalledGamesUserModsOrLinuxNativeSteamApps()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_cc1_cleanup_" + Guid.NewGuid().ToString("N"));
        string home = Path.Combine(tempRoot, "home");
        string dataDir = Path.Combine(home, ".local", "share", "shaderless");
        string steamRoot = Path.Combine(home, ".local", "share", "Steam");
        string steamApps = Path.Combine(steamRoot, "steamapps");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(steamApps, "common"));
        Directory.CreateDirectory(Path.Combine(steamApps, "shadercache"));
        Directory.CreateDirectory(Path.Combine(steamApps, "compatdata"));

        try
        {
            // libraryfolders.vdf with mounted library AND an unmounted offline drive containing app 222222
            File.WriteAllText(Path.Combine(steamApps, "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{steamRoot}}"
                        "apps"
                        {
                            "111111" "1000"
                            "413150" "1000"
                            "1493710" "1000"
                        }
                    }
                    "1"
                    {
                        "path" "/mnt/unmounted_drive_shaderless_test_999/SteamLibrary"
                        "apps"
                        {
                            "222222" "5000"
                        }
                    }
                }
                """);

            // 1. Installed Windows game (111111)
            string instWinDir = Path.Combine(steamApps, "common", "InstalledWinGame");
            Directory.CreateDirectory(instWinDir);
            File.WriteAllText(Path.Combine(instWinDir, "WinGame.exe"), "exe");
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_111111.acf"), "\"AppState\" { \"appid\" \"111111\" \"name\" \"Installed Win Game\" \"installdir\" \"InstalledWinGame\" }");
            Directory.CreateDirectory(Path.Combine(steamApps, "shadercache", "111111"));
            File.WriteAllBytes(Path.Combine(steamApps, "shadercache", "111111", "cache.bin"), new byte[4096]);
            Directory.CreateDirectory(Path.Combine(dataDir, "games", "111111"));
            File.WriteAllBytes(Path.Combine(dataDir, "games", "111111", "recording.db"), new byte[2048]);

            // 2. Installed Linux-native Steam game (413150, NOT in installedGames list!)
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_413150.acf"), "\"AppState\" { \"appid\" \"413150\" \"name\" \"Stardew Valley\" \"installdir\" \"Stardew Valley\" }");
            Directory.CreateDirectory(Path.Combine(steamApps, "shadercache", "413150"));
            File.WriteAllBytes(Path.Combine(steamApps, "shadercache", "413150", "native.bin"), new byte[4096]);

            // 3. Installed Proton tool (1493710, NOT in installedGames list!)
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_1493710.acf"), "\"AppState\" { \"appid\" \"1493710\" \"name\" \"Proton Experimental\" \"installdir\" \"Proton - Experimental\" }");
            Directory.CreateDirectory(Path.Combine(steamApps, "shadercache", "1493710"));
            File.WriteAllBytes(Path.Combine(steamApps, "shadercache", "1493710", "proton.bin"), new byte[4096]);

            // 4. Unmounted-drive game (222222) data in Shaderless
            Directory.CreateDirectory(Path.Combine(dataDir, "games", "222222"));
            File.WriteAllBytes(Path.Combine(dataDir, "games", "222222", "recording.db"), new byte[4096]);

            // 5. Shared compatdata/0
            Directory.CreateDirectory(Path.Combine(steamApps, "compatdata", "0"));
            File.WriteAllText(Path.Combine(steamApps, "compatdata", "0", "shared.txt"), "keep");

            // 6. Uninstalled Steam game 333333 (shadercache with Shaderless stamp + compatdata save + Shaderless data + common dir with ONLY allowlisted residue)
            Directory.CreateDirectory(Path.Combine(steamApps, "shadercache", "333333"));
            File.WriteAllBytes(Path.Combine(steamApps, "shadercache", "333333", "orphan.bin"), new byte[8192]);
            File.WriteAllText(Path.Combine(steamApps, "shadercache", "333333", "shaderless_runtime.stamp"), "stamp");
            Directory.CreateDirectory(Path.Combine(steamApps, "compatdata", "333333", "pfx"));
            string orphanSave = Path.Combine(steamApps, "compatdata", "333333", "pfx", "save.dat");
            File.WriteAllBytes(orphanSave, new byte[1024]);
            Directory.CreateDirectory(Path.Combine(dataDir, "games", "333333"));
            File.WriteAllBytes(Path.Combine(dataDir, "games", "333333", "recording.db"), new byte[4096]);
            Directory.CreateDirectory(Path.Combine(dataDir, "work", "333333"));
            File.WriteAllBytes(Path.Combine(dataDir, "work", "333333", "plan.bin"), new byte[2048]);
            string emptyUninstalledCommon = Path.Combine(steamApps, "common", "UninstalledEmptyGame");
            Directory.CreateDirectory(Path.Combine(emptyUninstalledCommon, "Binaries"));
            File.WriteAllText(Path.Combine(emptyUninstalledCommon, "Binaries", "shaderless.ini"), "enabled=1");
            File.WriteAllBytes(Path.Combine(emptyUninstalledCommon, "Binaries", "vkd3d-proton.cache"), new byte[4096]);

            // 7. Uninstalled Steam game folder with user mods + non-Shaderless d3d12.dll (must delete ONLY allowlisted Shaderless files!)
            string moddedCommon = Path.Combine(steamApps, "common", "UninstalledModdedGame");
            Directory.CreateDirectory(Path.Combine(moddedCommon, "reframework"));
            string modFile = Path.Combine(moddedCommon, "reframework", "dinput8.dll");
            string thirdPartyD3d12 = Path.Combine(moddedCommon, "d3d12.dll");
            string residueIni = Path.Combine(moddedCommon, "shaderless.ini");
            string residueVkd3d = Path.Combine(moddedCommon, "vkd3d-proton.cache");
            File.WriteAllBytes(modFile, new byte[2048]);
            File.WriteAllText(thirdPartyD3d12, "THIRD_PARTY_RESHADE_NOT_SHADERLESS");
            File.WriteAllText(residueIni, "enabled=1");
            File.WriteAllBytes(residueVkd3d, new byte[4096]);

            // 8. Untouched non-Shaderless Steam game (555555), Proton-only vkd3d folder, and 0 B / dev-test metadata entries
            //    -> NONE of these should show up in plan.Entries, untouched caches must NOT be deleted, and 0 B/test JSON keys are pruned silently!
            Directory.CreateDirectory(Path.Combine(steamApps, "shadercache", "555555"));
            string untouchedSteamBin = Path.Combine(steamApps, "shadercache", "555555", "untouched.bin");
            File.WriteAllBytes(untouchedSteamBin, new byte[8192]);
            string untouchedVkd3dDir = Path.Combine(steamApps, "common", "UntouchedVkd3dOnly");
            Directory.CreateDirectory(untouchedVkd3dDir);
            string untouchedVkd3dFile = Path.Combine(untouchedVkd3dDir, "vkd3d-proton.cache");
            File.WriteAllBytes(untouchedVkd3dFile, new byte[4096]);
            string stateJsonPath = Path.Combine(dataDir, "games-cache-state.json");
            File.WriteAllText(stateJsonPath, """
                {
                  "666666": { "State": 1, "CompiledCount": 10 },
                  "test_compiled_sl_fake": { "State": 1, "CompiledCount": 10 }
                }
                """);

            var installedWinGame = new GameInfo(
                Id: "111111",
                Name: "Installed Win Game",
                Source: GameSource.Steam,
                InstallPath: instWinDir,
                ExecutablePath: Path.Combine(instWinDir, "WinGame.exe"),
                PrefixPath: Path.Combine(steamApps, "compatdata", "111111"),
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 100,
                CompiledShadersCount: 100,
                LastCompiledAt: DateTime.UtcNow);

            var plan = await GameDataCleaner.ScanOrphanedGamesAsync(
                [installedWinGame],
                includeCompatData: false,
                homeOverride: home,
                dataDirOverride: dataDir);

            // Ironclad protections + strict Shaderless-only filter (> 0 B, zero non-Shaderless Steam caches, zero dev-test/0 B rows)
            Assert.IsFalse(plan.Entries.Any(e => e.GameId is "111111" or "413150" or "1493710" or "222222" or "0"),
                "Installed Windows games, Linux-native Steam games, Proton runtimes, unmounted-drive apps, and compatdata/0 must NEVER appear in cleanup plan.");
            Assert.IsFalse(plan.Entries.Any(e => e.GameId is "555555" or "common:UntouchedVkd3dOnly" or "666666" or "test_compiled_sl_fake"),
                "Untouched non-Shaderless Steam caches, Proton-only vkd3d folders, 0 B state entries, and dev-test IDs must NOT appear in visible cleanup list.");
            Assert.IsTrue(plan.Entries.All(e => e.TotalBytes(false) > 0), "Every visible cleanup entry must occupy > 0 B on disk.");
            Assert.IsTrue(plan.Entries.Any(e => e.GameId == "333333"), "Uninstalled Shaderless game 333333 must be detected.");

            var (cleaned, freed) = await GameDataCleaner.CleanOrphanedGamesAsync(plan, includeCompatData: false, dataDirOverride: dataDir);
            Assert.IsGreaterThanOrEqualTo(2, cleaned);
            Assert.IsGreaterThan(0L, freed);

            // Untouched non-Shaderless caches survived untouched, while 0 B / dev-test metadata entries were silently pruned
            Assert.IsTrue(File.Exists(untouchedSteamBin), "Non-Shaderless Steam shadercache must remain untouched.");
            Assert.IsTrue(File.Exists(untouchedVkd3dFile), "Proton-only vkd3d-proton.cache without Shaderless markers must remain untouched.");
            string stateAfter = File.ReadAllText(stateJsonPath);
            Assert.IsFalse(stateAfter.Contains("666666", StringComparison.Ordinal), "0 B orphaned state key should be silently pruned.");
            Assert.IsFalse(stateAfter.Contains("test_compiled_sl_fake", StringComparison.Ordinal), "Dev-test state key should be silently pruned.");

            // Uninstalled leftovers removed
            Assert.IsFalse(Directory.Exists(Path.Combine(steamApps, "shadercache", "333333")));
            Assert.IsFalse(Directory.Exists(Path.Combine(dataDir, "games", "333333")));
            Assert.IsFalse(Directory.Exists(Path.Combine(dataDir, "work", "333333")));
            Assert.IsFalse(Directory.Exists(emptyUninstalledCommon), "Common dir containing ONLY allowlisted Shaderless files should be pruned once empty.");

            // Compatdata OFF by default -> local save preserved
            Assert.IsTrue(File.Exists(orphanSave), "Compatdata save must remain untouched when includeCompatData is false.");

            // Modded uninstalled game: allowlisted residue deleted, user mods & non-Shaderless DLL preserved!
            Assert.IsFalse(File.Exists(residueIni));
            Assert.IsFalse(File.Exists(residueVkd3d));
            Assert.IsTrue(File.Exists(modFile), "User mod file MUST survive cleanup.");
            Assert.IsTrue(File.Exists(thirdPartyD3d12), "Non-Shaderless third-party d3d12.dll MUST survive cleanup.");

            // Protected games completely untouched
            Assert.IsTrue(File.Exists(Path.Combine(steamApps, "shadercache", "111111", "cache.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(dataDir, "games", "111111", "recording.db")));
            Assert.IsTrue(File.Exists(Path.Combine(steamApps, "shadercache", "413150", "native.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(steamApps, "shadercache", "1493710", "proton.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(dataDir, "games", "222222", "recording.db")));
            Assert.IsTrue(File.Exists(Path.Combine(steamApps, "compatdata", "0", "shared.txt")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Test_CC1_GameExitMonitor_SmartDeltaThreshold_DefersTinyCachedDeltas_WhenConfigured()
    {
        var cachedGame = new GameInfo(
            Id: "delta_test",
            Name: "Delta Threshold Game",
            Source: GameSource.Steam,
            InstallPath: "/tmp/game",
            ExecutablePath: "/tmp/game/Game.exe",
            PrefixPath: "/tmp/pfx",
            BannerPath: null,
            Engine: GameEngine.UnrealEngine5,
            State: CacheState.Cached,
            TotalShadersEstimated: 1000,
            CompiledShadersCount: 1000,
            LastCompiledAt: DateTime.UtcNow,
            NewRecordedPsos: 4);

        // Cached game with 4 tiny unwarmed PSOs deferred when minDelta=25
        Assert.IsFalse(GameExitMonitor.ShouldAutoCompileAfterExit(cachedGame, newlyImported: 4, minDeltaForCachedGame: 25));
        // Once unwarmed PSOs reach threshold (25), auto-compile triggers
        Assert.IsTrue(GameExitMonitor.ShouldAutoCompileAfterExit(cachedGame with { NewRecordedPsos = 25 }, newlyImported: 4, minDeltaForCachedGame: 25));

        // Full-archive-pass cached game uses higher threshold (200)
        Assert.IsFalse(GameExitMonitor.ShouldAutoCompileAfterExit(cachedGame with { NewRecordedPsos = 50 }, newlyImported: 50, minDeltaForCachedGame: 25, requiresFullArchivePass: true));
        Assert.IsTrue(GameExitMonitor.ShouldAutoCompileAfterExit(cachedGame with { NewRecordedPsos = 200 }, newlyImported: 10, minDeltaForCachedGame: 25, requiresFullArchivePass: true));

        // Uncompiled, stale, or stopped-partial games trigger immediately even for 1 recorded PSO
        var stoppedPartial = cachedGame with { State = CacheState.NeedsCompilation, IsStoppedPartial = true, NewRecordedPsos = 1 };
        Assert.IsTrue(GameExitMonitor.ShouldAutoCompileAfterExit(stoppedPartial, newlyImported: 1, minDeltaForCachedGame: 25));
    }

    [TestMethod]
    public void Test_SaveWarmedKeys_ReplacesGhostKeysOnCleanReset_AndMergesOnPreservedOrIncremental()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "shaderless_save_warmed_reset_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string installDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installDir);
        string exePath = Path.Combine(installDir, "Game.exe");
        File.WriteAllText(exePath, "fake");

        string? prevOverride = Shaderless.Core.AppPaths.TestDataDirOverride;
        Shaderless.Core.AppPaths.TestDataDirOverride = dataDir;
        try
        {
            var game = new GameInfo(
                Id: "reset_warmed_keys_test",
                Name: "Reset Warmed Keys Game",
                Source: GameSource.Steam,
                InstallPath: installDir,
                ExecutablePath: exePath,
                PrefixPath: null,
                BannerPath: null,
                Engine: GameEngine.UnrealEngine5,
                State: CacheState.Cached,
                TotalShadersEstimated: 100,
                CompiledShadersCount: 100,
                LastCompiledAt: DateTime.UtcNow);

            const string stamp = "620.73.04|/proton|6336512|7180288";
            string oldGhost1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            string oldGhost2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            string newKey1 = "cccccccccccccccccccccccccccccccccccccccc";
            string newKey2 = "dddddddddddddddddddddddddddddddddddddddd";

            // Seed old keys from a prior compile
            RecorderManager.SaveWarmedKeys(game, [oldGhost1, oldGhost2], stamp);
            Assert.HasCount(2, RecorderManager.LoadWarmedKeys(game.Id, stamp));

            // Clean full reset (replaceExistingKeys: true) must drop wiped old keys even on the same runtimeStamp
            RecorderManager.SaveWarmedKeys(game, [newKey1], stamp, replaceExistingKeys: true);
            var afterClean = RecorderManager.LoadWarmedKeys(game.Id, stamp);
            Assert.HasCount(1, afterClean);
            Assert.Contains(newKey1, afterClean);
            Assert.DoesNotContain(oldGhost1, afterClean, "Clean reset must not retain ghost keys from a wiped cache.");
            Assert.DoesNotContain(oldGhost2, afterClean, "Clean reset must not retain ghost keys from a wiped cache.");

            // Incremental / preserved compile (replaceExistingKeys: false) must merge new keys onto existing keys
            RecorderManager.SaveWarmedKeys(game, [newKey2], stamp, replaceExistingKeys: false);
            var afterMerge = RecorderManager.LoadWarmedKeys(game.Id, stamp);
            Assert.HasCount(2, afterMerge);
            Assert.Contains(newKey1, afterMerge);
            Assert.Contains(newKey2, afterMerge);
        }
        finally
        {
            Shaderless.Core.AppPaths.TestDataDirOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

