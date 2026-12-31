using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using CUE4Parse.Compression;
using OodleDotNet;
using ZlibngDotNet;

namespace Shaderless.Core.Codecs;

public sealed record NativeCodecStatus(
    bool CpuSupportsNativeOodle,
    bool NativeOodleLoaded,
    string? OodleLibraryPath,
    string OodleDetail,
    bool NativeZlibNgLoaded,
    string? ZlibNgLibraryPath,
    string? ZlibNgVersion,
    string ZlibNgDetail);

/// <summary>
/// Clean-room native Linux x86_64 codec loader and direct C ABI wrapper for Oodle (<c>liboodle-data-shared.so</c>
/// from open-source OodleUE) and <c>zlib-ng</c> (<c>libz-ng.so</c> / system <c>libz-ng.so.2</c>).
/// Wires verified native libraries into <see cref="OodleHelper"/> and <see cref="ZlibHelper"/> so CUE4Parse
/// archive readers run at native C/AVX2 speed on Linux, and exposes a zero-allocation <c>OodleLZ_Decompress</c>
/// wrapper for Shaderless's own archive readers.
/// Never loads any binary from a game's installation folder.
/// </summary>
public static class NativeCodecs
{
    public const string OodleSoFileName = "liboodle-data-shared.so";
    public const string OodleReleaseZipUrl = "https://github.com/WorkingRobot/OodleUE/releases/download/2026-06-04-1357/gcc-x64-release.zip";
    public const string OodleZipEntryPath = "lib/liboodle-data-shared.so";
    public const string OodleReleaseZipSha256 = "458c66945ea6124d4f6fcf64cec5601ab230f61f6677a6ecab6cca621a9d0e11";
    public const string OodleSoSha256 = "f21d70299bbe873f63e8aef778b30f4dee6dec1fc09140c185caf1f8d153f771";

    public const string ZlibNgSoFileName = "libz-ng.so";
    public const string ZlibNgReleaseGzUrl = "https://github.com/NotOfficer/Zlib-ng.NET/releases/download/1.0.0/libz-ng.so.gz";
    public const string ZlibNgReleaseGzSha256 = "b2b44a41c6789824f4f46130b3a08f47ea650a478098dc902213249ac5805de6";
    public const string ZlibNgSoSha256 = "583a6e04521b0406e2940f4ec61353f03bcf244c10f54038c352f300ab7bbb19";

    private const long DownloadRetryCooldownMs = 5 * 60 * 1000;

    private static readonly string[] TrustedSystemZlibNgPaths =
    [
        "/usr/lib/libz-ng.so.2",
        "/usr/lib64/libz-ng.so.2",
        "/usr/lib/x86_64-linux-gnu/libz-ng.so.2",
        "/lib/x86_64-linux-gnu/libz-ng.so.2"
    ];

    private static readonly Lock Gate = new();

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static readonly AsyncLocal<string?> _testCodecsDirOverride = new();
    private static readonly AsyncLocal<string?> _testSeedDirOverride = new();

    private static volatile bool _oodleLoaded;
    private static volatile bool _zlibLoaded;
    private static long _lastOodleDownloadFailTick;
    private static long _lastZlibDownloadFailTick;

    private static string? _oodleLibraryPath;
    private static string _oodleDetail = "Not initialized";
    private static string? _zlibLibraryPath;
    private static string? _zlibVersion;
    private static string _zlibDetail = "Not initialized";

    private static unsafe delegate* unmanaged[Cdecl]<
        byte*, nint,
        byte*, nint,
        int, int, int,
        nint, nint,
        nint, nint,
        nint, nint,
        int, nint> _oodleDecompressFn;

    internal static string? TestCodecsDirOverride
    {
        get => _testCodecsDirOverride.Value;
        set => _testCodecsDirOverride.Value = value;
    }

    internal static string? TestSeedDirOverride
    {
        get => _testSeedDirOverride.Value;
        set => _testSeedDirOverride.Value = value;
    }

    public static bool IsNativeOodleCpuSupported =>
        OperatingSystem.IsLinux() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Avx2.IsSupported &&
        Bmi2.X64.IsSupported;

    public static bool IsNativeZlibNgPlatformSupported =>
        OperatingSystem.IsLinux() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public static string CodecsDir =>
        !string.IsNullOrEmpty(TestCodecsDirOverride)
            ? TestCodecsDirOverride
            : Path.Combine(AppPaths.PersistentDataDir, "codecs");

    public static unsafe bool IsNativeOodleActive => _oodleDecompressFn != null;

    public static bool IsNativeZlibNgActive => ZlibHelper.Instance != null;

    /// <summary>
    /// Standard Oodle LZ quantum block header check (low 6 bits 0x0C, compressor id &lt; 13).
    /// </summary>
    public static bool IsLikelyOodleBlockHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && (data[0] & 0x3F) == 0x0C && (data[1] & 0x7F) < 13;

    public static bool VerifyFileSha256(string filePath, string expectedLowerHexSha256)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(expectedLowerHexSha256))
            return false;

        if (!File.Exists(filePath))
            return false;

        try
        {
            using var fs = File.OpenRead(filePath);
            string actual = Convert.ToHexStringLower(SHA256.HashData(fs));
            return string.Equals(actual, expectedLowerHexSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static string ExtractAndVerifyFromZipBytes(
        ReadOnlySpan<byte> zipBytes,
        string? expectedZipSha256,
        string zipEntryPath,
        string expectedSoSha256,
        string targetFilePath)
    {
        if (!string.IsNullOrEmpty(expectedZipSha256))
        {
            string actualZipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            if (!string.Equals(actualZipSha, expectedZipSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Downloaded Oodle archive failed SHA-256 verification (got {actualZipSha}).");
        }

        byte[] soBytes;
        using (var ms = new MemoryStream(zipBytes.ToArray(), writable: false))
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            var entry = archive.GetEntry(zipEntryPath)
                ?? archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.Replace('\\', '/'), zipEntryPath, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Expected entry '{zipEntryPath}' was not found inside Oodle archive.");

            using var entryStream = entry.Open();
            using var outMs = new MemoryStream((int)Math.Clamp(entry.Length, 0, 64 * 1024 * 1024));
            entryStream.CopyTo(outMs);
            soBytes = outMs.ToArray();
        }

        string actualSoSha = Convert.ToHexStringLower(SHA256.HashData(soBytes));
        if (!string.Equals(actualSoSha, expectedSoSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Extracted {Path.GetFileName(targetFilePath)} failed SHA-256 verification (got {actualSoSha}).");

        WriteVerifiedAtomically(soBytes, expectedSoSha256, targetFilePath);
        return targetFilePath;
    }

    internal static string ExtractAndVerifyFromGzipBytes(
        ReadOnlySpan<byte> gzBytes,
        string? expectedGzSha256,
        string expectedSoSha256,
        string targetFilePath)
    {
        if (!string.IsNullOrEmpty(expectedGzSha256))
        {
            string actualGzSha = Convert.ToHexStringLower(SHA256.HashData(gzBytes));
            if (!string.Equals(actualGzSha, expectedGzSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Downloaded zlib-ng archive failed SHA-256 verification (got {actualGzSha}).");
        }

        byte[] soBytes;
        using (var ms = new MemoryStream(gzBytes.ToArray(), writable: false))
        using (var gz = new GZipStream(ms, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            gz.CopyTo(outMs);
            soBytes = outMs.ToArray();
        }

        string actualSoSha = Convert.ToHexStringLower(SHA256.HashData(soBytes));
        if (!string.Equals(actualSoSha, expectedSoSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Extracted {Path.GetFileName(targetFilePath)} failed SHA-256 verification (got {actualSoSha}).");

        WriteVerifiedAtomically(soBytes, expectedSoSha256, targetFilePath);
        return targetFilePath;
    }

    internal static string EnsurePinnedCodecFile(
        string codecsDir,
        string fileName,
        string expectedSoSha256,
        string? seedDir,
        Func<string> downloadAndInstall)
    {
        string targetPath = Path.Combine(codecsDir, fileName);
        if (VerifyFileSha256(targetPath, expectedSoSha256))
            return targetPath;

        if (File.Exists(targetPath))
        {
            try { File.Delete(targetPath); } catch { }
        }

        string resolvedSeedDir = string.IsNullOrWhiteSpace(seedDir) ? AppContext.BaseDirectory : seedDir;
        string seedPath = Path.Combine(resolvedSeedDir, fileName);
        if (!string.Equals(Path.GetFullPath(seedPath), Path.GetFullPath(targetPath), StringComparison.Ordinal) &&
            VerifyFileSha256(seedPath, expectedSoSha256))
        {
            byte[] seedBytes = File.ReadAllBytes(seedPath);
            WriteVerifiedAtomically(seedBytes, expectedSoSha256, targetPath);
            return targetPath;
        }

        string installedPath = downloadAndInstall();
        if (!VerifyFileSha256(installedPath, expectedSoSha256))
        {
            try { if (File.Exists(installedPath)) File.Delete(installedPath); } catch { }
            throw new InvalidDataException($"{fileName} failed SHA-256 verification after provisioning.");
        }

        return installedPath;
    }

    /// <summary>
    /// Thread-safe, idempotent initializer for native Linux Oodle and zlib-ng codecs.
    /// Safe to call repeatedly: once loaded, returns immediately without locking.
    /// On offline or unsupported-CPU hosts, falls back cleanly to CUE4Parse managed decoders without throwing.
    /// </summary>
    public static void EnsureInitialized(bool loadZlibNg = true)
    {
        bool oodleDone = !IsNativeOodleCpuSupported || _oodleLoaded || IsInCooldown(_lastOodleDownloadFailTick);
        bool zlibDone = !loadZlibNg || !IsNativeZlibNgPlatformSupported || _zlibLoaded || IsInCooldown(_lastZlibDownloadFailTick);
        if (oodleDone && zlibDone)
            return;

        lock (Gate)
        {
            InitializeOodleLocked();
            if (loadZlibNg)
                InitializeZlibNgLocked();
        }
    }

    private static unsafe void InitializeOodleLocked()
    {
        if (!IsNativeOodleCpuSupported)
        {
            _oodleDetail = !OperatingSystem.IsLinux()
                ? "Non-Linux platform"
                : "Managed fallback (CPU lacks AVX2/BMI2)";
            return;
        }

        if (_oodleLoaded && _oodleDecompressFn != null && OodleHelper.Instance != null)
            return;

        if (OodleHelper.Instance != null)
        {
            if (_oodleDecompressFn == null && OodleHelper.Instance.Handle != IntPtr.Zero)
            {
                nint export = NativeLibrary.GetExport(OodleHelper.Instance.Handle, "OodleLZ_Decompress");
                _oodleDecompressFn = (delegate* unmanaged[Cdecl]<
                    byte*, nint, byte*, nint,
                    int, int, int,
                    nint, nint, nint, nint, nint, nint, int, nint>)export;
            }
            _oodleLoaded = _oodleDecompressFn != null;
            if (_oodleLoaded && _oodleDetail == "Not initialized")
                _oodleDetail = "Native AVX2+BMI2 (OodleUE 2.9)";
            return;
        }

        if (IsInCooldown(_lastOodleDownloadFailTick))
            return;

        try
        {
            string codecsDir = CodecsDir;
            string targetPath = Path.Combine(codecsDir, OodleSoFileName);
            string verifiedPath = EnsurePinnedCodecFile(
                codecsDir,
                OodleSoFileName,
                OodleSoSha256,
                TestSeedDirOverride,
                () =>
                {
                    byte[] zipBytes = DownloadBytesSync(OodleReleaseZipUrl);
                    return ExtractAndVerifyFromZipBytes(
                        zipBytes,
                        OodleReleaseZipSha256,
                        OodleZipEntryPath,
                        OodleSoSha256,
                        targetPath);
                });

            Oodle? oodle = null;
            try
            {
                oodle = new Oodle(verifiedPath);
                nint export = NativeLibrary.GetExport(oodle.Handle, "OodleLZ_Decompress");
                OodleHelper.Initialize(oodle);
                _oodleDecompressFn = (delegate* unmanaged[Cdecl]<
                    byte*, nint, byte*, nint,
                    int, int, int,
                    nint, nint, nint, nint, nint, nint, int, nint>)export;
                _oodleLibraryPath = verifiedPath;
                _oodleDetail = "Native AVX2+BMI2 (OodleUE 2.9)";
                _oodleLoaded = true;
                oodle = null; // Ownership transferred to process-lifetime singleton
            }
            finally
            {
                oodle?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _lastOodleDownloadFailTick = Environment.TickCount64;
            _oodleDetail = $"Managed fallback ({ex.GetType().Name}: {ex.Message})";
        }
    }

    private static void InitializeZlibNgLocked()
    {
        if (!IsNativeZlibNgPlatformSupported)
        {
            _zlibDetail = "Managed fallback (non-Linux x64)";
            return;
        }

        if (_zlibLoaded && ZlibHelper.Instance != null)
            return;

        if (ZlibHelper.Instance != null)
        {
            _zlibLoaded = true;
            if (_zlibDetail == "Not initialized")
                _zlibDetail = "Native zlib-ng";
            return;
        }

        if (IsInCooldown(_lastZlibDownloadFailTick))
            return;

        try
        {
            string codecsDir = CodecsDir;
            string targetPath = Path.Combine(codecsDir, ZlibNgSoFileName);

            // 1. Check already-pinned copy in codecsDir (delete if corrupted)
            if (VerifyFileSha256(targetPath, ZlibNgSoSha256))
            {
                LoadPinnedZlibNg(targetPath);
                return;
            }
            if (File.Exists(targetPath))
            {
                try { File.Delete(targetPath); } catch { }
            }

            // 2. Check optional seed copy next to executable
            string seedDir = string.IsNullOrWhiteSpace(TestSeedDirOverride) ? AppContext.BaseDirectory : TestSeedDirOverride;
            string seedPath = Path.Combine(seedDir, ZlibNgSoFileName);
            if (!string.Equals(Path.GetFullPath(seedPath), Path.GetFullPath(targetPath), StringComparison.Ordinal) &&
                VerifyFileSha256(seedPath, ZlibNgSoSha256))
            {
                WriteVerifiedAtomically(File.ReadAllBytes(seedPath), ZlibNgSoSha256, targetPath);
                LoadPinnedZlibNg(targetPath);
                return;
            }

            // 3. Prefer trusted root-owned distro zlib-ng (zero network traffic, distro-optimized)
            foreach (string sysPath in TrustedSystemZlibNgPaths)
            {
                if (!File.Exists(sysPath))
                    continue;

                Zlibng? sysZlib = null;
                try
                {
                    sysZlib = new Zlibng(sysPath);
                    string? ver = sysZlib.GetVersionString();
                    if (string.IsNullOrWhiteSpace(ver))
                        continue;

                    ZlibHelper.Initialize(sysZlib);
                    _zlibLibraryPath = sysPath;
                    _zlibVersion = ver;
                    _zlibDetail = $"Native system zlib-ng v{ver}";
                    _zlibLoaded = true;
                    sysZlib = null; // Ownership transferred to process-lifetime singleton
                    return;
                }
                catch
                {
                    // Try next system path or pinned download
                }
                finally
                {
                    sysZlib?.Dispose();
                }
            }

            // 4. Fallback: download SHA-256-pinned libz-ng.so.gz from Zlib-ng.NET release
            byte[] gzBytes = DownloadBytesSync(ZlibNgReleaseGzUrl);
            string installedPath = ExtractAndVerifyFromGzipBytes(
                gzBytes,
                ZlibNgReleaseGzSha256,
                ZlibNgSoSha256,
                targetPath);
            LoadPinnedZlibNg(installedPath);
        }
        catch (Exception ex)
        {
            _lastZlibDownloadFailTick = Environment.TickCount64;
            _zlibDetail = $"Managed fallback ({ex.GetType().Name}: {ex.Message})";
        }
    }

    private static void LoadPinnedZlibNg(string soPath)
    {
        Zlibng? zlib = null;
        try
        {
            zlib = new Zlibng(soPath);
            string? ver = zlib.GetVersionString();
            ZlibHelper.Initialize(zlib);
            _zlibLibraryPath = soPath;
            _zlibVersion = ver;
            _zlibDetail = string.IsNullOrWhiteSpace(ver) ? "Native pinned zlib-ng" : $"Native pinned zlib-ng v{ver}";
            _zlibLoaded = true;
            zlib = null; // Ownership transferred to process-lifetime singleton
        }
        finally
        {
            zlib?.Dispose();
        }
    }

    /// <summary>
    /// Invokes native <c>OodleLZ_Decompress</c> directly via unmanaged C ABI function pointer.
    /// Returns the number of bytes decoded (in <c>1..destination.Length</c>), <c>0</c> if both buffers are empty,
    /// or <c>-1</c> if native Oodle is unavailable or decompression failed.
    /// </summary>
    public static unsafe int TryDecompressOodleNative(
        ReadOnlySpan<byte> compressed,
        Span<byte> destination,
        bool fuzzSafe = true,
        bool checkCrc = false)
    {
        EnsureInitialized(loadZlibNg: false);

        if (destination.IsEmpty)
            return compressed.IsEmpty ? 0 : -1;

        var fn = _oodleDecompressFn;
        if (compressed.IsEmpty || fn == null)
            return -1;

        fixed (byte* pSrc = compressed)
        fixed (byte* pDst = destination)
        {
            nint decoded = fn(
                pSrc,
                (nint)compressed.Length,
                pDst,
                (nint)destination.Length,
                fuzzSafe ? 1 : 0,
                checkCrc ? 1 : 0,
                0, // OodleLZ_Verbosity_None
                0, // decBufBase
                0, // decBufSize
                0, // fpCallback
                0, // callbackUserData
                0, // decoderMemory
                0, // decoderMemorySize
                3  // OodleLZ_Decode_Unthreaded
            );

            return decoded > 0 && decoded <= destination.Length ? (int)decoded : -1;
        }
    }

    /// <summary>
    /// Decompresses an Oodle block into <paramref name="destination"/> using native <c>OodleLZ_Decompress</c>,
    /// optionally falling back to CUE4Parse's managed Oodle decoder when native Oodle is unavailable.
    /// </summary>
    public static bool TryDecompressOodle(
        ReadOnlySpan<byte> compressed,
        Span<byte> destination,
        bool allowManagedFallback = true)
    {
        int nativeBytes = TryDecompressOodleNative(compressed, destination);
        if (nativeBytes == destination.Length)
            return true;

        if (!IsNativeOodleActive && allowManagedFallback)
        {
            try
            {
                Compression.Decompress(compressed, destination, CompressionMethod.Oodle);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Allocates and returns the decompressed bytes of an Oodle block. Throws <see cref="InvalidDataException"/> on failure.
    /// </summary>
    public static byte[] DecompressOodle(
        ReadOnlySpan<byte> compressed,
        int uncompressedSize,
        bool allowManagedFallback = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(uncompressedSize);
        if (uncompressedSize == 0)
            return [];

        byte[] output = GC.AllocateUninitializedArray<byte>(uncompressedSize);
        if (!TryDecompressOodle(compressed, output, allowManagedFallback))
            throw new InvalidDataException($"Failed to decompress Oodle block ({compressed.Length} -> {uncompressedSize} bytes).");

        return output;
    }

    public static NativeCodecStatus GetStatus() => new(
        CpuSupportsNativeOodle: IsNativeOodleCpuSupported,
        NativeOodleLoaded: IsNativeOodleActive,
        OodleLibraryPath: _oodleLibraryPath,
        OodleDetail: _oodleDetail,
        NativeZlibNgLoaded: IsNativeZlibNgActive,
        ZlibNgLibraryPath: _zlibLibraryPath,
        ZlibNgVersion: _zlibVersion,
        ZlibNgDetail: _zlibDetail);

    public static string GetStatusSummary()
    {
        var s = GetStatus();
        string oodlePart = s.NativeOodleLoaded
            ? $"Oodle: Native AVX2+BMI2 ({Path.GetFileName(s.OodleLibraryPath) ?? OodleSoFileName})"
            : $"Oodle: {s.OodleDetail}";
        string zlibPart = s.NativeZlibNgLoaded
            ? $"Zlib-ng: Native{(string.IsNullOrWhiteSpace(s.ZlibNgVersion) ? "" : $" v{s.ZlibNgVersion}")} ({s.ZlibNgLibraryPath ?? ZlibNgSoFileName})"
            : $"Zlib-ng: {s.ZlibNgDetail}";
        return $"{oodlePart} • {zlibPart}";
    }

    private static void WriteVerifiedAtomically(byte[] bytes, string expectedSoSha256, string targetFilePath)
    {
        string? dir = Path.GetDirectoryName(targetFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = Path.Combine(
            string.IsNullOrEmpty(dir) ? "." : dir,
            $".{Path.GetFileName(targetFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, targetFilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        if (!VerifyFileSha256(targetFilePath, expectedSoSha256))
        {
            try { if (File.Exists(targetFilePath)) File.Delete(targetFilePath); } catch { }
            throw new InvalidDataException($"Written codec file {Path.GetFileName(targetFilePath)} failed post-write SHA-256 verification.");
        }
    }

    private static bool IsInCooldown(long lastFailTick) =>
        lastFailTick != 0 && (Environment.TickCount64 - lastFailTick) < DownloadRetryCooldownMs;

    private static byte[] DownloadBytesSync(string url) =>
        SharedHttp.GetByteArrayAsync(url).GetAwaiter().GetResult();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Shaderless", AppPaths.Version));
        return client;
    }
}
