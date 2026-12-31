using System.Security.Cryptography;
using System.Text;
using Shaderless.Core.Codecs;
using Shaderless.Engine;
using Shaderless.Engine.FromSoft;

namespace Shaderless.Core.Pipelines;

/// <summary>
/// Linux case-insensitive wrapper around frozen upstream <see cref="FromSoftReader"/>.
/// Ensures native Linux Oodle (<see cref="NativeCodecs"/>) is initialized for <c>KRAK</c> DCX decompression,
/// and presents a read-only symlink view strictly inside Shaderless's own <c>work/&lt;id&gt;/_fs_case_view</c>
/// directory whenever FromSoftware archive or shader names differ in case on Linux (e.g. ELDEN RING NIGHTREIGN's
/// lowercase <c>game/nightreign.exe</c> + <c>data0.bhd</c>/<c>data0.bdt</c>, or uppercase <c>Shader/*.DCX</c>) —
/// without ever writing or symlinking anything inside the game's installation folder (anti-cheat safe).
/// </summary>
internal sealed class LinuxFromSoftReader(string appDataDir, Func<string, string?>? download = null) : IEngineReader
{
    private readonly FromSoftReader _inner = new(appDataDir, download);
    private readonly string _appDataDir = appDataDir;
    private static readonly Lock ViewLock = new();

    public EngineInfo? Detect(Game game)
    {
        NativeCodecs.EnsureInitialized();
        return _inner.Detect(PrepareCaseNormalizedGame(game));
    }

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct)
    {
        NativeCodecs.EnsureInitialized();
        return _inner.Index(PrepareCaseNormalizedGame(game), engine, log, ct);
    }

    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        NativeCodecs.EnsureInitialized();
        _inner.ReadShaders(PrepareCaseNormalizedGame(game), engine, sha1s, sink, ct);
    }

    private Game PrepareCaseNormalizedGame(Game game)
    {
        try
        {
            var candidateDirs = CollectCandidateDirs(game);
            if (candidateDirs.Count == 0)
                return game;

            var (title, realExePath) = ResolveKnownTitleAndExe(game, candidateDirs);
            if (title != null && !string.IsNullOrEmpty(realExePath))
            {
                string? realDir = Path.GetDirectoryName(realExePath);
                if (string.IsNullOrEmpty(realDir) || !Directory.Exists(realDir))
                    return game;

                var entries = BuildEntriesForKnownTitle(realDir, title, realExePath);
                if (AllEntriesMatchInPlace(realDir, entries))
                {
                    return string.Equals(game.ExePath, realExePath, StringComparison.Ordinal)
                        ? game
                        : game with { ExePath = realExePath };
                }

                string viewDir = GetViewDirectory(game.Id, realDir);
                EnsureSymlinkView(viewDir, entries);
                return game with { ExePath = Path.Combine(viewDir, title.Exe) };
            }

            // Unknown FromSoftware title fallback: preserve upstream's encrypted *.bhd + *.bdt diagnostic on case-sensitive Linux
            foreach (string dir in candidateDirs)
            {
                var unknownPairs = CollectCaseInsensitiveBhdPairs(dir);
                if (unknownPairs.Count == 0)
                    continue;

                string? exeDir = !string.IsNullOrEmpty(game.ExePath) ? Path.GetDirectoryName(game.ExePath) : null;
                bool sameDir = !string.IsNullOrEmpty(exeDir) &&
                               string.Equals(Path.GetFullPath(exeDir), Path.GetFullPath(dir), StringComparison.Ordinal);

                var entries = new List<(string LinkRelPath, string TargetFullPath)>();
                string canonicalExeName = !string.IsNullOrEmpty(game.ExePath) && File.Exists(game.ExePath)
                    ? Path.GetFileName(game.ExePath)
                    : "game.exe";
                if (!string.IsNullOrEmpty(game.ExePath) && File.Exists(game.ExePath))
                    entries.Add((canonicalExeName, Path.GetFullPath(game.ExePath)));

                foreach (var (stem, bhdPath, bdtPath) in unknownPairs)
                {
                    entries.Add((stem + ".bhd", Path.GetFullPath(bhdPath)));
                    entries.Add((stem + ".bdt", Path.GetFullPath(bdtPath)));
                }

                if (sameDir && AllEntriesMatchInPlace(dir, entries))
                    return game;

                string viewDir = GetViewDirectory(game.Id, dir);
                EnsureSymlinkView(viewDir, entries);
                return game with { ExePath = Path.Combine(viewDir, canonicalExeName) };
            }
        }
        catch { }

        return game;
    }

    private static List<string> CollectCandidateDirs(Game game)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddDir(string? d)
        {
            if (string.IsNullOrWhiteSpace(d) || !Directory.Exists(d)) return;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(d));
            if (seen.Add(full))
                dirs.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(game.ExePath))
            AddDir(Path.GetDirectoryName(game.ExePath));

        if (!string.IsNullOrWhiteSpace(game.InstallDir) && Directory.Exists(game.InstallDir))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(game.InstallDir))
                {
                    if (Path.GetFileName(sub).Equals("Game", StringComparison.OrdinalIgnoreCase))
                        AddDir(sub);
                }
            }
            catch { }

            AddDir(game.InstallDir);
        }

        return dirs;
    }

    private static (FromSoftReader.Title? Title, string? RealExePath) ResolveKnownTitleAndExe(Game game, IReadOnlyList<string> candidateDirs)
    {
        if (!string.IsNullOrWhiteSpace(game.ExePath) && File.Exists(game.ExePath))
        {
            var direct = FromSoftReader.TitleOf(game);
            if (direct != null)
                return (direct, game.ExePath);
        }

        foreach (var dir in candidateDirs)
        {
            var filesByName = BuildCaseInsensitiveFileMap(dir);
            foreach (var title in FromSoftReader.Titles)
            {
                if (filesByName.TryGetValue(title.Exe, out string? foundExe) && File.Exists(foundExe))
                    return (title, foundExe);
            }
        }

        return (null, null);
    }

    private static List<(string LinkRelPath, string TargetFullPath)> BuildEntriesForKnownTitle(
        string realDir,
        FromSoftReader.Title title,
        string realExePath)
    {
        var entries = new List<(string LinkRelPath, string TargetFullPath)>
        {
            (title.Exe, Path.GetFullPath(realExePath))
        };

        if (title.Archives.Length > 0)
        {
            var filesByName = BuildCaseInsensitiveFileMap(realDir);
            foreach (string arch in title.Archives)
            {
                string canonicalBhd = arch + ".bhd";
                string canonicalBdt = arch + ".bdt";
                if (filesByName.TryGetValue(canonicalBhd, out string? realBhd) &&
                    filesByName.TryGetValue(canonicalBdt, out string? realBdt))
                {
                    entries.Add((canonicalBhd, Path.GetFullPath(realBhd)));
                    entries.Add((canonicalBdt, Path.GetFullPath(realBdt)));
                }
            }
        }
        else
        {
            // Loose shader files (e.g. Dark Souls: Remastered -> shader/*.dcx)
            string? shaderDir = FindChildDirectoryIgnoreCase(realDir, "shader");
            if (!string.IsNullOrEmpty(shaderDir))
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(shaderDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string name = Path.GetFileName(file);
                        if (!name.EndsWith(".dcx", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string canonicalName = name[..^4] + ".dcx";
                        entries.Add((Path.Combine("shader", canonicalName), Path.GetFullPath(file)));
                    }
                }
                catch { }
            }
        }

        return entries;
    }

    private static List<(string Stem, string BhdPath, string BdtPath)> CollectCaseInsensitiveBhdPairs(string dir)
    {
        var results = new List<(string Stem, string BhdPath, string BdtPath)>();
        var filesByName = BuildCaseInsensitiveFileMap(dir);
        foreach (var (name, fullPath) in filesByName)
        {
            if (!name.EndsWith(".bhd", StringComparison.OrdinalIgnoreCase))
                continue;
            string stem = name[..^4];
            if (filesByName.TryGetValue(stem + ".bdt", out string? bdtPath))
                results.Add((stem, fullPath, bdtPath));
        }
        return results;
    }

    private static Dictionary<string, string> BuildCaseInsensitiveFileMap(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                map.TryAdd(name, file);
            }
        }
        catch { }
        return map;
    }

    private static string? FindChildDirectoryIgnoreCase(string parentDir, string expectedName)
    {
        string exact = Path.Combine(parentDir, expectedName);
        if (Directory.Exists(exact))
            return exact;

        try
        {
            foreach (string sub in Directory.EnumerateDirectories(parentDir))
            {
                if (Path.GetFileName(sub).Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                    return sub;
            }
        }
        catch { }

        return null;
    }

    private static bool AllEntriesMatchInPlace(string realDir, IReadOnlyList<(string LinkRelPath, string TargetFullPath)> entries)
    {
        foreach (var (linkRelPath, targetFullPath) in entries)
        {
            string expectedPath = Path.GetFullPath(Path.Combine(realDir, linkRelPath));
            if (!string.Equals(expectedPath, targetFullPath, StringComparison.Ordinal))
                return false;
            if (!File.Exists(expectedPath))
                return false;
        }
        return true;
    }

    private string GetViewDirectory(string gameId, string realDir)
    {
        string folderKey = !string.IsNullOrWhiteSpace(gameId)
            ? SanitizeId(gameId)
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(realDir))))[..16];

        return Path.Combine(_appDataDir, "work", folderKey, "_fs_case_view");
    }

    private static string SanitizeId(string id) =>
        string.Concat(id.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));

    private static void EnsureSymlinkView(string viewDir, IReadOnlyList<(string LinkRelPath, string TargetFullPath)> entries)
    {
        var sorted = entries.OrderBy(e => e.LinkRelPath, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder();
        foreach (var (linkRelPath, targetFullPath) in sorted)
        {
            var fi = new FileInfo(targetFullPath);
            sb.Append(linkRelPath)
              .Append('|')
              .Append(targetFullPath)
              .Append('|')
              .Append(fi.Exists ? fi.Length : -1L)
              .Append('|')
              .Append(fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0L)
              .Append('\n');
        }
        string manifest = sb.ToString();
        string manifestPath = Path.Combine(viewDir, ".view-manifest");

        lock (ViewLock)
        {
            if (File.Exists(manifestPath))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(manifestPath), manifest, StringComparison.Ordinal) &&
                        sorted.All(e => File.Exists(Path.Combine(viewDir, e.LinkRelPath))))
                    {
                        return;
                    }
                }
                catch { }
            }

            if (Directory.Exists(viewDir))
            {
                Directory.Delete(viewDir, recursive: true);
            }
            Directory.CreateDirectory(viewDir);

            foreach (var (linkRelPath, targetFullPath) in sorted)
            {
                string linkFull = Path.Combine(viewDir, linkRelPath);
                string? linkParent = Path.GetDirectoryName(linkFull);
                if (!string.IsNullOrEmpty(linkParent))
                    Directory.CreateDirectory(linkParent);

                File.CreateSymbolicLink(linkFull, targetFullPath);
            }

            File.WriteAllText(manifestPath, manifest);
        }
    }
}
