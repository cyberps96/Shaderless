using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Shaderless.Core.Models;

namespace Shaderless.App.ViewModels;

public sealed class GameRowViewModel : ObservableObject
{
    private GameInfo _model;
    private Bitmap? _thumbnail;
    private Bitmap? _heroImage;
    private bool _isSelected;
    private bool _isLaunching;
    private bool _isCompiling;
    private double _compilePercent;
    private string? _compileActionText;
    private bool _recorderBusy;
    private bool _isBlockedByReboot;

    public GameRowViewModel(GameInfo model, bool loadArtSynchronously = false)
    {
        _model = model;
        if (loadArtSynchronously)
        {
            _thumbnail = ArtworkCache.LoadThumbSync(model.BannerPath ?? model.HeroPath);
            _heroImage = ArtworkCache.LoadHeroSync(model.HeroPath ?? model.BannerPath);
        }
        else
        {
            _thumbnail = ArtworkCache.TryGetCachedThumb(model.BannerPath ?? model.HeroPath);
            if (_thumbnail == null && !string.IsNullOrEmpty(model.BannerPath ?? model.HeroPath))
            {
                _ = LoadThumbnailAsync(model.BannerPath ?? model.HeroPath);
            }
        }
    }

    public GameInfo Model => _model;
    public string Id => _model.Id;
    public string RawId => _model.RawId;
    public string Name => _model.Name;
    public GameSource Source => _model.Source;
    public bool IsFlatpak => _model.IsFlatpak;

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail != null;

    public Bitmap? HeroImage
    {
        get => _heroImage;
        private set
        {
            if (SetProperty(ref _heroImage, value))
                OnPropertyChanged(nameof(HasHeroImage));
        }
    }

    public bool HasHeroImage => _heroImage != null;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(RowBackground));
                OnPropertyChanged(nameof(SelectionBarOpacity));
                if (value)
                {
                    EnsureHeroLoaded();
                }
            }
        }
    }

    public IBrush RowBackground => _isSelected ? ThemePalette.BgSelected : Brushes.Transparent;
    public double SelectionBarOpacity => _isSelected ? 1.0 : 0.0;

    public IBrush SelectionBarBrush
    {
        get
        {
            if (_isCompiling) return ThemePalette.ActiveCyanFg;
            if (_model.IsRunning || IsHealthyCached) return ThemePalette.EmeraldFg;
            if (IsAttentionAmber) return ThemePalette.AmberFg;
            return ThemePalette.TungstenFill;
        }
    }

    public bool IsLaunching
    {
        get => _isLaunching;
        set
        {
            if (SetProperty(ref _isLaunching, value))
                NotifyStateDependentProperties();
        }
    }

    public bool RecorderBusy
    {
        get => _recorderBusy;
        set
        {
            if (SetProperty(ref _recorderBusy, value))
                NotifyStateDependentProperties();
        }
    }

    public bool IsBlockedByReboot
    {
        get => _isBlockedByReboot;
        set
        {
            if (SetProperty(ref _isBlockedByReboot, value))
                NotifyStateDependentProperties();
        }
    }

    public bool IsCompiling => _isCompiling;
    public double CompilePercent => _compilePercent;
    public string? CompileActionText => _compileActionText;

    public void UpdateFromModel(GameInfo updated, bool loadArtSynchronously = false)
    {
        bool bannerChanged = !string.Equals(_model.BannerPath, updated.BannerPath, StringComparison.Ordinal) ||
                             !string.Equals(_model.HeroPath, updated.HeroPath, StringComparison.Ordinal);
        _model = updated;
        if (updated.IsRunning)
            _isLaunching = false;

        if (bannerChanged)
        {
            if (loadArtSynchronously)
            {
                Thumbnail = ArtworkCache.LoadThumbSync(updated.BannerPath ?? updated.HeroPath);
                if (_isSelected)
                    HeroImage = ArtworkCache.LoadHeroSync(updated.HeroPath ?? updated.BannerPath);
            }
            else
            {
                _ = LoadThumbnailAsync(updated.BannerPath ?? updated.HeroPath);
                if (_isSelected)
                    EnsureHeroLoaded();
            }
        }

        NotifyAllProperties();
    }

    public void SetCompileState(bool isCompiling, double percentage = 0, string? action = null)
    {
        _isCompiling = isCompiling;
        _compilePercent = Math.Clamp(percentage, 0, 100);
        _compileActionText = action;
        NotifyStateDependentProperties();
    }

    public void EnsureHeroLoaded(bool synchronous = false)
    {
        string? path = _model.HeroPath ?? _model.BannerPath;
        if (string.IsNullOrEmpty(path) || _heroImage != null)
            return;

        var cached = ArtworkCache.TryGetCachedHero(path);
        if (cached != null)
        {
            HeroImage = cached;
            return;
        }

        if (synchronous)
        {
            HeroImage = ArtworkCache.LoadHeroSync(path);
            return;
        }

        _ = Task.Run(async () =>
        {
            var bmp = await ArtworkCache.LoadHeroAsync(path);
            if (bmp != null)
            {
                Dispatcher.UIThread.Post(() => HeroImage = bmp);
            }
        });
    }

    private async Task LoadThumbnailAsync(string? path)
    {
        var bmp = await ArtworkCache.LoadThumbAsync(path);
        if (bmp != null)
        {
            Dispatcher.UIThread.Post(() => Thumbnail = bmp);
        }
    }

    public string Monogram
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_model.Name))
                return "SL";
            var words = _model.Name
                .Split([' ', ':', '-', '—', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Where(w => char.IsLetterOrDigit(w[0]))
                .ToArray();
            if (words.Length >= 2)
                return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
            return words.Length == 1 && words[0].Length >= 2
                ? words[0][..2].ToUpperInvariant()
                : _model.Name[..1].ToUpperInvariant();
        }
    }

    public string SourceShort => _model.Source switch
    {
        GameSource.Steam => "STEAM",
        GameSource.Heroic => "HEROIC",
        GameSource.Lutris => "LUTRIS",
        GameSource.Bottles => "BOTTLES",
        GameSource.Manual => "MANUAL",
        _ => "LOCAL"
    };

    public string SourceBadgeText => _model.IsFlatpak ? $"{SourceShort} · FP" : SourceShort;
    public string SourceFull => _model.SourceLabel;

    public string EngineShort => _model.Engine switch
    {
        GameEngine.UnrealEngine5 => "UE5",
        GameEngine.UnrealEngine4 => "UE4",
        GameEngine.Unity => "UNITY",
        GameEngine.RedEngine => "REDengine",
        GameEngine.FromSoftware => "FROMSOFT",
        GameEngine.ReEngine => "RE ENGINE",
        GameEngine.Northlight => "NORTHLIGHT",
        GameEngine.DirectX12 => "DX12",
        GameEngine.DirectX11 => "DX11",
        GameEngine.Dagor => "DAGOR",
        _ => "DIRECTX"
    };

    public string EngineFull => _model.Engine switch
    {
        GameEngine.UnrealEngine5 => "Unreal Engine 5",
        GameEngine.UnrealEngine4 => "Unreal Engine 4",
        GameEngine.Unity => "Unity Engine",
        GameEngine.RedEngine => "REDengine 4",
        GameEngine.FromSoftware => "FromSoftware Engine",
        GameEngine.ReEngine => "Capcom RE Engine",
        GameEngine.Northlight => "Remedy Northlight",
        GameEngine.DirectX12 => "DirectX 12",
        GameEngine.DirectX11 => "DirectX 11",
        GameEngine.Dagor => "Dagor Engine",
        _ => "DirectX / Proton"
    };

    public string ShortRawId => _model.RawId.Length > 12 ? $"{_model.RawId[..8]}..." : _model.RawId;
    public string InspectorSubtitle => $"{SourceFull.ToUpperInvariant()}  ·  {EngineFull.ToUpperInvariant()}  ·  ID {ShortRawId}";

    public bool IsCached => _model.State == CacheState.Cached;
    public bool IsStale => _model.State == CacheState.Outdated;
    public bool IsStoppedPartial => _model.IsStoppedPartial;
    public bool NeedsRecordFirst => !IsCached && !IsStale && !IsStoppedPartial && _model.NeedsRecordingFirst;
    public bool AntiCheatBlocksRecord =>
        NeedsRecordFirst &&
        !string.IsNullOrEmpty(_model.ReadinessNote) &&
        _model.ReadinessNote.Contains("blocks", StringComparison.OrdinalIgnoreCase);

    public bool NeedsAction => !IsCached || IsStoppedPartial || _model.NewRecordedPsos > 0 || !string.IsNullOrEmpty(_model.CompileNote);

    public bool IsHealthyCached => IsCached && !IsStoppedPartial && _model.NewRecordedPsos == 0 && string.IsNullOrEmpty(_model.CompileNote);
    private bool IsAttentionAmber =>
        IsStale ||
        IsStoppedPartial ||
        (IsCached && (_model.NewRecordedPsos > 0 || !string.IsNullOrEmpty(_model.CompileNote)));

    public int SortPriority
    {
        get
        {
            if (_isCompiling) return 0;
            if (_model.IsRunning) return 1;
            if (IsStale || IsStoppedPartial || (IsCached && _model.NewRecordedPsos > 0)) return 2;
            if (!IsCached && !NeedsRecordFirst) return 3;
            if (IsCached) return 4;
            return 5;
        }
    }

    public string StatusTag
    {
        get
        {
            if (_isCompiling) return $"COMPILING {_compilePercent:0}%";
            if (_model.IsRunning) return "RUNNING";
            if (_isLaunching) return "LAUNCHING";
            if (IsCached)
            {
                if (_model.NewRecordedPsos > 0) return $"CACHED +{_model.NewRecordedPsos:N0}";
                if (!string.IsNullOrEmpty(_model.CompileNote)) return "CACHED · PARTIAL";
                return "CACHED";
            }
            if (IsStale)
            {
                string r = (_model.StaleReason ?? string.Empty).ToLowerInvariant();
                if (r.Contains("driver")) return "STALE · DRIVER";
                if (r.Contains("gpu")) return "STALE · GPU";
                if (r.Contains("proton")) return "STALE · PROTON";
                if (r.Contains("truncated")) return "STALE · >2GB";
                if (r.Contains("launch")) return "STALE · FLAGS";
                if (r.Contains("game") || r.Contains("patch") || r.Contains("build")) return "STALE · PATCH";
                return "STALE";
            }
            if (IsStoppedPartial)
                return "STOPPED";
            if (NeedsRecordFirst)
                return AntiCheatBlocksRecord ? "AC BLOCKED" : "RECORD FIRST";
            return "UNCOMPILED";
        }
    }

    public IBrush StatusFgBrush
    {
        get
        {
            if (_isCompiling) return ThemePalette.ActiveCyanFg;
            if (_model.IsRunning || _isLaunching || IsHealthyCached) return ThemePalette.EmeraldFg;
            if (IsAttentionAmber) return ThemePalette.AmberFg;
            return ThemePalette.SteelFg;
        }
    }

    public IBrush StatusBgBrush
    {
        get
        {
            if (_isCompiling) return ThemePalette.ActiveCyanBg;
            if (_model.IsRunning || _isLaunching || IsHealthyCached) return ThemePalette.EmeraldBg;
            if (IsAttentionAmber) return ThemePalette.AmberBg;
            return ThemePalette.SteelBg;
        }
    }

    public IBrush StatusBorderBrush
    {
        get
        {
            if (_isCompiling) return ThemePalette.ActiveCyanBorder;
            if (_model.IsRunning || _isLaunching || IsHealthyCached) return ThemePalette.EmeraldBorder;
            if (IsAttentionAmber) return ThemePalette.AmberBorder;
            return ThemePalette.SteelBorder;
        }
    }

    public string CacheSizeText => _model.CacheSizeBytes > 0 ? FormatBytes(_model.CacheSizeBytes) : "—";
    public IBrush CacheSizeBrush => _model.CacheSizeBytes > 0 ? ThemePalette.InkPrimary : ThemePalette.InkMuted;

    public string RecordedShortText => _model.RecordedPsos > 0 ? _model.RecordedPsos.ToString("N0") : "—";
    public IBrush RecordedShortBrush => _model.RecordedPsos > 0 ? ThemePalette.InkPrimary : ThemePalette.InkMuted;

    public bool IsRecorderArmed => _model.RecorderInstalled;
    public bool ShowNewRecordedDelta => _model.NewRecordedPsos > 0;
    public string NewRecordedDeltaText => $"+{_model.NewRecordedPsos:N0} new";

    // Inspector metrics
    public string DetailStatusLine
    {
        get
        {
            if (_isCompiling) return $"Compiling ({_compilePercent:0.0}%)";
            if (_model.IsRunning) return "Running in Proton";
            if (IsCached)
            {
                if (_model.NewRecordedPsos > 0) return $"Cached (+{_model.NewRecordedPsos:N0} uncompiled)";
                if (!string.IsNullOrEmpty(_model.CompileNote)) return "Cached (Partial DX12)";
                return "Cached & Verified";
            }
            if (IsStale)
                return string.IsNullOrEmpty(_model.StaleReason) ? "Stale Cache" : $"Stale ({_model.StaleReason})";
            if (IsStoppedPartial)
            {
                int planned = Math.Max(_model.PlannedShadersCount, _model.TotalShadersEstimated);
                return planned > _model.CompiledShadersCount
                    ? $"Stopped ({_model.CompiledShadersCount:N0} of {planned:N0})"
                    : $"Stopped ({_model.CompiledShadersCount:N0} compiled)";
            }
            return NeedsRecordFirst ? "Needs Initial Recording" : "Needs Pre-Compilation";
        }
    }

    public string LastCompiledSubText =>
        _model.LastCompiledAt.HasValue
            ? $"Built {_model.LastCompiledAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "Never pre-compiled";

    public string DetailCachePrimary => _model.CacheSizeBytes > 0 ? FormatBytes(_model.CacheSizeBytes) : "0 B";
    public string DetailCacheSub =>
        _model.CacheSizeBytes > 0
            ? (_model.CachedFilesCount > 1 ? $"{_model.CachedFilesCount} cache files on disk" : "Installed in driver cache")
            : "No compiled cache on disk";

    public string DetailRecordedPrimary => _model.RecordedPsos.ToString("N0");
    public string DetailRecordedSub
    {
        get
        {
            if (_model.NewRecordedPsos > 0) return $"+{_model.NewRecordedPsos:N0} newly captured PSOs";
            if (_model.RecorderInstalled) return "Recorder armed for next launch";
            return _model.RecordedPsos > 0 ? "Captured from gameplay" : "No session captured yet";
        }
    }

    public string WarmedOrEstimateLabel
    {
        get
        {
            if (IsStoppedPartial && _model.PlannedShadersCount > 0) return "WARMED / PLANNED";
            if (_model.CompiledShadersCount > 0) return "WARMED PIPELINES";
            if (_model.PlannedShadersCount > 0) return "PLANNED PIPELINES";
            return "ESTIMATED SHADERS";
        }
    }

    public string WarmedOrEstimateValue
    {
        get
        {
            if (IsStoppedPartial && _model.PlannedShadersCount > 0)
                return $"{_model.CompiledShadersCount:N0} / {_model.PlannedShadersCount:N0}";
            if (_model.CompiledShadersCount > 0)
                return _model.CompiledShadersCount.ToString("N0");
            if (_model.PlannedShadersCount > 0)
                return _model.PlannedShadersCount.ToString("N0");
            return $"~{Math.Max(500, _model.TotalShadersEstimated):N0}";
        }
    }

    public string WarmedOrEstimateSub
    {
        get
        {
            if (IsStoppedPartial) return "Stopped — ready to resume";
            if (_model.CompiledShadersCount > 0) return IsStale ? "Built on previous runtime" : "Compiled ahead of time";
            if (_model.PlannedShadersCount > 0) return "Indexed from game archives";
            return $"{EngineShort} baseline estimate";
        }
    }

    // Segmented Coverage Bar math
    public double CoveragePrimaryFraction
    {
        get
        {
            int plannedOrEst = Math.Max(_model.PlannedShadersCount, _model.TotalShadersEstimated);
            int denom = Math.Max(_model.CompiledShadersCount, Math.Max(_model.RecordedPsos, Math.Max(1, plannedOrEst)));
            if (_model.RecordedPsos <= 0) return 0.0;
            return Math.Clamp((double)_model.RecordedPsos / denom, 0.04, 1.0);
        }
    }

    public double CoverageSecondaryFraction
    {
        get
        {
            if (_model.CompiledShadersCount <= 0) return 0.0;
            int plannedOrEst = IsStoppedPartial ? Math.Max(_model.PlannedShadersCount, _model.TotalShadersEstimated) : 1;
            int denom = Math.Max(_model.CompiledShadersCount, Math.Max(_model.RecordedPsos, Math.Max(1, plannedOrEst)));
            int staticPart = Math.Max(0, _model.CompiledShadersCount - _model.RecordedPsos);
            if (staticPart <= 0) return 0.0;
            return Math.Clamp((double)staticPart / denom, 0.0, 1.0 - CoveragePrimaryFraction);
        }
    }

    public IBrush CoverageSecondaryBrush => (IsStale || IsStoppedPartial) ? ThemePalette.AmberMutedBar : ThemePalette.EmeraldFg;

    public string CoverageLegendRight
    {
        get
        {
            if (IsStoppedPartial && _model.PlannedShadersCount > 0)
                return $"{_model.CompiledShadersCount:N0} warmed  ·  {Math.Max(0, _model.PlannedShadersCount - _model.CompiledShadersCount):N0} remaining";
            if (_model.CompiledShadersCount > 0)
            {
                int archiveCount = Math.Max(0, _model.CompiledShadersCount - _model.RecordedPsos);
                return $"{_model.RecordedPsos:N0} recorded  ·  {archiveCount:N0} archive";
            }
            if (_model.RecordedPsos > 0)
                return $"{_model.RecordedPsos:N0} recorded (ready to compile)";
            return "0 warmed";
        }
    }

    // Inspector alert callout
    public bool HasAlertBanner => !string.IsNullOrWhiteSpace(AlertBannerBody);

    public string AlertBannerTitle
    {
        get
        {
            if (IsStale)
            {
                return _model.StaleReason switch
                {
                    "cache truncated" => "LEGACY >2 GB CACHE TRUNCATION DETECTED",
                    "launch options changed" => "SHADER LAUNCH FLAGS CHANGED",
                    "GPU changed" => "GPU HARDWARE CHANGED SINCE LAST COMPILE",
                    _ when (_model.StaleReason ?? "").Contains("driver", StringComparison.OrdinalIgnoreCase) => "GPU DRIVER UPDATED SINCE LAST COMPILE",
                    _ when (_model.StaleReason ?? "").Contains("proton", StringComparison.OrdinalIgnoreCase) => "PROTON RUNTIME CHANGED",
                    _ => "CACHE OUT OF DATE"
                };
            }
            if (IsStoppedPartial) return "COMPILATION STOPPED — PARTIAL CACHE";
            if (!string.IsNullOrWhiteSpace(_model.CompileNote)) return "PARTIAL STATIC COMPILE";
            if (!string.IsNullOrWhiteSpace(_model.ReadinessNote)) return AntiCheatBlocksRecord ? "ANTI-CHEAT RESTRICTION" : "ENGINE READINESS NOTE";
            return string.Empty;
        }
    }

    public string AlertBannerBody
    {
        get
        {
            if (IsStale)
            {
                if (_model.StaleReason == "cache truncated")
                    return "Single-file NVIDIA cache hit the 2 GB limit. Run Re-Compile once to split into lock-free multi-part shards.";
                if (_model.StaleReason == "launch options changed")
                    return "VKD3D/DXVK compiler flags or Low-Latency settings changed since your last build. Re-Compile to match.";
                if (_model.StaleReason == "GPU changed")
                    return "Active GPU model changed since this cache was built. Click Re-Compile to rebuild all pipelines for the current GPU.";
                if ((_model.StaleReason ?? "").Contains("driver", StringComparison.OrdinalIgnoreCase))
                {
                    string prevVer = !string.IsNullOrEmpty(_model.CompiledDriverVersion)
                        ? $" (built on {_model.CompiledDriverVersion})"
                        : string.Empty;
                    return $"Your GPU driver was updated after this cache was built{prevVer}. Click Re-Compile to rebuild all pipelines for the active driver.";
                }
                if ((_model.StaleReason ?? "").Contains("proton", StringComparison.OrdinalIgnoreCase))
                    return "Proton version changed for this game. Click Re-Compile so vkd3d-proton / DXVK shaders match the active runner.";
                return $"Cache marked stale ({_model.StaleReason}). Re-Compile to refresh.";
            }

            string? note = (IsCached || IsStale || IsStoppedPartial) ? _model.CompileNote : _model.ReadinessNote;
            return note?.Replace("● Record", "Record").Replace("⚡", "").Trim() ?? string.Empty;
        }
    }

    // Action buttons
    public string PrimaryButtonText
    {
        get
        {
            if (_isCompiling) return "Compiling…";
            if (_model.IsRunning) return "Game Running";
            if (NeedsRecordFirst)
            {
                if (AntiCheatBlocksRecord) return "Recorder Blocked";
                return _model.RecorderInstalled ? "Launch to Record" : "Enable Recorder";
            }
            if (IsStoppedPartial)
                return "Resume Compile";
            if (IsCached && _model.NewRecordedPsos > 0)
                return $"Compile +{_model.NewRecordedPsos:N0} New";
            if (IsCached || IsStale)
                return "Re-Compile";
            return "Compile Shaders";
        }
    }

    public bool IsPrimaryEnabled =>
        !_isCompiling &&
        !_model.IsRunning &&
        !(_isBlockedByReboot && !NeedsRecordFirst) &&
        !(NeedsRecordFirst && AntiCheatBlocksRecord) &&
        !(NeedsRecordFirst && _model.RecorderInstalled && _isLaunching);

    public bool IsPrimaryAmber => !_isCompiling && !_model.IsRunning && (IsStale || IsStoppedPartial || (IsCached && _model.NewRecordedPsos > 0));
    public bool IsCompileProminent => !IsHealthyCached;
    public bool IsCompileSecondary => IsHealthyCached;
    public IBrush PrimaryButtonBg => IsPrimaryAmber ? ThemePalette.AmberFg : ThemePalette.TungstenFill;

    public bool ShowRecordedOnlyButton => !NeedsRecordFirst && _model.RecordedPsos > 0;
    public string RecordedOnlyButtonText => $"Recorded ({_model.RecordedPsos:N0})";
    public bool IsRecordedOnlyEnabled => !_isCompiling && !_model.IsRunning && !_isBlockedByReboot;

    public string PlayButtonText =>
        _model.IsRunning ? "Running" : (_isLaunching ? "Launching…" : "Play");
    public bool IsPlayEnabled => !_model.IsRunning && !_isLaunching && !_isCompiling;
    public bool IsPlayProminent => IsHealthyCached && !_model.IsRunning && !_isCompiling;
    public bool IsPlaySecondary => !IsPlayProminent;

    public bool CanToggleRecorder => !_model.IsRunning && !AntiCheatBlocksRecord && !_recorderBusy;
    public string RecorderStatusPillText =>
        AntiCheatBlocksRecord ? "BLOCKED" : (_model.RecorderInstalled ? "ARMED" : "OFF");
    public IBrush RecorderPillFg =>
        AntiCheatBlocksRecord ? ThemePalette.AmberFg : (_model.RecorderInstalled ? ThemePalette.ActiveCyanFg : ThemePalette.SteelFg);
    public IBrush RecorderPillBg =>
        AntiCheatBlocksRecord ? ThemePalette.AmberBg : (_model.RecorderInstalled ? ThemePalette.ActiveCyanBg : ThemePalette.SteelBg);
    public IBrush RecorderPillBorder =>
        AntiCheatBlocksRecord ? ThemePalette.AmberBorder : (_model.RecorderInstalled ? ThemePalette.ActiveCyanBorder : ThemePalette.SteelBorder);
    public string RecorderToggleActionText => _model.RecorderInstalled ? "Disarm" : "Arm Recorder";

    public bool CanClearCache => _model.CacheSizeBytes > 0 && !_model.IsRunning && !_isCompiling;
    public bool CanResetGame => !_model.IsRunning && !_isCompiling;

    public string InstallPathDisplay => ShortenHome(_model.InstallPath);
    public string ExecutableName => Path.GetFileName(_model.ExecutablePath);
    public bool HasPrefixPath => !string.IsNullOrWhiteSpace(_model.PrefixPath);
    public string PrefixPathDisplay => ShortenHome(_model.PrefixPath ?? string.Empty);

    private static string ShortenHome(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.Ordinal))
        {
            return "~" + path[home.Length..];
        }
        return path;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int idx = 0;
        double val = bytes;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx >= 2 ? $"{val:0.00} {units[idx]}" : $"{val:0.#} {units[idx]}";
    }

    private void NotifyStateDependentProperties()
    {
        OnPropertyChanged(nameof(IsCompiling));
        OnPropertyChanged(nameof(CompilePercent));
        OnPropertyChanged(nameof(CompileActionText));
        OnPropertyChanged(nameof(SelectionBarBrush));
        OnPropertyChanged(nameof(StatusTag));
        OnPropertyChanged(nameof(StatusFgBrush));
        OnPropertyChanged(nameof(StatusBgBrush));
        OnPropertyChanged(nameof(StatusBorderBrush));
        OnPropertyChanged(nameof(DetailStatusLine));
        OnPropertyChanged(nameof(PrimaryButtonText));
        OnPropertyChanged(nameof(IsPrimaryEnabled));
        OnPropertyChanged(nameof(IsPrimaryAmber));
        OnPropertyChanged(nameof(IsCompileProminent));
        OnPropertyChanged(nameof(IsCompileSecondary));
        OnPropertyChanged(nameof(PrimaryButtonBg));
        OnPropertyChanged(nameof(IsRecordedOnlyEnabled));
        OnPropertyChanged(nameof(PlayButtonText));
        OnPropertyChanged(nameof(IsPlayEnabled));
        OnPropertyChanged(nameof(IsPlayProminent));
        OnPropertyChanged(nameof(IsPlaySecondary));
        OnPropertyChanged(nameof(CanToggleRecorder));
        OnPropertyChanged(nameof(CanClearCache));
        OnPropertyChanged(nameof(CanResetGame));
    }

    private void NotifyAllProperties()
    {
        OnPropertyChanged(string.Empty);
    }
}
