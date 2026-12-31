using System.Diagnostics;
using Shaderless.Core.Models;

namespace Shaderless.Core.Drivers;

public class NvidiaBackend : IDriverBackend
{
    public GpuVendor Vendor => GpuVendor.Nvidia;

    public async Task<DriverInfo> GetDriverInfoAsync(CancellationToken cancellationToken = default)
    {
        string deviceName = "NVIDIA GeForce GPU";
        var nvProbe = DriverFingerprint.ProbeNvidiaVersions();
        string driverVersion = nvProbe.EffectiveVersion ?? "Unknown";
        bool rebootRequired = nvProbe.RebootRequired;
        string? rebootReason = nvProbe.RebootReason;

        // Fast kernel /proc read for GPU model (0.02 ms, avoids waking idle GPUs or spawning nvidia-smi repeatedly)
        try
        {
            if (Directory.Exists("/proc/driver/nvidia/gpus"))
            {
                foreach (var gpuDir in Directory.EnumerateDirectories("/proc/driver/nvidia/gpus"))
                {
                    string infoFile = Path.Combine(gpuDir, "information");
                    if (!File.Exists(infoFile)) continue;
                    foreach (var line in File.ReadLines(infoFile))
                    {
                        if (line.StartsWith("Model:", StringComparison.OrdinalIgnoreCase))
                        {
                            string model = line["Model:".Length..].Trim();
                            if (!string.IsNullOrWhiteSpace(model))
                            {
                                deviceName = model;
                                break;
                            }
                        }
                    }
                    if (deviceName != "NVIDIA GeForce GPU")
                        break;
                }
            }
        }
        catch { }

        if (driverVersion == "Unknown" || deviceName == "NVIDIA GeForce GPU")
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "nvidia-smi",
                        Arguments = "--query-gpu=gpu_name,driver_version --format=csv,noheader",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                proc.Start();
                var outputTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
                var errTask = proc.StandardError.ReadToEndAsync(cancellationToken);
                await proc.WaitForExitAsync(cancellationToken);
                string output = await outputTask;
                string stderr = await errTask;

                if (DriverFingerprint.ContainsNvmlVersionMismatch(output) ||
                    DriverFingerprint.ContainsNvmlVersionMismatch(stderr))
                {
                    rebootRequired = true;
                    rebootReason ??= "NVIDIA driver updated on disk (NVML driver/library mismatch) — reboot Linux before compiling shaders.";
                }
                else
                {
                    var parts = output.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length >= 2)
                    {
                        if (deviceName == "NVIDIA GeForce GPU" && !string.IsNullOrWhiteSpace(parts[0]))
                            deviceName = parts[0];
                        if (driverVersion == "Unknown" && !string.IsNullOrWhiteSpace(parts[1]))
                            driverVersion = parts[1];
                    }
                }
            }
            catch { }
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string xdgCache = Shaderless.Core.AppPaths.GetXdgCacheHome(home);
        string globalCachePath = Path.Combine(xdgCache, "nvidia", "GLCache");
        if (!Directory.Exists(globalCachePath))
        {
            string fallbackCache = Path.Combine(home, ".cache", "nvidia", "GLCache");
            if (Directory.Exists(fallbackCache))
            {
                globalCachePath = fallbackCache;
            }
            else
            {
                string legacyPath = Path.Combine(home, ".nv", "GLCache");
                if (Directory.Exists(legacyPath))
                {
                    globalCachePath = legacyPath;
                }
            }
        }

        long globalSize = 0;
        int globalFiles = 0;

        if (Directory.Exists(globalCachePath))
        {
            try
            {
                var files = Directory.GetFiles(globalCachePath, "*", SearchOption.AllDirectories);
                var summed = ProtonRunner.SumUniqueFileBytes(files);
                globalSize = summed.Bytes;
                globalFiles = summed.UniqueFiles;
            }
            catch { }
        }

        // Measure Steam per-game shader caches across Native & Flatpak Steam
        long steamSize = 0;
        int steamFiles = 0;
        var allSteamFiles = new List<string>();
        foreach (var steamShaderCache in ProtonRunner.GetAllSteamShaderCacheRoots())
        {
            try
            {
                allSteamFiles.AddRange(Directory.GetFiles(steamShaderCache, "*", SearchOption.AllDirectories)
                    .Where(ProtonRunner.IsCompiledShaderCacheFile));
            }
            catch { }
        }
        if (allSteamFiles.Count > 0)
        {
            var summedSteam = ProtonRunner.SumUniqueFileBytes(allSteamFiles);
            steamSize = summedSteam.Bytes;
            steamFiles = summedSteam.UniqueFiles;
        }

        long totalSize = globalSize + steamSize;
        int totalFiles = globalFiles + steamFiles;

        var status = DriverCacheStatus.Healthy;
        string? message = null;

        if (rebootRequired)
        {
            status = DriverCacheStatus.RebootRequired;
            message = rebootReason;
        }
        else if (totalFiles == 0)
        {
            status = DriverCacheStatus.InvalidatedByUpdate;
            message = "Cache is currently empty or recently cleared after a driver update.";
        }

        string fingerprint = DriverFingerprint.BuildStamp(driverVersion, deviceName);

        return new DriverInfo(
            Vendor: GpuVendor.Nvidia,
            DeviceName: deviceName,
            DriverName: "NVIDIA Proprietary Driver",
            DriverVersion: driverVersion,
            ShaderCachePath: globalCachePath,
            CacheSizeBytes: globalSize,
            CachedFilesCount: globalFiles,
            SteamShaderCacheSizeBytes: steamSize,
            SteamShaderCacheFilesCount: steamFiles,
            TotalCacheSizeBytes: totalSize,
            Status: status,
            StatusMessage: message,
            DriverFingerprint: fingerprint,
            RebootRequired: rebootRequired,
            RebootReason: rebootReason,
            KernelDriverVersion: nvProbe.KernelVersion,
            UserspaceDriverVersion: nvProbe.UserspaceVersion
        );
    }

    public async Task<(long Bytes, int Files, string Path)> GetGameCacheStatsAsync(string gameId, GameSource source, string? prefixPath = null, string? installPath = null)
    {
        return await Task.Run(() =>
        {
            string targetPath = source == GameSource.Steam
                ? ProtonRunner.GetSteamShaderCachePath(gameId, installPath, prefixPath)
                : ProtonRunner.GetNonSteamShaderCachePath(gameId, prefixPath);

            if (Directory.Exists(targetPath))
            {
                try
                {
                    var files = Directory.GetFiles(targetPath, "*", SearchOption.AllDirectories)
                        .Where(ProtonRunner.IsCompiledShaderCacheFile)
                        .ToArray();
                    var summed = ProtonRunner.SumUniqueFileBytes(files);
                    return (summed.Bytes, summed.UniqueFiles, targetPath);
                }
                catch { }
            }

            return (0L, 0, string.Empty);
        });
    }

    public async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        var info = await GetDriverInfoAsync(cancellationToken);
        if (Directory.Exists(info.ShaderCachePath))
        {
            await Task.Run(() =>
            {
                var dirs = Directory.GetDirectories(info.ShaderCachePath);
                foreach (var dir in dirs)
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
                var files = Directory.GetFiles(info.ShaderCachePath);
                foreach (var file in files)
                {
                    try { File.Delete(file); } catch { }
                }
            }, cancellationToken);
        }
    }

    public async Task ClearGameCacheAsync(string gameId, GameSource source, string? prefixPath = null, CancellationToken cancellationToken = default, string? installPath = null)
    {
        await Task.Run(() =>
        {
            if (source == GameSource.Steam)
            {
                string targetPath = ProtonRunner.GetSteamShaderCachePath(gameId, installPath, prefixPath);
                if (!string.IsNullOrEmpty(targetPath) && Directory.Exists(targetPath))
                {
                    string manifest = Path.Combine(targetPath, "installed-files.txt");
                    if (File.Exists(manifest))
                    {
                        foreach (var p in File.ReadAllLines(manifest).Where(l => l.Length > 0))
                        {
                            try { if (File.Exists(p)) File.Delete(p); } catch { }
                            if (p.EndsWith(".cache", StringComparison.OrdinalIgnoreCase))
                                ProtonRunner.DeleteVkd3dWriteCompanionsCaseInsensitive(p);
                        }
                    }
                    foreach (var subDir in Directory.GetDirectories(targetPath))
                    {
                        string name = Path.GetFileName(subDir);
                        if (name.StartsWith("fozpipelines", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("fozmedia", StringComparison.OrdinalIgnoreCase))
                            continue;
                        try { Directory.Delete(subDir, true); } catch { }
                    }
                    foreach (var file in Directory.GetFiles(targetPath))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            else
            {
                string effectivePrefix = !string.IsNullOrEmpty(prefixPath)
                    ? prefixPath
                    : Path.Combine(Shaderless.Core.AppPaths.DataDir, "prefixes", gameId);
                ProtonRunner.RemoveInstalledCaches(effectivePrefix, gameId);
                string targetPath = ProtonRunner.GetNonSteamShaderCachePath(gameId, prefixPath);
                if (Directory.Exists(targetPath))
                {
                    try { Directory.Delete(targetPath, true); } catch { }
                }
            }
            Shaderless.Core.Games.RecorderManager.ClearWarmedKeys(gameId);
            Shaderless.Core.Games.RecorderManager.SaveCompileNote(gameId, null);
            new Shaderless.Core.Games.GameManager().RemoveGameState(gameId);
        }, cancellationToken);
    }

    public async Task ClearAllCachesAsync(CancellationToken cancellationToken = default)
    {
        // 1. Clear Global GPU Driver Cache
        await ClearCacheAsync(cancellationToken);

        // 2. Clear All Steam Game Shader Caches across Native & Flatpak Steam
        await Task.Run(() =>
        {
            foreach (var steamShaderCache in ProtonRunner.GetAllSteamShaderCacheRoots())
            {
                var dirs = Directory.GetDirectories(steamShaderCache);
                foreach (var dir in dirs)
                {
                    try
                    {
                        string manifest = Path.Combine(dir, "installed-files.txt");
                        if (File.Exists(manifest))
                        {
                            foreach (var p in File.ReadAllLines(manifest).Where(l => l.Length > 0))
                            {
                                try { if (File.Exists(p)) File.Delete(p); } catch { }
                                if (p.EndsWith(".cache", StringComparison.OrdinalIgnoreCase))
                                    ProtonRunner.DeleteVkd3dWriteCompanionsCaseInsensitive(p);
                            }
                        }
                        Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            Shaderless.Core.Games.RecorderManager.ClearAllCompileMetadataKeepRecordings();
            new Shaderless.Core.Games.GameManager().ClearAllGameStates();
        }, cancellationToken);
    }

    public string GetRecommendedEnvironmentVariables()
    {
        var settings = Shaderless.Core.SettingsManager.Load();
        return $"__GL_SHADER_DISK_CACHE=1\n__GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1\n__GL_SHADER_DISK_CACHE_SIZE={settings.MaxCacheSizeBytes}";
    }
}
