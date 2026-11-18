using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class AppPersistedSettings
{
    public string DefaultOutputRoot { get; set; } = string.Empty;
    public double DefaultPhotoDurationSeconds { get; set; } = 4.0;
    public double DefaultMaxPartHours { get; set; } = 11.9;
    public double DefaultMaxPartGb { get; set; } = 250.0;
    public string PreferredEncoderId { get; set; } = "auto";
    public string ThemeMode { get; set; } = "System";
    public bool AutoResumeQueueOnStartup { get; set; } = true;
    public bool CleanSegmentCacheAfterMerge { get; set; } = true;
    public bool WasManuallyPaused { get; set; }
}

/// <summary>
/// 多工作佇列、隨時暫停與跨開機斷點續傳管理中樞：
/// 1. 透過 _controlGate 序列化開始/暫停/移除/重試控制指令，根除快速連點競爭條件。
/// 2. 雙向連動取消之無死鎖 BoundedChannel 生產者—消費者流水線，且所有 MediaItem 狀態變更嚴格受 _stateLock 保護（零 JSON 撕裂）。
/// 3. 內建 Windows 防睡眠守衛 (SystemSleepGuard)、外接硬碟代號自動重定位、輸出磁碟快取分流 (.yt8kbox_cache) 與磁碟空間不足安全自動暫停保護。
/// </summary>
public sealed class JobQueueManager
{
    private const long CriticalLowDiskBytes = 1536L * 1024L * 1024L; // 1.5 GiB 安全煞車線
    private const long Fat32SafeMaxBytes = 3900L * 1024L * 1024L;    // 3.8 GiB FAT32 單檔上限保護

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private sealed class LowDiskAutoPauseException(string message) : Exception(message);

    private readonly HardwareAcceleratorService _hwService;
    private readonly MediaScannerService _scanner = new();
    private readonly SegmentTranscoderService _transcoder = new();
    private readonly PartSplitterAndChapterService _partAssembler = new();

    private readonly Lock _stateLock = new();
    private readonly Lock _settingsLock = new();
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly SemaphoreSlim _saveSemaphore = new(1, 1);
    private readonly HashSet<string> _removingJobIds = new(StringComparer.Ordinal);

    private CancellationTokenSource? _workerCts;
    private CancellationTokenSource? _currentJobCts;
    private string? _currentRunningJobId;
    private Task? _currentJobTask;
    private Task? _workerLoopTask;
    private long _lastThrottledSaveTick;

    private List<BoxJob> _jobs = [];
    public IReadOnlyList<BoxJob> Jobs => GetJobsSnapshot();

    public AppPersistedSettings Settings { get; private set; } = new();

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _workerLoopTask is { IsCompleted: false };
            }
        }
    }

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
        lock (_settingsLock)
        {
            try
            {
                string extPath = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.AppSettingsFilePath);
                if (File.Exists(extPath))
                {
                    string json = File.ReadAllText(extPath, PortableEnvironment.Utf8NoBom);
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
    }

    public void SaveSettings()
    {
        lock (_settingsLock)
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
    }

    public async Task LoadQueueStateAsync(CancellationToken ct = default)
    {
        string extQueuePath = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.QueueStateFilePath);
        if (!File.Exists(extQueuePath))
            return;

        try
        {
            string json = await File.ReadAllTextAsync(extQueuePath, PortableEnvironment.Utf8NoBom, ct)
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
                    }

                    foreach (MediaItem item in job.Items)
                    {
                        if (item.Status == SegmentStatus.Processing)
                            item.Status = SegmentStatus.Pending;
                    }

                    RecalculateJobCounters(job);
                    if (job.Status == JobStatus.Paused)
                    {
                        job.StatusDetail = $"上次工作未完成已安全保留進度 ({job.CompletedItems}/{job.TotalItems})，隨時可繼續";
                    }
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
        long nowTick = Environment.TickCount64;
        if (throttled)
        {
            while (true)
            {
                long prevTick = Interlocked.Read(ref _lastThrottledSaveTick);
                if (nowTick - prevTick < 1500)
                    return;
                if (Interlocked.CompareExchange(ref _lastThrottledSaveTick, nowTick, prevTick) == prevTick)
                    break;
            }
        }
        else
        {
            Interlocked.Exchange(ref _lastThrottledSaveTick, nowTick);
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
        string cleanOutput = PortableEnvironment.NormalizeDirectoryPath(outputFolder);
        string folderTitle = PortableEnvironment.ExtractFolderDisplayTitle(cleanSource);

        var job = new BoxJob
        {
            Title = folderTitle,
            SourceFolderPath = cleanSource,
            OutputFolderPath = cleanOutput,
            QualityPresetId = qualityPresetId,
            PreferredEncoderId = string.IsNullOrWhiteSpace(preferredEncoderId) ? "auto" : preferredEncoderId,
            PhotoDurationSeconds = Math.Clamp(photoDurationSeconds, 0.5, 600.0),
            CleanCacheOnComplete = cleanCacheOnComplete
        };

        if (customMaxPartDurationSec.HasValue && double.IsFinite(customMaxPartDurationSec.Value))
            job.MaxPartDurationSeconds = Math.Clamp(customMaxPartDurationSec.Value, 2.0, BoxJob.SafeHardMaxPartSeconds);
        if (customMaxPartSizeBytes.HasValue)
            job.MaxPartSizeBytes = Math.Clamp(customMaxPartSizeBytes.Value, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);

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
        _controlGate.Wait();
        try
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

                _workerCts?.Dispose();
                var cts = new CancellationTokenSource();
                _workerCts = cts;
                _workerLoopTask = Task.Run(() => RunQueueLoopAsync(cts));
            }

            NotifyStateChanged();
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public async Task PauseQueueAsync(bool isShutdownAutoPause = false)
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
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

            if (cts != null && runningTask is { IsCompleted: false })
            {
                EmitLog("正在安全暫停佇列並儲存目前切片檢查點...");
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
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
                        RecalculateJobCounters(job);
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
        finally
        {
            _controlGate.Release();
        }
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
        bool moved = false;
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
            moved = true;
        }

        if (moved)
        {
            _ = SaveQueueStateAsync();
            NotifyStateChanged();
        }
    }

    public async Task RemoveJobAsync(string jobId, bool deleteCache = true)
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            BoxJob? removedTarget = null;
            CancellationTokenSource? jobCtsToCancel = null;
            Task? taskToWait = null;

            lock (_stateLock)
            {
                removedTarget = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (removedTarget == null)
                    return;

                _removingJobIds.Add(jobId);
                if (_currentRunningJobId == jobId)
                {
                    jobCtsToCancel = _currentJobCts;
                    taskToWait = _currentJobTask;
                }
                else
                {
                    _jobs.Remove(removedTarget);
                    _removingJobIds.Remove(jobId);
                }
            }

            if (jobCtsToCancel != null)
            {
                try { await jobCtsToCancel.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }

            if (taskToWait != null)
            {
                try { await taskToWait.ConfigureAwait(false); }
                catch { }
            }

            lock (_stateLock)
            {
                var target = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (target != null)
                {
                    removedTarget = target;
                    _jobs.Remove(target);
                }
                _removingJobIds.Remove(jobId);
            }

            if (deleteCache && removedTarget != null)
            {
                DeleteJobCacheDirectories(removedTarget);
            }

            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
            NotifyStateChanged();
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public void RemoveJob(string jobId, bool deleteCache = true) =>
        RemoveJobAsync(jobId, deleteCache).GetAwaiter().GetResult();

    public void RetryFailedJob(string jobId)
    {
        bool shouldStart = false;
        lock (_stateLock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null)
                return;

            // 防呆：正在執行中或已完成且無失敗項目的任務，不可被誤觸重設狀態！
            if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return;
            if (job.Status == JobStatus.Completed && job.FailedItems == 0)
                return;

            foreach (var item in job.Items.Where(i => i.Status == SegmentStatus.Failed))
            {
                item.Status = SegmentStatus.Pending;
                item.ErrorMessage = null;
            }

            job.LastError = null;
            job.Status = JobStatus.Pending;
            RecalculateJobCounters(job);
            job.StatusDetail = "準備重試未完成項目...";
            shouldStart = true;
        }

        if (shouldStart)
        {
            _ = SaveQueueStateAsync();
            StartOrResumeQueue();
        }
    }

    public static string GetJobSegmentCacheDirectory(string jobId) =>
        Path.Combine(PortableEnvironment.WorkCacheDirectory, jobId, "segments");

    private async Task RunQueueLoopAsync(CancellationTokenSource loopCts)
    {
        CancellationToken queueCt = loopCts.Token;
        // 啟用防系統休眠守衛：確保數小時 8K 編碼期間電腦不會進入睡眠或 S0ix 現代待命（螢幕仍可自動關閉省電）
        using var sleepGuard = SystemSleepGuard.Acquire();

        try
        {
            while (!queueCt.IsCancellationRequested)
            {
                BoxJob? nextJob;
                using var perJobCts = CancellationTokenSource.CreateLinkedTokenSource(queueCt);
                var jobCompletionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_stateLock)
                {
                    nextJob = _jobs.FirstOrDefault(j => j.Status == JobStatus.Pending && !_removingJobIds.Contains(j.JobId));
                    if (nextJob == null)
                        break;

                    _currentRunningJobId = nextJob.JobId;
                    _currentJobCts = perJobCts;
                    _currentJobTask = jobCompletionTcs.Task;
                }

                try
                {
                    await ExecuteSingleJobAsync(nextJob, perJobCts.Token).ConfigureAwait(false);
                }
                catch (LowDiskAutoPauseException diskEx)
                {
                    // 磁碟空間低於安全水位時自動安全暫停整個佇列，100% 保住已完成切片不損毀！
                    lock (_stateLock)
                    {
                        foreach (BoxJob j in _jobs)
                        {
                            if (j.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging or JobStatus.Pending)
                            {
                                RecalculateJobCounters(j);
                                j.Status = JobStatus.Paused;
                                j.StatusDetail = diskEx.Message;
                            }
                        }
                    }
                    Settings.WasManuallyPaused = true;
                    SaveSettings();
                    EmitLog($"[磁碟空間保護] {diskEx.Message}");
                    await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                    NotifyStateChanged();
                    break;
                }
                catch (OperationCanceledException) when (queueCt.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    EmitLog($"任務「{nextJob.Title}」已取消並移除。");
                }
                catch (Exception ex)
                {
                    bool wasRemoved;
                    lock (_stateLock)
                    {
                        wasRemoved = _removingJobIds.Contains(nextJob.JobId) || !_jobs.Contains(nextJob);
                        if (!wasRemoved)
                        {
                            nextJob.Status = JobStatus.Failed;
                            nextJob.LastError = ex.Message;
                            nextJob.StatusDetail = $"錯誤：{ex.Message}";
                        }
                    }

                    if (!wasRemoved)
                    {
                        EmitLog($"任務「{nextJob.Title}」發生錯誤：{ex.Message}");
                        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                        NotifyStateChanged();
                    }
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _currentRunningJobId = null;
                        _currentJobCts = null;
                        _currentJobTask = null;
                    }
                    jobCompletionTcs.TrySetResult();
                }
            }
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    private async Task ExecuteSingleJobAsync(BoxJob job, CancellationToken ct)
    {
        if (!PortableEnvironment.ValidateBundledTools(out string toolErr))
        {
            throw new InvalidOperationException(toolErr);
        }

        // 支援隨身碟/外接硬碟跨電腦代號變更自動重定位 (例如 E:\ 變成 F:\)
        RelocateJobDrivePathsIfMoved(job);

        QualityPreset preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
        string jobSegmentDir;
        lock (_stateLock)
        {
            job.StartedAt ??= DateTime.Now;
            jobSegmentDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);
        }
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir));
        CleanupInterruptedTempFiles(jobSegmentDir, job.OutputFolderPath, job.JobId);

        if (job.Items.Count == 0)
        {
            lock (_stateLock)
            {
                job.Status = JobStatus.Scanning;
                job.StatusDetail = "正在掃描資料夾並解析 EXIF / 跨時區拍攝時間軸...";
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
                preset.MaxBitrateMbps,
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

        // 檢查輸出磁碟機是否為 FAT32（單檔上限 4 GiB）或剩餘空間不足
        ValidateOutputDiskBeforeEncode(job, preset);

        var hwSummary = await _hwService.GetCapabilitiesAsync(forceReprobe: false, ct).ConfigureAwait(false);
        string requestedEnc;
        VideoCodecFamily? lockedFamily;
        lock (_stateLock)
        {
            requestedEnc = !string.IsNullOrEmpty(job.LockedFfmpegEncoder)
                ? job.LockedFfmpegEncoder
                : job.PreferredEncoderId;
            lockedFamily = job.CompletedItems > 0 ? job.LockedCodecFamily : null;
        }

        HardwareEncoderInfo encoder = _hwService.SelectBestEncoder(hwSummary, preset, requestedEnc, lockedFamily);
        bool actualUse10Bit;
        lock (_stateLock)
        {
            if (string.IsNullOrEmpty(job.LockedFfmpegEncoder) || job.CompletedItems == 0)
            {
                job.LockedFfmpegEncoder = encoder.FfmpegEncoderName;
                job.LockedCodecFamily = encoder.CodecFamily;
                job.LockedUse10Bit = preset.Use10Bit && encoder.Supports10BitForPreset(preset);
            }
            actualUse10Bit = job.LockedUse10Bit && encoder.Supports10BitForPreset(preset);
        }
        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

        EmitLog($"任務「{job.Title}」啟用編碼引擎：{encoder.DisplayName} ({preset.Width}×{preset.Height} @{preset.Fps}fps {(actualUse10Bit ? "10-bit" : "8-bit")} ｜ 目標流量 {preset.TargetBitrateMbps}Mbps / 峰值 {preset.MaxBitrateMbps}Mbps)");

        List<MediaItem> pendingItems;
        lock (_stateLock)
        {
            VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
            RecalculateJobCounters(job);
            job.Status = JobStatus.Processing;
            // 僅排入 Pending 或 Processing 項目（先前已標記 Failed 略過的損毀檔不重複執行，除非使用者點擊重試）
            pendingItems = job.Items
                .Where(i => i.Status is SegmentStatus.Pending or SegmentStatus.Processing)
                .OrderBy(i => i.Index)
                .ToList();
        }
        NotifyStateChanged();

        if (pendingItems.Count > 0)
        {
            string? sharedSilentAudioPath = pendingItems.Any(x => x.Kind == MediaKind.Photo)
                ? await _transcoder.EnsureSharedSilentAudioAsync(preset, job.PhotoDurationSeconds, jobSegmentDir, ct).ConfigureAwait(false)
                : null;

            var sw = Stopwatch.StartNew();
            int newlyProcessed = 0;
            int encodeWorkers = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);
            int cpuPredecodeWorkers = Math.Clamp(Environment.ProcessorCount / 3, 2, 6);

            // 雙向連動取消 Token：確保任一端發生非預期例外或磁碟空間不足時，生產者與消費者立即同步停止，絕不死鎖！
            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken pipelineToken = pipelineCts.Token;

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
                            CancellationToken = pipelineToken
                        }, async (item, token) =>
                        {
                            // 先確認通道有空位再渲染 8K 畫布，避免取消時多做白工及暫存檔暴增
                            if (!await channel.Writer.WaitToWriteAsync(token).ConfigureAwait(false))
                                return;

                            PreparedMediaWorkItem prepared = _transcoder.PrepareWorkItemOnCpu(item, preset, actualUse10Bit, jobSegmentDir);
                            try
                            {
                                await channel.Writer.WriteAsync(prepared, token).ConfigureAwait(false);
                            }
                            catch
                            {
                                SegmentTranscoderService.SafeDeleteFile(prepared.PreRenderedCanvasPath);
                                throw;
                            }
                        }).ConfigureAwait(false);

                        channel.Writer.TryComplete();
                    }
                    catch (OperationCanceledException) when (pipelineToken.IsCancellationRequested)
                    {
                        channel.Writer.TryComplete();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        try { pipelineCts.Cancel(); } catch { }
                        channel.Writer.TryComplete(ex);
                        throw;
                    }
                }, pipelineToken);

                var consumerTasks = Enumerable.Range(0, encodeWorkers).Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        await foreach (PreparedMediaWorkItem work in channel.Reader.ReadAllAsync(pipelineToken).ConfigureAwait(false))
                        {
                            MediaItem item = work.Item;
                            try
                            {
                                // 執行期磁碟空間斷路器：每 4 個切片檢查一次剩餘空間，低於 1.5 GiB 立即觸發無損安全自動暫停！
                                if ((item.Index & 3) == 0)
                                {
                                    ThrowIfCriticalLowDisk(job.OutputFolderPath, jobSegmentDir);
                                }

                                lock (_stateLock)
                                {
                                    item.Status = SegmentStatus.Processing;
                                    item.ErrorMessage = null;
                                }

                                TranscodeOutcome outcome = await _transcoder.TranscodeItemAsync(
                                    item,
                                    preset,
                                    encoder,
                                    actualUse10Bit,
                                    job.PhotoDurationSeconds,
                                    jobSegmentDir,
                                    pipelineToken,
                                    work.PreRenderedCanvasPath,
                                    work.PreDecodedWidth,
                                    work.PreDecodedHeight,
                                    sharedSilentAudioPath).ConfigureAwait(false);

                                lock (_stateLock)
                                {
                                    item.SegmentFileName = outcome.SegmentFileName;
                                    item.EncodedSizeBytes = outcome.EncodedSizeBytes;
                                    item.EncodedDurationSeconds = outcome.EncodedDurationSeconds;
                                    if (outcome.ResolvedSourceWidth > 0 && outcome.ResolvedSourceHeight > 0)
                                    {
                                        item.SourceWidth = outcome.ResolvedSourceWidth;
                                        item.SourceHeight = outcome.ResolvedSourceHeight;
                                    }
                                    item.ErrorMessage = null;
                                    item.Status = SegmentStatus.Completed;
                                }
                            }
                            catch (LowDiskAutoPauseException)
                            {
                                lock (_stateLock)
                                {
                                    if (item.Status == SegmentStatus.Processing)
                                        item.Status = SegmentStatus.Pending;
                                }
                                try { pipelineCts.Cancel(); } catch { }
                                throw;
                            }
                            catch (OperationCanceledException)
                            {
                                lock (_stateLock)
                                {
                                    if (item.Status == SegmentStatus.Processing)
                                        item.Status = SegmentStatus.Pending;
                                }
                                throw;
                            }
                            catch (Exception itemEx)
                            {
                                lock (_stateLock)
                                {
                                    item.Status = SegmentStatus.Failed;
                                    item.ErrorMessage = itemEx.Message;
                                }
                                EmitLog($"[警告] 檔案處理略過 ({item.FileName})：{itemEx.Message}");
                            }
                            finally
                            {
                                SegmentTranscoderService.SafeDeleteFile(work.PreRenderedCanvasPath);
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
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        try { pipelineCts.Cancel(); } catch { }
                        throw;
                    }
                }, pipelineToken)).ToArray();

                await Task.WhenAll([producerTask, .. consumerTasks]).ConfigureAwait(false);
            }
            finally
            {
                while (channel.Reader.TryRead(out var leftover))
                {
                    SegmentTranscoderService.SafeDeleteFile(leftover.PreRenderedCanvasPath);
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        // 清理共用靜音模板，避免殘留多餘檔案
        try
        {
            string extSegDir = PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir);
            if (Directory.Exists(extSegDir))
            {
                foreach (FileInfo f in new DirectoryInfo(extSegDir).EnumerateFiles("shared_silent_*"))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }

        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

        long totalSegmentsBytes;
        lock (_stateLock)
        {
            RecalculateJobCounters(job);
            if (job.CompletedItems == 0)
            {
                throw new InvalidOperationException("所有檔案皆無法完成解碼或轉碼，請確認來源檔案未損毀。");
            }
            totalSegmentsBytes = job.Items.Where(x => x.Status == SegmentStatus.Completed).Sum(x => x.EncodedSizeBytes);
            job.Status = JobStatus.Merging;
            job.StatusDetail = "正在計算 YouTube 十進位 256GB / 12小時分 Part 並無損高速封裝...";
        }
        NotifyStateChanged();

        // 封裝前確認輸出磁碟具備足夠剩餘空間容納合併輸出檔
        var outSpaceBeforeMerge = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
        if (outSpaceBeforeMerge.IsValid)
        {
            long singlePartNeed = Math.Min(totalSegmentsBytes + 64L * 1024 * 1024, BoxJob.YouTubeHardLimitBytes);
            if (outSpaceBeforeMerge.AvailableFreeBytes < singlePartNeed)
            {
                double needGb = singlePartNeed / 1_000_000_000.0;
                double freeGb = outSpaceBeforeMerge.AvailableFreeBytes / 1_000_000_000.0;
                throw new LowDiskAutoPauseException(
                    $"輸出磁碟 ({outSpaceBeforeMerge.VolumeRoot}) 剩餘空間不足（剩餘 {freeGb:F2} GB，無損合併需至少 {needGb:F2} GB）。已安全保留所有切片進度，清理空間後點擊「繼續佇列」即可直接合併！");
            }
        }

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
            DeleteJobCacheDirectories(job);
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

    private static void RelocateJobDrivePathsIfMoved(BoxJob job)
    {
        string oldSource = job.SourceFolderPath;
        string newSource = PortableEnvironment.TryRelocatePortablePath(oldSource, isDirectory: true);
        if (!string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase))
        {
            job.SourceFolderPath = PortableEnvironment.NormalizeDirectoryPath(newSource);
            // 同步更新已掃描項目的磁碟代號前綴
            if (oldSource.Length >= 3 && newSource.Length >= 3 && oldSource[1] == ':' && newSource[1] == ':')
            {
                string newDrivePrefix = newSource[..2];
                foreach (MediaItem item in job.Items)
                {
                    if (item.FullPath.Length >= 3 && item.FullPath[1] == ':' &&
                        char.ToUpperInvariant(item.FullPath[0]) == char.ToUpperInvariant(oldSource[0]))
                    {
                        item.FullPath = newDrivePrefix + item.FullPath[2..];
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(job.OutputFolderPath))
        {
            string oldOut = job.OutputFolderPath;
            string? oldOutParent = Path.GetDirectoryName(oldOut);
            if (!string.IsNullOrWhiteSpace(oldOutParent))
            {
                string relocatedParent = PortableEnvironment.TryRelocatePortablePath(oldOutParent, isDirectory: true);
                if (!string.Equals(oldOutParent, relocatedParent, StringComparison.OrdinalIgnoreCase))
                {
                    string leaf = Path.GetFileName(oldOut);
                    job.OutputFolderPath = string.IsNullOrEmpty(leaf) ? relocatedParent : Path.Combine(relocatedParent, leaf);
                }
            }
        }
    }

    private static void ValidateOutputDiskBeforeEncode(BoxJob job, QualityPreset preset)
    {
        var vol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
        if (!vol.IsValid)
            return;

        double totalEstSeconds = job.Items
            .Where(i => i.Status != SegmentStatus.Completed)
            .Sum(i => i.Kind == MediaKind.Photo
                ? Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0)
                : Math.Max(0.5, i.ClipDurationSeconds ?? i.SourceDurationSeconds));

        double totalAllSeconds = job.Items.Sum(i => i.Kind == MediaKind.Photo
            ? Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0)
            : Math.Max(0.5, i.ClipDurationSeconds ?? i.SourceDurationSeconds));

        // 照片因為只有 IDR 幀高流量、後續 clone P 幀極小，實際平均流量約為動態影片的 25%
        double photoSec = job.Items.Where(i => i.Kind == MediaKind.Photo).Count() * Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0);
        double videoSec = Math.Max(0, totalAllSeconds - photoSec);
        double targetBytesPerSec = (preset.TargetBitrateMbps * 1_000_000.0 / 8.0);
        long estimatedTotalBytes = (long)((videoSec * targetBytesPerSec) + (photoSec * targetBytesPerSec * 0.30));

        if (vol.IsFat32 && (estimatedTotalBytes > Fat32SafeMaxBytes || job.MaxPartSizeBytes > Fat32SafeMaxBytes))
        {
            if (estimatedTotalBytes > Fat32SafeMaxBytes)
            {
                throw new InvalidOperationException(
                    $"輸出資料夾所在的磁碟 ({vol.VolumeRoot}) 為 FAT32 檔案系統（Windows/FAT32 單一檔案硬性上限僅 4 GB），無法儲存大容量 8K 典藏箱！請改選 NTFS 或 exFAT 格式的硬碟作為輸出位置。");
            }
        }

        if (vol.AvailableFreeBytes < CriticalLowDiskBytes && totalEstSeconds > 0.5)
        {
            double freeGb = vol.AvailableFreeBytes / 1_000_000_000.0;
            throw new LowDiskAutoPauseException(
                $"目標磁碟 ({vol.VolumeRoot}) 可用空間僅剩 {freeGb:F2} GB（低於 1.5 GB 安全保護線），已自動暫停排程以保護硬碟與進度。");
        }
    }

    private static void ThrowIfCriticalLowDisk(string outputFolder, string cacheFolder)
    {
        var outVol = PortableEnvironment.GetVolumeSpaceInfo(outputFolder);
        if (outVol.IsValid && outVol.AvailableFreeBytes < CriticalLowDiskBytes)
        {
            double freeGb = outVol.AvailableFreeBytes / 1_000_000_000.0;
            throw new LowDiskAutoPauseException(
                $"輸出磁碟 ({outVol.VolumeRoot}) 剩餘空間低於安全線（僅剩 {freeGb:F2} GB），已自動暫停並完整保存目前切片檢查點！");
        }

        var cacheVol = PortableEnvironment.GetVolumeSpaceInfo(cacheFolder);
        if (cacheVol.IsValid && cacheVol.AvailableFreeBytes < CriticalLowDiskBytes)
        {
            double freeGb = cacheVol.AvailableFreeBytes / 1_000_000_000.0;
            throw new LowDiskAutoPauseException(
                $"暫存磁碟 ({cacheVol.VolumeRoot}) 剩餘空間低於安全線（僅剩 {freeGb:F2} GB），已自動暫停並完整保存目前切片檢查點！");
        }
    }

    private static void CleanupInterruptedTempFiles(string jobSegmentDir, string outputFolder, string jobId)
    {
        try
        {
            string extSegDir = PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir);
            if (Directory.Exists(extSegDir))
            {
                var di = new DirectoryInfo(extSegDir);
                foreach (FileInfo f in di.EnumerateFiles("tmp_*"))
                {
                    try { f.Delete(); } catch { }
                }
                foreach (FileInfo f in di.EnumerateFiles("precanvas_*"))
                {
                    try { f.Delete(); } catch { }
                }
                foreach (FileInfo f in di.EnumerateFiles(".tmp_*"))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }

        try
        {
            string extOutDir = PortableEnvironment.ToExtendedSyntaxPath(outputFolder);
            if (Directory.Exists(extOutDir))
            {
                var di = new DirectoryInfo(extOutDir);
                foreach (FileInfo f in di.EnumerateFiles($".merging_{jobId}_*"))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    private static void DeleteJobCacheDirectories(BoxJob job)
    {
        // 1. 刪除輸出磁碟上的專屬快取 (.yt8kbox_cache/{JobId})，若外層 .yt8kbox_cache 已無其他任務則一併刪除保持輸出目錄乾淨
        if (!string.IsNullOrWhiteSpace(job.WorkCacheDirectoryPath))
        {
            try
            {
                string? jobCacheRoot = Path.GetDirectoryName(PortableEnvironment.NormalizeDirectoryPath(job.WorkCacheDirectoryPath));
                if (!string.IsNullOrEmpty(jobCacheRoot))
                {
                    string extJobCache = PortableEnvironment.ToExtendedSyntaxPath(jobCacheRoot);
                    if (Directory.Exists(extJobCache))
                        Directory.Delete(extJobCache, recursive: true);

                    string? hiddenCacheRoot = Path.GetDirectoryName(jobCacheRoot);
                    if (!string.IsNullOrEmpty(hiddenCacheRoot) &&
                        Path.GetFileName(hiddenCacheRoot).Equals(".yt8kbox_cache", StringComparison.OrdinalIgnoreCase))
                    {
                        string extHidden = PortableEnvironment.ToExtendedSyntaxPath(hiddenCacheRoot);
                        if (Directory.Exists(extHidden) && !Directory.EnumerateFileSystemEntries(extHidden).Any())
                        {
                            Directory.Delete(extHidden, recursive: false);
                        }
                    }
                }
            }
            catch { }
        }

        // 2. 刪除預設 WorkCacheDirectory 下的對應目錄
        try
        {
            string defaultCache = PortableEnvironment.ToExtendedSyntaxPath(
                Path.Combine(PortableEnvironment.WorkCacheDirectory, job.JobId));
            if (Directory.Exists(defaultCache))
                Directory.Delete(defaultCache, recursive: true);
        }
        catch { }
    }

    private static void VerifyExistingSegmentsOnDisk(BoxJob job, QualityPreset preset, string jobSegmentDir)
    {
        foreach (MediaItem item in job.Items)
        {
            string expectedName = Path.ChangeExtension(item.SegmentFileName, preset.ContainerExtension);
            item.SegmentFileName = expectedName;
            string extFullSegPath = PortableEnvironment.ToExtendedSyntaxPath(Path.Combine(jobSegmentDir, expectedName));
            if (item.Status == SegmentStatus.Completed)
            {
                var fi = new FileInfo(extFullSegPath);
                if (!fi.Exists || fi.Length <= SegmentTranscoderService.MinValidSegmentBytes || item.EncodedDurationSeconds <= 0.05)
                {
                    item.Status = SegmentStatus.Pending;
                }
                else
                {
                    item.EncodedSizeBytes = fi.Length;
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
