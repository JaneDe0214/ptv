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

public sealed class KeyLabelOption<T>
{
    public T Value { get; init; } = default!;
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
    private readonly YouTubeUploadQueueManager _uploadQueue;
    private int _uiRefreshPending;
    private int _uploadUiRefreshPending;
    private bool _isOutputFolderUserModified;
    private bool _suppressOutputUserModifiedFlag;
    private bool _isProbingHardware;
    private bool _isQueueControlBusy;
    private bool _isYouTubeAuthBusy;
    private bool _isClosing;

    public IReadOnlyList<QualityPreset> QualityPresets => QualityPreset.AllPresets;
    public IReadOnlyList<ThemeChoiceOption> ThemeOptions { get; } =
    [
        new() { Preference = AppThemePreference.System, DisplayLabel = "🖥️ 主題：跟隨裝置" },
        new() { Preference = AppThemePreference.Dark,   DisplayLabel = "🌙 主題：深色模式" },
        new() { Preference = AppThemePreference.Light,  DisplayLabel = "☀️ 主題：淺色模式" }
    ];
    public IReadOnlyList<KeyLabelOption<string>> PreviewModeOptions { get; } =
    [
        new() { Value = "desc", DisplayLabel = "📑 YouTube 說明導航 (5000字內)" },
        new() { Value = "full_txt", DisplayLabel = "📄 完整時間軸清單 (零遺漏)" },
        new() { Value = "srt", DisplayLabel = "📝 SRT 字幕備註預覽 (.srt)" }
    ];
    public IReadOnlyList<KeyLabelOption<string>> YouTubePrivacyOptions { get; } =
    [
        new() { Value = "private", DisplayLabel = "🔒 私人 (推薦・免費個人專案無限制)" },
        new() { Value = "unlisted", DisplayLabel = "🔗 不公開 (僅持連結可看)" },
        new() { Value = "public", DisplayLabel = "🌍 公開" }
    ];
    public IReadOnlyList<KeyLabelOption<int>> YouTubeChunkOptions { get; } =
    [
        new() { Value = 16, DisplayLabel = "16 MB 分塊 (一般寬頻)" },
        new() { Value = 32, DisplayLabel = "32 MB 分塊 (中高速寬頻)" },
        new() { Value = 64, DisplayLabel = "64 MB 分塊 (極速推薦)" },
        new() { Value = 128, DisplayLabel = "128 MB 分塊 (千兆光纖)" }
    ];
    public IReadOnlyList<KeyLabelOption<int>> YouTubeConcurrencyOptions { get; } =
    [
        new() { Value = 1, DisplayLabel = "1 卷上傳 (穩定省流)" },
        new() { Value = 2, DisplayLabel = "2 卷並行 (推薦吃滿頻寬)" },
        new() { Value = 3, DisplayLabel = "3 卷並行 (千兆滿速)" }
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
                if (!value && _pauseAfterEachPart)
                {
                    PauseAfterEachPart = false;
                }
                if (!value && _directMergeWhenRamFull)
                {
                    DirectMergeWhenRamFull = false;
                }
            }
        }
    }

    private bool _pauseAfterEachPart;
    public bool PauseAfterEachPart
    {
        get => _pauseAfterEachPart;
        set
        {
            if (_pauseAfterEachPart != value)
            {
                _pauseAfterEachPart = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.PauseAfterEachPart = value);
                if (value && !_cleanCacheOnComplete)
                {
                    CleanCacheOnComplete = true;
                }
                // 即時同步至所有尚未完成之佇列任務（讓使用者在任務執行或暫停中途勾選也能立刻生效！）
                _queueManager.MutateStateUnderLock(() =>
                {
                    foreach (BoxJob j in _queueManager.GetJobsSnapshot())
                    {
                        if (j.Status != JobStatus.Completed)
                        {
                            j.PauseAfterEachPart = value;
                            if (value) j.CleanCacheOnComplete = true;
                        }
                    }
                });
                _ = _queueManager.PersistStateNowAsync(throttled: true);
            }
        }
    }

    private bool _directMergeWhenRamFull = true;
    public bool DirectMergeWhenRamFull
    {
        get => _directMergeWhenRamFull;
        set
        {
            if (_directMergeWhenRamFull != value)
            {
                _directMergeWhenRamFull = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.DirectMergeWhenRamFull = value);
                if (value && !_cleanCacheOnComplete)
                {
                    CleanCacheOnComplete = true;
                }
                // 即時同步至所有尚未完成之佇列任務（執行或暫停中途切換皆立即生效）
                _queueManager.MutateStateUnderLock(() =>
                {
                    foreach (BoxJob j in _queueManager.GetJobsSnapshot())
                    {
                        if (j.Status != JobStatus.Completed)
                        {
                            j.DirectMergeWhenRamFull = value;
                            if (value) j.CleanCacheOnComplete = true;
                        }
                    }
                });
                _ = _queueManager.PersistStateNowAsync(throttled: true);
            }
        }
    }

    public string RamCacheStatusText => _queueManager.GetLiveRamCacheSummaryText();
    public Visibility RamCacheStatusVisibility =>
        string.IsNullOrWhiteSpace(RamCacheStatusText) ? Visibility.Collapsed : Visibility.Visible;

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
                OnPropertyChanged(nameof(SelectedPartPreviewText));
                OnPropertyChanged(nameof(SelectedPartUploadDetail));
                OnPropertyChanged(nameof(HasSelectedPart));
                OnPropertyChanged(nameof(HasSelectedPartVideoOnDisk));
                OnPropertyChanged(nameof(CanDeleteSelectedPartLocalVideo));
                OnPropertyChanged(nameof(CanRebuildSelectedPart));
                OnPropertyChanged(nameof(CanUpgradeSelectedPartSrt));
                OnPropertyChanged(nameof(HasSelectedPartSrt));
                OnPropertyChanged(nameof(HasSelectedPartCsv));
                NotifyYouTubeCommandStatesChanged();
            }
        }
    }

    private KeyLabelOption<string> _selectedPreviewMode = null!;
    public KeyLabelOption<string> SelectedPreviewMode
    {
        get => _selectedPreviewMode;
        set
        {
            if (_selectedPreviewMode != value && value != null)
            {
                _selectedPreviewMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedPartPreviewText));
            }
        }
    }

    private KeyLabelOption<string> _selectedYouTubePrivacy = null!;
    public KeyLabelOption<string> SelectedYouTubePrivacy
    {
        get => _selectedYouTubePrivacy;
        set
        {
            if (_selectedYouTubePrivacy != value && value != null)
            {
                _selectedYouTubePrivacy = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.YouTubePrivacyStatus = value.Value);
            }
        }
    }

    private KeyLabelOption<int> _selectedYouTubeChunk = null!;
    public KeyLabelOption<int> SelectedYouTubeChunk
    {
        get => _selectedYouTubeChunk;
        set
        {
            if (_selectedYouTubeChunk != value && value != null)
            {
                _selectedYouTubeChunk = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.YouTubeUploadChunkMb = value.Value);
            }
        }
    }

    private KeyLabelOption<int> _selectedYouTubeConcurrency = null!;
    public KeyLabelOption<int> SelectedYouTubeConcurrency
    {
        get => _selectedYouTubeConcurrency;
        set
        {
            if (_selectedYouTubeConcurrency != value && value != null)
            {
                _selectedYouTubeConcurrency = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.YouTubeMaxConcurrentUploads = value.Value);
            }
        }
    }

    private bool _youTubeUploadSrtCaption = true;
    public bool YouTubeUploadSrtCaption
    {
        get => _youTubeUploadSrtCaption;
        set
        {
            if (_youTubeUploadSrtCaption != value)
            {
                _youTubeUploadSrtCaption = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.YouTubeUploadSrtCaption = value);
            }
        }
    }

    private bool _autoUploadToYouTube;
    public bool AutoUploadToYouTube
    {
        get => _autoUploadToYouTube;
        set
        {
            if (_autoUploadToYouTube != value)
            {
                _autoUploadToYouTube = value;
                OnPropertyChanged();
                _queueManager.UpdateSettings(s => s.AutoUploadToYouTubeAfterMerge = value);
            }
        }
    }

    public bool HasSelectedJobParts => SelectedJobParts.Count > 0;
    public bool HasSelectedPart => SelectedPart != null;
    public bool HasSelectedPartVideoOnDisk =>
        SelectedPart != null &&
        !string.IsNullOrWhiteSpace(SelectedPart.VideoOutputPath) &&
        File.Exists(PortableEnvironment.ToExtendedSyntaxPath(SelectedPart.VideoOutputPath));
    public bool CanDeleteSelectedPartLocalVideo =>
        !_isClosing &&
        !_isQueueControlBusy &&
        SelectedJobRow != null &&
        SelectedPart != null &&
        SelectedPart.YouTubeUploadStatus != YouTubeUploadStatus.Uploading &&
        HasSelectedPartVideoOnDisk;
    public bool CanRebuildSelectedPart =>
        !_isClosing &&
        !_isQueueControlBusy &&
        SelectedJobRow != null &&
        !SelectedJobRow.IsActivelyRunning &&
        SelectedPart != null &&
        SelectedPart.YouTubeUploadStatus != YouTubeUploadStatus.Uploading;
    public bool CanFlushCompletedSegmentsAsPart
    {
        get
        {
            if (_isClosing || _isQueueControlBusy || SelectedJobRow == null || SelectedJobRow.IsActivelyRunning)
                return false;
            var (cnt, _) = _queueManager.GetFlushableUnmergedSegmentsInfo(SelectedJobRow.JobId);
            return cnt > 0;
        }
    }
    public string FlushSegmentsButtonTooltip
    {
        get
        {
            if (SelectedJobRow == null)
                return "在任務暫停時，可將目前已轉碼完成的暫存切片立即合併為一卷 Part 並刪除暫存檔以騰出硬碟空間";
            var (cnt, bytes) = _queueManager.GetFlushableUnmergedSegmentsInfo(SelectedJobRow.JobId);
            if (cnt <= 0)
                return "目前尚無已轉碼完成且未合併的連續暫存切片（請先暫停執行中任務）";
            string sz = bytes >= 1_000_000_000L ? $"{bytes / 1_000_000_000.0:F2} GB" : $"{bytes / 1_000_000.0:F1} MB";
            return $"立即將目前已完成的 {cnt} 筆連續切片（約 {sz}）逐卷無損封裝為完整 Part 並即時清除暫存檔，方便先上傳雲端並刪檔騰出空間！";
        }
    }
    private bool _isUpgradingSrt;
    public bool CanUpgradeSelectedPartSrt =>
        !_isClosing &&
        !_isUpgradingSrt &&
        SelectedJobRow != null &&
        SelectedPart != null;
    public bool HasSelectedPartSrt => SelectedPart != null && !string.IsNullOrWhiteSpace(SelectedPart.SrtSubtitlePath) && File.Exists(PortableEnvironment.ToExtendedSyntaxPath(SelectedPart.SrtSubtitlePath));
    public bool HasSelectedPartCsv => SelectedPart != null && !string.IsNullOrWhiteSpace(SelectedPart.FullTimelineCsvPath) && File.Exists(PortableEnvironment.ToExtendedSyntaxPath(SelectedPart.FullTimelineCsvPath));

    public bool IsYouTubeAuthenticated => _uploadQueue.Service.IsAuthenticated;
    public bool CanYouTubeSignIn => !_isClosing && !_isYouTubeAuthBusy && _uploadQueue.Service.HasClientCredentials;
    public bool CanYouTubeSignOut => !_isClosing && !_isYouTubeAuthBusy && _uploadQueue.Service.IsAuthenticated;
    public bool CanUploadSelectedPart => !_isClosing && _uploadQueue.Service.IsAuthenticated && SelectedJobRow != null && SelectedPart != null && HasSelectedPartVideoOnDisk && SelectedPart.YouTubeUploadStatus != YouTubeUploadStatus.Uploading && SelectedPart.YouTubeUploadStatus != YouTubeUploadStatus.Completed;
    public bool CanUploadAllJobParts => !_isClosing && _uploadQueue.Service.IsAuthenticated && SelectedJobRow != null && SelectedJobParts.Any(p => p.YouTubeUploadStatus != YouTubeUploadStatus.Completed && !string.IsNullOrWhiteSpace(p.VideoOutputPath) && File.Exists(PortableEnvironment.ToExtendedSyntaxPath(p.VideoOutputPath)));
    public bool CanPauseYouTubeUploads => !_isClosing && _uploadQueue.IsUploading;
    public bool CanOpenUploadedYouTubeUrl => SelectedPart != null && !string.IsNullOrWhiteSpace(SelectedPart.YouTubeVideoUrl);

    public string YouTubeAuthStatusText
    {
        get
        {
            if (_isYouTubeAuthBusy)
                return "正在開啟瀏覽器等待 Google／YouTube OAuth 2.0 授權確認...";
            if (_uploadQueue.Service.IsAuthenticated)
            {
                string ch = _uploadQueue.Service.ConnectedChannelTitle;
                return string.IsNullOrWhiteSpace(ch)
                    ? "✅ 已綁定 Google／YouTube 帳號（DPAPI 加密保存，永久免重登）"
                    : $"✅ 已綁定 YouTube 頻道：{ch}（DPAPI 加密保存，免重登）";
            }
            if (_uploadQueue.Service.HasClientCredentials)
                return $"🔑 已匯入 Google OAuth 金鑰（{_uploadQueue.Service.ClientIdPreview}），請點擊「登入綁定 YouTube」";
            return "未綁定 YouTube API（請先點「免費設定教學」取得個人免費 client_secret.json 後匯入）";
        }
    }

    public string YouTubeLiveSummary => _uploadQueue.LiveStatusSummary;
    public double YouTubeUploadProgressPercent => _uploadQueue.OverallProgressPercent;

    public string SelectedPartUploadDetail
    {
        get
        {
            if (SelectedPart == null)
                return "請從上方任務佇列選擇已完成的箱子任務，即可一鍵高速續傳至 YouTube（自動帶入標題、5,000 字時間軸目錄、私人隱私權與 SRT CC 字幕）。";

            string status = SelectedPart.UploadStatusDisplay;
            string urlPart = string.IsNullOrWhiteSpace(SelectedPart.YouTubeVideoUrl) ? string.Empty : $" ｜ 連結：{SelectedPart.YouTubeVideoUrl}";
            string errPart = string.IsNullOrWhiteSpace(SelectedPart.YouTubeUploadError) ? string.Empty : $" ｜ 備註：{SelectedPart.YouTubeUploadError}";
            return $"{SelectedPart.DisplayLabel} ｜ 狀態：{status}{urlPart}{errPart}";
        }
    }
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
            string deletedTag = SelectedPart.LocalVideoDeletedByUser ? " ｜ 🗑️ 本機影片已刪除釋放空間（進度已鎖定）" : string.Empty;
            string extraTag = !string.IsNullOrWhiteSpace(SelectedPart.SrtSubtitlePath) ? " ｜ 已產出 .srt + 完整清單" : string.Empty;
            string ytTag = SelectedPart.YouTubeUploadStatus != YouTubeUploadStatus.NotUploaded ? $" ｜ YT：{SelectedPart.UploadStatusDisplay}" : string.Empty;
            return $"{SelectedPart.DisplayLabel} ｜ 容量：{sizeStr} ｜ 總長：{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2} ｜ 說明：{SelectedPart.DescriptionCharCount} / 5000 字{deletedTag}{extraTag}{ytTag}";
        }
    }

    public string SelectedPartDescription =>
        SelectedPart?.YouTubeDescription ?? "（請從上方工作佇列選取已完成的任務以檢視並一鍵複製 YouTube 時間導航目錄）";

    public string SelectedPartPreviewText
    {
        get
        {
            if (SelectedPart == null)
                return "（請從上方工作佇列選取已完成的任務以檢視 YouTube 時間導航目錄、完整時間軸檔案清單與 .srt 字幕備註）";

            string mode = SelectedPreviewMode?.Value ?? "desc";
            if (mode == "desc")
                return SelectedPartDescription;

            string? path = mode == "srt" ? SelectedPart.SrtSubtitlePath : SelectedPart.FullTimelineTxtPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(path)))
            {
                return mode == "srt"
                    ? "（此歷史分卷尚未產生 .srt 字幕檔；新版封裝的所有箱子皆會自動產生同名 .srt 字幕備註）"
                    : "（此歷史分卷尚未產生完整時間軸清單；新版封裝的所有箱子皆會自動產生零遺漏 TXT / CSV 清單）";
            }

            try
            {
                string extPath = PortableEnvironment.ToExtendedSyntaxPath(path);
                long len = new FileInfo(extPath).Length;
                const int maxPreviewBytes = 256 * 1024;
                if (len <= maxPreviewBytes)
                {
                    return File.ReadAllText(extPath, System.Text.Encoding.UTF8);
                }

                using var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buf = new byte[maxPreviewBytes];
                int read = fs.Read(buf, 0, buf.Length);
                string partial = System.Text.Encoding.UTF8.GetString(buf, 0, read);
                int lastNl = partial.LastIndexOf('\n');
                if (lastNl > 0) partial = partial[..lastNl];
                return partial + $"\n\n...（檔案總大小 {len / 1024.0:F1} KB，上方僅預覽前段內容；請點擊上方「開啟 SRT」或「完整清單(CSV)」按鈕以檢視全部內容）";
            }
            catch (Exception ex)
            {
                return $"（無法讀取預覽檔：{ex.Message}）";
            }
        }
    }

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

        _uploadQueue = new YouTubeUploadQueueManager(_queueManager);
        _uploadQueue.UploadStateChanged += OnUploadQueueStateChanged;
        _uploadQueue.LogEmitted += line => OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] {line}");

        _queueManager.StateChanged += OnQueueManagerStateChanged;
        _queueManager.LogEmitted += OnLogEmitted;

        _selectedThemeOption = ThemeOptions.FirstOrDefault(t => t.Preference == ThemeManager.CurrentPreference) ?? ThemeOptions[0];
        _selectedPreviewMode = PreviewModeOptions[0];
        _selectedYouTubePrivacy = YouTubePrivacyOptions[0];
        _selectedYouTubeChunk = YouTubeChunkOptions[2];       // 64 MB
        _selectedYouTubeConcurrency = YouTubeConcurrencyOptions[1]; // 2 卷並行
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
        _pauseAfterEachPart = _queueManager.Settings.PauseAfterEachPart;
        _directMergeWhenRamFull = _queueManager.Settings.DirectMergeWhenRamFull;
        _selectedYouTubePrivacy = YouTubePrivacyOptions.FirstOrDefault(x => x.Value == _queueManager.Settings.YouTubePrivacyStatus) ?? YouTubePrivacyOptions[0];
        _selectedYouTubeChunk = YouTubeChunkOptions.FirstOrDefault(x => x.Value == _queueManager.Settings.YouTubeUploadChunkMb) ?? YouTubeChunkOptions[2];
        _selectedYouTubeConcurrency = YouTubeConcurrencyOptions.FirstOrDefault(x => x.Value == _queueManager.Settings.YouTubeMaxConcurrentUploads) ?? YouTubeConcurrencyOptions[1];
        _youTubeUploadSrtCaption = _queueManager.Settings.YouTubeUploadSrtCaption;
        _autoUploadToYouTube = _queueManager.Settings.AutoUploadToYouTubeAfterMerge;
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
        OnPropertyChanged(nameof(PauseAfterEachPart));
        OnPropertyChanged(nameof(DirectMergeWhenRamFull));
        OnPropertyChanged(nameof(RamCacheStatusText));
        OnPropertyChanged(nameof(RamCacheStatusVisibility));
        OnPropertyChanged(nameof(SelectedYouTubePrivacy));
        OnPropertyChanged(nameof(SelectedYouTubeChunk));
        OnPropertyChanged(nameof(SelectedYouTubeConcurrency));
        OnPropertyChanged(nameof(YouTubeUploadSrtCaption));
        OnPropertyChanged(nameof(AutoUploadToYouTube));
        NotifyYouTubeCommandStatesChanged();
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
            cleanCacheOnComplete: CleanCacheOnComplete,
            pauseAfterEachPart: PauseAfterEachPart,
            directMergeWhenRamFull: DirectMergeWhenRamFull);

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

    public async Task<(bool Success, string Message)> FlushSelectedJobSegmentsAsPartNowAsync()
    {
        if (SelectedJobRow == null || _isClosing || _isQueueControlBusy)
            return (false, "請先選取已暫停的任務。");

        string targetJobId = SelectedJobRow.JobId;
        (bool Success, string Message, List<PartResult> CreatedParts) res = (false, string.Empty, []);
        await RunQueueControlOperationAsync(async () =>
        {
            res = await _queueManager.FlushCompletedSegmentsToPartNowAsync(targetJobId);
        });
        SyncJobRowsFromManager();
        RefreshSelectedJobParts();
        NotifyCommandStatesChanged();
        return (res.Success, res.Message);
    }

    public async Task<(bool Success, string Message)> DeleteSelectedPartLocalVideoAsync()
    {
        if (SelectedJobRow == null || SelectedPart == null || _isClosing || _isQueueControlBusy)
            return (false, "請先選取要釋放本機空間的 Part。");

        string targetJobId = SelectedJobRow.JobId;
        int targetPartNo = SelectedPart.PartNumber;
        (bool Success, string Message, long ReclaimedBytes) res = (false, string.Empty, 0);
        await RunQueueControlOperationAsync(async () =>
        {
            res = await _queueManager.DeleteLocalPartVideoKeepRecordsAsync(targetJobId, targetPartNo);
        });
        RefreshSelectedJobParts();
        NotifyCommandStatesChanged();
        return (res.Success, res.Message);
    }

    public async Task<(bool Success, string Message)> RebuildSelectedPartAsync()
    {
        if (SelectedJobRow == null || SelectedPart == null || _isClosing || _isQueueControlBusy)
            return (false, "請先暫停任務並選取要單獨重做的 Part。");

        string targetJobId = SelectedJobRow.JobId;
        int targetPartNo = SelectedPart.PartNumber;
        (bool Success, string Message) res = (false, string.Empty);
        await RunQueueControlOperationAsync(async () =>
        {
            res = await _queueManager.RequestRebuildSpecificPartAsync(targetJobId, targetPartNo);
        });
        SyncJobRowsFromManager();
        RefreshSelectedJobParts();
        NotifyCommandStatesChanged();
        return res;
    }

    public async Task<(bool Success, string Message)> UpgradeSelectedPartSrtAsync()
    {
        if (SelectedJobRow == null || SelectedPart == null || _isClosing || _isUpgradingSrt)
            return (false, "請先選取要升級完整 SRT 字幕的 Part。");

        string targetJobId = SelectedJobRow.JobId;
        int targetPartNo = SelectedPart.PartNumber;
        _isUpgradingSrt = true;
        NotifyCommandStatesChanged();
        try
        {
            var (ok, msg, _) = await _queueManager.RegeneratePartSidecarsWithFullMetadataAsync(targetJobId, targetPartNo);
            RefreshSelectedJobParts();
            OnPropertyChanged(nameof(SelectedPartPreviewText));
            return (ok, msg);
        }
        finally
        {
            _isUpgradingSrt = false;
            NotifyCommandStatesChanged();
        }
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

    public bool TryOpenSelectedSrtFile(out string errorMessage) =>
        TryOpenSidecarFile(SelectedPart?.SrtSubtitlePath, "本 Part 尚未產出 .srt 字幕備註檔。", out errorMessage);

    public bool TryOpenSelectedCsvManifest(out string errorMessage) =>
        TryOpenSidecarFile(SelectedPart?.FullTimelineCsvPath, "本 Part 尚未產出完整時間軸清單 (.csv)。", out errorMessage);

    public bool TryOpenSelectedYouTubeUrl(out string errorMessage)
    {
        errorMessage = string.Empty;
        string? url = SelectedPart?.YouTubeVideoUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            errorMessage = "本 Part 尚未完成 YouTube 上傳。";
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"無法開啟瀏覽器：{ex.Message}";
            return false;
        }
    }

    private static bool TryOpenSidecarFile(string? path, string missingMsg, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(path)))
        {
            errorMessage = missingMsg;
            return false;
        }

        try
        {
            string clean = PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(path)));
            Process.Start(new ProcessStartInfo { FileName = clean, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"無法開啟檔案：{ex.Message}";
            return false;
        }
    }

    public (bool Success, string Message) ImportYouTubeClientSecret(string jsonPath)
    {
        var res = _uploadQueue.Service.ImportClientSecretJson(jsonPath);
        if (res.Success)
        {
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] [YouTube 認證] {res.Message}");
        }
        NotifyYouTubeCommandStatesChanged();
        return res;
    }

    public async Task<(bool Success, string Message)> AuthenticateYouTubeAsync()
    {
        if (_isYouTubeAuthBusy || _isClosing)
            return (false, "目前正在進行 Google 授權中，請稍候。");

        _isYouTubeAuthBusy = true;
        NotifyYouTubeCommandStatesChanged();
        try
        {
            return await _uploadQueue.Service.AuthenticateInteractiveAsync(
                openBrowserAction: null,
                logCallback: msg => OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] {msg}"));
        }
        finally
        {
            _isYouTubeAuthBusy = false;
            NotifyYouTubeCommandStatesChanged();
        }
    }

    public void SignOutYouTube()
    {
        _uploadQueue.Service.SignOut(keepClientCredentials: true);
        OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] [YouTube 認證] 已登出目前綁定的 YouTube 帳號（保留 OAuth 用戶端金鑰，隨時可一鍵重新登入）。");
        NotifyYouTubeCommandStatesChanged();
    }

    public (bool Enqueued, string Message) EnqueueSelectedPartUpload()
    {
        if (SelectedJobRow == null || SelectedPart == null)
            return (false, "請先選取已完成封裝的任務與 Part！");

        var res = _uploadQueue.EnqueuePartUpload(SelectedJobRow.Model, SelectedPart);
        NotifyYouTubeCommandStatesChanged();
        return res;
    }

    public (int Count, string Message) EnqueueSelectedJobAllPartsUpload()
    {
        if (SelectedJobRow == null)
            return (0, "請先從上方佇列選取要上傳的任務！");
        if (!_uploadQueue.Service.IsAuthenticated)
            return (0, "請先匯入 client_secret.json 並點擊「登入綁定 YouTube」！");

        int added = _uploadQueue.EnqueueJobAllParts(SelectedJobRow.Model);
        NotifyYouTubeCommandStatesChanged();
        return added > 0
            ? (added, $"已將「{SelectedJobRow.Title}」的 {added} 卷未上傳影片加入 YouTube 極速續傳佇列！")
            : (0, "此任務目前沒有尚未上傳的 Part（可能全部已上傳或尚未封裝完成）。");
    }

    public Task PauseYouTubeUploadsAsync() => _uploadQueue.PauseAllUploadsAsync();

    public static string GetYouTubeSetupGuideText() =>
        """
        【YouTube Data API v3 免費個人極速上傳：一次性 3 分鐘設定教學】

        為何需要這一步？
        Google 規定任何桌面應用程式上傳 YouTube 都必須透過 OAuth 2.0 授權，且每個 Google Cloud 專案享有免費 10,000 units／天配額（完全免費、不需綁信用卡）。使用自己的免費專案可獨享完整配額、不怕與他人共用額度！

        步驟 1：前往 https://console.cloud.google.com/ 建立新專案（例如命名 YT8KBox）。
        步驟 2：左側選單「API 和服務」→「程式庫」→ 搜尋並啟用「YouTube Data API v3」。
        步驟 3：左側選單「Google Auth Platform（或 OAuth 同意畫面）」：
                · 選擇「外部 (External)」→ 填寫應用程式名稱（如 YT8KBox）與您的 Gmail。
                · 於「測試使用者 (Test users)」新增您自己的 Gmail 帳號。
        步驟 4：左側選單「憑證 (Credentials)」→「建立憑證」→「OAuth 用戶端 ID」：
                · 應用程式類型選擇「桌面應用程式 (Desktop app)」。
                · 建立完成後點擊「下載 JSON」(client_secret_xxx.json)。
        步驟 5：回到 YT8KBox「☁️ YouTube API 極速上傳」分頁：
                · 點「🔑 匯入 client_secret.json」選取剛下載的 JSON 檔。
                · 點「🌐 登入綁定 YouTube」→ 瀏覽器登入 Gmail 並點「繼續／允許」。
                · 授權 Token 會以 Windows DPAPI 加密保存，之後永久免重複登入！

        💡 實用規格說明：
        · 隱私權：Google 免費個人未審核專案預設僅允許上傳為「私人 (Private)」，剛好 100% 符合私人典藏箱需求！
        · 每日免費額度：每部影片 1,600 units ＋ 自動掛載 .srt CC 字幕 400 units ＝ 2,000 units，每天免費可極速傳 5 部（最高 1.25 TB／天），太平洋時間午夜自動重置。
        · 吃滿頻寬密技：建議保持「64 MB 分塊」＋「2 卷並行上傳」，並支援斷線／重開機 308 精準斷點續傳！
        """;

    public async Task ShutdownGracefullyAsync()
    {
        MarkClosing();
        ThemeManager.EffectiveThemeChanged -= OnEffectiveThemeChanged;

        if (_uploadQueue.IsUploading)
        {
            await _uploadQueue.PauseAllUploadsAsync();
        }

        if (_queueManager.IsRunning || _isQueueControlBusy)
        {
            // 關閉視窗或關機時的自動暫停不標記 WasManuallyPaused，以便下次開機自動接續！
            await _queueManager.PauseQueueAsync(isShutdownAutoPause: true);
        }
        else
        {
            await _queueManager.SaveQueueStateAsync(throttled: false);
        }

        _uploadQueue.Dispose();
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

    private void OnUploadQueueStateChanged()
    {
        if (Interlocked.Exchange(ref _uploadUiRefreshPending, 1) == 1)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _uploadUiRefreshPending, 0);
            NotifyYouTubeCommandStatesChanged();
            OnPropertyChanged(nameof(SelectedPartSummary));
        });
    }

    private void NotifyYouTubeCommandStatesChanged()
    {
        OnPropertyChanged(nameof(IsYouTubeAuthenticated));
        OnPropertyChanged(nameof(CanYouTubeSignIn));
        OnPropertyChanged(nameof(CanYouTubeSignOut));
        OnPropertyChanged(nameof(CanUploadSelectedPart));
        OnPropertyChanged(nameof(CanUploadAllJobParts));
        OnPropertyChanged(nameof(CanPauseYouTubeUploads));
        OnPropertyChanged(nameof(CanOpenUploadedYouTubeUrl));
        OnPropertyChanged(nameof(YouTubeAuthStatusText));
        OnPropertyChanged(nameof(YouTubeLiveSummary));
        OnPropertyChanged(nameof(YouTubeUploadProgressPercent));
        OnPropertyChanged(nameof(SelectedPartUploadDetail));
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
        OnPropertyChanged(nameof(HasSelectedPartVideoOnDisk));
        OnPropertyChanged(nameof(CanDeleteSelectedPartLocalVideo));
        OnPropertyChanged(nameof(CanRebuildSelectedPart));
        OnPropertyChanged(nameof(CanUpgradeSelectedPartSrt));
        OnPropertyChanged(nameof(CanFlushCompletedSegmentsAsPart));
        OnPropertyChanged(nameof(FlushSegmentsButtonTooltip));
        OnPropertyChanged(nameof(HasSelectedPartSrt));
        OnPropertyChanged(nameof(HasSelectedPartCsv));
        OnPropertyChanged(nameof(RamCacheStatusText));
        OnPropertyChanged(nameof(RamCacheStatusVisibility));
        NotifyYouTubeCommandStatesChanged();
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
            OnPropertyChanged(nameof(SelectedPartPreviewText));
            OnPropertyChanged(nameof(SelectedPartUploadDetail));
            OnPropertyChanged(nameof(HasSelectedJobParts));
            OnPropertyChanged(nameof(HasSelectedPart));
            OnPropertyChanged(nameof(HasSelectedPartVideoOnDisk));
            OnPropertyChanged(nameof(CanDeleteSelectedPartLocalVideo));
            OnPropertyChanged(nameof(CanRebuildSelectedPart));
            OnPropertyChanged(nameof(CanUpgradeSelectedPartSrt));
            OnPropertyChanged(nameof(HasSelectedPartSrt));
            OnPropertyChanged(nameof(HasSelectedPartCsv));
            NotifyYouTubeCommandStatesChanged();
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
        OnPropertyChanged(nameof(HasSelectedPartVideoOnDisk));
        OnPropertyChanged(nameof(CanDeleteSelectedPartLocalVideo));
        OnPropertyChanged(nameof(CanRebuildSelectedPart));
        OnPropertyChanged(nameof(CanUpgradeSelectedPartSrt));
        OnPropertyChanged(nameof(HasSelectedPartSrt));
        OnPropertyChanged(nameof(HasSelectedPartCsv));
        OnPropertyChanged(nameof(SelectedPartPreviewText));
        NotifyYouTubeCommandStatesChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
