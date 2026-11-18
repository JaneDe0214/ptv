using System.Diagnostics;
using System.Text.Json;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class AppPersistedSettings
{
    public string DefaultOutputRoot { get; set; } = string.Empty;
    public double DefaultPhotoDurationSeconds { get; set; } = 4.0;
    public string PreferredEncoderId { get; set; } = "auto";
    public bool AutoResumeQueueOnStartup { get; set; } = true;
    public bool CleanSegmentCacheAfterMerge { get; set; } = true;
}

/// <summary>
/// 多工作佇列、隨時暫停與跨開機斷點續傳管理中樞：
/// 支援多任務排隊、即時硬體雙引擎並行加速、安全暫停（立即終止當前暫存切片並保留所有已完成切片）、
/// 以及下次開機啟動自動從上次中斷處接續。
/// </summary>
public sealed class JobQueueManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly HardwareAcceleratorService _hwService;
    private readonly MediaScannerService _scanner = new();
    private readonly SegmentTranscoderService _transcoder = new();
    private readonly PartSplitterAndChapterService _partAssembler = new();

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _saveSemaphore = new(1, 1);
    private CancellationTokenSource? _workerCts;
    private Task? _workerLoopTask;

    public List<BoxJob> Jobs { get; private set; } = [];
    public AppPersistedSettings Settings { get; private set; } = new();
    public bool IsRunning => _workerLoopTask is { IsCompleted: false };

    public event Action? StateChanged;
    public event Action<string>? LogEmitted;

    public JobQueueManager(HardwareAcceleratorService hwService)
    {
        _hwService = hwService;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        LoadSettings();
        await LoadQueueStateAsync(ct).ConfigureAwait(false);
    }

    public void LoadSettings()
    {
        try
        {
            if (File.Exists(PortableEnvironment.AppSettingsFilePath))
            {
                string json = File.ReadAllText(PortableEnvironment.AppSettingsFilePath, PortableEnvironment.Utf8NoBom);
                var loaded = JsonSerializer.Deserialize<AppPersistedSettings>(json);
                if (loaded != null)
                {
                    Settings = loaded;
                }
            }
        }
        catch
        {
            Settings = new AppPersistedSettings();
        }
    }

    public void SaveSettings()
    {
        try
        {
            string json = JsonSerializer.Serialize(Settings, JsonOptions);
            PortableEnvironment.AtomicWriteAllText(PortableEnvironment.AppSettingsFilePath, json);
        }
        catch
        {
            // Ignore
        }
    }

    public async Task LoadQueueStateAsync(CancellationToken ct = default)
    {
        if (!File.Exists(PortableEnvironment.QueueStateFilePath))
            return;

        try
        {
            string json = await File.ReadAllTextAsync(PortableEnvironment.QueueStateFilePath, PortableEnvironment.Utf8NoBom, ct)
                .ConfigureAwait(false);
            var loadedJobs = JsonSerializer.Deserialize<List<BoxJob>>(json);
            if (loadedJobs == null)
                return;

            lock (_stateLock)
            {
                foreach (BoxJob job in loadedJobs)
                {
                    // 若上次電腦關機或斷電時處於執行中狀態，安全轉為待接續狀態
                    if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                    {
                        job.Status = JobStatus.Paused;
                        job.StatusDetail = $"上次工作未完成已安全保留進度 ({job.CompletedItems}/{job.TotalItems})，隨時可繼續";
                    }

                    foreach (MediaItem item in job.Items)
                    {
                        if (item.Status == SegmentStatus.Processing)
                            item.Status = SegmentStatus.Pending;
                    }

                    RecalculateJobCounters(job);
                }

                Jobs = loadedJobs;
            }

            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            EmitLog($"讀取歷史佇列狀態時發生例外（已安全略過）：{ex.Message}");
        }
    }

    public async Task SaveQueueStateAsync()
    {
        await _saveSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            string json;
            lock (_stateLock)
            {
                json = JsonSerializer.Serialize(Jobs, JsonOptions);
            }
            PortableEnvironment.AtomicWriteAllText(PortableEnvironment.QueueStateFilePath, json);
        }
        catch (Exception ex)
        {
            EmitLog($"儲存佇列狀態失敗：{ex.Message}");
        }
        finally
        {
            _saveSemaphore.Release();
        }
    }

    public BoxJob EnqueueNewJob(
        string sourceFolder,
        string outputFolder,
        string qualityPresetId,
        string preferredEncoderId,
        double photoDurationSeconds,
        double? customMaxPartDurationSec = null,
        long? customMaxPartSizeBytes = null,
        bool cleanCacheOnComplete = true)
    {
        string cleanSource = Path.GetFullPath(sourceFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string folderTitle = Path.GetFileName(cleanSource);
        if (string.IsNullOrWhiteSpace(folderTitle))
            folderTitle = "YT8KBox";

        var job = new BoxJob
        {
            Title = folderTitle,
            SourceFolderPath = cleanSource,
            OutputFolderPath = Path.GetFullPath(outputFolder),
            QualityPresetId = qualityPresetId,
            PreferredEncoderId = string.IsNullOrWhiteSpace(preferredEncoderId) ? "auto" : preferredEncoderId,
            PhotoDurationSeconds = Math.Clamp(photoDurationSeconds, 0.5, 600.0),
            CleanCacheOnComplete = cleanCacheOnComplete
        };

        if (customMaxPartDurationSec.HasValue)
            job.MaxPartDurationSeconds = customMaxPartDurationSec.Value;
        if (customMaxPartSizeBytes.HasValue)
            job.MaxPartSizeBytes = customMaxPartSizeBytes.Value;

        lock (_stateLock)
        {
            Jobs.Add(job);
        }

        _ = SaveQueueStateAsync();
        EmitLog($"已加入工作佇列：「{job.Title}」({QualityPreset.GetByIdOrDefault(qualityPresetId).DisplayName})");
        NotifyStateChanged();
        return job;
    }

    public void StartOrResumeQueue()
    {
        lock (_stateLock)
        {
            foreach (BoxJob job in Jobs)
            {
                if (job.Status == JobStatus.Paused)
                {
                    job.Status = JobStatus.Pending;
                    job.StatusDetail = $"排隊接續中 ({job.CompletedItems}/{job.TotalItems})";
                }
            }

            if (_workerLoopTask is { IsCompleted: false })
            {
                NotifyStateChanged();
                return;
            }

            _workerCts = new CancellationTokenSource();
            _workerLoopTask = Task.Run(() => RunQueueLoopAsync(_workerCts.Token));
        }

        NotifyStateChanged();
    }

    public async Task PauseQueueAsync()
    {
        CancellationTokenSource? cts;
        Task? runningTask;
        lock (_stateLock)
        {
            cts = _workerCts;
            runningTask = _workerLoopTask;
        }

        if (cts != null)
        {
            EmitLog("正在安全暫停佇列並儲存目前切片檢查點...");
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (runningTask != null)
        {
            try
            {
                await runningTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 預期內的暫停取消
            }
        }

        lock (_stateLock)
        {
            foreach (BoxJob job in Jobs)
            {
                if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging or JobStatus.Pending)
                {
                    if (job.CompletedItems > 0 || job.Items.Count > 0)
                    {
                        job.Status = JobStatus.Paused;
                        job.StatusDetail = $"已暫停 — 已完成 {job.CompletedItems}/{job.TotalItems}，下次開機或點擊繼續可立即接續";
                    }
                }
            }
        }

        await SaveQueueStateAsync().ConfigureAwait(false);
        NotifyStateChanged();
        EmitLog("工作佇列已安全暫停，所有已完成進度皆已寫入磁碟。");
    }

    public async Task WaitForIdleAsync()
    {
        Task? t;
        lock (_stateLock)
        {
            t = _workerLoopTask;
        }
        if (t != null)
        {
            await t.ConfigureAwait(false);
        }
    }

    public void MoveJob(string jobId, int delta)
    {
        lock (_stateLock)
        {
            int idx = Jobs.FindIndex(j => j.JobId == jobId);
            if (idx < 0) return;
            if (Jobs[idx].Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return; // 執行中的項目不移動

            int targetIdx = Math.Clamp(idx + delta, 0, Jobs.Count - 1);
            if (targetIdx == idx) return;
            if (Jobs[targetIdx].Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return;

            (Jobs[idx], Jobs[targetIdx]) = (Jobs[targetIdx], Jobs[idx]);
        }

        _ = SaveQueueStateAsync();
        NotifyStateChanged();
    }

    public void RemoveJob(string jobId, bool deleteCache = true)
    {
        BoxJob? target;
        lock (_stateLock)
        {
            target = Jobs.FirstOrDefault(j => j.JobId == jobId);
            if (target == null) return;
            if (target.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return; // 請先暫停再移除執行中任務

            Jobs.Remove(target);
        }

        if (deleteCache)
        {
            string jobCacheDir = GetJobSegmentCacheDirectory(jobId);
            try
            {
                if (Directory.Exists(jobCacheDir))
                    Directory.Delete(jobCacheDir, recursive: true);
            }
            catch { }
        }

        _ = SaveQueueStateAsync();
        NotifyStateChanged();
    }

    public void RetryFailedJob(string jobId)
    {
        lock (_stateLock)
        {
            var job = Jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null) return;

            foreach (var item in job.Items.Where(i => i.Status == SegmentStatus.Failed))
            {
                item.Status = SegmentStatus.Pending;
                item.ErrorMessage = null;
            }

            job.LastError = null;
            job.Status = JobStatus.Pending;
            RecalculateJobCounters(job);
            job.StatusDetail = "準備重試未完成項目...";
        }

        _ = SaveQueueStateAsync();
        StartOrResumeQueue();
    }

    public static string GetJobSegmentCacheDirectory(string jobId) =>
        Path.Combine(PortableEnvironment.WorkCacheDirectory, jobId, "segments");

    private async Task RunQueueLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            BoxJob? nextJob;
            lock (_stateLock)
            {
                nextJob = Jobs.FirstOrDefault(j => j.Status == JobStatus.Pending);
            }

            if (nextJob == null)
                break;

            try
            {
                await ExecuteSingleJobAsync(nextJob, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                nextJob.Status = JobStatus.Failed;
                nextJob.LastError = ex.Message;
                nextJob.StatusDetail = $"錯誤：{ex.Message}";
                EmitLog($"任務「{nextJob.Title}」發生錯誤：{ex.Message}");
                await SaveQueueStateAsync().ConfigureAwait(false);
                NotifyStateChanged();
            }
        }

        NotifyStateChanged();
    }

    private async Task ExecuteSingleJobAsync(BoxJob job, CancellationToken ct)
    {
        job.StartedAt ??= DateTime.Now;
        QualityPreset preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
        string jobSegmentDir = GetJobSegmentCacheDirectory(job.JobId);
        Directory.CreateDirectory(jobSegmentDir);

        // 1. 若尚未掃描過媒體清單，執行高速時間順序掃描
        if (job.Items.Count == 0)
        {
            job.Status = JobStatus.Scanning;
            job.StatusDetail = "正在掃描資料夾並解析 EXIF / 影片時間軸...";
            NotifyStateChanged();
            EmitLog($"開始掃描資料夾：{job.SourceFolderPath}");

            var scanProgress = new Progress<(int Scanned, int Total, string CurrentFile)>(p =>
            {
                job.StatusDetail = $"正在解析拍攝時間 ({p.Scanned}/{p.Total})：{p.CurrentFile}";
                NotifyStateChanged();
            });

            job.Items = await _scanner.ScanFolderAsync(
                job.SourceFolderPath,
                job.MaxPartDurationSeconds,
                scanProgress,
                ct).ConfigureAwait(false);

            job.TotalItems = job.Items.Count;
            if (job.TotalItems == 0)
            {
                throw new InvalidOperationException("所選資料夾內沒有找到任何受支援的照片或影片檔案。");
            }

            EmitLog($"掃描完成：共找到 {job.TotalItems} 個照片/影片項目，已嚴格依拍攝時間順序排列。");
            await SaveQueueStateAsync().ConfigureAwait(false);
        }

        // 2. 探測並鎖定硬體加速編碼器（確保斷點續傳前後所有切片使用完全相同的編碼器規格）
        var hwSummary = await _hwService.GetCapabilitiesAsync(forceReprobe: false, ct).ConfigureAwait(false);
        string requestedEnc = !string.IsNullOrEmpty(job.LockedFfmpegEncoder)
            ? job.LockedFfmpegEncoder
            : job.PreferredEncoderId;

        HardwareEncoderInfo encoder = _hwService.SelectBestEncoder(hwSummary, preset, requestedEnc);
        if (string.IsNullOrEmpty(job.LockedFfmpegEncoder))
        {
            job.LockedFfmpegEncoder = encoder.FfmpegEncoderName;
            job.LockedUse10Bit = preset.Use10Bit && encoder.Supports10Bit;
            await SaveQueueStateAsync().ConfigureAwait(false);
        }

        bool actualUse10Bit = job.LockedUse10Bit;
        EmitLog($"任務「{job.Title}」啟用編碼引擎：{encoder.DisplayName} ({preset.Width}×{preset.Height} @{preset.Fps}fps {(actualUse10Bit ? "10-bit" : "8-bit")})");

        // 3. 驗證磁碟上已完成的快取切片，支援關機後秒速續傳
        VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
        RecalculateJobCounters(job);
        job.Status = JobStatus.Processing;
        NotifyStateChanged();

        var pendingItems = job.Items
            .Where(i => i.Status != SegmentStatus.Completed)
            .OrderBy(i => i.Index)
            .ToList();

        var sw = Stopwatch.StartNew();
        int initialDone = job.CompletedItems;
        int newlyProcessed = 0;

        int workerCount = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);

        await Parallel.ForEachAsync(pendingItems, new ParallelOptions
        {
            MaxDegreeOfParallelism = workerCount,
            CancellationToken = ct
        }, async (item, token) =>
        {
            try
            {
                await _transcoder.TranscodeItemAsync(
                    item,
                    preset,
                    encoder,
                    actualUse10Bit,
                    job.PhotoDurationSeconds,
                    jobSegmentDir,
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception itemEx)
            {
                // 單一損毀檔案記錄失敗但不炸毀整個數千張照片的備份箱任務
                EmitLog($"[警告] 檔案處理略過 ({item.FileName})：{itemEx.Message}");
            }

            int doneNow = Interlocked.Increment(ref newlyProcessed);
            lock (_stateLock)
            {
                RecalculateJobCounters(job);
                double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                double itemsPerSec = doneNow / elapsedSec;
                int remaining = Math.Max(0, pendingItems.Count - doneNow);
                string etaText = itemsPerSec > 0.01
                    ? FormatEta(TimeSpan.FromSeconds(remaining / itemsPerSec))
                    : "計算中";

                job.StatusDetail =
                    $"[{encoder.FfmpegEncoderName}] 已處理 {job.CompletedItems}/{job.TotalItems} ({job.ProgressPercent:F1}%) ｜ 預估剩餘 {etaText} ｜ 目前：{item.FileName}";
            }

            NotifyStateChanged();

            // 每完成一個切片即持久化檢查點，確保隨時斷電重開機零損失
            await SaveQueueStateAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        RecalculateJobCounters(job);
        if (job.CompletedItems == 0)
        {
            throw new InvalidOperationException("所有檔案皆無法完成解碼或轉碼，請確認來源檔案未損毀。");
        }

        // 4. 自動分 PART 無損封裝與產生 5,000 字內 YouTube 時間導航說明
        job.Status = JobStatus.Merging;
        job.StatusDetail = "正在計算 YouTube 256GB / 12小時分 Part 並無損高速封裝...";
        NotifyStateChanged();

        var mergeProgress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
        {
            job.StatusDetail = p.Message;
            NotifyStateChanged();
        });

        job.Parts = await _partAssembler.AssembleAllPartsAsync(
            job, preset, jobSegmentDir, mergeProgress, ct).ConfigureAwait(false);

        // 5. 完成後清理中繼切片快取以釋放硬碟空間
        if (job.CleanCacheOnComplete)
        {
            try
            {
                string jobRootCache = Path.Combine(PortableEnvironment.WorkCacheDirectory, job.JobId);
                if (Directory.Exists(jobRootCache))
                    Directory.Delete(jobRootCache, recursive: true);
            }
            catch
            {
                // 忽略清理例外
            }
        }

        job.CompletedAt = DateTime.Now;
        job.Status = JobStatus.Completed;
        job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片與 YouTube 時間導航說明檔" +
                           (job.FailedItems > 0 ? $"（略過 {job.FailedItems} 個損毀檔）" : string.Empty);

        EmitLog($"任務「{job.Title}」全部製作完成！共產出 {job.Parts.Count} 個 Part，輸出目錄：{job.OutputFolderPath}");
        await SaveQueueStateAsync().ConfigureAwait(false);
        NotifyStateChanged();
    }

    private static void VerifyExistingSegmentsOnDisk(BoxJob job, QualityPreset preset, string jobSegmentDir)
    {
        foreach (MediaItem item in job.Items)
        {
            string expectedName = Path.ChangeExtension(item.SegmentFileName, preset.ContainerExtension);
            string fullSegPath = Path.Combine(jobSegmentDir, expectedName);
            if (item.Status == SegmentStatus.Completed)
            {
                if (!File.Exists(fullSegPath) || new FileInfo(fullSegPath).Length <= 1024)
                {
                    item.Status = SegmentStatus.Pending;
                }
            }
        }
    }

    private static void RecalculateJobCounters(BoxJob job)
    {
        job.TotalItems = job.Items.Count;
        job.CompletedItems = job.Items.Count(x => x.Status == SegmentStatus.Completed);
        job.FailedItems = job.Items.Count(x => x.Status == SegmentStatus.Failed);
    }

    private static string FormatEta(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}小時{ts.Minutes:D2}分";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}分{ts.Seconds:D2}秒";
        return $"{Math.Max(1, ts.Seconds)}秒";
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();
    private void EmitLog(string message) => LogEmitted?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
}
