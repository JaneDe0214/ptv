using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using YT8KBox.App.Services;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

namespace YT8KBox.App.ViewModels;

public sealed class EncoderChoiceOption
{
    public string Id { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
}

public sealed class ThemeChoiceOption
{
    public AppThemePreference Preference { get; init; }
    public string DisplayLabel { get; init; } = string.Empty;
}

public sealed class JobRowViewModel : INotifyPropertyChanged
{
    public BoxJob Model { get; }

    public JobRowViewModel(BoxJob model)
    {
        Model = model;
    }

    public string JobId => Model.JobId;
    public string Title => Model.Title;
    public string SourceFolder => Model.SourceFolderPath;
    public string PresetSummary => QualityPreset.GetByIdOrDefault(Model.QualityPresetId).DisplayName;
    public double ProgressPercent => Model.ProgressPercent;
    public string ProgressLabel => Model.TotalItems > 0
        ? $"{Model.CompletedItems} / {Model.TotalItems} ({Model.ProgressPercent:F1}%)"
        : "尚未掃描";
    public string StatusDetail => Model.StatusDetail;
    public bool IsActivelyRunning => Model.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging;

    public string StatusBadgeText => Model.Status switch
    {
        JobStatus.Pending => "排隊等待中",
        JobStatus.Scanning => "解析時間軸",
        JobStatus.Processing => "硬體加速封裝中",
        JobStatus.Paused => "已暫停 (可隨時接續)",
        JobStatus.Merging => "分 Part 無損合併中",
        JobStatus.Completed => $"已完成 ({Model.Parts.Count} Part)",
        JobStatus.Failed => "發生錯誤",
        _ => "未知"
    };

    public string StatusBadgeColor => Model.Status switch
    {
        JobStatus.Processing or JobStatus.Scanning or JobStatus.Merging => "#2563EB",
        JobStatus.Completed => "#047857",
        JobStatus.Paused => "#B45309",
        JobStatus.Failed => "#DC2626",
        _ => "#475569"
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SourceFolder));
        OnPropertyChanged(nameof(PresetSummary));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressLabel));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeColor));
        OnPropertyChanged(nameof(IsActivelyRunning));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly HardwareAcceleratorService _hwService = new();
    private readonly JobQueueManager _queueManager;
    private int _uiRefreshPending;
    private bool _isOutputFolderUserModified;
    private bool _suppressOutputUserModifiedFlag;
    private bool _isProbingHardware;
    private bool _isQueueControlBusy;
    private bool _isClosing;

    public IReadOnlyList<QualityPreset> QualityPresets => QualityPreset.AllPresets;
    public IReadOnlyList<ThemeChoiceOption> ThemeOptions { get; } =
    [
        new() { Preference = AppThemePreference.System, DisplayLabel = "🖥️ 主題：跟隨裝置" },
        new() { Preference = AppThemePreference.Dark,   DisplayLabel = "🌙 主題：深色模式" },
        new() { Preference = AppThemePreference.Light,  DisplayLabel = "☀️ 主題：淺色模式" }
    ];
    public ObservableCollection<EncoderChoiceOption> EncoderOptions { get; } = [];
    public ObservableCollection<JobRowViewModel> JobRows { get; } = [];
    public ObservableCollection<PartResult> SelectedJobParts { get; } = [];

    private ThemeChoiceOption _selectedThemeOption;
    public ThemeChoiceOption SelectedThemeOption
    {
        get => _selectedThemeOption;
        set
        {
            if (_selectedThemeOption != value && value != null)
            {
                _selectedThemeOption = value;
                OnPropertyChanged();
                ThemeManager.ApplyTheme(value.Preference);
                OnPropertyChanged(nameof(SelectedThemeTooltip));
                _queueManager.UpdateSettings(s => s.ThemeMode = ThemeManager.ToSettingString(value.Preference));
            }
        }
    }

    public string SelectedThemeTooltip
    {
        get
        {
            string activeLabel = ThemeManager.IsEffectiveDark ? "深色模式" : "淺色模式";
            return SelectedThemeOption.Preference switch
            {
                AppThemePreference.System => $"介面主題：預設自動跟隨 Windows 裝置設定（目前已自動套用「{activeLabel}」）",
                AppThemePreference.Dark => "介面主題：已手動鎖定「深色模式」",
                AppThemePreference.Light => "介面主題：已手動鎖定「淺色模式」（所有文字皆經高對比調校）",
                _ => $"介面主題：{activeLabel}"
            };
        }
    }

    private QualityPreset _selectedPreset = QualityPreset.Default; // 開啟預設自動選擇最高畫質選項
    public QualityPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (_selectedPreset != value && value != null)
            {
                _selectedPreset = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedPresetSubtitle));
            }
        }
    }

    public string SelectedPresetSubtitle => SelectedPreset.Subtitle;

    private EncoderChoiceOption? _selectedEncoderOption;
    public EncoderChoiceOption? SelectedEncoderOption
    {
        get => _selectedEncoderOption;
        set
        {
            if (_selectedEncoderOption != value)
            {
                _selectedEncoderOption = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedEncoderTooltip));
                if (value != null)
                {
                    _queueManager.UpdateSettings(s => s.PreferredEncoderId = value.Id);
                }
            }
        }
    }

    public string SelectedEncoderTooltip => SelectedEncoderOption?.DisplayLabel ?? string.Empty;

    private string _sourceFolderPath = string.Empty;
    public string SourceFolderPath
    {
        get => _sourceFolderPath;
        set
        {
            if (_sourceFolderPath != value)
            {
                _sourceFolderPath = value;
                OnPropertyChanged();

                // 智慧輸出磁碟對齊：當使用者尚未手動指定自訂輸出路徑，且選取了真實存在的來源資料夾（例如 E:\Photos\Trip），
                // 自動將預設輸出切換至同一顆硬碟的 E:\Photos\YT8KBox_Output，防止 250GB 8K 輸出塞爆 C 槽系統碟！
                if ((!_isOutputFolderUserModified || string.IsNullOrWhiteSpace(OutputFolderPath)) &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    TryAutoDeriveOutputFolderFromSource(value);
                }
            }
        }
    }

    private string _outputFolderPath = string.Empty;
    public string OutputFolderPath
    {
        get => _outputFolderPath;
        set
        {
            if (_outputFolderPath != value)
            {
                _outputFolderPath = value;
                if (!_suppressOutputUserModifiedFlag)
                {
                    _isOutputFolderUserModified = !string.IsNullOrWhiteSpace(value);
                }
                OnPropertyChanged();
            }
        }
    }

    private void SetOutputFolderAuto(string path)
    {
        _suppressOutputUserModifiedFlag = true;
        try
        {
            OutputFolderPath = path;
        }
        finally
        {
            _suppressOutputUserModifiedFlag = false;
        }
    }

    private static string? TryComputeDerivedOutputFolder(string sourceCandidate)
    {
        try
        {
            string clean = PortableEnvironment.StripExtendedPrefix(sourceCandidate);
            if (!Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(clean)))
                return null;

            string norm = PortableEnvironment.NormalizeDirectoryPath(clean);
            string? parent = Path.GetDirectoryName(norm);
            return !string.IsNullOrWhiteSpace(parent)
                ? Path.Combine(parent, "YT8KBox_Output")
                : Path.Combine(norm, "YT8KBox_Output");
        }
        catch
        {
            return null;
        }
    }

    private void TryAutoDeriveOutputFolderFromSource(string sourceCandidate)
    {
        string? derived = TryComputeDerivedOutputFolder(sourceCandidate);
        if (!string.IsNullOrWhiteSpace(derived))
        {
            SetOutputFolderAuto(derived);
        }
    }

    private string _photoDurationText = "4.0";
    public string PhotoDurationText
    {
        get => _photoDurationText;
        set
        {
            if (_photoDurationText != value)
            {
                _photoDurationText = value;
                OnPropertyChanged();
            }
        }
    }

    private string _maxPartHoursText = "11.9";
    public string MaxPartHoursText
    {
        get => _maxPartHoursText;
        set
        {
            if (_maxPartHoursText != value)
            {
                _maxPartHoursText = value;
                OnPropertyChanged();
            }
        }
    }

    private string _maxPartGbText = "250";
    public string MaxPartGbText
    {
        get => _maxPartGbText;
        set
        {
            if (_maxPartGbText != value)
            {
                _maxPartGbText = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _autoResumeOnStartup = true;
    public bool AutoResumeOnStartup
    {
        get => _autoResumeOnStartup;
        set
        {
            if (_autoResumeOnStartup != value)
            {
                _autoResumeOnStartup = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.AutoResumeQueueOnStartup = value);
            }
        }
    }

    private bool _cleanCacheOnComplete = true;
    public bool CleanCacheOnComplete
    {
        get => _cleanCacheOnComplete;
        set
        {
            if (_cleanCacheOnComplete != value)
            {
                _cleanCacheOnComplete = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.CleanSegmentCacheAfterMerge = value);
            }
        }
    }

    private string _hardwareBadgeText = "正在探測系統 GPU 硬體加速晶片 (Intel / NVIDIA / AMD)...";
    public string HardwareBadgeText
    {
        get => _hardwareBadgeText;
        set
        {
            if (_hardwareBadgeText != value)
            {
                _hardwareBadgeText = value;
                OnPropertyChanged();
            }
        }
    }

    public bool CanReprobeHardware => !_isProbingHardware && !_isClosing;

    public bool IsQueueControlBusy
    {
        get => _isQueueControlBusy;
        private set
        {
            if (_isQueueControlBusy != value)
            {
                _isQueueControlBusy = value;
                OnPropertyChanged();
                NotifyCommandStatesChanged();
            }
        }
    }

    public bool CanAddAndStart => !_isQueueControlBusy && !_isClosing;
    public bool CanEnqueueJob => !_isClosing;

    private JobRowViewModel? _selectedJobRow;
    public JobRowViewModel? SelectedJobRow
    {
        get => _selectedJobRow;
        set
        {
            if (_selectedJobRow != value)
            {
                _selectedJobRow = value;
                OnPropertyChanged();
                RefreshSelectedJobParts();
                NotifyCommandStatesChanged();
            }
        }
    }

    private PartResult? _selectedPart;
    public PartResult? SelectedPart
    {
        get => _selectedPart;
        set
        {
            if (_selectedPart != value)
            {
                _selectedPart = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedPartSummary));
                OnPropertyChanged(nameof(SelectedPartDescription));
                OnPropertyChanged(nameof(HasSelectedPart));
            }
        }
    }

    public bool HasSelectedJobParts => SelectedJobParts.Count > 0;
    public bool HasSelectedPart => SelectedPart != null;
    public Visibility EmptyQueueVisibility => JobRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool CanStartQueue =>
        !_isClosing &&
        !_isQueueControlBusy &&
        !IsQueueRunning &&
        JobRows.Any(r => r.Model.Status is JobStatus.Pending or JobStatus.Paused);

    public bool CanPauseQueue =>
        !_isClosing &&
        !_isQueueControlBusy &&
        IsQueueRunning;

    public bool CanMoveUp
    {
        get
        {
            if (_isClosing || _isQueueControlBusy || SelectedJobRow == null || SelectedJobRow.IsActivelyRunning)
                return false;
            int idx = JobRows.IndexOf(SelectedJobRow);
            return idx > 0 && !JobRows[idx - 1].IsActivelyRunning;
        }
    }

    public bool CanMoveDown
    {
        get
        {
            if (_isClosing || _isQueueControlBusy || SelectedJobRow == null || SelectedJobRow.IsActivelyRunning)
                return false;
            int idx = JobRows.IndexOf(SelectedJobRow);
            return idx >= 0 && idx < JobRows.Count - 1 && !JobRows[idx + 1].IsActivelyRunning;
        }
    }

    public bool CanRetryJob =>
        !_isClosing &&
        !_isQueueControlBusy &&
        SelectedJobRow != null &&
        !SelectedJobRow.IsActivelyRunning &&
        (SelectedJobRow.Model.Status == JobStatus.Failed || SelectedJobRow.Model.FailedItems > 0);

    public bool CanRemoveJob =>
        !_isClosing &&
        !_isQueueControlBusy &&
        SelectedJobRow != null;

    public string SelectedPartSummary
    {
        get
        {
            if (SelectedPart == null)
                return "完成任務後，此處將顯示各 Part 影片資訊與 5,000 字內 YouTube 時間導航說明目錄。";

            double decimalGb = SelectedPart.FileSizeBytes / 1_000_000_000.0;
            double binaryGib = SelectedPart.FileSizeBytes / (1024.0 * 1024.0 * 1024.0);
            double sizeMb = SelectedPart.FileSizeBytes / (1024.0 * 1024.0);
            string sizeStr = decimalGb >= 1.0
                ? $"{decimalGb:F2} GB ({binaryGib:F2} GiB)"
                : $"{sizeMb:F1} MB";

            TimeSpan ts = TimeSpan.FromSeconds(SelectedPart.TotalDurationSeconds);
            return $"{SelectedPart.DisplayLabel} ｜ 容量：{sizeStr} ｜ 總長：{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2} ｜ 說明：{SelectedPart.DescriptionCharCount} / 5000 字";
        }
    }

    public string SelectedPartDescription =>
        SelectedPart?.YouTubeDescription ?? "（請從上方工作佇列選取已完成的任務以檢視並一鍵複製 YouTube 時間導航目錄）";

    private string _systemLogText = string.Empty;
    public string SystemLogText
    {
        get => _systemLogText;
        set
        {
            if (_systemLogText != value)
            {
                _systemLogText = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsQueueRunning => _queueManager.IsRunning;

    public MainViewModel()
    {
        _queueManager = new JobQueueManager(_hwService);
        // 預先同步載入持久化設定，防止 InitializeAsync 完成前任何 UI 變更將預設值寫回覆蓋 app_settings.json
        _queueManager.LoadSettings();

        _queueManager.StateChanged += OnQueueManagerStateChanged;
        _queueManager.LogEmitted += OnLogEmitted;

        _selectedThemeOption = ThemeOptions.FirstOrDefault(t => t.Preference == ThemeManager.CurrentPreference) ?? ThemeOptions[0];
        ThemeManager.EffectiveThemeChanged += OnEffectiveThemeChanged;

        EncoderOptions.Add(new EncoderChoiceOption
        {
            Id = "auto",
            DisplayLabel = "⚡ 自動最佳晶片硬體加速（優先 Intel / NVIDIA / AMD，不支援則自動 CPU 軟編）"
        });
        _selectedEncoderOption = EncoderOptions[0];
    }

    private void OnEffectiveThemeChanged(bool _)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(SelectedThemeTooltip)));
    }

    public void MarkClosing()
    {
        if (!_isClosing)
        {
            _isClosing = true;
            OnPropertyChanged(nameof(CanReprobeHardware));
            NotifyCommandStatesChanged();
        }
    }

    public async Task InitializeAsync(bool launchedFromWindowsStartup)
    {
        await _queueManager.InitializeAsync();

        AppThemePreference savedTheme = ThemeManager.ParsePreference(_queueManager.Settings.ThemeMode);
        var matchedThemeOpt = ThemeOptions.FirstOrDefault(t => t.Preference == savedTheme) ?? ThemeOptions[0];
        _selectedThemeOption = matchedThemeOpt;
        ThemeManager.ApplyTheme(matchedThemeOpt.Preference);
        OnPropertyChanged(nameof(SelectedThemeOption));
        OnPropertyChanged(nameof(SelectedThemeTooltip));

        _autoResumeOnStartup = _queueManager.Settings.AutoResumeQueueOnStartup;
        _cleanCacheOnComplete = _queueManager.Settings.CleanSegmentCacheAfterMerge;
        _photoDurationText = Math.Clamp(_queueManager.Settings.DefaultPhotoDurationSeconds, 0.5, 600.0)
            .ToString("0.#", CultureInfo.InvariantCulture);
        _maxPartHoursText = Math.Clamp(_queueManager.Settings.DefaultMaxPartHours, 0.02, 11.91)
            .ToString("0.##", CultureInfo.InvariantCulture);
        _maxPartGbText = Math.Clamp(_queueManager.Settings.DefaultMaxPartGb, 0.05, 254.0)
            .ToString("0.##", CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(_queueManager.Settings.DefaultOutputRoot))
        {
            SetOutputFolderAuto(_queueManager.Settings.DefaultOutputRoot);
            _isOutputFolderUserModified = _queueManager.Settings.IsCustomOutputRoot;
        }
        else
        {
            string baseRoot = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrWhiteSpace(baseRoot))
                baseRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(baseRoot))
                baseRoot = PortableEnvironment.AppBaseDirectory;

            SetOutputFolderAuto(Path.Combine(baseRoot, "YT8KBox_Output"));
            _isOutputFolderUserModified = false;
        }

        OnPropertyChanged(nameof(AutoResumeOnStartup));
        OnPropertyChanged(nameof(CleanCacheOnComplete));
        OnPropertyChanged(nameof(PhotoDurationText));
        OnPropertyChanged(nameof(MaxPartHoursText));
        OnPropertyChanged(nameof(MaxPartGbText));

        SyncJobRowsFromManager();

        if (!PortableEnvironment.ValidateBundledTools(out string toolMissingErr))
        {
            HardwareBadgeText = "警示：找不到隨附 tools/ffmpeg.exe 解碼引擎";
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] [錯誤] {toolMissingErr}");
            return;
        }

        await RefreshHardwareCapabilitiesAsync(forceReprobe: false);

        // 若上次並非使用者手動按下暫停，且存在未完成的佇列工作，則開機自動接續！
        var snapshot = _queueManager.GetJobsSnapshot();
        bool hasUnfinished = snapshot.Any(j => j.Status is JobStatus.Paused or JobStatus.Pending);
        if (hasUnfinished && !_queueManager.Settings.WasManuallyPaused && (launchedFromWindowsStartup || AutoResumeOnStartup))
        {
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] 偵測到上次未完成的工作佇列，已自動啟動斷點接續！");
            await StartOrResumeQueueAsync();
        }
    }

    public async Task RefreshHardwareCapabilitiesAsync(bool forceReprobe)
    {
        if (_isProbingHardware || _isClosing)
            return;

        _isProbingHardware = true;
        OnPropertyChanged(nameof(CanReprobeHardware));
        HardwareBadgeText = "正在實機測試 8K / 4K GPU 硬體編碼器...";

        try
        {
            var summary = await _hwService.GetCapabilitiesAsync(forceReprobe);
            var best8k = _hwService.SelectBestEncoder(summary, QualityPreset.Default, "auto");

            string gpuLabel = string.Join(" + ", summary.GpuNames);
            string accelMode = best8k.IsHardwareAccelerated
                ? $"已就緒：{best8k.FfmpegEncoderName} 8K 硬體加速"
                : $"CPU 軟體保底模式 ({best8k.FfmpegEncoderName})";

            HardwareBadgeText = $"{summary.CpuName} ｜ {gpuLabel} ｜ {accelMode}";

            string preferredId = !string.IsNullOrWhiteSpace(_queueManager.Settings.PreferredEncoderId)
                ? _queueManager.Settings.PreferredEncoderId
                : (_selectedEncoderOption?.Id ?? "auto");

            EncoderOptions.Clear();
            EncoderOptions.Add(new EncoderChoiceOption
            {
                Id = "auto",
                DisplayLabel = $"⚡ 自動最佳晶片硬體加速（目前首選：{best8k.DisplayName}）"
            });

            foreach (var enc in summary.AvailableEncoders)
            {
                EncoderOptions.Add(new EncoderChoiceOption
                {
                    Id = enc.Id,
                    DisplayLabel = enc.DisplayName
                });
            }

            _selectedEncoderOption = EncoderOptions.FirstOrDefault(x => x.Id == preferredId) ?? EncoderOptions[0];
            OnPropertyChanged(nameof(SelectedEncoderOption));
            OnPropertyChanged(nameof(SelectedEncoderTooltip));
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] 硬體探測完成：{HardwareBadgeText}");
        }
        catch (Exception ex)
        {
            HardwareBadgeText = $"硬體偵測警示：{ex.Message}";
        }
        finally
        {
            _isProbingHardware = false;
            OnPropertyChanged(nameof(CanReprobeHardware));
        }
    }

    public bool TryValidateSettings(out double photoSec, out double maxDurSec, out long maxBytes, out string validationError)
    {
        photoSec = 4.0;
        maxDurSec = BoxJob.DefaultMaxPartSeconds;
        maxBytes = BoxJob.DefaultMaxPartBytes;
        validationError = string.Empty;

        if (!PortableEnvironment.ValidateBundledTools(out string toolErr))
        {
            validationError = toolErr;
            return false;
        }

        if (string.IsNullOrWhiteSpace(OutputFolderPath))
        {
            validationError = "請指定輸出儲存資料夾！";
            return false;
        }

        try
        {
            _ = PortableEnvironment.NormalizeDirectoryPath(OutputFolderPath);
        }
        catch
        {
            validationError = "輸出儲存資料夾路徑格式不合法，請重新選擇有效的資料夾。";
            return false;
        }

        string normalizedPhoto = PhotoDurationText.Trim().Replace('，', '.').Replace(',', '.');
        if (!double.TryParse(normalizedPhoto, NumberStyles.Float, CultureInfo.InvariantCulture, out photoSec) ||
            !double.IsFinite(photoSec) ||
            photoSec < 0.5 || photoSec > 600.0)
        {
            validationError = "每張照片展示秒數請輸入 0.5 ～ 600 之間的有效數值。";
            return false;
        }

        string normalizedHours = MaxPartHoursText.Trim().Replace('，', '.').Replace(',', '.');
        if (!double.TryParse(normalizedHours, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxHours) ||
            !double.IsFinite(maxHours) ||
            maxHours < 0.02 || maxHours > 11.91)
        {
            validationError = "單一 Part 時長上限請輸入 0.02 ～ 11.91 小時之間的數值（嚴格低於 YouTube 12 小時硬上限）。";
            return false;
        }

        string normalizedGb = MaxPartGbText.Trim().Replace('，', '.').Replace(',', '.');
        if (!double.TryParse(normalizedGb, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxGb) ||
            !double.IsFinite(maxGb) ||
            maxGb < 0.05 || maxGb > 254.0)
        {
            validationError = "單一 Part 容量上限請輸入 0.05 ～ 254 GB 之間的數值（YouTube 硬上限為十進位 256 GB = 256,000,000,000 Bytes ≈ 238.4 GiB）。";
            return false;
        }

        maxDurSec = Math.Min(BoxJob.SafeHardMaxPartSeconds, maxHours * 3600.0);
        // 採用十進位 GB (1 GB = 1,000,000,000 Bytes) 精確對齊 YouTube 上傳限制！
        maxBytes = Math.Min(BoxJob.SafeHardMaxPartBytes, (long)(maxGb * 1_000_000_000.0));
        return true;
    }

    public async Task<(bool Ok, string Error)> AddJobFromInputsAsync(bool startImmediately)
    {
        if (!AddSpecificFolderJob(SourceFolderPath, startImmediately: false, out string err))
        {
            return (false, err);
        }

        if (startImmediately)
        {
            await StartOrResumeQueueAsync();
        }

        return (true, string.Empty);
    }

    public bool AddJobFromInputs(bool startImmediately, out string validationError) =>
        AddSpecificFolderJob(SourceFolderPath, startImmediately, out validationError);

    public bool AddSpecificFolderJob(string folderPath, bool startImmediately, out string validationError)
    {
        string cleanedSource = PortableEnvironment.StripExtendedPrefix(folderPath);
        if (string.IsNullOrWhiteSpace(cleanedSource) ||
            !Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(cleanedSource)))
        {
            validationError = "請先選擇有效的照片/影片來源資料夾！";
            return false;
        }

        if (!TryValidateSettings(out double photoSec, out double maxDurSec, out long maxBytes, out validationError))
        {
            return false;
        }

        // 當使用者未手動鎖定自訂輸出路徑時，針對每一個來源資料夾自動推算其所在磁碟之輸出目錄（支援跨磁碟多資料夾拖放）
        string effectiveOutputFolder = OutputFolderPath;
        if (!_isOutputFolderUserModified)
        {
            string? derivedForThisFolder = TryComputeDerivedOutputFolder(cleanedSource);
            if (!string.IsNullOrWhiteSpace(derivedForThisFolder))
            {
                effectiveOutputFolder = derivedForThisFolder;
                if (string.Equals(cleanedSource, PortableEnvironment.StripExtendedPrefix(SourceFolderPath), StringComparison.OrdinalIgnoreCase))
                {
                    SetOutputFolderAuto(derivedForThisFolder);
                }
            }
        }

        bool isCustomOutput = _isOutputFolderUserModified;
        _queueManager.UpdateSettings(s =>
        {
            s.DefaultOutputRoot = effectiveOutputFolder;
            s.IsCustomOutputRoot = isCustomOutput;
            s.DefaultPhotoDurationSeconds = photoSec;
            s.DefaultMaxPartHours = Math.Round(maxDurSec / 3600.0, 2);
            s.DefaultMaxPartGb = Math.Round(maxBytes / 1_000_000_000.0, 2);
        });

        BoxJob created = _queueManager.EnqueueNewJob(
            sourceFolder: cleanedSource,
            outputFolder: effectiveOutputFolder,
            qualityPresetId: SelectedPreset.Id,
            preferredEncoderId: SelectedEncoderOption?.Id ?? "auto",
            photoDurationSeconds: photoSec,
            customMaxPartDurationSec: maxDurSec,
            customMaxPartSizeBytes: maxBytes,
            cleanCacheOnComplete: CleanCacheOnComplete);

        SyncJobRowsFromManager();
        SelectedJobRow = JobRows.FirstOrDefault(r => r.JobId == created.JobId) ?? SelectedJobRow;

        if (startImmediately)
        {
            _queueManager.StartOrResumeQueue();
        }

        return true;
    }

    private async Task RunQueueControlOperationAsync(Func<Task> operation)
    {
        if (_isQueueControlBusy || _isClosing)
            return;

        IsQueueControlBusy = true;
        try
        {
            await operation();
        }
        finally
        {
            IsQueueControlBusy = false;
        }
    }

    public Task StartOrResumeQueueAsync() =>
        RunQueueControlOperationAsync(() => _queueManager.StartOrResumeQueueAsync());

    public void StartOrResumeQueue() => _queueManager.StartOrResumeQueue();

    public Task PauseQueueAsync() =>
        RunQueueControlOperationAsync(() => _queueManager.PauseQueueAsync(isShutdownAutoPause: false));

    public void MoveSelectedJobUp()
    {
        if (!_isClosing && !_isQueueControlBusy && SelectedJobRow != null)
            _queueManager.MoveJob(SelectedJobRow.JobId, -1);
    }

    public void MoveSelectedJobDown()
    {
        if (!_isClosing && !_isQueueControlBusy && SelectedJobRow != null)
            _queueManager.MoveJob(SelectedJobRow.JobId, +1);
    }

    public Task RetryJobByIdAsync(string jobId) =>
        RunQueueControlOperationAsync(() => _queueManager.RetryFailedJobAsync(jobId));

    public void RetrySelectedJob()
    {
        if (SelectedJobRow != null)
            _queueManager.RetryFailedJob(SelectedJobRow.JobId);
    }

    public Task RemoveJobByIdAsync(string jobId) =>
        RunQueueControlOperationAsync(() => _queueManager.RemoveJobAsync(jobId, deleteCache: true));

    public Task RemoveSelectedJobAsync()
    {
        if (SelectedJobRow == null)
            return Task.CompletedTask;
        return RemoveJobByIdAsync(SelectedJobRow.JobId);
    }

    public bool TryOpenSelectedOutputFolder(out string errorMessage)
    {
        errorMessage = string.Empty;
        try
        {
            string? targetVideo = SelectedPart?.VideoOutputPath;
            if (!string.IsNullOrWhiteSpace(targetVideo) &&
                File.Exists(PortableEnvironment.ToExtendedSyntaxPath(targetVideo)))
            {
                string cleanVideo = PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(targetVideo)));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{cleanVideo}\"",
                    UseShellExecute = false
                });
                return true;
            }

            string? folder = SelectedJobRow?.Model.OutputFolderPath ?? OutputFolderPath;
            if (!string.IsNullOrWhiteSpace(folder))
            {
                string cleanFolder = PortableEnvironment.NormalizeDirectoryPath(folder);
                if (Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(cleanFolder)))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = cleanFolder,
                        UseShellExecute = true
                    });
                    return true;
                }
            }

            errorMessage = "輸出資料夾尚未建立或已被移除。";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"無法開啟檔案總管：{ex.Message}";
            return false;
        }
    }

    public bool TryPlaySelectedPartVideo(out string errorMessage)
    {
        errorMessage = string.Empty;
        string? videoPath = SelectedPart?.VideoOutputPath;
        if (string.IsNullOrWhiteSpace(videoPath) ||
            !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(videoPath)))
        {
            errorMessage = "請先選取已封裝完成且存在於磁碟上的箱子影片！";
            return false;
        }

        try
        {
            string cleanVideo = PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(videoPath)));
            Process.Start(new ProcessStartInfo
            {
                FileName = cleanVideo,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"無法啟動系統預設播放器開啟影片：{ex.Message}";
            return false;
        }
    }

    public async Task ShutdownGracefullyAsync()
    {
        MarkClosing();
        ThemeManager.EffectiveThemeChanged -= OnEffectiveThemeChanged;

        if (_queueManager.IsRunning || _isQueueControlBusy)
        {
            // 關閉視窗或關機時的自動暫停不標記 WasManuallyPaused，以便下次開機自動接續！
            await _queueManager.PauseQueueAsync(isShutdownAutoPause: true);
        }
        else
        {
            await _queueManager.SaveQueueStateAsync(throttled: false);
        }
    }

    public void SaveImmediateStateOnSessionEnding()
    {
        _queueManager.FlushForSessionEnding(TimeSpan.FromMilliseconds(1500));
    }

    private void OnQueueManagerStateChanged()
    {
        if (Interlocked.Exchange(ref _uiRefreshPending, 1) == 1)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _uiRefreshPending, 0);
            SyncJobRowsFromManager();
            RefreshSelectedJobParts();
            NotifyCommandStatesChanged();
        });
    }

    private void NotifyCommandStatesChanged()
    {
        OnPropertyChanged(nameof(IsQueueRunning));
        OnPropertyChanged(nameof(EmptyQueueVisibility));
        OnPropertyChanged(nameof(CanAddAndStart));
        OnPropertyChanged(nameof(CanEnqueueJob));
        OnPropertyChanged(nameof(CanStartQueue));
        OnPropertyChanged(nameof(CanPauseQueue));
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        OnPropertyChanged(nameof(CanRetryJob));
        OnPropertyChanged(nameof(CanRemoveJob));
        OnPropertyChanged(nameof(HasSelectedJobParts));
        OnPropertyChanged(nameof(HasSelectedPart));
    }

    private void OnLogEmitted(string line)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_systemLogText.Length > 24000)
            {
                int safeCut = _systemLogText.Length - 16000;
                if (safeCut > 0 && safeCut < _systemLogText.Length && char.IsLowSurrogate(_systemLogText[safeCut]))
                {
                    safeCut++;
                }
                _systemLogText = _systemLogText[safeCut..];
            }
            SystemLogText = string.IsNullOrEmpty(_systemLogText)
                ? line
                : _systemLogText + Environment.NewLine + line;
        });
    }

    private void SyncJobRowsFromManager()
    {
        string? prevSelectedId = SelectedJobRow?.JobId;
        var modelList = _queueManager.GetJobsSnapshot();

        if (JobRows.Count == modelList.Count &&
            JobRows.Select(r => r.JobId).SequenceEqual(modelList.Select(m => m.JobId)))
        {
            foreach (var row in JobRows)
                row.Refresh();
            NotifyCommandStatesChanged();
            return;
        }

        JobRows.Clear();
        foreach (BoxJob job in modelList)
        {
            JobRows.Add(new JobRowViewModel(job));
        }

        if (prevSelectedId != null)
        {
            SelectedJobRow = JobRows.FirstOrDefault(r => r.JobId == prevSelectedId) ?? JobRows.FirstOrDefault();
        }
        else if (SelectedJobRow == null && JobRows.Count > 0)
        {
            SelectedJobRow = JobRows[0];
        }

        NotifyCommandStatesChanged();
    }

    private void RefreshSelectedJobParts()
    {
        int? prevPartNum = SelectedPart?.PartNumber;
        var parts = SelectedJobRow?.Model.Parts ?? [];

        if (SelectedJobParts.Count == parts.Count &&
            SelectedJobParts.Select(p => p.VideoOutputPath).SequenceEqual(parts.Select(p => p.VideoOutputPath)))
        {
            OnPropertyChanged(nameof(SelectedPartSummary));
            OnPropertyChanged(nameof(SelectedPartDescription));
            OnPropertyChanged(nameof(HasSelectedJobParts));
            OnPropertyChanged(nameof(HasSelectedPart));
            return;
        }

        SelectedJobParts.Clear();
        foreach (PartResult p in parts)
        {
            SelectedJobParts.Add(p);
        }

        SelectedPart = prevPartNum.HasValue
            ? SelectedJobParts.FirstOrDefault(p => p.PartNumber == prevPartNum.Value) ?? SelectedJobParts.FirstOrDefault()
            : SelectedJobParts.FirstOrDefault();

        OnPropertyChanged(nameof(HasSelectedJobParts));
        OnPropertyChanged(nameof(HasSelectedPart));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
