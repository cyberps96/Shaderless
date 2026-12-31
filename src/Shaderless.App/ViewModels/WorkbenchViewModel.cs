using Avalonia.Media;
using Avalonia.Threading;
using Shaderless.Core;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using System.Collections.ObjectModel;
using System.Diagnostics;

namespace Shaderless.App.ViewModels;

public enum ModalKind
{
    None,
    Settings,
    Diagnose,
    Guide,
    Support,
    Confirm,
    Cleanup
}

public sealed class OrphanedCleanupItemViewModel
{
    public required string GameId { get; init; }
    public required string DisplayName { get; init; }
    public required string SourceBadge { get; init; }
    public required string SizeText { get; init; }
    public required string BreakdownText { get; init; }
}

public sealed class CryptoSupportItem : ObservableObject
{
    private string _copyLabel = "Copy";
    private bool _isCopied;

    public required string Coin { get; init; }
    public required string Network { get; init; }
    public required string Address { get; init; }
    public bool IsWarningNetwork { get; init; }

    public string CopyLabel
    {
        get => _copyLabel;
        private set => SetProperty(ref _copyLabel, value);
    }

    public bool IsCopied
    {
        get => _isCopied;
        private set
        {
            if (SetProperty(ref _isCopied, value))
                OnPropertyChanged(nameof(CopyFgBrush));
        }
    }

    public IBrush CopyFgBrush => _isCopied ? ThemePalette.EmeraldFg : ThemePalette.InkPrimary;
    public IBrush NetworkFgBrush => IsWarningNetwork ? ThemePalette.AmberFg : ThemePalette.InkSecondary;
    public IBrush NetworkBgBrush => IsWarningNetwork ? ThemePalette.AmberBg : ThemePalette.SteelBg;
    public IBrush NetworkBorderBrush => IsWarningNetwork ? ThemePalette.AmberBorder : ThemePalette.SteelBorder;

    public async void TriggerCopiedFeedback()
    {
        IsCopied = true;
        CopyLabel = "Copied";
        await Task.Delay(1800);
        IsCopied = false;
        CopyLabel = "Copy";
    }
}

public sealed class DiagLineItem
{
    public required string Tag { get; init; }
    public required IBrush TagBrush { get; init; }
    public required string Primary { get; init; }
    public required string Secondary { get; init; }
}

public sealed class DiagSourceSection
{
    public required string SourceName { get; init; }
    public required string SummaryCounts { get; init; }
    public string? ErrorMessage { get; init; }
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public required IReadOnlyList<DiagLineItem> Lines { get; init; }
}

public sealed class WorkbenchViewModel : ObservableObject, IDisposable
{
    private readonly GameManager _gameManager = new();
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _compileLock = new(1, 1);
    private readonly CancellationTokenSource _watchCts = new();
    private readonly Dictionary<string, GameRowViewModel> _rowsById = new(StringComparer.Ordinal);

    private IDriverBackend? _driverBackend;
    private DriverInfo? _driverInfo;
    private long _cachedTotalGpuCacheBytes;
    private IReadOnlyList<GameInfo> _lastKnownGames = Array.Empty<GameInfo>();
    private GameExitMonitor? _exitMonitor;

    private bool _isScanning = true;
    private bool _isCompactHeader;
    private string _launcherFilter = "all";
    private bool _needsActionOnly;
    private string _searchQuery = string.Empty;
    private GameRowViewModel? _selectedGame;

    // Settings state
    private AppSettings _settings = new();
    private CrashLogStatus _crashStatus = new(string.Empty, string.Empty, false, 0, null);
    private bool _isCustomMaxCache;
    private string _customMaxCacheText = "10";
    private string _crashCopyLabel = "Copy Crash Log";
    private bool _welcomeAutoShown;

    // Update & Driver change banners
    private UpdateCheckResult? _updateInfo;
    private bool _hasUpdateBanner;
    private string? _dismissedDriverBannerStamp;

    // Diagnostics state
    private bool _isDiagnoseLoading;
    private string _diagDriverSummary = "Detecting…";
    private string _diagDefaultProton = "Detecting…";
    private string _diagDataDir = AppPaths.DataDir;
    private string _diagCrashSummary = "No crashes recorded";
    private IBrush _diagCrashBrush = ThemePalette.EmeraldFg;

    // Live Compiler Telemetry Dock
    private string? _activeCompilingGameId;
    private CancellationTokenSource? _activeCompileCts;
    private Task? _activeCompileTask;
    private bool _isDockActive;
    private bool _isDockCompiling;
    private string _dockStatusBadge = "IDLE";
    private IBrush _dockStatusFg = ThemePalette.InkSecondary;
    private IBrush _dockStatusBg = ThemePalette.SteelBg;
    private IBrush _dockStatusBorder = ThemePalette.SteelBorder;
    private IBrush _dockBarBrush = ThemePalette.EmeraldFg;
    private string _dockGameTitle = string.Empty;
    private string _dockPhaseText = string.Empty;
    private string _dockCountsText = string.Empty;
    private string _dockRateText = string.Empty;
    private string _dockEtaText = string.Empty;
    private string _dockPercentText = "0%";
    private double _dockFraction;

    // Throughput / ETA tracking
    private long _rateSampleTick;
    private int _rateSampleProcessed;
    private double _smoothedPsoPerSec;

    // Modal & Confirm state
    private ModalKind _activeModal = ModalKind.None;
    private string _confirmTitle = string.Empty;
    private string _confirmBody = string.Empty;
    private string _confirmActionLabel = "CONFIRM";
    private bool _isConfirmAlertOnly;
    private bool _isConfirmDestructive;
    private Func<Task>? _pendingConfirmCallback;
    private Action? _pendingConfirmCancelCallback;

    // Uninstalled games cleanup state (CC1.9)
    private OrphanedCleanupPlan? _lastCleanupPlan;
    private bool _isCleanupScanning;
    private bool _isCleanupRunning;
    private bool _includeOrphanedCompatData;

    public Action<string>? CopyToClipboardRequested { get; set; }

    public WorkbenchViewModel(bool previewMode = false)
    {
        VersionText = $"v{AppPaths.Version}";

        RescanCommand = new RelayCommand(() => _ = RefreshStateAsync());
        CompileAllCommand = new RelayCommand(
            () => _ = CompileAllEligibleAsync(),
            () => !_isDockCompiling && !HasRebootBanner && ActionableCompileCount > 0);
        RecompileDriverStaleCommand = new RelayCommand(
            () => _ = CompileDriverStaleGamesAsync(),
            () => !_isDockCompiling && !HasRebootBanner && DriverStaleActionableCount > 0);
        DismissDriverBannerCommand = new RelayCommand(() =>
        {
            _dismissedDriverBannerStamp = _driverInfo?.EffectiveDriverStamp ?? _driverInfo?.DriverVersion ?? "dismissed";
            OnPropertyChanged(nameof(HasDriverUpdateBanner));
        });
        PrimaryActionCommand = new RelayCommand(() => _ = ExecutePrimaryForSelectedAsync());
        CompileRecordedOnlyCommand = new RelayCommand(() =>
        {
            if (_selectedGame != null)
                _ = StartSingleCompileAsync(_selectedGame.Id, recordedOnly: true);
        });
        PlaySelectedCommand = new RelayCommand(() =>
        {
            if (_selectedGame != null)
                _ = LaunchGameAsync(_selectedGame.Id);
        });
        ToggleRecorderCommand = new RelayCommand(() =>
        {
            if (_selectedGame != null)
                _ = ToggleRecorderAsync(_selectedGame.Id);
        });
        OpenSelectedFolderCommand = new RelayCommand(() =>
        {
            if (_selectedGame != null)
                OpenDirectory(_selectedGame.Model.InstallPath);
        });
        RequestClearSelectedCacheCommand = new RelayCommand(() =>
        {
            if (_selectedGame == null || !_selectedGame.CanClearCache) return;
            var target = _selectedGame;
            ShowConfirm(
                title: $"CLEAR SHADER CACHE — {target.Name.ToUpperInvariant()}",
                body: $"Delete {target.DetailCachePrimary} of compiled shader cache on disk for \"{target.Name}\"?\n\nRecorded gameplay pipelines ({target.DetailRecordedPrimary}) are preserved so driver or Proton updates can rebuild anytime without re-playing.",
                actionLabel: "CLEAR GAME CACHE",
                destructive: true,
                callback: () => ClearSingleGameCacheAsync(target.Id));
        });
        RequestResetSelectedGameCommand = new RelayCommand(() =>
        {
            if (_selectedGame == null || !_selectedGame.CanResetGame) return;
            _ = PromptResetSingleGameAsync(_selectedGame.Id);
        });

        SetFilterAllCommand = new RelayCommand(() => LauncherFilter = "all");
        SetFilterSteamCommand = new RelayCommand(() => LauncherFilter = "steam");
        SetFilterHeroicCommand = new RelayCommand(() => LauncherFilter = "heroic");
        SetFilterLutrisCommand = new RelayCommand(() => LauncherFilter = "lutris");
        ToggleNeedsActionCommand = new RelayCommand(() => NeedsActionOnly = !NeedsActionOnly);
        ClearSearchCommand = new RelayCommand(() => SearchQuery = string.Empty);
        ResetFiltersCommand = new RelayCommand(ResetAllFilters);

        OpenSettingsCommand = new RelayCommand(OpenSettingsModal);
        OpenDiagnoseCommand = new RelayCommand(() => _ = OpenDiagnoseModalAsync());
        OpenGuideCommand = new RelayCommand(() => ActiveModal = ModalKind.Guide);
        OpenSupportCommand = new RelayCommand(() => ActiveModal = ModalKind.Support);
        CloseModalCommand = new RelayCommand(CloseActiveModal);

        SelectCachePreset10Command = new RelayCommand(() => ApplyCachePreset(10));
        SelectCachePreset25Command = new RelayCommand(() => ApplyCachePreset(25));
        SelectCachePreset50Command = new RelayCommand(() => ApplyCachePreset(50));
        SelectCachePreset100Command = new RelayCommand(() => ApplyCachePreset(100));
        SelectCacheCustomCommand = new RelayCommand(() =>
        {
            IsCustomMaxCache = true;
            CustomMaxCacheText = _settings.EffectiveMaxCacheSizeGb.ToString();
        });
        ApplyCustomCacheCommand = new RelayCommand(CommitCustomCacheGb);
        ToggleAutoRecordSettingCommand = new RelayCommand(() => AutoRecordAllGames = !AutoRecordAllGames);
        ToggleAutoCompileSettingCommand = new RelayCommand(() => AutoCompileOnExit = !AutoCompileOnExit);

        OpenDataFolderCommand = new RelayCommand(() => OpenDirectory(AppPaths.DataDir));
        CopyCrashLogCommand = new RelayCommand(CopyCrashLog);
        OpenCleanupModalCommand = new RelayCommand(
            () => _ = OpenCleanupModalAsync(),
            () => !_isCleanupScanning && !_isCleanupRunning && !_isDockCompiling && HasOrphanedCleanupItems);
        BackToSettingsFromCleanupCommand = new RelayCommand(() => ActiveModal = ModalKind.Settings);
        ToggleIncludeCompatDataCommand = new RelayCommand(() =>
        {
            IncludeOrphanedCompatData = !IncludeOrphanedCompatData;
            _ = RefreshOrphanedCleanupScanAsync();
        });
        ExecuteOrphanedCleanupCommand = new RelayCommand(
            () => _ = ExecuteOrphanedCleanupAsync(),
            () => !_isCleanupScanning && !_isCleanupRunning && !_isDockCompiling && HasOrphanedCleanupItems);
        RequestPurgeAllCachesCommand = new RelayCommand(() =>
        {
            ShowConfirm(
                title: "PURGE ALL COMPILED SHADER CACHES",
                body: "Delete ALL compiled shaders across GPU driver and launcher game cache directories?\n\nEvery game will return to Needs Pre-Compilation (0 B). Gameplay recordings are kept.",
                actionLabel: "PURGE ALL CACHES",
                destructive: true,
                callback: PurgeAllCachesAsync);
        });

        CopyCryptoCommand = new RelayCommand(param =>
        {
            if (param is CryptoSupportItem item)
            {
                CopyText(item.Address);
                item.TriggerCopiedFeedback();
            }
        });
        OpenGitHubCommand = new RelayCommand(() => OpenHttpsUrl("https://github.com/cyberps96/Shaderless"));
        OpenUpdateReleaseCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(_updateInfo?.ReleaseUrl))
                OpenHttpsUrl(_updateInfo.ReleaseUrl);
        });
        DismissUpdateBannerCommand = new RelayCommand(() =>
        {
            HasUpdateBanner = false;
            if (!string.IsNullOrEmpty(_updateInfo?.LatestTag))
            {
                _settings = _settings with { DismissedUpdateTag = _updateInfo.LatestTag };
                SettingsManager.SetDismissedUpdateTag(_updateInfo.LatestTag);
            }
        });

        DismissDockCommand = new RelayCommand(() =>
        {
            if (!_isDockCompiling)
                IsDockActive = false;
        });
        StopCompileCommand = new RelayCommand(() =>
        {
            try { _activeCompileCts?.Cancel(); } catch { }
        }, () => _isDockCompiling);

        ConfirmAcceptCommand = new RelayCommand(() => _ = ExecutePendingConfirmAsync());

        CryptoItems =
        [
            new CryptoSupportItem
            {
                Coin = "Bitcoin (BTC)",
                Network = "Bitcoin · SegWit",
                Address = "bc1q3hefk7fswsgq5zxed05vy0v4rt2qks90en5mjp"
            },
            new CryptoSupportItem
            {
                Coin = "Solana (SOL)",
                Network = "Solana Mainnet",
                Address = "cQiSktSJbtLNEpZZwsKw8NxEpdXeLKTKXDnCccS6f9g"
            },
            new CryptoSupportItem
            {
                Coin = "Litecoin (LTC)",
                Network = "Litecoin",
                Address = "LLdkGKhNdWJwRjHm4RERn9qnEuCzRBAnZK"
            },
            new CryptoSupportItem
            {
                Coin = "USDT (Tether)",
                Network = "TRON (TRC-20) ONLY",
                Address = "TStfK2yMPrV5xzXffGaaoMd2CU6RDHTvbg",
                IsWarningNetwork = true
            }
        ];

        if (!previewMode)
        {
            StartBackgroundServices();
        }
    }

    public string VersionText { get; }
    public ObservableCollection<GameRowViewModel> FilteredGames { get; } = new();
    public ObservableCollection<DiagSourceSection> DiagnosticSections { get; } = new();
    public ObservableCollection<OrphanedCleanupItemViewModel> OrphanedCleanupItems { get; } = new();
    public IReadOnlyList<CryptoSupportItem> CryptoItems { get; }

    // Commands
    public RelayCommand RescanCommand { get; }
    public RelayCommand CompileAllCommand { get; }
    public RelayCommand RecompileDriverStaleCommand { get; }
    public RelayCommand DismissDriverBannerCommand { get; }
    public RelayCommand PrimaryActionCommand { get; }
    public RelayCommand CompileRecordedOnlyCommand { get; }
    public RelayCommand PlaySelectedCommand { get; }
    public RelayCommand ToggleRecorderCommand { get; }
    public RelayCommand OpenSelectedFolderCommand { get; }
    public RelayCommand RequestClearSelectedCacheCommand { get; }
    public RelayCommand RequestResetSelectedGameCommand { get; }

    public RelayCommand SetFilterAllCommand { get; }
    public RelayCommand SetFilterSteamCommand { get; }
    public RelayCommand SetFilterHeroicCommand { get; }
    public RelayCommand SetFilterLutrisCommand { get; }
    public RelayCommand ToggleNeedsActionCommand { get; }
    public RelayCommand ClearSearchCommand { get; }
    public RelayCommand ResetFiltersCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenDiagnoseCommand { get; }
    public RelayCommand OpenGuideCommand { get; }
    public RelayCommand OpenSupportCommand { get; }
    public RelayCommand CloseModalCommand { get; }

    public RelayCommand SelectCachePreset10Command { get; }
    public RelayCommand SelectCachePreset25Command { get; }
    public RelayCommand SelectCachePreset50Command { get; }
    public RelayCommand SelectCachePreset100Command { get; }
    public RelayCommand SelectCacheCustomCommand { get; }
    public RelayCommand ApplyCustomCacheCommand { get; }
    public RelayCommand ToggleAutoRecordSettingCommand { get; }
    public RelayCommand ToggleAutoCompileSettingCommand { get; }

    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand CopyCrashLogCommand { get; }
    public RelayCommand OpenCleanupModalCommand { get; }
    public RelayCommand BackToSettingsFromCleanupCommand { get; }
    public RelayCommand ToggleIncludeCompatDataCommand { get; }
    public RelayCommand ExecuteOrphanedCleanupCommand { get; }
    public RelayCommand RequestPurgeAllCachesCommand { get; }

    public RelayCommand CopyCryptoCommand { get; }
    public RelayCommand OpenGitHubCommand { get; }
    public RelayCommand OpenUpdateReleaseCommand { get; }
    public RelayCommand DismissUpdateBannerCommand { get; }
    public RelayCommand DismissDockCommand { get; }
    public RelayCommand StopCompileCommand { get; }
    public RelayCommand ConfirmAcceptCommand { get; }

    public bool IsCompactHeader
    {
        get => _isCompactHeader;
        set
        {
            if (SetProperty(ref _isCompactHeader, value))
                OnPropertyChanged(nameof(ShowUtilityButtonLabels));
        }
    }

    public bool ShowUtilityButtonLabels => !_isCompactHeader;

    // Header GPU & Library summary
    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
                OnPropertyChanged(nameof(RescanButtonLabel));
        }
    }

    public string RescanButtonLabel => _isScanning ? "Scanning…" : "Rescan";

    public string GpuDeviceText
    {
        get
        {
            if (_driverInfo == null) return "Detecting GPU…";
            return _driverInfo.DeviceName
                .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
                .Replace("AMD Radeon ", "Radeon ", StringComparison.OrdinalIgnoreCase)
                .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
                .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
        }
    }

    public string GpuDriverText
    {
        get
        {
            if (_driverInfo == null) return "—";
            string vendor = _driverInfo.DriverName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                ? "NVIDIA"
                : (_driverInfo.DriverName.Contains("Mesa", StringComparison.OrdinalIgnoreCase) ? "Mesa" : _driverInfo.DriverName);
            return $"{vendor} {_driverInfo.DriverVersion}";
        }
    }

    public string GpuFullTooltip =>
        _driverInfo != null
            ? $"{_driverInfo.DeviceName}  ·  {_driverInfo.DriverName} v{_driverInfo.DriverVersion}  ·  Total GPU Cache: {TotalCacheText}"
            : "Detecting GPU driver…";

    public string TotalCacheText
    {
        get
        {
            if (_driverInfo == null) return "—";
            return GameRowViewModel.FormatBytes(_cachedTotalGpuCacheBytes);
        }
    }

    public int ActionableCompileCount =>
        _lastKnownGames.Count(g => (g.State != CacheState.Cached || g.IsStoppedPartial || g.NewRecordedPsos > 0) && !g.NeedsRecordingFirst && !g.IsRunning);

    public string CompileAllButtonLabel =>
        HasRebootBanner
            ? "Reboot Required"
            : (_isDockCompiling
                ? "Compiling…"
                : (ActionableCompileCount > 0 ? $"Pre-Compile All ({ActionableCompileCount})" : "All Ready"));

    public IBrush HeaderStatusDotBrush => HasRebootBanner ? ThemePalette.RecordRedFg : ThemePalette.EmeraldFg;

    // D1: Reboot-Required Guard & Global Driver Update Notice
    public bool HasRebootBanner => _driverInfo?.RebootRequired == true;

    public string RebootBannerText =>
        _driverInfo?.RebootReason
        ?? "GPU driver was updated on disk — reboot Linux before compiling shaders so the loaded kernel module matches userspace.";

    public int DriverStaleTotalCount =>
        _lastKnownGames.Count(g => g.State == CacheState.Outdated && DriverFingerprint.IsDriverOrGpuStaleReason(g.StaleReason));

    public int DriverStaleActionableCount =>
        _lastKnownGames.Count(g => g.State == CacheState.Outdated && DriverFingerprint.IsDriverOrGpuStaleReason(g.StaleReason) && !g.NeedsRecordingFirst && !g.IsRunning);

    public bool HasDriverUpdateBanner
    {
        get
        {
            if (HasRebootBanner || DriverStaleTotalCount == 0)
                return false;
            string cur = _driverInfo?.EffectiveDriverStamp ?? _driverInfo?.DriverVersion ?? string.Empty;
            return !string.Equals(_dismissedDriverBannerStamp, cur, StringComparison.Ordinal);
        }
    }

    public string DriverUpdateBadgeText =>
        _lastKnownGames.Any(g => g.State == CacheState.Outdated && g.StaleReason == "GPU changed") &&
        !_lastKnownGames.Any(g => g.State == CacheState.Outdated && g.StaleReason == "driver updated")
            ? "GPU CHANGED"
            : "DRIVER UPDATED";

    public string DriverUpdateBannerText
    {
        get
        {
            int count = DriverStaleTotalCount;
            if (count <= 0 || _driverInfo == null) return string.Empty;

            string gamesWord = count == 1 ? "1 compiled game needs" : $"{count} compiled games need";
            bool onlyGpuChanged = DriverUpdateBadgeText == "GPU CHANGED";
            if (onlyGpuChanged)
            {
                return $"Active GPU changed ({GpuDeviceText}) — {gamesWord} a rebuild";
            }

            string vendor = _driverInfo.DriverName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                ? "NVIDIA driver"
                : (_driverInfo.DriverName.Contains("Mesa", StringComparison.OrdinalIgnoreCase) ? "Mesa driver" : "GPU driver");

            var prevVersions = _lastKnownGames
                .Where(g => g.State == CacheState.Outdated && g.StaleReason == "driver updated" && !string.IsNullOrWhiteSpace(g.CompiledDriverVersion))
                .Select(g => g.CompiledDriverVersion!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToList();

            string transition = prevVersions.Count switch
            {
                1 when !string.Equals(prevVersions[0], _driverInfo.DriverVersion, StringComparison.Ordinal) =>
                    $" {prevVersions[0]} → {_driverInfo.DriverVersion}",
                > 1 =>
                    $" ({string.Join(", ", prevVersions)}) → {_driverInfo.DriverVersion}",
                _ =>
                    $" to {_driverInfo.DriverVersion}"
            };

            return $"{vendor} updated{transition} — {gamesWord} a rebuild";
        }
    }

    public string DriverUpdateActionLabel =>
        _isDockCompiling
            ? "Compiling…"
            : $"Re-Compile All ({DriverStaleActionableCount})";

    // Filter state
    public string LauncherFilter
    {
        get => _launcherFilter;
        set
        {
            if (SetProperty(ref _launcherFilter, value))
            {
                NotifyFilterTabs();
                RebuildFilteredRows();
            }
        }
    }

    public bool IsFilterAll => _launcherFilter == "all";
    public bool IsFilterSteam => _launcherFilter == "steam";
    public bool IsFilterHeroic => _launcherFilter == "heroic";
    public bool IsFilterLutris => _launcherFilter == "lutris";

    public bool NeedsActionOnly
    {
        get => _needsActionOnly;
        set
        {
            if (SetProperty(ref _needsActionOnly, value))
            {
                OnPropertyChanged(nameof(HasActiveFilter));
                RebuildFilteredRows();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasSearchQuery));
                OnPropertyChanged(nameof(HasActiveFilter));
                RebuildFilteredRows();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrEmpty(_searchQuery);
    public bool HasActiveFilter => _launcherFilter != "all" || _needsActionOnly || !string.IsNullOrWhiteSpace(_searchQuery);

    public int CountAll => _rowsById.Count;
    public int CountSteam => _rowsById.Values.Count(r => r.Source == GameSource.Steam);
    public int CountHeroic => _rowsById.Values.Count(r => r.Source == GameSource.Heroic);
    public int CountLutris => _rowsById.Values.Count(r => r.Source == GameSource.Lutris);
    public int CountNeedsAction => _rowsById.Values.Count(r => r.NeedsAction);

    public bool ShowEmptyLibrary => !_isScanning && _rowsById.Count == 0;
    public bool ShowEmptyFilterMatch => !_isScanning && _rowsById.Count > 0 && FilteredGames.Count == 0;
    public bool HasSelectedGame => _selectedGame != null;

    public GameRowViewModel? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (ReferenceEquals(_selectedGame, value))
                return;

            if (_selectedGame != null)
                _selectedGame.IsSelected = false;

            _selectedGame = value;
            if (_selectedGame != null)
                _selectedGame.IsSelected = true;

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedGame));
        }
    }

    // Footer status summary (when compiler dock is idle)
    public string IdleFooterLeft
    {
        get
        {
            if (_isScanning && _rowsById.Count == 0)
                return "Scanning Steam, Heroic, and Lutris game libraries…";

            int total = _rowsById.Count;
            int stale = _rowsById.Values.Count(g => g.IsStale);
            int uncompiled = _rowsById.Values.Count(g => !g.IsCached && !g.IsStale && !g.NeedsRecordFirst);
            int cached = _rowsById.Values.Count(g => g.IsCached);
            int recFirst = _rowsById.Values.Count(g => g.NeedsRecordFirst);
            return recFirst > 0
                ? $"{total} indexed  ·  {cached} cached  ·  {stale} stale  ·  {uncompiled} uncompiled  ·  {recFirst} record-first"
                : $"{total} indexed  ·  {cached} cached  ·  {stale} stale  ·  {uncompiled} uncompiled";
        }
    }

    public string IdleFooterRight =>
        $"CAP {_settings.EffectiveMaxCacheSizeGb} GB  ·  AUTO-REC {(_settings.AutoRecordAllGames ? "ON" : "OFF")}  ·  AUTO-COMPILE {(_settings.AutoCompileOnExit ? "ON" : "OFF")}";

    // Update Banner
    public bool HasUpdateBanner
    {
        get => _hasUpdateBanner;
        private set => SetProperty(ref _hasUpdateBanner, value);
    }

    public string UpdateBannerText =>
        _updateInfo != null
            ? $"Shaderless {_updateInfo.LatestTag}{(_updateInfo.IsPrerelease ? " (pre-release)" : "")} is available on GitHub  ·  installed v{_updateInfo.CurrentVersion}"
            : string.Empty;

    // Compiler Telemetry Dock
    public bool IsDockActive
    {
        get => _isDockActive;
        private set
        {
            if (SetProperty(ref _isDockActive, value))
                OnPropertyChanged(nameof(IsIdleFooterVisible));
        }
    }

    public bool IsIdleFooterVisible => !_isDockActive;
    public bool IsDockCompiling
    {
        get => _isDockCompiling;
        private set
        {
            if (SetProperty(ref _isDockCompiling, value))
            {
                OnPropertyChanged(nameof(CanDismissDock));
                OnPropertyChanged(nameof(CompileAllButtonLabel));
                OnPropertyChanged(nameof(DriverUpdateActionLabel));
                CompileAllCommand.NotifyCanExecuteChanged();
                RecompileDriverStaleCommand.NotifyCanExecuteChanged();
                StopCompileCommand.NotifyCanExecuteChanged();
                OpenCleanupModalCommand.NotifyCanExecuteChanged();
                ExecuteOrphanedCleanupCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanDismissDock => !_isDockCompiling;
    public string DockStatusBadge { get => _dockStatusBadge; private set => SetProperty(ref _dockStatusBadge, value); }
    public IBrush DockStatusFg { get => _dockStatusFg; private set => SetProperty(ref _dockStatusFg, value); }
    public IBrush DockStatusBg { get => _dockStatusBg; private set => SetProperty(ref _dockStatusBg, value); }
    public IBrush DockStatusBorder { get => _dockStatusBorder; private set => SetProperty(ref _dockStatusBorder, value); }
    public IBrush DockBarBrush { get => _dockBarBrush; private set => SetProperty(ref _dockBarBrush, value); }
    public string DockGameTitle { get => _dockGameTitle; private set => SetProperty(ref _dockGameTitle, value); }
    public string DockPhaseText { get => _dockPhaseText; private set => SetProperty(ref _dockPhaseText, value); }
    public string DockCountsText { get => _dockCountsText; private set => SetProperty(ref _dockCountsText, value); }
    public string DockRateText { get => _dockRateText; private set => SetProperty(ref _dockRateText, value); }
    public string DockEtaText { get => _dockEtaText; private set => SetProperty(ref _dockEtaText, value); }
    public string DockPercentText { get => _dockPercentText; private set => SetProperty(ref _dockPercentText, value); }
    public double DockFraction { get => _dockFraction; private set => SetProperty(ref _dockFraction, value); }
    public bool HasDockRate => !string.IsNullOrEmpty(_dockRateText);
    public bool HasDockEta => !string.IsNullOrEmpty(_dockEtaText);

    // Modals
    public ModalKind ActiveModal
    {
        get => _activeModal;
        set
        {
            if (SetProperty(ref _activeModal, value))
            {
                OnPropertyChanged(nameof(IsAnyModalOpen));
                OnPropertyChanged(nameof(IsSettingsModalOpen));
                OnPropertyChanged(nameof(IsDiagnoseModalOpen));
                OnPropertyChanged(nameof(IsGuideModalOpen));
                OnPropertyChanged(nameof(IsSupportModalOpen));
                OnPropertyChanged(nameof(IsConfirmModalOpen));
                OnPropertyChanged(nameof(IsCleanupModalOpen));
            }
        }
    }

    public bool IsAnyModalOpen => _activeModal != ModalKind.None;
    public bool IsSettingsModalOpen => _activeModal == ModalKind.Settings;
    public bool IsDiagnoseModalOpen => _activeModal == ModalKind.Diagnose;
    public bool IsGuideModalOpen => _activeModal == ModalKind.Guide;
    public bool IsSupportModalOpen => _activeModal == ModalKind.Support;
    public bool IsConfirmModalOpen => _activeModal == ModalKind.Confirm;
    public bool IsCleanupModalOpen => _activeModal == ModalKind.Cleanup;

    // Uninstalled games cleanup properties (CC1.9)
    public bool IsCleanupScanning
    {
        get => _isCleanupScanning;
        private set
        {
            if (SetProperty(ref _isCleanupScanning, value))
                NotifyCleanupProperties();
        }
    }

    public bool IsCleanupRunning
    {
        get => _isCleanupRunning;
        private set
        {
            if (SetProperty(ref _isCleanupRunning, value))
                NotifyCleanupProperties();
        }
    }

    public bool IncludeOrphanedCompatData
    {
        get => _includeOrphanedCompatData;
        set
        {
            if (SetProperty(ref _includeOrphanedCompatData, value))
                NotifyCleanupProperties();
        }
    }

    public string IncludeCompatSwitchText => _includeOrphanedCompatData ? "ON" : "OFF";
    public IBrush IncludeCompatSwitchFg => _includeOrphanedCompatData ? ThemePalette.AmberFg : ThemePalette.InkSecondary;
    public IBrush IncludeCompatLedBrush => _includeOrphanedCompatData ? ThemePalette.AmberFg : ThemePalette.SeamStrong;

    public bool HasOrphanedCleanupItems => (_lastCleanupPlan?.Count ?? 0) > 0;
    public bool CanOpenCleanupModal => !_isCleanupScanning && !_isCleanupRunning && !_isDockCompiling && HasOrphanedCleanupItems;
    public bool CanExecuteCleanup => !_isCleanupScanning && !_isCleanupRunning && !_isDockCompiling && HasOrphanedCleanupItems;

    public string CleanupSettingsSummaryText
    {
        get
        {
            if (_isCleanupScanning) return "Scanning uninstalled game leftovers…";
            if (_isCleanupRunning) return "Cleaning uninstalled game data…";
            if (_lastCleanupPlan == null) return "Click to scan uninstalled caches & recordings";
            if (_lastCleanupPlan.Count == 0) return "No uninstalled game leftovers found (0 B)";
            string word = _lastCleanupPlan.Count == 1 ? "1 uninstalled entry" : $"{_lastCleanupPlan.Count} uninstalled entries";
            return $"{word}  ·  {GameRowViewModel.FormatBytes(_lastCleanupPlan.TotalBytes)} reclaimable";
        }
    }

    public IBrush CleanupSettingsSummaryBrush =>
        _isCleanupScanning || _isCleanupRunning
            ? ThemePalette.InkSecondary
            : (HasOrphanedCleanupItems ? ThemePalette.AmberFg : ThemePalette.EmeraldFg);

    public string CleanupModalHeaderSummary
    {
        get
        {
            if (_isCleanupScanning) return "SCANNING UNINSTALLED GAME DIRECTORIES…";
            if (_lastCleanupPlan == null || _lastCleanupPlan.Count == 0) return "0 UNINSTALLED ENTRIES  ·  0 B RECLAIMABLE";
            string word = _lastCleanupPlan.Count == 1 ? "1 UNINSTALLED ENTRY" : $"{_lastCleanupPlan.Count} UNINSTALLED ENTRIES";
            return $"{word}  ·  {GameRowViewModel.FormatBytes(_lastCleanupPlan.TotalBytes)} RECLAIMABLE";
        }
    }

    public string CleanupActionButtonLabel =>
        _isCleanupRunning
            ? "Cleaning…"
            : (HasOrphanedCleanupItems
                ? $"Clean Up ({GameRowViewModel.FormatBytes(_lastCleanupPlan!.TotalBytes)})"
                : "Nothing to Clean");

    // Settings properties
    public bool AutoRecordAllGames
    {
        get => _settings.AutoRecordAllGames;
        set
        {
            if (_settings.AutoRecordAllGames != value)
            {
                _settings = _settings with { AutoRecordAllGames = value };
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoRecordSwitchText));
                OnPropertyChanged(nameof(AutoRecordSwitchFg));
                OnPropertyChanged(nameof(AutoRecordLedBrush));
                _ = PersistSettingsAsync();
            }
        }
    }

    public string AutoRecordSwitchText => AutoRecordAllGames ? "ON" : "OFF";
    public IBrush AutoRecordSwitchFg => AutoRecordAllGames ? ThemePalette.EmeraldFg : ThemePalette.InkSecondary;
    public IBrush AutoRecordLedBrush => AutoRecordAllGames ? ThemePalette.EmeraldFg : ThemePalette.SeamStrong;

    public bool AutoCompileOnExit
    {
        get => _settings.AutoCompileOnExit;
        set
        {
            if (_settings.AutoCompileOnExit != value)
            {
                _settings = _settings with { AutoCompileOnExit = value };
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoCompileSwitchText));
                OnPropertyChanged(nameof(AutoCompileSwitchFg));
                OnPropertyChanged(nameof(AutoCompileLedBrush));
                _ = PersistSettingsAsync();
            }
        }
    }

    public string AutoCompileSwitchText => AutoCompileOnExit ? "ON" : "OFF";
    public IBrush AutoCompileSwitchFg => AutoCompileOnExit ? ThemePalette.EmeraldFg : ThemePalette.InkSecondary;
    public IBrush AutoCompileLedBrush => AutoCompileOnExit ? ThemePalette.EmeraldFg : ThemePalette.SeamStrong;

    public bool IsCachePreset10 => !_isCustomMaxCache && _settings.EffectiveMaxCacheSizeGb == 10;
    public bool IsCachePreset25 => !_isCustomMaxCache && _settings.EffectiveMaxCacheSizeGb == 25;
    public bool IsCachePreset50 => !_isCustomMaxCache && _settings.EffectiveMaxCacheSizeGb == 50;
    public bool IsCachePreset100 => !_isCustomMaxCache && _settings.EffectiveMaxCacheSizeGb == 100;

    public bool IsCustomMaxCache
    {
        get => _isCustomMaxCache;
        set
        {
            if (SetProperty(ref _isCustomMaxCache, value))
                NotifyCachePresetProperties();
        }
    }

    public string CustomMaxCacheText
    {
        get => _customMaxCacheText;
        set => SetProperty(ref _customMaxCacheText, value);
    }

    public string CrashStatusSummary =>
        _crashStatus.Exists
            ? $"crash.log present ({GameRowViewModel.FormatBytes(_crashStatus.SizeBytes)})"
            : "No crashes recorded";
    public IBrush CrashStatusBrush => _crashStatus.Exists ? ThemePalette.AmberFg : ThemePalette.EmeraldFg;
    public bool CanCopyCrashLog => _crashStatus.Exists;
    public string CrashCopyLabel { get => _crashCopyLabel; private set => SetProperty(ref _crashCopyLabel, value); }

    // Diagnose properties
    public bool IsDiagnoseLoading { get => _isDiagnoseLoading; private set => SetProperty(ref _isDiagnoseLoading, value); }
    public string DiagDriverSummary { get => _diagDriverSummary; private set => SetProperty(ref _diagDriverSummary, value); }
    public string DiagDefaultProton { get => _diagDefaultProton; private set => SetProperty(ref _diagDefaultProton, value); }
    public string DiagDataDir { get => _diagDataDir; private set => SetProperty(ref _diagDataDir, value); }
    public string DiagCrashSummary { get => _diagCrashSummary; private set => SetProperty(ref _diagCrashSummary, value); }
    public IBrush DiagCrashBrush { get => _diagCrashBrush; private set => SetProperty(ref _diagCrashBrush, value); }

    // Confirm properties
    public string ConfirmTitle { get => _confirmTitle; private set => SetProperty(ref _confirmTitle, value); }
    public string ConfirmBody { get => _confirmBody; private set => SetProperty(ref _confirmBody, value); }
    public string ConfirmActionLabel { get => _confirmActionLabel; private set => SetProperty(ref _confirmActionLabel, value); }
    public bool IsConfirmAlertOnly
    {
        get => _isConfirmAlertOnly;
        private set
        {
            if (SetProperty(ref _isConfirmAlertOnly, value))
                OnPropertyChanged(nameof(ShowConfirmCancelButton));
        }
    }
    public bool ShowConfirmCancelButton => !_isConfirmAlertOnly;
    public bool IsConfirmDestructive
    {
        get => _isConfirmDestructive;
        private set
        {
            if (SetProperty(ref _isConfirmDestructive, value))
                OnPropertyChanged(nameof(ConfirmButtonBg));
        }
    }
    public IBrush ConfirmButtonBg => _isConfirmDestructive ? ThemePalette.RecordRedFg : ThemePalette.TungstenFill;
    public IBrush ConfirmButtonFg => _isConfirmDestructive ? ThemePalette.InkPrimary : ThemePalette.InkDarkOnLight;

    private void StartBackgroundServices()
    {
        _ = Task.Run(() =>
        {
            try { ProtonRunner.CleanupStaleWorkTempFiles(); } catch { }
            try { ProtonRunner.RefreshInstalledProtonShaderCacheSettings(); } catch { }
        });

        _ = RefreshStateAsync();

        _exitMonitor = new GameExitMonitor(
            () => _lastKnownGames,
            async (exitedGame, ct) =>
            {
                await RefreshStateAsync();
                var target = _lastKnownGames.FirstOrDefault(g => g.Id == exitedGame.Id) ?? exitedGame;
                await RunGameCompilationCoreAsync(
                    target,
                    ct,
                    recordedOnly: _gameManager.IsSavedAsRecordedOnly(target.Id),
                    waitForGameExit: true,
                    promptOnHugeFileOnlyPlan: false);
            },
            onGameExited: async (_, _) =>
            {
                if (_compileLock.CurrentCount > 0)
                    await RefreshStateAsync();
            },
            onGamesStarted: (startedGames, _) =>
            {
                var startedIds = new HashSet<string>(startedGames.Select(g => g.Id), StringComparer.Ordinal);
                Dispatcher.UIThread.Post(() =>
                {
                    _lastKnownGames = _lastKnownGames
                        .Select(g => startedIds.Contains(g.Id) ? g with { IsRunning = true } : g)
                        .ToList();
                    foreach (string id in startedIds)
                    {
                        if (_rowsById.TryGetValue(id, out var row))
                            row.UpdateFromModel(row.Model with { IsRunning = true });
                    }
                    RebuildFilteredRows();
                });
                return Task.CompletedTask;
            },
            requiresFullArchivePass: g =>
            {
                if (_gameManager.IsSavedAsRecordedOnly(g.Id)) return false;
                string? drv = _driverInfo?.EffectiveDriverStamp;
                return !_gameManager.CanUseIncrementalRecordedDelta(
                    g.Id,
                    drv,
                    ProtonRunner.GetProtonStamp(g),
                    ProtonRunner.GetGameBuildStamp(g),
                    Shaderless.Engine.Planning.Planner.Version);
            },
            minDeltaForCachedGame: GameExitMonitor.DefaultMinFastAutoCompileDelta);
        _exitMonitor.Start();

        _ = Task.Run(async () =>
        {
            string? lastSig = null;
            try { lastSig = ProtonRunner.GetLauncherProtonConfigSignature(); } catch { }

            while (!_watchCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2000, _watchCts.Token);
                    if (_compileLock.CurrentCount == 0) continue;

                    string curSig = ProtonRunner.GetLauncherProtonConfigSignature();
                    if (lastSig == null) { lastSig = curSig; continue; }
                    if (!string.Equals(lastSig, curSig, StringComparison.Ordinal))
                    {
                        lastSig = curSig;
                        await RefreshStateAsync();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                string? dismissed = SettingsManager.Load().DismissedUpdateTag;
                var upd = await UpdateChecker.CheckForUpdateAsync(dismissedTag: dismissed);
                if (upd != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        _updateInfo = upd;
                        OnPropertyChanged(nameof(UpdateBannerText));
                        HasUpdateBanner = true;
                    });
                }
            }
            catch { }
        });
    }

    public async Task RefreshStateAsync(bool synchronousArtwork = false)
    {
        if (!await _stateLock.WaitAsync(0))
        {
            await _stateLock.WaitAsync();
            _stateLock.Release();
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(() => IsScanning = true);

            var (backend, driver, games, totalGpuCacheBytes, settings, crash) = await Task.Run(async () =>
            {
                var b = _driverBackend ?? await DriverDetector.DetectActiveBackendAsync();
                var d = await b.GetDriverInfoAsync();
                var g = await _gameManager.ScanAllGamesAsync(b, preloadedDriverInfo: d);
                long totBytes = ProtonRunner.ComputeTotalGpuCacheBytes(d, g);
                var s = SettingsManager.Load();
                var c = CrashLogger.GetStatus();
                return (b, d, g, totBytes, s, c);
            });

            _driverBackend = backend;
            CrashLogger.SetActiveDriverSummary($"{driver.DeviceName} • {driver.DriverName} (v{driver.DriverVersion})");

            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplySnapshotOnUiThread(driver, games, totalGpuCacheBytes, settings, crash, synchronousArtwork);
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                    ApplySnapshotOnUiThread(driver, games, totalGpuCacheBytes, settings, crash, synchronousArtwork));
            }
        }
        catch (Exception ex)
        {
            CrashLogger.LogException(ex, "WorkbenchViewModel.RefreshStateAsync");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsScanning = false);
            _stateLock.Release();
        }
    }

    private void ApplySnapshotOnUiThread(
        DriverInfo driver,
        IReadOnlyList<GameInfo> games,
        long totalGpuCacheBytes,
        AppSettings settings,
        CrashLogStatus crash,
        bool synchronousArtwork)
    {
        _driverInfo = driver;
        _cachedTotalGpuCacheBytes = totalGpuCacheBytes;
        _lastKnownGames = games;
        _settings = settings;
        _crashStatus = crash;

        int cap = settings.EffectiveMaxCacheSizeGb;
        _isCustomMaxCache = cap is not (10 or 25 or 50 or 100);
        _customMaxCacheText = cap.ToString();

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in games)
        {
            seenIds.Add(g.Id);
            if (_rowsById.TryGetValue(g.Id, out var existing))
            {
                existing.UpdateFromModel(g, synchronousArtwork);
                existing.IsBlockedByReboot = driver.RebootRequired;
            }
            else
            {
                var row = new GameRowViewModel(g, synchronousArtwork)
                {
                    IsBlockedByReboot = driver.RebootRequired
                };
                _rowsById[g.Id] = row;
            }
        }

        var staleIds = _rowsById.Keys.Where(id => !seenIds.Contains(id)).ToList();
        foreach (string id in staleIds)
            _rowsById.Remove(id);

        RebuildFilteredRows();

        OnPropertyChanged(nameof(GpuDeviceText));
        OnPropertyChanged(nameof(GpuDriverText));
        OnPropertyChanged(nameof(GpuFullTooltip));
        OnPropertyChanged(nameof(TotalCacheText));
        OnPropertyChanged(nameof(HeaderStatusDotBrush));
        OnPropertyChanged(nameof(HasRebootBanner));
        OnPropertyChanged(nameof(RebootBannerText));
        OnPropertyChanged(nameof(DriverStaleTotalCount));
        OnPropertyChanged(nameof(DriverStaleActionableCount));
        OnPropertyChanged(nameof(HasDriverUpdateBanner));
        OnPropertyChanged(nameof(DriverUpdateBadgeText));
        OnPropertyChanged(nameof(DriverUpdateBannerText));
        OnPropertyChanged(nameof(DriverUpdateActionLabel));
        OnPropertyChanged(nameof(ActionableCompileCount));
        OnPropertyChanged(nameof(CompileAllButtonLabel));
        OnPropertyChanged(nameof(CountAll));
        OnPropertyChanged(nameof(CountSteam));
        OnPropertyChanged(nameof(CountHeroic));
        OnPropertyChanged(nameof(CountLutris));
        OnPropertyChanged(nameof(CountNeedsAction));
        OnPropertyChanged(nameof(IdleFooterLeft));
        OnPropertyChanged(nameof(IdleFooterRight));
        OnPropertyChanged(nameof(AutoRecordAllGames));
        OnPropertyChanged(nameof(AutoRecordSwitchText));
        OnPropertyChanged(nameof(AutoRecordSwitchFg));
        OnPropertyChanged(nameof(AutoRecordLedBrush));
        OnPropertyChanged(nameof(AutoCompileOnExit));
        OnPropertyChanged(nameof(AutoCompileSwitchText));
        OnPropertyChanged(nameof(AutoCompileSwitchFg));
        OnPropertyChanged(nameof(AutoCompileLedBrush));
        OnPropertyChanged(nameof(CrashStatusSummary));
        OnPropertyChanged(nameof(CrashStatusBrush));
        OnPropertyChanged(nameof(CanCopyCrashLog));
        NotifyCachePresetProperties();
        CompileAllCommand.NotifyCanExecuteChanged();
        RecompileDriverStaleCommand.NotifyCanExecuteChanged();

        if (!synchronousArtwork && !_welcomeAutoShown && !settings.HasSeenWelcome)
        {
            _welcomeAutoShown = true;
            ActiveModal = ModalKind.Guide;
        }
    }

    private void RebuildFilteredRows()
    {
        string? prevSelectedId = _selectedGame?.Id;
        string q = _searchQuery.Trim().ToLowerInvariant();

        var matching = _rowsById.Values
            .Where(r =>
            {
                if (_launcherFilter == "steam" && r.Source != GameSource.Steam) return false;
                if (_launcherFilter == "heroic" && r.Source != GameSource.Heroic) return false;
                if (_launcherFilter == "lutris" && r.Source != GameSource.Lutris) return false;
                if (_needsActionOnly && !r.NeedsAction) return false;

                if (q.Length > 0)
                {
                    bool hit = r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               r.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               r.EngineFull.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               r.EngineShort.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               r.SourceFull.Contains(q, StringComparison.OrdinalIgnoreCase);
                    if (!hit) return false;
                }
                return true;
            })
            .OrderBy(r => r.SortPriority)
            .ThenByDescending(r => r.Model.RecordedPsos)
            .ThenByDescending(r => r.Model.CacheSizeBytes)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FilteredGames.Clear();
        foreach (var row in matching)
            FilteredGames.Add(row);

        if (prevSelectedId != null)
        {
            var keep = FilteredGames.FirstOrDefault(r => r.Id == prevSelectedId);
            SelectedGame = keep ?? FilteredGames.FirstOrDefault();
        }
        else if (_selectedGame == null || !FilteredGames.Contains(_selectedGame))
        {
            SelectedGame = FilteredGames.FirstOrDefault();
        }

        OnPropertyChanged(nameof(ShowEmptyLibrary));
        OnPropertyChanged(nameof(ShowEmptyFilterMatch));
        OnPropertyChanged(nameof(CountNeedsAction));
        OnPropertyChanged(nameof(IdleFooterLeft));
    }

    public void SelectAdjacentRow(int delta)
    {
        if (FilteredGames.Count == 0) return;
        if (_selectedGame == null)
        {
            SelectedGame = FilteredGames[0];
            return;
        }
        int idx = FilteredGames.IndexOf(_selectedGame);
        int next = Math.Clamp(idx + delta, 0, FilteredGames.Count - 1);
        SelectedGame = FilteredGames[next];
    }

    public void SelectGameById(string gameId, bool syncHero = false)
    {
        var match = FilteredGames.FirstOrDefault(g => g.Id == gameId || g.RawId == gameId);
        if (match != null)
        {
            SelectedGame = match;
            if (syncHero)
                match.EnsureHeroLoaded(synchronous: true);
        }
    }

    public void SimulateCompileDockForPreview(string gameId, string gameTitle, string phase, int processed, int total, double psoPerSec, string eta)
    {
        double pct = total > 0 ? (double)processed / total * 100.0 : 0;
        if (_rowsById.TryGetValue(gameId, out var row))
        {
            row.SetCompileState(true, pct, phase);
        }
        RebuildFilteredRows();

        IsDockActive = true;
        IsDockCompiling = true;
        DockStatusBadge = "COMPILING";
        DockStatusFg = ThemePalette.ActiveCyanFg;
        DockStatusBg = ThemePalette.ActiveCyanBg;
        DockStatusBorder = ThemePalette.ActiveCyanBorder;
        DockBarBrush = ThemePalette.ActiveCyanFg;
        DockGameTitle = gameTitle;
        DockPhaseText = phase;
        DockCountsText = $"{processed:N0} / {total:N0}";
        DockRateText = $"{psoPerSec:0} PSO/s";
        DockEtaText = $"ETA {eta}";
        DockPercentText = $"{pct:0.0}%";
        DockFraction = Math.Clamp(pct / 100.0, 0, 1);
        OnPropertyChanged(nameof(HasDockRate));
        OnPropertyChanged(nameof(HasDockEta));
    }

    public void SimulateD1StateForPreview(bool rebootRequired)
    {
        if (_driverInfo == null) return;

        IsDockActive = false;
        IsDockCompiling = false;
        foreach (var row in _rowsById.Values)
            row.SetCompileState(false, 0, string.Empty);

        DriverInfo simulatedDriver;
        IReadOnlyList<GameInfo> simulatedGames = _lastKnownGames;

        if (rebootRequired)
        {
            simulatedDriver = _driverInfo with
            {
                Status = DriverCacheStatus.RebootRequired,
                RebootRequired = true,
                RebootReason = $"NVIDIA driver updated (620.70.06 -> {_driverInfo.DriverVersion}) — reboot Linux before compiling shaders so the loaded kernel module matches userspace.",
                KernelDriverVersion = "620.70.06",
                UserspaceDriverVersion = _driverInfo.DriverVersion
            };
        }
        else
        {
            simulatedDriver = _driverInfo with
            {
                Status = DriverCacheStatus.Healthy,
                RebootRequired = false,
                RebootReason = null,
                KernelDriverVersion = _driverInfo.DriverVersion,
                UserspaceDriverVersion = _driverInfo.DriverVersion
            };

            if (!simulatedGames.Any(g => g.State == CacheState.Outdated && DriverFingerprint.IsDriverOrGpuStaleReason(g.StaleReason)) && simulatedGames.Count > 0)
            {
                simulatedGames = simulatedGames
                    .Select((g, idx) => idx < 2
                        ? g with { State = CacheState.Outdated, StaleReason = "driver updated", CompiledDriverVersion = "620.70.06" }
                        : g)
                    .ToList();
            }
        }

        _dismissedDriverBannerStamp = null;
        ApplySnapshotOnUiThread(simulatedDriver, simulatedGames, _cachedTotalGpuCacheBytes, _settings, _crashStatus, synchronousArtwork: true);
    }

    public async Task SimulateCleanupPreviewAsync(bool openCleanupModal)
    {
        var plan = await GameDataCleaner.ScanOrphanedGamesAsync(_lastKnownGames, includeCompatData: false);
        if (plan.Count == 0)
        {
            var sampleEntries = new List<OrphanedGameEntry>
            {
                new("3734220", "GunsOfEschaton", "Steam", 2_950_000_000L, 94_200_000L, 84_000_000L, 0L, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<(string, string)>(), true),
                new("ea5f9a88243c48908d0205c245fddea0", "Borderlands 4", "Heroic", 0L, 35_000_000L, 240_000_000L, 0L, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<(string, string)>(), true)
            };
            plan = new OrphanedCleanupPlan(sampleEntries, false);
        }

        ApplyCleanupPlanOnUiThread(plan);
        ActiveModal = openCleanupModal ? ModalKind.Cleanup : ModalKind.Settings;
    }

    public void SimulateStoppedPartialForPreview()
    {
        ActiveModal = ModalKind.None;
        IsDockActive = false;
        IsDockCompiling = false;
        var target = _lastKnownGames.FirstOrDefault();
        if (target == null || _driverInfo == null) return;

        var updated = _lastKnownGames
            .Select(g => g.Id == target.Id
                ? g with
                {
                    State = CacheState.NeedsCompilation,
                    IsStoppedPartial = true,
                    CompiledShadersCount = 120_000,
                    PlannedShadersCount = 325_088,
                    TotalShadersEstimated = 325_088,
                    CacheSizeBytes = 1_150_000_000L,
                    CachedFilesCount = 4,
                    CompileNote = "Stopped (partial — 120,000 of 325,088 pipelines compiled). Click Resume Compile to continue from where you stopped."
                }
                : g)
            .ToList();

        ApplySnapshotOnUiThread(_driverInfo, updated, _cachedTotalGpuCacheBytes, _settings, _crashStatus, synchronousArtwork: true);
        SelectGameById(target.Id, syncHero: true);
    }

    public void RequestStopCompileAndCloseWindow(Action proceedCloseOnUiThread)
    {
        if (!_isDockCompiling)
        {
            proceedCloseOnUiThread();
            return;
        }

        string progressLabel = string.IsNullOrEmpty(_dockCountsText)
            ? _dockPercentText
            : $"{_dockCountsText}, {_dockPercentText}";

        ShowConfirm(
            title: "COMPILATION IN PROGRESS",
            body: $"Shaderless is currently compiling shaders for \"{_dockGameTitle}\" ({progressLabel}).\n\nStop compilation cleanly, save completed shader batches, and exit Shaderless?",
            actionLabel: "STOP COMPILE & EXIT",
            destructive: true,
            callback: async () =>
            {
                try { _activeCompileCts?.Cancel(); } catch { }
                DockPhaseText = "Stopping warmer and packing completed shaders…";

                var pending = _activeCompileTask;
                if (pending != null)
                {
                    try { await Task.WhenAny(pending, Task.Delay(15_000)); } catch { }
                }

                Dispose();
                Dispatcher.UIThread.Post(proceedCloseOnUiThread);
            });
    }

    private async Task ExecutePrimaryForSelectedAsync()
    {
        if (_selectedGame == null) return;
        var row = _selectedGame;
        if (row.NeedsRecordFirst)
        {
            if (row.AntiCheatBlocksRecord) return;
            if (row.IsRecorderArmed)
                await LaunchGameAsync(row.Id);
            else
                await ToggleRecorderAsync(row.Id);
            return;
        }

        await StartSingleCompileAsync(row.Id, recordedOnly: false);
    }

    private async Task StartSingleCompileAsync(string gameId, bool recordedOnly)
    {
        if (HasRebootBanner)
        {
            ShowAlert("REBOOT REQUIRED BEFORE COMPILING", RebootBannerText);
            return;
        }

        if (_driverBackend == null)
            _driverBackend = await DriverDetector.DetectActiveBackendAsync();

        var existing = _lastKnownGames.FirstOrDefault(g => g.Id == gameId);
        GameInfo? target;
        if (existing != null)
        {
            target = await Task.Run(() => _gameManager.RefreshSingleGameRecorderState(existing, _driverBackend.Vendor));
            _lastKnownGames = _lastKnownGames.Select(g => g.Id == target.Id ? target : g).ToList();
        }
        else
        {
            await RefreshStateAsync();
            target = _lastKnownGames.FirstOrDefault(g => g.Id == gameId);
        }

        if (target == null) return;
        if (target.IsRunning)
        {
            ShowAlert("GAME CURRENTLY RUNNING", $"Close \"{target.Name}\" before compiling shaders so the GPU driver cache is not open in Proton.");
            return;
        }

        // If we already know from a previous plan.bin that this unrecorded game has > 250k static archive pipelines, confirm upfront
        bool alreadyConfirmedHuge = false;
        if (!recordedOnly &&
            target.PlannedShadersCount > ShaderCompilerCoordinator.HugeFileOnlyPlanThreshold &&
            target.RecordedPsos == 0 &&
            target.CompiledShadersCount == 0 &&
            !target.IsStoppedPartial &&
            RecorderManager.DetectAntiCheat(target) == Shaderless.Engine.AntiCheat.None)
        {
            var estDuration = TimeSpan.FromSeconds(Math.Max(60, target.PlannedShadersCount / 125.0));
            long estBytes = (long)target.PlannedShadersCount * 9_500L;
            var preInfo = new ShaderCompilerCoordinator.HugePlanWarningInfo(target.Id, target.Name, target.PlannedShadersCount, estDuration, estBytes);
            bool ok = await PromptHugePlanConfirmationAsync(preInfo, CancellationToken.None);
            if (!ok) return;
            alreadyConfirmedHuge = true;
        }

        await RunGameCompilationCoreAsync(
            target,
            CancellationToken.None,
            recordedOnly,
            waitForGameExit: false,
            promptOnHugeFileOnlyPlan: !recordedOnly && !alreadyConfirmedHuge);
    }

    private async Task CompileAllEligibleAsync()
    {
        await RefreshStateAsync();
        if (HasRebootBanner)
        {
            ShowAlert("REBOOT REQUIRED BEFORE COMPILING", RebootBannerText);
            return;
        }

        var queue = _lastKnownGames
            .Where(g => (g.State != CacheState.Cached || g.IsStoppedPartial || g.NewRecordedPsos > 0) && !g.NeedsRecordingFirst && !g.IsRunning)
            .ToList();

        foreach (var game in queue)
        {
            await RunGameCompilationCoreAsync(game, CancellationToken.None, recordedOnly: false);
            if (_dockStatusBadge == "STOPPED")
                break;
        }
    }

    private async Task CompileDriverStaleGamesAsync()
    {
        await RefreshStateAsync();
        if (HasRebootBanner)
        {
            ShowAlert("REBOOT REQUIRED BEFORE COMPILING", RebootBannerText);
            return;
        }

        var queue = _lastKnownGames
            .Where(g => g.State == CacheState.Outdated && DriverFingerprint.IsDriverOrGpuStaleReason(g.StaleReason) && !g.NeedsRecordingFirst && !g.IsRunning)
            .ToList();

        foreach (var game in queue)
        {
            await RunGameCompilationCoreAsync(game, CancellationToken.None, recordedOnly: false);
            if (_dockStatusBadge == "STOPPED")
                break;
        }
    }

    private async Task<bool> PromptHugePlanConfirmationAsync(ShaderCompilerCoordinator.HugePlanWarningInfo info, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetResult(false));

        string durationText = info.EstimatedDuration.TotalHours >= 1
            ? $"~{(int)info.EstimatedDuration.TotalHours}h {info.EstimatedDuration.Minutes}m"
            : $"~{Math.Max(1, (int)Math.Round(info.EstimatedDuration.TotalMinutes))} min";

        Dispatcher.UIThread.Post(() =>
        {
            ShowConfirm(
                title: $"LARGE FILE-ONLY PLAN — {info.PlannedPipelines:N0} PIPELINES",
                body: $"\"{info.GameName}\" has {info.PlannedPipelines:N0} static shader pipelines in its archives (no gameplay recording yet).\n\n" +
                      $"• Estimated compile time: {durationText}\n" +
                      $"• Estimated disk cache:   ~{GameRowViewModel.FormatBytes(info.EstimatedDiskBytes)}\n\n" +
                      $"Tip: Cancel, click Arm Recorder, and play ~5–10 minutes first to compile only the exact pipelines the game uses — or continue to pre-compile all {info.PlannedPipelines:N0} archive pipelines now.",
                actionLabel: $"COMPILE ALL ({info.PlannedPipelines:N0})",
                destructive: false,
                callback: () =>
                {
                    tcs.TrySetResult(true);
                    return Task.CompletedTask;
                },
                onCancel: () => tcs.TrySetResult(false));
        });

        return await tcs.Task;
    }

    private Task RunGameCompilationCoreAsync(
        GameInfo game,
        CancellationToken ct,
        bool recordedOnly,
        bool waitForGameExit = false,
        bool promptOnHugeFileOnlyPlan = false)
    {
        var task = RunGameCompilationCoreInternalAsync(game, ct, recordedOnly, waitForGameExit, promptOnHugeFileOnlyPlan);
        _activeCompileTask = task;
        return task;
    }

    private async Task RunGameCompilationCoreInternalAsync(
        GameInfo game,
        CancellationToken ct,
        bool recordedOnly,
        bool waitForGameExit,
        bool promptOnHugeFileOnlyPlan)
    {
        if (!await _compileLock.WaitAsync(0, ct))
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeCompileCts = linkedCts;
        var runCt = linkedCts.Token;

        _activeCompilingGameId = game.Id;
        _rateSampleTick = 0;
        _rateSampleProcessed = 0;
        _smoothedPsoPerSec = 0;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_rowsById.TryGetValue(game.Id, out var row))
                row.SetCompileState(true, 0, "Preparing…");

            IsDockActive = true;
            IsDockCompiling = true;
            DockStatusBadge = "COMPILING";
            DockStatusFg = ThemePalette.ActiveCyanFg;
            DockStatusBg = ThemePalette.ActiveCyanBg;
            DockStatusBorder = ThemePalette.ActiveCyanBorder;
            DockBarBrush = ThemePalette.ActiveCyanFg;
            DockGameTitle = game.Name;
            DockPhaseText = "Initializing compiler pipeline…";
            DockCountsText = string.Empty;
            DockRateText = string.Empty;
            DockEtaText = string.Empty;
            DockPercentText = "0.0%";
            DockFraction = 0;
            OnPropertyChanged(nameof(HasDockRate));
            OnPropertyChanged(nameof(HasDockEta));
            RebuildFilteredRows();
        });

        bool cancelledAtHugePrompt = false;
        Func<ShaderCompilerCoordinator.HugePlanWarningInfo, CancellationToken, Task<bool>>? hugePlanConfirm = promptOnHugeFileOnlyPlan
            ? async (info, token) =>
            {
                bool ok = await PromptHugePlanConfirmationAsync(info, token);
                if (!ok) cancelledAtHugePrompt = true;
                return ok;
            }
            : null;

        try
        {
            _driverBackend ??= await DriverDetector.DetectActiveBackendAsync(runCt);
            var coordinator = new ShaderCompilerCoordinator(_gameManager, _driverBackend);
            long lastUiTick = 0;

            await Task.Run(async () =>
            {
                await foreach (var p in coordinator.CompileGameShadersAsync(
                    game,
                    runCt,
                    recordedOnly,
                    waitForGameExit: waitForGameExit,
                    confirmHugeFileOnlyPlanAsync: hugePlanConfirm))
                {
                    long now = Environment.TickCount64;
                    bool terminal = p.IsComplete || p.Failed;
                    if (!terminal && p.ProcessedShaders > 0 && (now - lastUiTick) < 50)
                        continue;

                    lastUiTick = now;
                    Dispatcher.UIThread.Post(() => ApplyCompileProgressOnUiThread(p));
                }
            }, CancellationToken.None);

            await RefreshStateAsync();
        }
        catch (OperationCanceledException)
        {
            await RefreshStateAsync();
            var refreshed = _lastKnownGames.FirstOrDefault(g => g.Id == game.Id);
            string stopText = cancelledAtHugePrompt
                ? "Cancelled large file-only plan — Arm Recorder to capture exact gameplay pipelines first, or click Compile again."
                : (refreshed is { IsStoppedPartial: true }
                    ? $"Stopped (partial — {refreshed.CompiledShadersCount:N0} of {Math.Max(refreshed.PlannedShadersCount, refreshed.TotalShadersEstimated):N0} compiled, cache saved). Click Resume Compile to continue."
                    : "Compilation stopped by user.");

            Dispatcher.UIThread.Post(() =>
            {
                IsDockCompiling = false;
                DockStatusBadge = cancelledAtHugePrompt ? "CANCELLED" : "STOPPED";
                DockStatusFg = ThemePalette.AmberFg;
                DockStatusBg = ThemePalette.AmberBg;
                DockStatusBorder = ThemePalette.AmberBorder;
                DockBarBrush = ThemePalette.AmberFg;
                DockPhaseText = stopText;
                DockRateText = string.Empty;
                DockEtaText = string.Empty;
                OnPropertyChanged(nameof(HasDockRate));
                OnPropertyChanged(nameof(HasDockEta));
            });
        }
        catch (Exception ex)
        {
            CrashLogger.LogException(ex, $"CompileGame ({game.Name} [{game.Id}])");
            Dispatcher.UIThread.Post(() =>
            {
                IsDockCompiling = false;
                DockStatusBadge = "FAILED";
                DockStatusFg = ThemePalette.RecordRedFg;
                DockStatusBg = ThemePalette.RecordRedBg;
                DockStatusBorder = ThemePalette.RecordRedBorder;
                DockBarBrush = ThemePalette.RecordRedFg;
                DockPhaseText = $"Error: {ex.Message} (saved to crash.log)";
            });
        }
        finally
        {
            string finishedId = game.Id;
            _activeCompileCts = null;
            _activeCompileTask = null;
            _activeCompilingGameId = null;
            _compileLock.Release();
            Dispatcher.UIThread.Post(() =>
            {
                if (_rowsById.TryGetValue(finishedId, out var row))
                    row.SetCompileState(false);
                IsDockCompiling = false;
                RebuildFilteredRows();
            });
        }
    }

    private void ApplyCompileProgressOnUiThread(CompilationProgress p)
    {
        if (_rowsById.TryGetValue(p.GameId, out var row))
        {
            row.SetCompileState(!p.IsComplete, p.Percentage, p.CurrentAction);
        }

        DockGameTitle = p.GameName;
        DockPhaseText = p.CurrentAction ?? string.Empty;
        DockCountsText = p.TotalShaders > 0 ? $"{p.ProcessedShaders:N0} / {p.TotalShaders:N0}" : string.Empty;
        DockPercentText = $"{p.Percentage:0.0}%";
        DockFraction = Math.Clamp(p.Percentage / 100.0, 0.0, 1.0);

        if (!p.IsComplete && p.ProcessedShaders > 0 && p.TotalShaders > 0)
        {
            long now = Environment.TickCount64;
            if (_rateSampleTick == 0 || p.ProcessedShaders < _rateSampleProcessed)
            {
                _rateSampleTick = now;
                _rateSampleProcessed = p.ProcessedShaders;
            }
            else
            {
                long elapsedMs = now - _rateSampleTick;
                int delta = p.ProcessedShaders - _rateSampleProcessed;
                if (elapsedMs >= 450 && delta > 0)
                {
                    double instRate = delta / (elapsedMs / 1000.0);
                    _smoothedPsoPerSec = _smoothedPsoPerSec <= 0.1
                        ? instRate
                        : (_smoothedPsoPerSec * 0.65) + (instRate * 0.35);
                    _rateSampleTick = now;
                    _rateSampleProcessed = p.ProcessedShaders;
                }
            }

            if (_smoothedPsoPerSec >= 0.5)
            {
                DockRateText = $"{_smoothedPsoPerSec:0} PSO/s";
                int remaining = Math.Max(0, p.TotalShaders - p.ProcessedShaders);
                int etaSec = (int)Math.Ceiling(remaining / _smoothedPsoPerSec);
                TimeSpan ts = TimeSpan.FromSeconds(Math.Min(etaSec, 359_999));
                DockEtaText = ts.TotalHours >= 1
                    ? $"ETA {(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"ETA {ts.Minutes:D2}:{ts.Seconds:D2}";
            }
        }
        else if (p.IsComplete)
        {
            IsDockCompiling = false;
            DockRateText = string.Empty;
            DockEtaText = string.Empty;
            if (p.Failed)
            {
                DockStatusBadge = "FAILED";
                DockStatusFg = ThemePalette.RecordRedFg;
                DockStatusBg = ThemePalette.RecordRedBg;
                DockStatusBorder = ThemePalette.RecordRedBorder;
                DockBarBrush = ThemePalette.RecordRedFg;
            }
            else if (p.CacheVerified == false)
            {
                DockStatusBadge = "UNVERIFIED";
                DockStatusFg = ThemePalette.AmberFg;
                DockStatusBg = ThemePalette.AmberBg;
                DockStatusBorder = ThemePalette.AmberBorder;
                DockBarBrush = ThemePalette.AmberFg;
            }
            else
            {
                DockStatusBadge = "COMPLETED";
                DockStatusFg = ThemePalette.EmeraldFg;
                DockStatusBg = ThemePalette.EmeraldBg;
                DockStatusBorder = ThemePalette.EmeraldBorder;
                DockBarBrush = ThemePalette.EmeraldFg;
                DockFraction = 1.0;
                DockPercentText = "100%";
            }
        }

        OnPropertyChanged(nameof(HasDockRate));
        OnPropertyChanged(nameof(HasDockEta));
    }

    private async Task LaunchGameAsync(string gameId)
    {
        if (!_rowsById.TryGetValue(gameId, out var row)) return;
        row.IsLaunching = true;

        var freshGame = await Task.Run(() => row.Model with { IsRunning = ProtonRunner.IsGameRunning(row.Model) });
        bool isCompilingThis = string.Equals(_activeCompilingGameId, freshGame.Id, StringComparison.Ordinal);
        var res = await Task.Run(() => GameLauncher.Launch(freshGame, isCompiling: isCompilingThis));

        if (!res.Ok)
        {
            row.IsLaunching = false;
            ShowAlert("UNABLE TO LAUNCH GAME", res.Message);
            if (freshGame.IsRunning)
                await RefreshStateAsync();
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(8000);
            Dispatcher.UIThread.Post(() => row.IsLaunching = false);
        });
    }

    private async Task ToggleRecorderAsync(string gameId)
    {
        if (!_rowsById.TryGetValue(gameId, out var row)) return;
        row.RecorderBusy = true;
        try
        {
            _driverBackend ??= await DriverDetector.DetectActiveBackendAsync();
            var (updatedGame, error) = await Task.Run(() =>
            {
                string? err = null;
                try
                {
                    if (RecorderManager.IsInstalled(row.Model))
                    {
                        RecorderManager.Uninstall(row.Model);
                        SettingsManager.SetGameAutoRecordOptOut(row.Id, optOut: true);
                    }
                    else
                    {
                        RecorderManager.Install(row.Model);
                        SettingsManager.SetGameAutoRecordOptOut(row.Id, optOut: false);
                    }
                }
                catch (Exception ex) { err = ex.Message; }

                var refreshed = _gameManager.RefreshSingleGameRecorderState(row.Model, _driverBackend.Vendor);
                return (refreshed, err);
            });

            _lastKnownGames = _lastKnownGames.Select(g => g.Id == updatedGame.Id ? updatedGame : g).ToList();
            row.UpdateFromModel(updatedGame);
            RebuildFilteredRows();

            if (error != null)
                ShowAlert("RECORDER ERROR", error);
        }
        finally
        {
            row.RecorderBusy = false;
        }
    }

    private async Task ClearSingleGameCacheAsync(string gameId)
    {
        if (!_rowsById.TryGetValue(gameId, out var row)) return;
        _driverBackend ??= await DriverDetector.DetectActiveBackendAsync();
        await Task.Run(async () =>
        {
            await _driverBackend.ClearGameCacheAsync(row.Id, row.Source, row.Model.PrefixPath, installPath: row.Model.InstallPath);
            ProtonRunner.RemoveGameWorkingDirVkd3dCaches(row.Model);
        });
        await RefreshStateAsync();
    }

    private async Task PromptResetSingleGameAsync(string gameId)
    {
        if (!_rowsById.TryGetValue(gameId, out var row)) return;
        _driverBackend ??= await DriverDetector.DetectActiveBackendAsync();

        var inspection = await GameDataCleaner.InspectResetGameAsync(row.Model, _driverBackend);
        if (!inspection.HasAnythingToReset)
        {
            ShowAlert(
                "NOTHING TO RESET",
                $"No compiled shader cache, gameplay recordings, or temporary work files were found on disk for \"{row.Name}\".");
            return;
        }

        string recLabel = inspection.RecordedPsos > 0
            ? $"{GameRowViewModel.FormatBytes(inspection.RecordingBytes)} ({inspection.RecordedPsos:N0} PSOs)"
            : GameRowViewModel.FormatBytes(inspection.RecordingBytes);

        string body =
            $"Perform a full clean reset for \"{row.Name}\"?\n\n" +
            $"• Compiled shader cache:  {GameRowViewModel.FormatBytes(inspection.CompiledCacheBytes)}\n" +
            $"• Gameplay recording:     {recLabel}\n" +
            $"• Warmed keys & notes:    {GameRowViewModel.FormatBytes(inspection.MetadataBytes)}\n" +
            $"• Working plan & temp:    {GameRowViewModel.FormatBytes(inspection.WorkDirBytes)}\n" +
            $"• Total to remove:        {GameRowViewModel.FormatBytes(inspection.TotalBytes)}\n\n" +
            $"Recorder remains {(inspection.RecorderArmed ? "ARMED" : "OFF")} as currently configured.";

        ShowConfirm(
            title: $"RESET GAME — {row.Name.ToUpperInvariant()}",
            body: body,
            actionLabel: "RESET GAME",
            destructive: true,
            callback: async () =>
            {
                try
                {
                    await GameDataCleaner.ResetGameAsync(row.Model, _driverBackend);
                    await RefreshStateAsync();
                }
                catch (Exception ex)
                {
                    ShowAlert("RESET FAILED", ex.Message);
                }
            });
    }

    private async Task PurgeAllCachesAsync()
    {
        _driverBackend ??= await DriverDetector.DetectActiveBackendAsync();
        var gamesSnapshot = _lastKnownGames.ToList();
        await Task.Run(async () =>
        {
            foreach (var g in gamesSnapshot)
            {
                if (g.Source != GameSource.Steam)
                {
                    try { await _driverBackend.ClearGameCacheAsync(g.Id, g.Source, g.PrefixPath, installPath: g.InstallPath); } catch { }
                }
                ProtonRunner.RemoveGameWorkingDirVkd3dCaches(g);
            }
            await _driverBackend.ClearAllCachesAsync();
        });
        IsDockActive = false;
        await RefreshStateAsync();
    }

    private void ResetAllFilters()
    {
        _launcherFilter = "all";
        _needsActionOnly = false;
        _searchQuery = string.Empty;
        NotifyFilterTabs();
        OnPropertyChanged(nameof(NeedsActionOnly));
        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(HasActiveFilter));
        RebuildFilteredRows();
    }

    private void OpenSettingsModal()
    {
        _crashStatus = CrashLogger.GetStatus();
        OnPropertyChanged(nameof(CrashStatusSummary));
        OnPropertyChanged(nameof(CrashStatusBrush));
        OnPropertyChanged(nameof(CanCopyCrashLog));
        ActiveModal = ModalKind.Settings;
        _ = RefreshOrphanedCleanupScanAsync();
    }

    private async Task OpenCleanupModalAsync()
    {
        ActiveModal = ModalKind.Cleanup;
        await RefreshOrphanedCleanupScanAsync();
    }

    private async Task RefreshOrphanedCleanupScanAsync()
    {
        if (_isCleanupScanning) return;
        IsCleanupScanning = true;
        try
        {
            var gamesSnapshot = _lastKnownGames.ToList();
            bool includeCompat = _includeOrphanedCompatData;
            var plan = await GameDataCleaner.ScanOrphanedGamesAsync(gamesSnapshot, includeCompatData: includeCompat);
            Dispatcher.UIThread.Post(() => ApplyCleanupPlanOnUiThread(plan));
        }
        catch (Exception ex)
        {
            CrashLogger.LogException(ex, "WorkbenchViewModel.RefreshOrphanedCleanupScanAsync");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsCleanupScanning = false);
        }
    }

    private void ApplyCleanupPlanOnUiThread(OrphanedCleanupPlan plan)
    {
        _lastCleanupPlan = plan;
        OrphanedCleanupItems.Clear();

        foreach (var e in plan.Entries)
        {
            var parts = new List<string>();
            if (e.ShaderCacheBytes > 0) parts.Add($"{GameRowViewModel.FormatBytes(e.ShaderCacheBytes)} shader cache");
            if (e.GameFolderResidueBytes > 0) parts.Add($"{GameRowViewModel.FormatBytes(e.GameFolderResidueBytes)} game folder proxy/cache");
            if (e.ShaderlessDataBytes > 0) parts.Add($"{GameRowViewModel.FormatBytes(e.ShaderlessDataBytes)} Shaderless data");
            if (plan.IncludeCompatData && e.CompatDataBytes > 0) parts.Add($"{GameRowViewModel.FormatBytes(e.CompatDataBytes)} compatdata");
            if (parts.Count == 0 && e.HasStateEntries) parts.Add("stale state metadata entry");

            string rawShort = e.GameId.StartsWith("common:", StringComparison.Ordinal)
                ? "common"
                : (e.GameId.Length > 14 ? $"{e.GameId[..10]}…" : e.GameId);

            OrphanedCleanupItems.Add(new OrphanedCleanupItemViewModel
            {
                GameId = e.GameId,
                DisplayName = e.DisplayName,
                SourceBadge = $"{e.SourceLabel.ToUpperInvariant()} · {rawShort}",
                SizeText = GameRowViewModel.FormatBytes(e.TotalBytes(plan.IncludeCompatData)),
                BreakdownText = string.Join("  ·  ", parts)
            });
        }

        NotifyCleanupProperties();
    }

    private async Task ExecuteOrphanedCleanupAsync()
    {
        if (_lastCleanupPlan == null || _lastCleanupPlan.Count == 0 || _isCleanupRunning)
            return;

        IsCleanupRunning = true;
        try
        {
            var plan = _lastCleanupPlan;
            bool includeCompat = _includeOrphanedCompatData;
            var (cleaned, freed) = await GameDataCleaner.CleanOrphanedGamesAsync(plan, includeCompatData: includeCompat);
            await RefreshStateAsync();
            await RefreshOrphanedCleanupScanAsync();
            ActiveModal = ModalKind.Settings;

            ShowAlert(
                "UNINSTALLED DATA CLEANED",
                $"Cleaned {cleaned} uninstalled game {(cleaned == 1 ? "entry" : "entries")} and reclaimed {GameRowViewModel.FormatBytes(freed)} of disk space.");
        }
        catch (Exception ex)
        {
            CrashLogger.LogException(ex, "WorkbenchViewModel.ExecuteOrphanedCleanupAsync");
            ShowAlert("CLEANUP ERROR", ex.Message);
        }
        finally
        {
            IsCleanupRunning = false;
        }
    }

    private void NotifyCleanupProperties()
    {
        OnPropertyChanged(nameof(IncludeCompatSwitchText));
        OnPropertyChanged(nameof(IncludeCompatSwitchFg));
        OnPropertyChanged(nameof(IncludeCompatLedBrush));
        OnPropertyChanged(nameof(HasOrphanedCleanupItems));
        OnPropertyChanged(nameof(CanOpenCleanupModal));
        OnPropertyChanged(nameof(CanExecuteCleanup));
        OnPropertyChanged(nameof(CleanupSettingsSummaryText));
        OnPropertyChanged(nameof(CleanupSettingsSummaryBrush));
        OnPropertyChanged(nameof(CleanupModalHeaderSummary));
        OnPropertyChanged(nameof(CleanupActionButtonLabel));
        OpenCleanupModalCommand.NotifyCanExecuteChanged();
        ExecuteOrphanedCleanupCommand.NotifyCanExecuteChanged();
    }

    private async Task OpenDiagnoseModalAsync()
    {
        ActiveModal = ModalKind.Diagnose;
        IsDiagnoseLoading = true;
        DiagnosticSections.Clear();

        try
        {
            _driverBackend ??= await DriverDetector.DetectActiveBackendAsync();
            var report = await Task.Run(() => _gameManager.DiagnoseAsync(_driverBackend));

            DiagDriverSummary = report.ActiveDriverSummary;
            DiagDefaultProton = report.DefaultProtonBinary ?? "Not found";
            DiagDataDir = report.DataDirectory ?? AppPaths.DataDir;
            DiagCrashSummary = report.CrashLogExists
                ? $"{report.CrashLogPath} ({GameRowViewModel.FormatBytes(report.CrashLogSizeBytes)})"
                : "No crashes recorded";
            DiagCrashBrush = report.CrashLogExists ? ThemePalette.AmberFg : ThemePalette.EmeraldFg;

            foreach (var src in report.Sources)
            {
                var lines = new List<DiagLineItem>();
                foreach (var p in src.CheckedPaths)
                {
                    lines.Add(new DiagLineItem
                    {
                        Tag = p.Exists ? "FOUND" : "MISSING",
                        TagBrush = p.Exists ? ThemePalette.EmeraldFg : ThemePalette.InkMuted,
                        Primary = p.Description,
                        Secondary = p.Path
                    });
                }
                foreach (var g in src.DiscoveredGames)
                {
                    lines.Add(new DiagLineItem
                    {
                        Tag = "GAME",
                        TagBrush = ThemePalette.ActiveCyanFg,
                        Primary = $"{g.Name}  ·  {g.Engine}  ·  {GameRowViewModel.FormatBytes(g.CacheSizeBytes)}",
                        Secondary = g.ExecutablePath
                    });
                }
                foreach (var sk in src.SkippedItems)
                {
                    lines.Add(new DiagLineItem
                    {
                        Tag = "SKIPPED",
                        TagBrush = ThemePalette.AmberFg,
                        Primary = $"{sk.NameOrId} — {sk.Reason}",
                        Secondary = sk.Path
                    });
                }

                DiagnosticSections.Add(new DiagSourceSection
                {
                    SourceName = src.Source.ToString().ToUpperInvariant(),
                    SummaryCounts = $"{src.DiscoveredGames.Count} discovered  ·  {src.CheckedPaths.Count} paths  ·  {src.SkippedItems.Count} skipped",
                    ErrorMessage = src.Error,
                    Lines = lines
                });
            }
        }
        finally
        {
            IsDiagnoseLoading = false;
        }
    }

    public void CloseActiveModal()
    {
        if (_activeModal == ModalKind.Guide && !_settings.HasSeenWelcome)
        {
            _settings = _settings with { HasSeenWelcome = true };
            SettingsManager.MarkWelcomeSeen();
        }
        var cancelCb = _pendingConfirmCancelCallback;
        _pendingConfirmCallback = null;
        _pendingConfirmCancelCallback = null;
        ActiveModal = ModalKind.None;
        try { cancelCb?.Invoke(); } catch { }
    }

    private void ApplyCachePreset(int gb)
    {
        _isCustomMaxCache = false;
        _customMaxCacheText = gb.ToString();
        _settings = _settings with { MaxCacheSizeGb = AppSettings.ClampMaxCacheSizeGb(gb) };
        NotifyCachePresetProperties();
        OnPropertyChanged(nameof(CustomMaxCacheText));
        _ = PersistSettingsAsync();
    }

    public void CommitCustomCacheGb()
    {
        int parsed = int.TryParse(_customMaxCacheText, out int v) ? AppSettings.ClampMaxCacheSizeGb(v) : _settings.EffectiveMaxCacheSizeGb;
        _customMaxCacheText = parsed.ToString();
        _isCustomMaxCache = parsed is not (10 or 25 or 50 or 100);
        _settings = _settings with { MaxCacheSizeGb = parsed };
        OnPropertyChanged(nameof(CustomMaxCacheText));
        NotifyCachePresetProperties();
        _ = PersistSettingsAsync();
    }

    private async Task PersistSettingsAsync()
    {
        var snapshot = _settings;
        OnPropertyChanged(nameof(IdleFooterRight));
        await Task.Run(() =>
        {
            SettingsManager.Save(snapshot);
            ProtonRunner.RefreshInstalledProtonShaderCacheSettings(snapshot);
        });
        await RefreshStateAsync();
    }

    private async void CopyCrashLog()
    {
        string? tail = CrashLogger.ReadRecentTail();
        if (!string.IsNullOrEmpty(tail))
        {
            CopyText(tail);
            CrashCopyLabel = "Copied";
            await Task.Delay(1800);
            CrashCopyLabel = "Copy Crash Log";
        }
    }

    private void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        CopyToClipboardRequested?.Invoke(text);

        // Native Linux clipboard fallback (wl-copy / xclip / xsel)
        _ = Task.Run(() =>
        {
            var candidates = new List<(string Exe, string[] Args)>();
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                candidates.Add(("wl-copy", Array.Empty<string>()));
            candidates.Add(("xclip", ["-selection", "clipboard"]));
            candidates.Add(("xsel", ["--clipboard", "--input"]));

            foreach (var (exe, args) in candidates)
            {
                try
                {
                    var psi = new ProcessStartInfo(exe)
                    {
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    foreach (string a in args) psi.ArgumentList.Add(a);
                    using var p = Process.Start(psi);
                    if (p == null) continue;
                    p.StandardInput.Write(text);
                    p.StandardInput.Close();
                    p.WaitForExit(250);
                    return;
                }
                catch { }
            }
        });
    }

    private void ShowConfirm(string title, string body, string actionLabel, bool destructive, Func<Task> callback, Action? onCancel = null)
    {
        ConfirmTitle = title;
        ConfirmBody = body;
        ConfirmActionLabel = actionLabel;
        IsConfirmAlertOnly = false;
        IsConfirmDestructive = destructive;
        _pendingConfirmCallback = callback;
        _pendingConfirmCancelCallback = onCancel;
        ActiveModal = ModalKind.Confirm;
    }

    private void ShowAlert(string title, string body)
    {
        ConfirmTitle = title;
        ConfirmBody = body;
        ConfirmActionLabel = "OK";
        IsConfirmAlertOnly = true;
        IsConfirmDestructive = false;
        _pendingConfirmCallback = null;
        _pendingConfirmCancelCallback = null;
        ActiveModal = ModalKind.Confirm;
    }

    private async Task ExecutePendingConfirmAsync()
    {
        var cb = _pendingConfirmCallback;
        _pendingConfirmCallback = null;
        _pendingConfirmCancelCallback = null;
        ActiveModal = ModalKind.None;
        if (cb != null)
            await cb();
    }

    private static void OpenDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(path);
            Process.Start(psi);
        }
        catch { }
    }

    private static void OpenHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;
        try
        {
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(uri.AbsoluteUri);
            Process.Start(psi);
        }
        catch { }
    }

    private void NotifyFilterTabs()
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterSteam));
        OnPropertyChanged(nameof(IsFilterHeroic));
        OnPropertyChanged(nameof(IsFilterLutris));
        OnPropertyChanged(nameof(HasActiveFilter));
    }

    private void NotifyCachePresetProperties()
    {
        OnPropertyChanged(nameof(IsCachePreset10));
        OnPropertyChanged(nameof(IsCachePreset25));
        OnPropertyChanged(nameof(IsCachePreset50));
        OnPropertyChanged(nameof(IsCachePreset100));
        OnPropertyChanged(nameof(IsCustomMaxCache));
    }

    public void Dispose()
    {
        try { _activeCompileCts?.Cancel(); } catch { }
        _watchCts.Cancel();
        _exitMonitor?.Dispose();
        _watchCts.Dispose();
    }
}
