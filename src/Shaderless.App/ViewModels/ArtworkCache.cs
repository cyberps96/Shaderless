using Avalonia.Media.Imaging;
using System.Collections.Concurrent;

namespace Shaderless.App.ViewModels;

public static class ArtworkCache
{
    private static readonly ConcurrentDictionary<string, Bitmap?> ThumbCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Bitmap?> HeroCache = new(StringComparer.Ordinal);

    public static Bitmap? TryGetCachedThumb(string? path) =>
        !string.IsNullOrEmpty(path) && ThumbCache.TryGetValue(path, out var bmp) ? bmp : null;

    public static Bitmap? TryGetCachedHero(string? path) =>
        !string.IsNullOrEmpty(path) && HeroCache.TryGetValue(path, out var bmp) ? bmp : null;

    public static Task<Bitmap?> LoadThumbAsync(string? path) =>
        LoadScaledAsync(path, targetWidth: 176, ThumbCache);

    public static Task<Bitmap?> LoadHeroAsync(string? path) =>
        LoadScaledAsync(path, targetWidth: 960, HeroCache);

    public static Bitmap? LoadThumbSync(string? path) =>
        LoadScaledCore(path, targetWidth: 176, ThumbCache);

    public static Bitmap? LoadHeroSync(string? path) =>
        LoadScaledCore(path, targetWidth: 960, HeroCache);

    private static Task<Bitmap?> LoadScaledAsync(string? path, int targetWidth, ConcurrentDictionary<string, Bitmap?> cache)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult<Bitmap?>(null);

        if (cache.TryGetValue(path, out var existing))
            return Task.FromResult(existing);

        return Task.Run(() => LoadScaledCore(path, targetWidth, cache));
    }

    private static Bitmap? LoadScaledCore(string? path, int targetWidth, ConcurrentDictionary<string, Bitmap?> cache)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (cache.TryGetValue(path, out var existing))
            return existing;

        Bitmap? decoded = null;
        try
        {
            if (File.Exists(path))
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                decoded = Bitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.HighQuality);
            }
        }
        catch
        {
            decoded = null;
        }

        cache.TryAdd(path, decoded);
        return decoded;
    }
}
