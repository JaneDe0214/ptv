using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class AppPersistedSettings
{
    public string DefaultOutputRoot { get; set; } = string.Empty;
    public double DefaultPhotoDurationSeconds { get; set; } = 4.0;
    public string PreferredEncoderId { get; set; } = "auto";
    public bool AutoResumeQueueOnStartup { get; set; } = true;
    public bool CleanSegmentCacheAfterMerge { get; set; } = true;
    public bool WasManuallyPaused { get; set; }
}

/// <summary>
/// 多工作佇列、隨時暫停與跨開機斷點續傳管理中樞：
/// 具備完整執行緒安全鎖定、節流檢查點寫入、單一執行中任務安全取消移除，以及智慧區分手動暫停與斷電接續。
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
    private CancellationTokenSource? _currentJobCts;
    private string? _currentRunningJobId;
    private Task? _workerLoopTask;
    private long _lastThrottledSaveTick;

    private List<BoxJob> _jobs = [];
    public IReadOnlyList<BoxJob> Jobs => GetJobsSnapshot();

    public AppPersistedSettings Settings { get; private set; } = new();
    public bool IsRunning => _workerLoopTask is { IsCompleted: false };

    public event Action? StateChanged;
    public event Action<string>? LogEmitted;

    public JobQueueManager(HardwareAcceleratorService hwService)
    {
        _hwService = hwService;
    }

    public List<BoxJob> GetJobsSnapshot()
    {
        lock (_stateLock)
        {
            return [.. _jobs];
        }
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

                _jobs = loadedJobs;
            }

            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            EmitLog($"讀取歷史佇列狀態時發生例外（已安全略過）：{ex.Message}");
        }
    }

    public async Task SaveQueueStateAsync(bool throttled = false)
    {
        if (throttled)
        {
            long nowTick = Environment.TickCount64;
            long prevTick = Interlocked.Read(ref _lastThrottledSaveTick);
            if (nowTick - prevTick < 1500)
                return;
            Interlocked.Exchange(ref _lastThrottledSaveTick, nowTick);
        }
        else
        {
            Interlocked.Exchange(ref _lastThrottledSaveTick, Environment.TickCount64);
        }

        await _saveSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            string json;
            lock (_stateLock)
            {
                json = JsonSerializer.Serialize(_jobs, JsonOptions);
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
        string cleanSource = PortableEnvironment.NormalizeDirectoryPath(sourceFolder);
        string folderTitle = PortableEnvironment.ExtractFolderDisplayTitle(cleanSource);

        var job = new BoxJob
        {
            Title = folderTitle,
            SourceFolderPath = cleanSource,
            OutputFolderPath = PortableEnvironment.NormalizeDirectoryPath(outputFolder),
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
            _jobs.Add(job);
        }

        _ = SaveQueueStateAsync();
        EmitLog($"已加入工作佇列：「{job.Title}」({QualityPreset.GetByIdOrDefault(qualityPresetId).DisplayName})");
        NotifyStateChanged();
        return job;
    }

    public void StartOrResumeQueue()
    {
        Settings.WasManuallyPaused = false;
        SaveSettings();

        lock (_stateLock)
        {
            foreach (BoxJob job in _jobs)
            {
                if (job.Status == JobStatus.Paused)
                {
                    job.Status = JobStatus.Pending;
                    job.StatusDetail = job.TotalItems > 0
                        ? $"排隊接續中 ({job.CompletedItems}/{job.TotalItems})"
                        : "排隊等待掃描中";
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

    public async Task PauseQueueAsync(bool isShutdownAutoPause = false)
    {
        if (!isShutdownAutoPause)
        {
            Settings.WasManuallyPaused = true;
            SaveSettings();
        }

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
            foreach (BoxJob job in _jobs)
            {
                if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging or JobStatus.Pending)
                {
                    job.Status = JobStatus.Paused;
                    job.StatusDetail = job.TotalItems > 0
                        ? $"已暫停 — 已完成 {job.CompletedItems}/{job.TotalItems}，下次開機或點擊繼續可立即接續"
                        : "已暫停排程 — 點擊開始可隨時啟動";
                }
            }
        }

        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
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
            int idx = _jobs.FindIndex(j => j.JobId == jobId);
            if (idx < 0) return;
            if (_jobs[idx].Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return;

            int targetIdx = Math.Clamp(idx + delta, 0, _jobs.Count - 1);
            if (targetIdx == idx) return;
            if (_jobs[targetIdx].Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return;

            (_jobs[idx], _jobs[targetIdx]) = (_jobs[targetIdx], _jobs[idx]);
        }

        _ = SaveQueueStateAsync();
        NotifyStateChanged();
    }

    public async Task RemoveJobAsync(string jobId, bool deleteCache = true)
    {
        CancellationTokenSource? jobCtsToCancel = null;
        lock (_stateLock)
        {
            var target = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (target == null) return;

            if (_currentRunningJobId == jobId && _currentJobCts != null)
            {
                jobCtsToCancel = _currentJobCts;
            }
            else
            {
                _jobs.Remove(target);
            }
        }

        if (jobCtsToCancel != null)
        {
            await jobCtsToCancel.CancelAsync().ConfigureAwait(false);
            // 等待當前任務跳出清理
            for (int i = 0; i < 40; i++)
            {
                lock (_stateLock)
                {
                    if (_currentRunningJobId != jobId)
                        break;
                }
                await Task.Delay(50).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                var target = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (target != null)
                    _jobs.Remove(target);
            }
        }

        if (deleteCache)
        {
            string jobRootCache = Path.Combine(PortableEnvironment.WorkCacheDirectory, jobId);
            try
            {
                if (Directory.Exists(jobRootCache))
                    Directory.Delete(jobRootCache, recursive: true);
            }
            catch { }
        }

        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        NotifyStateChanged();
    }

    public void RemoveJob(string jobId, bool deleteCache = true) =>
        RemoveJobAsync(jobId, deleteCache).GetAwaiter().GetResult();

    public void RetryFailedJob(string jobId)
    {
        lock (_stateLock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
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

    private async Task RunQueueLoopAsync(CancellationToken queueCt)
    {
        while (!queueCt.IsCancellationRequested)
        {
            BoxJob? nextJob;
            using var perJobCts = CancellationTokenSource.CreateLinkedTokenSource(queueCt);

            lock (_stateLock)
            {
                nextJob = _jobs.FirstOrDefault(j => j.Status == JobStatus.Pending);
                if (nextJob == null)
                    break;

                _currentRunningJobId = nextJob.JobId;
                _currentJobCts = perJobCts;
            }

            try
            {
                await ExecuteSingleJobAsync(nextJob, perJobCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (queueCt.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // 單一任務被使用者主動移除，安全繼續處理佇列中的下一個任務
                EmitLog($"任務「{nextJob.Title}」已取消並移除。");
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    nextJob.Status = JobStatus.Failed;
                    nextJob.LastError = ex.Message;
                    nextJob.StatusDetail = $"錯誤：{ex.Message}";
                }
                EmitLog($"任務「{nextJob.Title}」發生錯誤：{ex.Message}");
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                NotifyStateChanged();
            }
            finally
            {
                lock (_stateLock)
                {
                    _currentRunningJobId = null;
                    _currentJobCts = null;
                }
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

        if (job.Items.Count == 0)
        {
            lock (_stateLock)
            {
                job.Status = JobStatus.Scanning;
                job.StatusDetail = "正在掃描資料夾並解析 EXIF / 影片時間軸...";
            }
            NotifyStateChanged();
            EmitLog($"開始掃描資料夾：{job.SourceFolderPath}");

            var scanProgress = new Progress<(int Scanned, int Total, string CurrentFile)>(p =>
            {
                lock (_stateLock)
                {
                    job.StatusDetail = $"正在解析拍攝時間 ({p.Scanned}/{p.Total})：{p.CurrentFile}";
                }
                NotifyStateChanged();
            });

            var scannedItems = await _scanner.ScanFolderAsync(
                job.SourceFolderPath,
                job.MaxPartDurationSeconds,
                job.MaxPartSizeBytes,
                job.OutputFolderPath,
                preset.ContainerExtension,
                scanProgress,
                ct).ConfigureAwait(false);

            lock (_stateLock)
            {
                job.Items = scannedItems;
                job.TotalItems = job.Items.Count;
            }

            if (job.TotalItems == 0)
            {
                throw new InvalidOperationException("所選資料夾內沒有找到任何受支援的照片或影片檔案。");
            }

            EmitLog($"掃描完成：共找到 {job.TotalItems} 個照片/影片項目，已嚴格依拍攝時間順序排列。");
            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        }

        var hwSummary = await _hwService.GetCapabilitiesAsync(forceReprobe: false, ct).ConfigureAwait(false);
        string requestedEnc = !string.IsNullOrEmpty(job.LockedFfmpegEncoder)
            ? job.LockedFfmpegEncoder
            : job.PreferredEncoderId;

        HardwareEncoderInfo encoder = _hwService.SelectBestEncoder(hwSummary, preset, requestedEnc);
        if (string.IsNullOrEmpty(job.LockedFfmpegEncoder))
        {
            lock (_stateLock)
            {
                job.LockedFfmpegEncoder = encoder.FfmpegEncoderName;
                job.LockedUse10Bit = preset.Use10Bit && encoder.Supports10Bit;
            }
            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        }

        bool actualUse10Bit = job.LockedUse10Bit;
        EmitLog($"任務「{job.Title}」啟用編碼引擎：{encoder.DisplayName} ({preset.Width}×{preset.Height} @{preset.Fps}fps {(actualUse10Bit ? "10-bit" : "8-bit")} ｜ 目標流量 {preset.TargetBitrateMbps}Mbps / 峰值 {preset.MaxBitrateMbps}Mbps)");

        List<MediaItem> pendingItems;
        lock (_stateLock)
        {
            VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
            RecalculateJobCounters(job);
            job.Status = JobStatus.Processing;
            pendingItems = job.Items
                .Where(i => i.Status != SegmentStatus.Completed)
                .OrderBy(i => i.Index)
                .ToList();
        }
        NotifyStateChanged();

        if (pendingItems.Count > 0)
        {
            // 預建全任務共用靜音音軌模板，讓所有照片切片直接執行雙無損 Stream-Copy (省去逐張重編 AAC 與啟動 ffprobe 開銷)
            string? sharedSilentAudioPath = pendingItems.Any(x => x.Kind == MediaKind.Photo)
                ? await _transcoder.EnsureSharedSilentAudioAsync(preset, job.PhotoDurationSeconds, jobSegmentDir, ct).ConfigureAwait(false)
                : null;

            var sw = Stopwatch.StartNew();
            int newlyProcessed = 0;
            int encodeWorkers = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);
            int cpuPredecodeWorkers = Math.Clamp(Environment.ProcessorCount / 3, 2, 6);

            // 建立有界雙階段生產者—消費者流水線 (Bounded Channel Capacity = 6)：
            // CPU 多核心預先在背景解碼超高畫素照片 (HEIC/RAW/40MP JPG)，GPU 雙媒體引擎零等待持續 100% 滿載編碼！
            var channel = Channel.CreateBounded<PreparedMediaWorkItem>(new BoundedChannelOptions(6)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = false
            });

            try
            {
                var producerTask = Task.Run(async () =>
                {
                    try
                    {
                        await Parallel.ForEachAsync(pendingItems, new ParallelOptions
                        {
                            MaxDegreeOfParallelism = cpuPredecodeWorkers,
                            CancellationToken = ct
                        }, async (item, token) =>
                        {
                            PreparedMediaWorkItem prepared = _transcoder.PrepareWorkItemOnCpu(item, preset, jobSegmentDir);
                            try
                            {
                                await channel.Writer.WriteAsync(prepared, token).ConfigureAwait(false);
                            }
                            catch
                            {
                                SegmentTranscoderService.SafeDeleteFile(prepared.PreRenderedCanvasBmpPath);
                                throw;
                            }
                        }).ConfigureAwait(false);
                        channel.Writer.TryComplete();
                    }
                    catch (Exception ex)
                    {
                        channel.Writer.TryComplete(ex);
                        throw;
                    }
                }, ct);

                var consumerTasks = Enumerable.Range(0, encodeWorkers).Select(_ => Task.Run(async () =>
                {
                    await foreach (PreparedMediaWorkItem work in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        MediaItem item = work.Item;
                        try
                        {
                            await _transcoder.TranscodeItemAsync(
                                item,
                                preset,
                                encoder,
                                actualUse10Bit,
                                job.PhotoDurationSeconds,
                                jobSegmentDir,
                                ct,
                                work.PreRenderedCanvasBmpPath,
                                work.PreDecodedWidth,
                                work.PreDecodedHeight,
                                sharedSilentAudioPath).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception itemEx)
                        {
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
                                $"[{encoder.FfmpegEncoderName} · {preset.TargetBitrateMbps}Mbps] 已處理 {job.CompletedItems}/{job.TotalItems} ({job.ProgressPercent:F1}%) ｜ 預估剩餘 {etaText} ｜ 目前：{item.FileName}";
                        }

                        NotifyStateChanged();
                        await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                    }
                }, ct)).ToArray();

                await Task.WhenAll([producerTask, .. consumerTasks]).ConfigureAwait(false);
            }
            finally
            {
                // 若因暫停或取消而中斷，安全回收通道內尚未消費的預解碼畫布暫存檔
                while (channel.Reader.TryRead(out var leftover))
                {
                    SegmentTranscoderService.SafeDeleteFile(leftover.PreRenderedCanvasBmpPath);
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        // 清理共用靜音模板，避免殘留多餘檔案
        foreach (string f in Directory.EnumerateFiles(jobSegmentDir, "shared_silent_*"))
        {
            SegmentTranscoderService.SafeDeleteFile(f);
        }

        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

        lock (_stateLock)
        {
            RecalculateJobCounters(job);
            if (job.CompletedItems == 0)
            {
                throw new InvalidOperationException("所有檔案皆無法完成解碼或轉碼，請確認來源檔案未損毀。");
            }
            job.Status = JobStatus.Merging;
            job.StatusDetail = "正在計算 YouTube 256GB / 12小時分 Part 並無損高速封裝...";
        }
        NotifyStateChanged();

        var mergeProgress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
        {
            lock (_stateLock)
            {
                job.StatusDetail = p.Message;
            }
            NotifyStateChanged();
        });

        var assembledParts = await _partAssembler.AssembleAllPartsAsync(
            job, preset, jobSegmentDir, mergeProgress, ct).ConfigureAwait(false);

        if (job.CleanCacheOnComplete)
        {
            try
            {
                string jobRootCache = Path.Combine(PortableEnvironment.WorkCacheDirectory, job.JobId);
                if (Directory.Exists(jobRootCache))
                    Directory.Delete(jobRootCache, recursive: true);
            }
            catch { }
        }

        lock (_stateLock)
        {
            job.Parts = assembledParts;
            job.CompletedAt = DateTime.Now;
            job.Status = JobStatus.Completed;
            job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片與 YouTube 時間導航說明檔" +
                               (job.FailedItems > 0 ? $"（略過 {job.FailedItems} 個損毀檔）" : string.Empty);
        }

        EmitLog($"任務「{job.Title}」全部製作完成！共產出 {assembledParts.Count} 個 Part，輸出目錄：{job.OutputFolderPath}");
        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        NotifyStateChanged();
    }

    private static void VerifyExistingSegmentsOnDisk(BoxJob job, QualityPreset preset, string jobSegmentDir)
    {
        foreach (MediaItem item in job.Items)
        {
            string expectedName = Path.ChangeExtension(item.SegmentFileName, preset.ContainerExtension);
            item.SegmentFileName = expectedName;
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
