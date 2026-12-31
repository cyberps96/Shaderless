using Shaderless.Core.Drivers;
using Shaderless.Core.Models;

namespace Shaderless.Core.Games;

/// <summary>Watches running processes for known games.
/// When a running game exits and no other game is running, imports any newly recorded pipelines and refreshes UI state,
/// and optionally triggers an incremental compile when AutoCompileOnExit is enabled in Settings (default: OFF).</summary>
public sealed class GameExitMonitor : IDisposable
{
    public const int DefaultMinFastAutoCompileDelta = 25;
    public const int DefaultMinFullReplanAutoCompileDelta = 200;
    public static readonly TimeSpan DefaultAutoCompileGraceDelay = TimeSpan.FromSeconds(12);

    private readonly Func<IReadOnlyList<GameInfo>> _getKnownGames;
    private readonly Func<GameInfo, CancellationToken, Task> _onGameReadyToCompile;
    private readonly Func<GameInfo, CancellationToken, Task>? _onGameExited;
    private readonly Func<IReadOnlyList<GameInfo>, CancellationToken, Task>? _onGamesStarted;
    private readonly Func<GameInfo, bool> _isGameRunning;
    private readonly Func<GameInfo, bool>? _requiresFullArchivePass;
    private readonly int _minDeltaForCachedGame;
    private readonly bool _hasCustomRunningCheck;
    private readonly HashSet<string> _runningGameIds = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    public GameExitMonitor(
        Func<IReadOnlyList<GameInfo>> getKnownGames,
        Func<GameInfo, CancellationToken, Task> onGameReadyToCompile,
        Func<GameInfo, bool>? isGameRunning = null,
        Func<GameInfo, CancellationToken, Task>? onGameExited = null,
        Func<IReadOnlyList<GameInfo>, CancellationToken, Task>? onGamesStarted = null,
        Func<GameInfo, bool>? requiresFullArchivePass = null,
        int minDeltaForCachedGame = 0)
    {
        _getKnownGames = getKnownGames;
        _onGameReadyToCompile = onGameReadyToCompile;
        _hasCustomRunningCheck = isGameRunning != null;
        _isGameRunning = isGameRunning ?? (g => ProtonRunner.IsGameRunning(g));
        _onGameExited = onGameExited;
        _onGamesStarted = onGamesStarted;
        _requiresFullArchivePass = requiresFullArchivePass;
        _minDeltaForCachedGame = Math.Max(0, minDeltaForCachedGame);
    }

    public void Start(TimeSpan? pollInterval = null, TimeSpan? settleDelay = null, TimeSpan? autoCompileGraceDelay = null)
    {
        if (_loopTask != null) return;
        var interval = pollInterval ?? TimeSpan.FromSeconds(3);
        var settle = settleDelay ?? TimeSpan.FromSeconds(3);
        var grace = autoCompileGraceDelay ?? (settleDelay.HasValue ? TimeSpan.Zero : DefaultAutoCompileGraceDelay);
        _loopTask = Task.Run(() => MonitorLoopAsync(interval, settle, grace, _cts.Token));
    }

    /// <summary>Updates <paramref name="runningGameIds"/> with the current running state of <paramref name="games"/>
    /// and returns both newly started games and games that transitioned from running to exited while no other game remains running.</summary>
    public static (IReadOnlyList<GameInfo> Started, IReadOnlyList<GameInfo> Exited) DetectGameTransitions(
        IReadOnlyList<GameInfo> games,
        ISet<string> runningGameIds,
        Func<GameInfo, bool>? isRunningPredicate = null)
    {
        Func<GameInfo, bool> checkRunning;
        if (isRunningPredicate != null)
        {
            checkRunning = isRunningPredicate;
        }
        else
        {
            var snapshot = ProtonRunner.CaptureRunningExeNames();
            checkRunning = g => ProtonRunner.IsGameRunning(g, snapshot);
        }

        var started = new List<GameInfo>();
        var exited = new List<GameInfo>();
        bool anyStillRunning = false;

        foreach (var game in games)
        {
            bool runningNow = false;
            try { runningNow = checkRunning(game); } catch { }

            if (runningNow)
            {
                if (runningGameIds.Add(game.Id))
                    started.Add(game);
                anyStillRunning = true;
            }
            else if (runningGameIds.Remove(game.Id))
            {
                exited.Add(game);
            }
        }

        // Never start a background compile while another game is still running
        return (started, anyStillRunning ? Array.Empty<GameInfo>() : exited);
    }

    /// <summary>Updates <paramref name="runningGameIds"/> with the current running state of <paramref name="games"/>
    /// and returns the list of games that just transitioned from running to exited while no other game remains running.</summary>
    public static IReadOnlyList<GameInfo> DetectExitedGames(
        IReadOnlyList<GameInfo> games,
        ISet<string> runningGameIds,
        Func<GameInfo, bool>? isRunningPredicate = null) =>
        DetectGameTransitions(games, runningGameIds, isRunningPredicate).Exited;

    /// <summary>Determines whether an exited game should trigger AutoCompileOnExit.
    /// Checks <see cref="RecorderManager.UnwarmedRecordedPsos"/> directly so auto-compile still triggers even if a
    /// concurrent UI scan already imported shaderless.db into recording.db (making <paramref name="newlyImported"/> 0)
    /// and even when static UE5 warmed keys outnumber total recorded PSOs.
    /// When <paramref name="minDeltaForCachedGame"/> &gt; 0 or <paramref name="requiresFullArchivePass"/> is true on an
    /// already-cached game, tiny deltas below threshold are deferred until more new pipelines accumulate.</summary>
    public static bool ShouldAutoCompileAfterExit(
        GameInfo exited,
        int newlyImported,
        int minDeltaForCachedGame = 0,
        bool requiresFullArchivePass = false)
    {
        int totalRecorded = Math.Max(exited.RecordedPsos, RecorderManager.RecordedPsos(exited));
        if (exited.NeedsRecordingFirst && newlyImported <= 0 && totalRecorded <= 0)
            return false;

        if (exited.State != CacheState.Cached || exited.IsStoppedPartial)
            return true;

        int unwarmed = RecorderManager.UnwarmedRecordedPsos(exited);
        int effectiveDelta = Math.Max(newlyImported, Math.Max(exited.NewRecordedPsos, unwarmed));
        if (effectiveDelta <= 0)
        {
            var warmedKeys = RecorderManager.LoadWarmedKeys(exited.Id);
            if (warmedKeys.Count == 0 && totalRecorded > 0)
                effectiveDelta = totalRecorded;
            else
                return false;
        }

        int requiredMin = requiresFullArchivePass
            ? Math.Max(minDeltaForCachedGame, DefaultMinFullReplanAutoCompileDelta)
            : minDeltaForCachedGame;

        return requiredMin <= 0 || effectiveDelta >= requiredMin;
    }

    private bool IsAnyGameRunning(IReadOnlyList<GameInfo> games)
    {
        if (_hasCustomRunningCheck)
            return games.Any(g => { try { return _isGameRunning(g); } catch { return false; } });

        var snapshot = ProtonRunner.CaptureRunningExeNames();
        return games.Any(g => { try { return ProtonRunner.IsGameRunning(g, snapshot); } catch { return false; } });
    }

    private async Task MonitorLoopAsync(TimeSpan pollInterval, TimeSpan settleDelay, TimeSpan autoCompileGraceDelay, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollInterval, ct);

                var games = _getKnownGames();
                if (games == null || games.Count == 0) continue;

                var (startedGames, exitedGames) = DetectGameTransitions(
                    games,
                    _runningGameIds,
                    _hasCustomRunningCheck ? _isGameRunning : null);
                if (startedGames.Count > 0 && _onGamesStarted != null)
                {
                    try { await _onGamesStarted(startedGames, ct); } catch { }
                }
                if (exitedGames.Count == 0) continue;

                // Wait for Wine / launcher wrapper processes to finish flushing shaderless.db and releasing cache locks
                await Task.Delay(settleDelay, ct);

                var latestGames = _getKnownGames();
                if (IsAnyGameRunning(latestGames))
                    continue;

                bool autoCompile = SettingsManager.Load().AutoCompileOnExit;
                var candidatesForAutoCompile = new List<GameInfo>();

                foreach (var exited in exitedGames)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        if (_isGameRunning(exited)) continue;

                        try { ProtonRunner.FinalizeGameDriverCaches(exited); } catch { }

                        int newlyImported = 0;
                        try { newlyImported = RecorderManager.Import(exited, _hasCustomRunningCheck ? _isGameRunning : null); } catch { }

                        bool willAutoCompile = false;
                        if (autoCompile)
                        {
                            bool fullReplan = false;
                            if (_requiresFullArchivePass != null)
                            {
                                try { fullReplan = _requiresFullArchivePass(exited); } catch { }
                            }
                            willAutoCompile = ShouldAutoCompileAfterExit(exited, newlyImported, _minDeltaForCachedGame, fullReplan);
                        }

                        if (willAutoCompile)
                        {
                            candidatesForAutoCompile.Add(exited);
                            // When a grace period is configured, immediately refresh UI state first so newly recorded PSOs appear right away
                            if (autoCompileGraceDelay > TimeSpan.Zero && _onGameExited != null)
                            {
                                await _onGameExited(exited, ct);
                            }
                        }
                        else if (_onGameExited != null)
                        {
                            await _onGameExited(exited, ct);
                        }
                    }
                    catch { }
                }

                if (candidatesForAutoCompile.Count == 0)
                    continue;

                if (autoCompileGraceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(autoCompileGraceDelay, ct);
                    if (IsAnyGameRunning(_getKnownGames()))
                        continue;
                }

                foreach (var target in candidatesForAutoCompile)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        if (_isGameRunning(target) || IsAnyGameRunning(_getKnownGames()))
                            break;
                        await _onGameReadyToCompile(target, ct);
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
