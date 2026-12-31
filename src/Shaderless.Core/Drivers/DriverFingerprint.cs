using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Shaderless.Core.Drivers;

public readonly record struct NvidiaVersionProbe(
    string? KernelVersion,
    string? UserspaceVersion,
    bool RebootRequired,
    string? RebootReason)
{
    public string? EffectiveVersion =>
        !string.IsNullOrWhiteSpace(UserspaceVersion) ? UserspaceVersion : KernelVersion;
}

/// <summary>
/// Clean-room Linux GPU driver fingerprinting, ELF .note.gnu.build-id extraction,
/// and NVIDIA kernel-vs-userspace reboot-required detection (D1).
/// Stamp format (never contains '|' so #STAMP:driver|proton parsing stays unambiguous):
///   &lt;version&gt;[~so=&lt;buildIdOrStat&gt;][@&lt;gpuModel&gt;]
/// </summary>
public static partial class DriverFingerprint
{
    private static readonly string[] DefaultLibDirectories =
    [
        "/usr/lib",
        "/usr/lib64",
        "/usr/lib/x86_64-linux-gnu",
        "/usr/lib/nvidia",
        "/run/host/usr/lib",
        "/run/host/usr/lib64",
        "/run/host/usr/lib/x86_64-linux-gnu"
    ];

    private static readonly HashSet<string> GenericGpuPlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Unknown",
        "NVIDIA GeForce GPU",
        "NVIDIA GPU",
        "AMD Radeon GPU",
        "Intel Graphics",
        "Mesa"
    };

    [GeneratedRegex(@"^\d+\.\d+(?:\.\d+)*$")]
    private static partial Regex VersionDigitsRegex();

    public static bool IsDriverOrGpuStaleReason(string? staleReason) =>
        string.Equals(staleReason, "driver updated", StringComparison.Ordinal) ||
        string.Equals(staleReason, "GPU changed", StringComparison.Ordinal);

    public static NvidiaVersionProbe ProbeNvidiaVersions(
        string sysModuleVersionPath = "/sys/module/nvidia/version",
        IEnumerable<string>? libDirectories = null)
    {
        string? kernelVer = null;
        try
        {
            if (!string.IsNullOrEmpty(sysModuleVersionPath) && File.Exists(sysModuleVersionPath))
            {
                string raw = File.ReadAllText(sysModuleVersionPath).Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                    kernelVer = raw;
            }
        }
        catch { }

        string? userspaceVer = ProbeUserspaceNvidiaVersion(libDirectories ?? DefaultLibDirectories);

        bool mismatch =
            !string.IsNullOrWhiteSpace(kernelVer) &&
            !string.IsNullOrWhiteSpace(userspaceVer) &&
            !string.Equals(kernelVer, userspaceVer, StringComparison.Ordinal);

        string? reason = mismatch
            ? $"NVIDIA driver updated ({kernelVer} -> {userspaceVer}) — reboot Linux before compiling shaders so the loaded kernel module matches userspace."
            : null;

        return new NvidiaVersionProbe(kernelVer, userspaceVer, mismatch, reason);
    }

    public static string? ProbeUserspaceNvidiaVersion(IEnumerable<string>? libDirectories = null)
    {
        var dirs = libDirectories ?? DefaultLibDirectories;

        // 1. Prefer active SONAME symlinks (exact library version the dynamic linker resolves at runtime)
        string[] sonameCandidates = ["libGLX_nvidia.so.0", "libEGL_nvidia.so.0", "libnvidia-glcore.so"];
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string soname in sonameCandidates)
            {
                string linkPath = Path.Combine(dir, soname);
                if (!File.Exists(linkPath)) continue;
                try
                {
                    var fi = new FileInfo(linkPath);
                    var resolved = fi.ResolveLinkTarget(returnFinalTarget: true);
                    string targetName = resolved?.Name ?? fi.Name;
                    string? extracted = TryExtractSoVersionSuffix(targetName);
                    if (extracted != null)
                        return extracted;
                }
                catch { }
            }
        }

        // 2. Fallback: direct scan for libnvidia-glcore.so.<version>
        string? best = null;
        Version? bestParsed = null;
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string path in Directory.EnumerateFiles(dir, "libnvidia-glcore.so.*"))
                {
                    string? ver = TryExtractSoVersionSuffix(Path.GetFileName(path));
                    if (ver == null) continue;
                    if (Version.TryParse(ver, out var parsed))
                    {
                        if (bestParsed == null || parsed > bestParsed)
                        {
                            bestParsed = parsed;
                            best = ver;
                        }
                    }
                    else
                    {
                        best ??= ver;
                    }
                }
            }
            catch { }
        }

        return best;
    }

    private static string? TryExtractSoVersionSuffix(string fileName)
    {
        int idx = fileName.IndexOf(".so.", StringComparison.Ordinal);
        if (idx < 0) return null;
        string suffix = fileName[(idx + 4)..].Trim();
        if (suffix is "0" or "1" or "2")
            return null;
        return VersionDigitsRegex().IsMatch(suffix) ? suffix : null;
    }

    public static bool ContainsNvmlVersionMismatch(string? output) =>
        !string.IsNullOrWhiteSpace(output) &&
        output.Contains("Driver/library version mismatch", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Probes the active Mesa Vulkan/Gallium driver shared object (.so) and returns a compact
    /// build signature (16-hex ELF .note.gnu.build-id prefix, or size-mtime fallback) so same-version
    /// Mesa rebuilds (-git, LLVM bumps, distro pkgrel rebuilds) invalidate stale caches accurately.
    /// </summary>
    public static string? ProbeMesaBuildSignature(GpuVendor vendor, IEnumerable<string>? libDirectories = null)
    {
        var dirs = libDirectories ?? DefaultLibDirectories;
        string[] candidates = vendor == GpuVendor.Intel
            ? ["libvulkan_intel.so", "libvulkan_intel_hasvk.so", "libGLX_mesa.so.0"]
            : ["libvulkan_radeon.so", "libGLX_mesa.so.0"];

        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string name in candidates)
            {
                string full = Path.Combine(dir, name);
                if (!File.Exists(full)) continue;
                try
                {
                    var fi = new FileInfo(full);
                    if (fi.LinkTarget != null)
                    {
                        var target = fi.ResolveLinkTarget(returnFinalTarget: true);
                        if (target is FileInfo targetFi && targetFi.Exists)
                            fi = targetFi;
                    }

                    string? buildId = ReadElfBuildId(fi.FullName);
                    if (!string.IsNullOrEmpty(buildId))
                    {
                        return buildId.Length > 16 ? buildId[..16] : buildId;
                    }

                    return $"{fi.Length:x}-{fi.LastWriteTimeUtc.Ticks:x}";
                }
                catch { }
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the GNU ELF Build-ID (.note.gnu.build-id, NT_GNU_BUILD_ID = 3) from a 32-bit or 64-bit little-endian ELF binary.
    /// </summary>
    public static string? ReadElfBuildId(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 64) return null;

            Span<byte> ehdr = stackalloc byte[64];
            if (fs.ReadAtLeast(ehdr, 64, throwOnEndOfStream: false) < 64)
                return null;

            // 0x7F 'E' 'L' 'F'
            if (ehdr[0] != 0x7F || ehdr[1] != (byte)'E' || ehdr[2] != (byte)'L' || ehdr[3] != (byte)'F')
                return null;

            byte eiClass = ehdr[4]; // 1 = ELF32, 2 = ELF64
            byte eiData = ehdr[5];  // 1 = little-endian
            if (eiData != 1 || (eiClass != 1 && eiClass != 2))
                return null;

            ulong phOff;
            ushort phEntSize;
            ushort phNum;

            if (eiClass == 2)
            {
                phOff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.Slice(0x20, 8));
                phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(0x36, 2));
                phNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(0x38, 2));
                if (phEntSize < 56) return null;
            }
            else
            {
                phOff = BinaryPrimitives.ReadUInt32LittleEndian(ehdr.Slice(0x1C, 4));
                phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(0x2A, 2));
                phNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(0x2C, 2));
                if (phEntSize < 32) return null;
            }

            if (phOff == 0 || phNum == 0 || phNum > 128)
                return null;

            long totalPhBytes = (long)phEntSize * phNum;
            if ((long)phOff + totalPhBytes > fs.Length)
                return null;

            byte[] phTable = new byte[totalPhBytes];
            fs.Position = (long)phOff;
            if (fs.ReadAtLeast(phTable, (int)totalPhBytes, throwOnEndOfStream: false) < totalPhBytes)
                return null;

            const uint PT_NOTE = 4;
            const uint NT_GNU_BUILD_ID = 3;

            for (int i = 0; i < phNum; i++)
            {
                ReadOnlySpan<byte> ph = phTable.AsSpan(i * phEntSize, phEntSize);
                uint pType = BinaryPrimitives.ReadUInt32LittleEndian(ph[..4]);
                if (pType != PT_NOTE)
                    continue;

                ulong pOffset = eiClass == 2
                    ? BinaryPrimitives.ReadUInt64LittleEndian(ph.Slice(0x08, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(ph.Slice(0x04, 4));
                ulong pFileSz = eiClass == 2
                    ? BinaryPrimitives.ReadUInt64LittleEndian(ph.Slice(0x20, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(ph.Slice(0x10, 4));

                if (pFileSz < 16 || pFileSz > 65536 || (long)pOffset + (long)pFileSz > fs.Length)
                    continue;

                byte[] noteBuf = new byte[pFileSz];
                fs.Position = (long)pOffset;
                if (fs.ReadAtLeast(noteBuf, (int)pFileSz, throwOnEndOfStream: false) < (int)pFileSz)
                    continue;

                int pos = 0;
                while (pos + 12 <= noteBuf.Length)
                {
                    uint nameSz = BinaryPrimitives.ReadUInt32LittleEndian(noteBuf.AsSpan(pos, 4));
                    uint descSz = BinaryPrimitives.ReadUInt32LittleEndian(noteBuf.AsSpan(pos + 4, 4));
                    uint nType = BinaryPrimitives.ReadUInt32LittleEndian(noteBuf.AsSpan(pos + 8, 4));
                    pos += 12;

                    int alignedName = Align4(nameSz);
                    int alignedDesc = Align4(descSz);
                    if (alignedName < 0 || alignedDesc < 0 || pos + alignedName + alignedDesc > noteBuf.Length)
                        break;

                    if (nType == NT_GNU_BUILD_ID &&
                        nameSz == 4 &&
                        descSz is >= 8 and <= 64 &&
                        noteBuf[pos] == (byte)'G' &&
                        noteBuf[pos + 1] == (byte)'N' &&
                        noteBuf[pos + 2] == (byte)'U' &&
                        noteBuf[pos + 3] == 0)
                    {
                        ReadOnlySpan<byte> desc = noteBuf.AsSpan(pos + alignedName, (int)descSz);
                        return Convert.ToHexStringLower(desc);
                    }

                    pos += alignedName + alignedDesc;
                }
            }
        }
        catch { }

        return null;
    }

    private static int Align4(uint v) => v > 65536 ? -1 : (int)((v + 3u) & ~3u);

    /// <summary>
    /// Builds a pipe-free driver stamp: &lt;version&gt;[~so=&lt;soTag&gt;][@&lt;gpuModel&gt;].
    /// </summary>
    public static string BuildStamp(string? driverVersion, string? deviceName, string? soBuildTag = null)
    {
        string cleanVer = SanitizeToken(string.IsNullOrWhiteSpace(driverVersion) ? "Unknown" : driverVersion.Trim());
        if (string.Equals(cleanVer, "Unknown", StringComparison.OrdinalIgnoreCase))
            return "Unknown";

        string soPart = !string.IsNullOrWhiteSpace(soBuildTag)
            ? $"~so={SanitizeToken(soBuildTag.Trim())}"
            : string.Empty;

        string gpuPart = string.Empty;
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            string trimmedGpu = deviceName.Trim();
            if (!GenericGpuPlaceholders.Contains(trimmedGpu))
            {
                gpuPart = $"@{SanitizeToken(trimmedGpu)}";
            }
        }

        return $"{cleanVer}{soPart}{gpuPart}";
    }

    public static (string Version, string? SoTag, string? GpuModel) ParseStamp(string? stamp)
    {
        if (string.IsNullOrWhiteSpace(stamp))
            return (string.Empty, null, null);

        string s = stamp.Trim();
        string? gpu = null;
        int atIdx = s.IndexOf('@');
        if (atIdx >= 0)
        {
            gpu = s[(atIdx + 1)..].Trim();
            if (gpu.Length == 0) gpu = null;
            s = s[..atIdx];
        }

        string? so = null;
        int tildeIdx = s.IndexOf("~so=", StringComparison.Ordinal);
        if (tildeIdx >= 0)
        {
            so = s[(tildeIdx + 4)..].Trim();
            if (so.Length == 0) so = null;
            s = s[..tildeIdx];
        }

        return (s.Trim(), so, gpu);
    }

    public static string ExtractDisplayVersion(string? stamp) => ParseStamp(stamp).Version;

    /// <summary>
    /// Compares a previously saved driver stamp against the active driver stamp.
    /// Backward-compatible with pre-v0.4.0 bare version strings (e.g. "620.70.06"):
    /// optional ~so= and @gpu segments are only enforced when present on BOTH sides.
    /// Returns null if compatible, "driver updated", or "GPU changed".
    /// </summary>
    public static string? CompareStamps(string? savedStamp, string? currentStamp)
    {
        if (string.IsNullOrWhiteSpace(savedStamp) || string.IsNullOrWhiteSpace(currentStamp))
            return null;

        var saved = ParseStamp(savedStamp);
        var current = ParseStamp(currentStamp);

        if (string.IsNullOrEmpty(saved.Version) ||
            string.IsNullOrEmpty(current.Version) ||
            string.Equals(saved.Version, "Unknown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(current.Version, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.Equals(saved.Version, current.Version, StringComparison.Ordinal))
            return "driver updated";

        if (!string.IsNullOrEmpty(saved.SoTag) &&
            !string.IsNullOrEmpty(current.SoTag) &&
            !string.Equals(saved.SoTag, current.SoTag, StringComparison.Ordinal))
        {
            return "driver updated";
        }

        if (!string.IsNullOrEmpty(saved.GpuModel) &&
            !string.IsNullOrEmpty(current.GpuModel) &&
            !string.Equals(saved.GpuModel, current.GpuModel, StringComparison.OrdinalIgnoreCase))
        {
            return "GPU changed";
        }

        return null;
    }

    /// <summary>
    /// Returns the compact runtime cache token written into shaderless_runtime.stamp.
    /// Prefers userspace NVIDIA version, falling back to kernel NVIDIA version, then Mesa .so build-id.
    /// </summary>
    public static string DetectRuntimeCacheDriverToken()
    {
        var nv = ProbeNvidiaVersions();
        if (!string.IsNullOrWhiteSpace(nv.EffectiveVersion))
            return nv.EffectiveVersion!;

        string? mesaSig = ProbeMesaBuildSignature(GpuVendor.Amd) ?? ProbeMesaBuildSignature(GpuVendor.Intel);
        if (!string.IsNullOrWhiteSpace(mesaSig))
            return $"mesa:{mesaSig}";

        return "default";
    }

    private static string SanitizeToken(string input) =>
        input.Replace('|', '/').Replace('~', '-').Replace('@', '_').Replace('\r', ' ').Replace('\n', ' ');
}
