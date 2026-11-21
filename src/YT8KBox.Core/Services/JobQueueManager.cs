using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class AppPersistedSettings
{
    public string DefaultOutputRoot { get; set; } = string.Empty;
    public bool IsCustomOutputRoot { get; set; }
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
/// 1. 透過 _controlGate 非同步序列化開始/暫停/移除/重試控制指令，根除快速連點競爭條件與 UI 執行緒凍結。
/// 2. 雙向連動取消之無死鎖 BoundedChannel 生產者—消費者流水線，內建例外優先權仲裁（外部取消 -> LowDiskAutoPauseException -> 一般例外）。
/// 3. 內建 Windows 防睡眠守衛 (SystemSleepGuard)、VolumeSerialNumber 磁碟硬體序號外接硬碟重定位、輸出磁碟快取分流 (.yt8kbox_cache)、
///    既有成品防降級保護，以及磁碟空間不足安全自動暫停保護。
/// </summary>
public sealed class JobQueueManager
{
    private const long CriticalLowDiskBytes = 1536L * 1024L * 1024L; // 1.5 GiB 安全煞車線
    private const long Fat32SafeMaxBytes = 3900L * 1024L * 1024L;    // 3.8 GiB FAT32 單檔上限保護

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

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
    private bool _workerDraining; // 佇列迴圈已決定退出（僅剩收尾），此時 IsRunning 視為 false 並允許新迴圈接手

    private List<BoxJob> _jobs = [];
    public IReadOnlyList<BoxJob> Jobs => GetJobsSnapshot();

    public AppPersistedSettings Settings { get; private set; } = new();

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _workerLoopTask is { IsCompleted: false } && !_workerDraining;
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

    public void UpdateSettings(Action<AppPersistedSettings> mutator, bool persistToDisk = true)
    {
        lock (_settingsLock)
        {
            mutator(Settings);
            if (persistToDisk)
            {
                WriteSettingsUnderLock();
            }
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
                    var loaded = JsonSerializer.Deserialize<AppPersistedSettings>(json, JsonOptions);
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
            WriteSettingsUnderLock();
        }
    }

    private void WriteSettingsUnderLock()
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
        string extQueuePath = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.QueueStateFilePath);
        if (!File.Exists(extQueuePath))
            return;

        try
        {
            string json = await File.ReadAllTextAsync(extQueuePath, PortableEnvironment.Utf8NoBom, ct)
                .ConfigureAwait(false);
            var loadedJobs = JsonSerializer.Deserialize<List<BoxJob>>(json, JsonOptions);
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

    /// <summary>
    /// 供 Windows 關機 / 登出 (OnSessionEnding) 呼叫的快速有界儲存方法：
    /// 立即發出非阻塞取消訊號，將執行中任務轉為 Paused 快照（保留自動續傳旗標）並以 1.5 秒逾時寫入磁碟，絕不卡死關機程序。
    /// </summary>
    public void FlushForSessionEnding(TimeSpan timeout)
    {
        try
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                cts = _workerCts;
            }
            try { cts?.Cancel(); } catch { }

            bool lockTaken = _saveSemaphore.Wait(timeout);
            try
            {
                string json;
                lock (_stateLock)
                {
                    foreach (BoxJob job in _jobs)
                    {
                        if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                        {
                            job.Status = JobStatus.Paused;
                            job.StatusDetail = $"系統關機自動保存進度 ({job.CompletedItems}/{job.TotalItems})，開機後將自動接續";
                        }
                        foreach (MediaItem item in job.Items)
                        {
                            if (item.Status == SegmentStatus.Processing)
                                item.Status = SegmentStatus.Pending;
                        }
                        RecalculateJobCounters(job);
                    }
                    json = JsonSerializer.Serialize(_jobs, JsonOptions);
                }
                PortableEnvironment.AtomicWriteAllText(PortableEnvironment.QueueStateFilePath, json);
            }
            finally
            {
                if (lockTaken)
                {
                    _saveSemaphore.Release();
                }
            }
        }
        catch
        {
            // Ignore during OS shutdown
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

        uint? srcSerial = PortableEnvironment.TryGetVolumeSerialNumber(cleanSource, out uint sSer) ? sSer : null;
        uint? outSerial = PortableEnvironment.TryGetVolumeSerialNumber(cleanOutput, out uint oSer) ? oSer : null;

        var job = new BoxJob
        {
            Title = folderTitle,
            SourceFolderPath = cleanSource,
            OutputFolderPath = cleanOutput,
            SourceVolumeSerialNumber = srcSerial,
            OutputVolumeSerialNumber = outSerial,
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

    private Task? GetDrainingWorkerTask()
    {
        lock (_stateLock)
        {
            return _workerLoopTask is { IsCompleted: false } t && _workerDraining ? t : null;
        }
    }

    public async Task StartOrResumeQueueAsync()
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Task? draining = GetDrainingWorkerTask();
            if (draining != null)
            {
                try { await draining.ConfigureAwait(false); } catch { }
            }
            StartOrResumeQueueUnderControlGate();
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public void StartOrResumeQueue()
    {
        _controlGate.Wait();
        try
        {
            try { GetDrainingWorkerTask()?.Wait(); } catch { }
            StartOrResumeQueueUnderControlGate();
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private void StartOrResumeQueueUnderControlGate()
    {
        UpdateSettings(s => s.WasManuallyPaused = false);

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

            if (_workerLoopTask is not { IsCompleted: false })
            {
                _workerDraining = false;
                _workerCts?.Dispose();
                var cts = new CancellationTokenSource();
                _workerCts = cts;
                _workerLoopTask = Task.Run(() => RunQueueLoopAsync(cts));
            }
        }

        // 在釋放 _stateLock 後才觸發事件，防止鎖定順序反轉
        NotifyStateChanged();
    }

    public async Task PauseQueueAsync(bool isShutdownAutoPause = false)
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!isShutdownAutoPause)
            {
                UpdateSettings(s => s.WasManuallyPaused = true);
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
                    foreach (MediaItem item in job.Items)
                    {
                        if (item.Status == SegmentStatus.Processing)
                            item.Status = SegmentStatus.Pending;
                    }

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

    public async Task RetryFailedJobAsync(string jobId)
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Task? drainingRetry = GetDrainingWorkerTask();
            if (drainingRetry != null)
            {
                try { await drainingRetry.ConfigureAwait(false); } catch { }
            }
            if (PrepareJobForRetryUnderLock(jobId))
            {
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                StartOrResumeQueueUnderControlGate();
            }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public void RetryFailedJob(string jobId)
    {
        _controlGate.Wait();
        try
        {
            try { GetDrainingWorkerTask()?.Wait(); } catch { }
            if (PrepareJobForRetryUnderLock(jobId))
            {
                _ = SaveQueueStateAsync();
                StartOrResumeQueueUnderControlGate();
            }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private bool PrepareJobForRetryUnderLock(string jobId)
    {
        string? rejectWarning = null;
        bool shouldStart = false;

        lock (_stateLock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null)
                return false;

            if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return false;
            if (job.Status == JobStatus.Completed && job.FailedItems == 0)
                return false;

            // 防降級守門員：若任務已是 Completed（已有完整箱子成品在磁碟上），先檢查若需重編時原始來源檔是否仍在，
            // 絕不允許因為來源記憶卡已拔除或檔案已刪而把既有 99 個項目的成品洗掉！
            if (job.Status == JobStatus.Completed && job.Parts.Count > 0)
            {
                QualityPreset preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
                string segDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);
                foreach (MediaItem item in job.Items.Where(i => i.Status == SegmentStatus.Completed))
                {
                    string segPath = Path.Combine(segDir, Path.ChangeExtension(item.SegmentFileName, preset.ContainerExtension));
                    bool segOnDisk = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(segPath));
                    bool srcOnDisk = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(item.FullPath));
                    if (!segOnDisk && !srcOnDisk)
                    {
                        rejectWarning = $"已取消重試：原始檔案「{item.FileName}」已不在來源位置且暫存已清除，為保護已完成的箱子成品不被降級覆寫，已保留原完成狀態。";
                        break;
                    }
                }
            }

            if (rejectWarning == null)
            {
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
        }

        if (rejectWarning != null)
        {
            EmitLog($"[保護提示] {rejectWarning}");
            NotifyStateChanged();
            return false;
        }

        return shouldStart;
    }

    public static string GetJobSegmentCacheDirectory(string jobId) =>
        Path.Combine(PortableEnvironment.WorkCacheDirectory, jobId, "segments");

    private async Task RunQueueLoopAsync(CancellationTokenSource loopCts)
    {
        CancellationToken queueCt = loopCts.Token;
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
                    {
                        _workerDraining = true;
                        break;
                    }

                    _currentRunningJobId = nextJob.JobId;
                    _currentJobCts = perJobCts;
                    _currentJobTask = jobCompletionTcs.Task;
                }

                try
                {
                    await ExecuteSingleJobAsync(nextJob, perJobCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (queueCt.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException) when (perJobCts.IsCancellationRequested)
                {
                    EmitLog($"任務「{nextJob.Title}」已取消並移除。");
                }
                catch (LowDiskAutoPauseException diskEx)
                {
                    // 磁碟空間低於安全水位時自動安全暫停整個佇列，100% 保住已完成切片不損毀！
                    lock (_stateLock)
                    {
                        foreach (BoxJob j in _jobs)
                        {
                            foreach (MediaItem item in j.Items)
                            {
                                if (item.Status == SegmentStatus.Processing)
                                    item.Status = SegmentStatus.Pending;
                            }

                            if (j.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging or JobStatus.Pending)
                            {
                                RecalculateJobCounters(j);
                                j.Status = JobStatus.Paused;
                                j.StatusDetail = diskEx.Message;
                            }
                        }
                    }
                    UpdateSettings(s => s.WasManuallyPaused = true);
                    EmitLog($"[磁碟空間保護] {diskEx.Message}");
                    await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                    NotifyStateChanged();
                    break;
                }
                catch (Exception ex)
                {
                    bool wasRemoved;
                    lock (_stateLock)
                    {
                        foreach (MediaItem item in nextJob.Items)
                        {
                            if (item.Status == SegmentStatus.Processing)
                                item.Status = SegmentStatus.Pending;
                        }
                        RecalculateJobCounters(nextJob);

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
            lock (_stateLock)
            {
                _workerDraining = true;
            }
            NotifyStateChanged();
        }
    }

    private async Task ExecuteSingleJobAsync(BoxJob job, CancellationToken ct)
    {
        if (!PortableEnvironment.ValidateBundledTools(out string toolErr))
        {
            throw new InvalidOperationException(toolErr);
        }

        QualityPreset preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
        string jobSegmentDir;
        int previousProducedItemCount;
        string sourceFolderSnapshot;
        string outputFolderSnapshot;
        double maxPartDurSnapshot;
        long maxPartBytesSnapshot;

        lock (_stateLock)
        {
            job.StartedAt ??= DateTime.Now;
            RelocateJobDrivePathsUnderLock(job);
            jobSegmentDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);
            previousProducedItemCount = job.Parts.Sum(p => p.ItemCount);
            sourceFolderSnapshot = job.SourceFolderPath;
            outputFolderSnapshot = job.OutputFolderPath;
            maxPartDurSnapshot = job.MaxPartDurationSeconds;
            maxPartBytesSnapshot = job.MaxPartSizeBytes;
        }

        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir));
        CleanupInterruptedTempFiles(jobSegmentDir, outputFolderSnapshot, job.JobId);

        bool needScan;
        lock (_stateLock)
        {
            needScan = job.Items.Count == 0;
            if (needScan)
            {
                job.Status = JobStatus.Scanning;
                job.StatusDetail = "正在掃描資料夾並解析 EXIF / 跨時區拍攝時間軸...";
            }
        }

        if (needScan)
        {
            NotifyStateChanged();
            EmitLog($"開始掃描資料夾：{sourceFolderSnapshot}");

            var scanProgress = new Progress<(int Scanned, int Total, string CurrentFile)>(p =>
            {
                lock (_stateLock)
                {
                    job.StatusDetail = $"正在解析拍攝時間 ({p.Scanned}/{p.Total})：{p.CurrentFile}";
                }
                NotifyStateChanged();
            });

            var scannedItems = await _scanner.ScanFolderAsync(
                sourceFolderSnapshot,
                maxPartDurSnapshot,
                maxPartBytesSnapshot,
                outputFolderSnapshot,
                preset.ContainerExtension,
                preset.MaxBitrateMbps,
                scanProgress,
                ct).ConfigureAwait(false);

            lock (_stateLock)
            {
                job.Items = scannedItems;
                job.TotalItems = job.Items.Count;
            }

            if (scannedItems.Count == 0)
            {
                throw new InvalidOperationException("所選資料夾內沒有找到任何受支援的照片或影片檔案。");
            }

            EmitLog($"掃描完成：共找到 {scannedItems.Count} 個照片/影片項目，已嚴格依拍攝時間順序排列。");
            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        }

        // 關鍵修正：先執行 VerifyExistingSegmentsOnDisk 與 RecalculateJobCounters，
        // 再執行磁碟空間預檢與編碼器鎖定判斷（避免快取已清空時誤讀過期 CompletedItems）！
        List<MediaItem> pendingItems;
        string requestedEnc;
        VideoCodecFamily? lockedFamily;
        bool? locked10BitRequirement;

        lock (_stateLock)
        {
            VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
            RecalculateJobCounters(job);

            if (job.CompletedItems == 0)
            {
                job.LockedFfmpegEncoder = string.Empty;
                job.LockedCodecFamily = null;
            }

            requestedEnc = !string.IsNullOrEmpty(job.LockedFfmpegEncoder)
                ? job.LockedFfmpegEncoder
                : job.PreferredEncoderId;
            lockedFamily = job.CompletedItems > 0 ? job.LockedCodecFamily : null;
            locked10BitRequirement = job.CompletedItems > 0 ? job.LockedUse10Bit : null;

            job.Status = JobStatus.Processing;
            pendingItems = job.Items
                .Where(i => i.Status is SegmentStatus.Pending or SegmentStatus.Processing)
                .OrderBy(i => i.Index)
                .ToList();
        }

        // 檢查輸出磁碟機是否為 FAT32（單檔上限 4 GiB）或剩餘空間不足
        ValidateOutputDiskBeforeEncode(job, preset);

        var hwSummary = await _hwService.GetCapabilitiesAsync(forceReprobe: false, ct).ConfigureAwait(false);
        HardwareEncoderInfo encoder = _hwService.SelectBestEncoder(
            hwSummary,
            preset,
            requestedEnc,
            lockedFamily,
            locked10BitRequirement);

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
                            if (!await channel.Writer.WaitToWriteAsync(token).ConfigureAwait(false))
                                return;

                            PreparedMediaWorkItem prepared = _transcoder.PrepareWorkItemOnCpu(item, preset, actualUse10Bit, jobSegmentDir, token);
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
                                pipelineToken.ThrowIfCancellationRequested();

                                // 執行期磁碟空間斷路器：每 4 個切片檢查一次剩餘空間
                                if ((item.Index & 3) == 0)
                                {
                                    ThrowIfCriticalLowDisk(outputFolderSnapshot, jobSegmentDir);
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
                            catch (Exception) when (pipelineToken.IsCancellationRequested)
                            {
                                // 關鍵修正：當暫停/移除/關機取消瞬間導致子程序或 I/O 拋出例外時，一律歸位為 Pending，絕不誤標為 Failed！
                                lock (_stateLock)
                                {
                                    if (item.Status == SegmentStatus.Processing)
                                        item.Status = SegmentStatus.Pending;
                                }
                                throw new OperationCanceledException(pipelineToken);
                            }
                            catch (Exception itemEx)
                            {
                                // 若非 4 倍數項目因硬碟寫滿導致轉碼失敗，立即檢查剩餘空間，若低於安全線則轉拋 LowDiskAutoPauseException！
                                try
                                {
                                    ThrowIfCriticalLowDisk(outputFolderSnapshot, jobSegmentDir);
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

                Task allPipelineTasks = Task.WhenAll([producerTask, .. consumerTasks]);
                try
                {
                    await allPipelineTasks.ConfigureAwait(false);
                }
                catch
                {
                    // 例外優先權仲裁：1. 外部取消 (Pause/Remove) 優先 -> 2. 磁碟空間不足保護優先 -> 3. 其他例外
                    ct.ThrowIfCancellationRequested();
                    var lowDiskEx = allPipelineTasks.Exception?.Flatten().InnerExceptions.OfType<LowDiskAutoPauseException>().FirstOrDefault();
                    if (lowDiskEx != null)
                    {
                        ExceptionDispatchInfo.Capture(lowDiskEx).Throw();
                    }
                    throw;
                }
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
            if (previousProducedItemCount > 0 && job.CompletedItems < previousProducedItemCount)
            {
                job.Status = JobStatus.Completed;
                job.StatusDetail = $"重試中止：可用切片數 ({job.CompletedItems}) 少於既有成品項目數 ({previousProducedItemCount})，已保留既有完整箱子成品。";
                return;
            }
            totalSegmentsBytes = job.Items.Where(x => x.Status == SegmentStatus.Completed).Sum(x => x.EncodedSizeBytes);
            job.Status = JobStatus.Merging;
            job.StatusDetail = "正在計算 YouTube 十進位 256GB / 12小時分 Part 並無損高速封裝...";
        }
        NotifyStateChanged();

        // 封裝前確認輸出磁碟具備足夠剩餘空間容納合併輸出檔（不誤截斷於 256 GB）
        var outSpaceBeforeMerge = PortableEnvironment.GetVolumeSpaceInfo(outputFolderSnapshot);
        if (outSpaceBeforeMerge.IsValid)
        {
            long mergeNeedBytes = (long)(totalSegmentsBytes * 1.01) + 64L * 1024 * 1024;
            if (outSpaceBeforeMerge.AvailableFreeBytes < mergeNeedBytes)
            {
                double needGb = mergeNeedBytes / 1_000_000_000.0;
                double freeGb = outSpaceBeforeMerge.AvailableFreeBytes / 1_000_000_000.0;
                throw new LowDiskAutoPauseException(
                    $"輸出磁碟 ({outSpaceBeforeMerge.VolumeRoot}) 剩餘空間不足（剩餘 {freeGb:F2} GB，無損合併需至少 {needGb:F2} GB）。已安全保留所有切片進度，清理空間後點擊「開始 / 繼續」即可直接合併！");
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

        // 關鍵修正：僅在 FailedItems == 0（全部項目成功）時自動清除切片快取；
        // 若有單一檔案失敗被略過，保留已完成切片快取以便使用者點擊「重試」時只需補轉失敗檔案，無須重轉全部！
        bool shouldCleanCache;
        lock (_stateLock)
        {
            RecalculateJobCounters(job);
            shouldCleanCache = job.CleanCacheOnComplete && job.FailedItems == 0;
        }

        if (shouldCleanCache)
        {
            DeleteJobCacheDirectories(job);
        }

        lock (_stateLock)
        {
            job.Parts = assembledParts;
            job.CompletedAt = DateTime.Now;
            job.Status = JobStatus.Completed;
            job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片與 YouTube 時間導航說明檔" +
                               (job.FailedItems > 0 ? $"（略過 {job.FailedItems} 個損毀檔，可按重試補轉）" : string.Empty);
        }

        EmitLog($"任務「{job.Title}」全部製作完成！共產出 {assembledParts.Count} 個 Part，輸出目錄：{outputFolderSnapshot}");
        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        NotifyStateChanged();
    }

    private static void RelocateJobDrivePathsUnderLock(BoxJob job)
    {
        string oldSource = job.SourceFolderPath;
        string newSource = PortableEnvironment.TryRelocatePortablePath(
            oldSource,
            isDirectory: true,
            expectedVolumeSerial: job.SourceVolumeSerialNumber);

        // 若為舊版未記錄 VolumeSerialNumber 之任務且有已掃描項目，抽樣驗證檔案路徑與精確位元組大小完全吻合才允許重定位
        if (string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(oldSource)) &&
            job.Items.Count > 0 &&
            oldSource.Length >= 3 && oldSource[1] == ':')
        {
            string relativeTail = oldSource[3..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(relativeTail))
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
                        continue;

                    string candDir = Path.Combine(drive.RootDirectory.FullName, relativeTail);
                    if (!Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(candDir)))
                        continue;

                    var sampleItems = job.Items.Take(3).Append(job.Items[^1]).Distinct().ToList();
                    bool allMatch = sampleItems.All(it =>
                    {
                        string candFile = Path.Combine(candDir, it.RelativePath);
                        var fi = new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(candFile));
                        return fi.Exists && fi.Length == it.SourceFileSizeBytes;
                    });

                    if (allMatch)
                    {
                        newSource = candDir;
                        break;
                    }
                }
            }
        }

        if (!string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase))
        {
            job.SourceFolderPath = PortableEnvironment.NormalizeDirectoryPath(newSource);
            if (PortableEnvironment.TryGetVolumeSerialNumber(job.SourceFolderPath, out uint newSrcSer))
            {
                job.SourceVolumeSerialNumber = newSrcSer;
            }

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
            string relocatedOut = PortableEnvironment.TryRelocatePortablePath(
                oldOut,
                isDirectory: true,
                expectedVolumeSerial: job.OutputVolumeSerialNumber);

            if (!string.Equals(oldOut, relocatedOut, StringComparison.OrdinalIgnoreCase))
            {
                job.OutputFolderPath = PortableEnvironment.NormalizeDirectoryPath(relocatedOut);
            }
            else if (!Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(oldOut)) &&
                     oldOut.Length >= 3 && oldOut[1] == ':')
            {
                // 若輸出目錄尚未建立，但來源磁碟已從 E: 變更為 F: 且輸出原與來源同磁碟（或透過 OutputVolumeSerialNumber 匹配磁碟根目錄）
                if (!string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase) &&
                    oldSource.Length >= 2 && newSource.Length >= 2 &&
                    char.ToUpperInvariant(oldOut[0]) == char.ToUpperInvariant(oldSource[0]))
                {
                    job.OutputFolderPath = newSource[..2] + oldOut[2..];
                }
                else if (job.OutputVolumeSerialNumber.HasValue && job.OutputVolumeSerialNumber.Value != 0)
                {
                    string relocatedRoot = PortableEnvironment.TryRelocatePortablePath(
                        oldOut[..3],
                        isDirectory: true,
                        expectedVolumeSerial: job.OutputVolumeSerialNumber);
                    if (relocatedRoot.Length >= 2 && relocatedRoot[1] == ':')
                    {
                        job.OutputFolderPath = relocatedRoot[..2] + oldOut[2..];
                    }
                }
            }
        }
    }

    private void ValidateOutputDiskBeforeEncode(BoxJob job, QualityPreset preset)
    {
        string outputFolder;
        double photoDur;
        long maxPartBytes;
        List<MediaItem> itemsSnapshot;

        lock (_stateLock)
        {
            outputFolder = job.OutputFolderPath;
            photoDur = Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0);
            maxPartBytes = job.MaxPartSizeBytes;
            itemsSnapshot = [.. job.Items];
        }

        var vol = PortableEnvironment.GetVolumeSpaceInfo(outputFolder);
        if (!vol.IsValid)
            return;

        double totalEstSeconds = itemsSnapshot
            .Where(i => i.Status != SegmentStatus.Completed)
            .Sum(i => i.Kind == MediaKind.Photo
                ? photoDur
                : Math.Max(0.5, i.ClipDurationSeconds ?? i.SourceDurationSeconds));

        double totalAllSeconds = itemsSnapshot.Sum(i => i.Kind == MediaKind.Photo
            ? photoDur
            : Math.Max(0.5, i.ClipDurationSeconds ?? i.SourceDurationSeconds));

        double photoSec = itemsSnapshot.Count(i => i.Kind == MediaKind.Photo) * photoDur;
        double videoSec = Math.Max(0, totalAllSeconds - photoSec);
        double targetBytesPerSec = preset.TargetBitrateMbps * 1_000_000.0 / 8.0;
        long estimatedTotalBytes = (long)((videoSec * targetBytesPerSec) + (photoSec * targetBytesPerSec * 0.30));

        if (vol.IsFat32 && (estimatedTotalBytes > Fat32SafeMaxBytes || maxPartBytes > Fat32SafeMaxBytes))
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
