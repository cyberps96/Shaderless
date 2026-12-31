namespace Shaderless.Core.Drivers;

public enum GpuVendor
{
    Unknown,
    Nvidia,
    Amd,
    Intel
}

public enum DriverCacheStatus
{
    Healthy,
    NeedsEnlargement,
    InvalidatedByUpdate,
    DirectoryMissing,
    RebootRequired
}

public record DriverInfo(
    GpuVendor Vendor,
    string DeviceName,
    string DriverName,
    string DriverVersion,
    string ShaderCachePath,
    long CacheSizeBytes,
    int CachedFilesCount,
    long SteamShaderCacheSizeBytes,
    int SteamShaderCacheFilesCount,
    long TotalCacheSizeBytes,
    DriverCacheStatus Status,
    string? StatusMessage,
    string? DriverFingerprint = null,
    bool RebootRequired = false,
    string? RebootReason = null,
    string? KernelDriverVersion = null,
    string? UserspaceDriverVersion = null
)
{
    public string EffectiveDriverStamp =>
        !string.IsNullOrWhiteSpace(DriverFingerprint) ? DriverFingerprint : DriverVersion;
}
