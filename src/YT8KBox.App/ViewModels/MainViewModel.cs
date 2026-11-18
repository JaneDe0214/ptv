using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

namespace YT8KBox.App.ViewModels;

public sealed class EncoderChoiceOption
{
    public string Id { get; init; } = string.Empty;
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
        JobStatus.Completed => "#059669",
        JobStatus.Paused => "#D97706",
        JobStatus.Failed => "#DC2626",
        _ => "#4B5563"
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(PresetSummary));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressLabel));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeColor));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly HardwareAcceleratorService _hwService = new();
    private readonly JobQueueManager _queueManager;

    public IReadOnlyList<QualityPreset> QualityPresets => QualityPreset.AllPresets;
    public ObservableCollection<EncoderChoiceOption> EncoderOptions { get; } = [];
    public ObservableCollection<JobRowViewModel> JobRows { get; } = [];
    public ObservableCollection<PartResult> SelectedJobParts { get; } = [];

    private QualityPreset _selectedPreset = QualityPreset.Default; // 預設自動選中第 1 項最高畫質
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
            }
        }
    }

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

                // 若輸出路徑尚未填寫，智慧帶入來源資料夾同層的 YT8KBox_Output
                if (string.IsNullOrWhiteSpace(OutputFolderPath) && !string.IsNullOrWhiteSpace(value))
                {
                    try
                    {
                        string? parent = Path.GetDirectoryName(value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (!string.IsNullOrWhiteSpace(parent))
                        {
                            OutputFolderPath = Path.Combine(parent, "YT8KBox_Output");
                        }
                    }
                    catch { }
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
                OnPropertyChanged();
            }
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

    private string _maxPartHoursText = "11.96";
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

    private string _maxPartGbText = "252";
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
                _queueManager.Settings.AutoResumeQueueOnStartup = value;
                _queueManager.SaveSettings();
            }
        }
    }

    private bool _autoStartWindowsLogin;
    public bool AutoStartWindowsLogin
    {
        get => _autoStartWindowsLogin;
        set
        {
            if (_autoStartWindowsLogin != value)
            {
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "YT8KBox.exe");
                if (PortableEnvironment.SetAutoStartOnBoot(value, exePath))
                {
                    _autoStartWindowsLogin = value;
                    OnPropertyChanged();
                }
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
                _queueManager.Settings.CleanSegmentCacheAfterMerge = value;
                _queueManager.SaveSettings();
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
            }
        }
    }

    public string SelectedPartSummary
    {
        get
        {
            if (SelectedPart == null)
                return "完成任務後，此處將顯示各 Part 影片資訊與 5,000 字內 YouTube 時間導航說明目錄。";

            double sizeMb = SelectedPart.FileSizeBytes / (1024.0 * 1024.0);
            string sizeStr = sizeMb >= 1024.0 ? $"{sizeMb / 1024.0:F2} GB" : $"{sizeMb:F1} MB";
            TimeSpan ts = TimeSpan.FromSeconds(SelectedPart.TotalDurationSeconds);
            return $"Part {SelectedPart.PartNumber}/{SelectedPart.TotalParts} ｜ 檔案大小：{sizeStr} ｜ 影片總長：{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2} ｜ 說明字數：{SelectedPart.DescriptionCharCount} / 5000 字";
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
        _queueManager.StateChanged += OnQueueManagerStateChanged;
        _queueManager.LogEmitted += OnLogEmitted;

        EncoderOptions.Add(new EncoderChoiceOption
        {
            Id = "auto",
            DisplayLabel = "⚡ 自動最佳晶片硬體加速（優先 Intel / NVIDIA / AMD，不支援則自動 CPU 軟編）"
        });
        SelectedEncoderOption = EncoderOptions[0];
    }

    public async Task InitializeAsync(bool launchedFromWindowsStartup)
    {
        await _queueManager.InitializeAsync();

        _autoResumeOnStartup = _queueManager.Settings.AutoResumeQueueOnStartup;
        _cleanCacheOnComplete = _queueManager.Settings.CleanSegmentCacheAfterMerge;
        _autoStartWindowsLogin = PortableEnvironment.IsAutoStartOnBootEnabled();
        if (!string.IsNullOrWhiteSpace(_queueManager.Settings.DefaultOutputRoot))
        {
            OutputFolderPath = _queueManager.Settings.DefaultOutputRoot;
        }
        else
        {
            OutputFolderPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "YT8KBox_Output");
        }

        OnPropertyChanged(nameof(AutoResumeOnStartup));
        OnPropertyChanged(nameof(CleanCacheOnComplete));
        OnPropertyChanged(nameof(AutoStartWindowsLogin));

        SyncJobRowsFromManager();

        await RefreshHardwareCapabilitiesAsync(forceReprobe: false);

        // 若上次關機有未完成的佇列工作，且開啟了自動接續，自動恢復執行！
        bool hasUnfinished = _queueManager.Jobs.Any(j => j.Status is JobStatus.Paused or JobStatus.Pending);
        if (hasUnfinished && (launchedFromWindowsStartup || AutoResumeOnStartup))
        {
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] 偵測到上次未完成的工作佇列，已自動啟動斷點接續！");
            _queueManager.StartOrResumeQueue();
        }
    }

    public async Task RefreshHardwareCapabilitiesAsync(bool forceReprobe)
    {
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

            string prevId = SelectedEncoderOption?.Id ?? "auto";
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

            SelectedEncoderOption = EncoderOptions.FirstOrDefault(x => x.Id == prevId) ?? EncoderOptions[0];
            OnLogEmitted($"[{DateTime.Now:HH:mm:ss}] 硬體探測完成：{HardwareBadgeText}");
        }
        catch (Exception ex)
        {
            HardwareBadgeText = $"硬體偵測警示：{ex.Message}";
        }
    }

    public bool AddJobFromInputs(bool startImmediately, out string validationError)
    {
        validationError = string.Empty;

        if (string.IsNullOrWhiteSpace(SourceFolderPath) || !Directory.Exists(SourceFolderPath))
        {
            validationError = "請先選擇有效的照片/影片來源資料夾！";
            return false;
        }

        if (string.IsNullOrWhiteSpace(OutputFolderPath))
        {
            validationError = "請指定輸出儲存資料夾！";
            return false;
        }

        if (!double.TryParse(PhotoDurationText, NumberStyles.Float, CultureInfo.InvariantCulture, out double photoSec) ||
            photoSec < 0.5 || photoSec > 600)
        {
            validationError = "每張照片展示秒數請輸入 0.5 ～ 600 之間的數值。";
            return false;
        }

        if (!double.TryParse(MaxPartHoursText, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxHours) ||
            maxHours <= 0.01 || maxHours > 12.0)
        {
            validationError = "單一 Part 時長上限必須大於 0 且不可超過 YouTube 12 小時限制。";
            return false;
        }

        if (!double.TryParse(MaxPartGbText, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxGb) ||
            maxGb <= 0.05 || maxGb > 255.5)
        {
            validationError = "單一 Part 容量上限必須大於 0.05 GB 且不可超過 YouTube 256 GB 限制。";
            return false;
        }

        _queueManager.Settings.DefaultOutputRoot = OutputFolderPath;
        _queueManager.SaveSettings();

        double maxDurSec = Math.Min(43140.0, maxHours * 3600.0);
        long maxBytes = (long)(maxGb * 1024.0 * 1024.0 * 1024.0);

        BoxJob created = _queueManager.EnqueueNewJob(
            sourceFolder: SourceFolderPath,
            outputFolder: OutputFolderPath,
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

    public void StartOrResumeQueue() => _queueManager.StartOrResumeQueue();
    public Task PauseQueueAsync() => _queueManager.PauseQueueAsync();

    public void MoveSelectedJobUp()
    {
        if (SelectedJobRow != null)
            _queueManager.MoveJob(SelectedJobRow.JobId, -1);
    }

    public void MoveSelectedJobDown()
    {
        if (SelectedJobRow != null)
            _queueManager.MoveJob(SelectedJobRow.JobId, +1);
    }

    public void RetrySelectedJob()
    {
        if (SelectedJobRow != null)
            _queueManager.RetryFailedJob(SelectedJobRow.JobId);
    }

    public void RemoveSelectedJob()
    {
        if (SelectedJobRow == null) return;
        string id = SelectedJobRow.JobId;
        _queueManager.RemoveJob(id, deleteCache: true);
    }

    public void OpenSelectedOutputFolder()
    {
        string? folder = SelectedPart != null
            ? Path.GetDirectoryName(SelectedPart.VideoOutputPath)
            : SelectedJobRow?.Model.OutputFolderPath;

        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
        }
    }

    public void PlaySelectedPartVideo()
    {
        string? videoPath = SelectedPart?.VideoOutputPath;
        if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = videoPath,
                UseShellExecute = true
            });
        }
    }

    public async Task ShutdownGracefullyAsync()
    {
        if (_queueManager.IsRunning)
        {
            await _queueManager.PauseQueueAsync();
        }
        else
        {
            await _queueManager.SaveQueueStateAsync();
        }
    }

    private void OnQueueManagerStateChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            SyncJobRowsFromManager();
            RefreshSelectedJobParts();
            OnPropertyChanged(nameof(IsQueueRunning));
        });
    }

    private void OnLogEmitted(string line)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_systemLogText.Length > 24000)
            {
                _systemLogText = _systemLogText[^16000..];
            }
            SystemLogText = string.IsNullOrEmpty(_systemLogText)
                ? line
                : _systemLogText + Environment.NewLine + line;
        });
    }

    private void SyncJobRowsFromManager()
    {
        string? prevSelectedId = SelectedJobRow?.JobId;
        var modelList = _queueManager.Jobs.ToList();

        // 若筆數與順序一致，原地更新屬性以獲得極致滑順 UI 效能與保留焦點
        if (JobRows.Count == modelList.Count &&
            JobRows.Select(r => r.JobId).SequenceEqual(modelList.Select(m => m.JobId)))
        {
            foreach (var row in JobRows)
                row.Refresh();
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
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
