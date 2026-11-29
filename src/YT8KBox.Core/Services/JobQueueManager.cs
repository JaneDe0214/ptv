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
    public bool PauseAfterEachPart { get; set; }
    public bool WasManuallyPaused { get; set; }

    // YouTube Data API v3 極速上傳偏好設定
    public string YouTubePrivacyStatus { get; set; } = "private";
    public int YouTubeUploadChunkMb { get; set; } = 64;
    public int YouTubeMaxConcurrentUploads { get; set; } = 2;
    public bool YouTubeUploadSrtCaption { get; set; } = true;
    public bool AutoUploadToYouTubeAfterMerge { get; set; }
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
    public event Action<BoxJob>? JobCompleted;
    public event Action<BoxJob, PartResult>? RollingPartFinalized;

    public void MutateStateUnderLock(Action mutator)
    {
        lock (_stateLock)
        {
            mutator();
        }
    }

    public Task PersistStateNowAsync(bool throttled = false) => SaveQueueStateAsync(throttled);
    public void NotifyExternalStateChanged() => NotifyStateChanged();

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
            PortableEnvironment.AtomicWriteAllText(PortableEnvironment.AppSettingsFilePath, json, flushToDisk: true);
        }
        catch
        {
            // Ignore
        }
    }

    public async Task LoadQueueStateAsync(CancellationToken ct = default)
    {
        string extQueuePath = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.QueueStateFilePath);
        string extBackupPath = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.QueueStateBackupFilePath);

        List<BoxJob>? loadedJobs = await TryDeserializeQueueFileAsync(extQueuePath, ct).ConfigureAwait(false);
        if (loadedJobs == null && File.Exists(extBackupPath))
        {
            loadedJobs = await TryDeserializeQueueFileAsync(extBackupPath, ct).ConfigureAwait(false);
            if (loadedJobs != null)
            {
                EmitLog("偵測到主佇列狀態檔異常，已自動從斷電備援檔 (.bak) 100% 還原歷史工作進度！");
            }
        }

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

                foreach (PartResult part in job.Parts)
                {
                    if (part.YouTubeUploadStatus is YouTubeUploadStatus.Uploading or YouTubeUploadStatus.Queued)
                    {
                        part.YouTubeUploadStatus = YouTubeUploadStatus.Paused;
                    }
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

    private async Task<List<BoxJob>?> TryDeserializeQueueFileAsync(string extFilePath, CancellationToken ct)
    {
        if (!File.Exists(extFilePath))
            return null;

        try
        {
            string json = await File.ReadAllTextAsync(extFilePath, PortableEnvironment.Utf8NoBom, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json) || json[0] == '\0')
                return null;
            return JsonSerializer.Deserialize<List<BoxJob>>(json, JsonOptions);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            EmitLog($"讀取歷史佇列狀態檔時發生例外（已嘗試安全復原）：{ex.Message}");
            return null;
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
            PortableEnvironment.AtomicWriteAllText(
                PortableEnvironment.QueueStateFilePath,
                json,
                flushToDisk: !throttled,
                backupTargetPath: PortableEnvironment.QueueStateBackupFilePath);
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
                PortableEnvironment.AtomicWriteAllText(
                    PortableEnvironment.QueueStateFilePath,
                    json,
                    flushToDisk: true,
                    backupTargetPath: PortableEnvironment.QueueStateBackupFilePath);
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
        bool cleanCacheOnComplete = true,
        bool pauseAfterEachPart = false)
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
            CleanCacheOnComplete = cleanCacheOnComplete,
            PauseAfterEachPart = pauseAfterEachPart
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

        // 先在鎖內擷取防降級檢查所需的唯讀快照，將磁碟 File.Exists 檢查移出 _stateLock 以徹底避免卡住 UI 執行緒！
        QualityPreset? completedPreset = null;
        BoxJob? snapshotJob = null;
        List<(string SegmentFileName, string FullPath, string ContainerSourcePath, string FileName, bool CleanedAfterMerge, int Index)>? completedChecks = null;
        List<(int FirstIdx, int LastIdx, string VideoPath)>? finalizedPartRanges = null;

        lock (_stateLock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null)
                return false;

            if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return false;
            if (job.Status == JobStatus.Completed && job.FailedItems == 0)
                return false;

            if (job.Status == JobStatus.Completed && job.Parts.Count > 0)
            {
                completedPreset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
                snapshotJob = job;
                completedChecks = job.Items
                    .Where(i => i.Status == SegmentStatus.Completed)
                    .Select(i => (i.SegmentFileName, i.FullPath, i.ContainerSourcePath, i.FileName, i.SegmentCleanedAfterPartMerge, i.Index))
                    .ToList();
                finalizedPartRanges = job.Parts
                    .Select(p => (p.FirstItemIndex, p.LastItemIndex, p.VideoOutputPath))
                    .ToList();
            }
        }

        if (snapshotJob != null && completedPreset != null && completedChecks != null)
        {
            string segDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(snapshotJob);
            foreach (var entry in completedChecks)
            {
                if (entry.CleanedAfterMerge && finalizedPartRanges != null)
                {
                    var coveringPart = finalizedPartRanges.FirstOrDefault(p => entry.Index >= p.FirstIdx && entry.Index <= p.LastIdx);
                    if (!string.IsNullOrWhiteSpace(coveringPart.VideoPath) &&
                        File.Exists(PortableEnvironment.ToExtendedSyntaxPath(coveringPart.VideoPath)))
                    {
                        continue;
                    }
                }

                string segPath = Path.Combine(segDir, Path.ChangeExtension(entry.SegmentFileName, completedPreset.ContainerExtension));
                bool segOnDisk = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(segPath));
                string physicalSrc = !string.IsNullOrWhiteSpace(entry.ContainerSourcePath) ? entry.ContainerSourcePath : entry.FullPath;
                bool srcOnDisk = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(physicalSrc));
                if (!segOnDisk && !srcOnDisk)
                {
                    rejectWarning = $"已取消重試：原始檔案「{entry.FileName}」已不在來源位置且暫存已清除，為保護已完成的箱子成品不被降級覆寫，已保留原完成狀態。";
                    break;
                }
            }
        }

        lock (_stateLock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null || job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return false;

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
                catch (PauseAfterPartCompletedException partPauseEx)
                {
                    // 彈性空間調度暫停：剛完成封裝 1 卷 Part 並已刪除其暫存切片，安全暫停佇列讓使用者先上傳雲端並刪檔騰出空間後再按「繼續」
                    lock (_stateLock)
                    {
                        foreach (MediaItem item in nextJob.Items)
                        {
                            if (item.Status == SegmentStatus.Processing)
                                item.Status = SegmentStatus.Pending;
                        }
                        RecalculateJobCounters(nextJob);
                        nextJob.Status = JobStatus.Paused;
                        nextJob.StatusDetail = partPauseEx.Message;
                    }
                    UpdateSettings(s => s.WasManuallyPaused = true);
                    EmitLog($"⏸ [彈性空間調度] {partPauseEx.Message}");
                    await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                    NotifyStateChanged();
                    break;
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

        // 先在鎖外執行外接硬碟代號重定位與快取目錄可寫性探測（絕不在 _stateLock 內執行同步磁碟/網路 I/O 阻塞 UI！）
        var relocatedPaths = ComputeRelocatedJobPathsOffLock(job);

        lock (_stateLock)
        {
            job.StartedAt ??= DateTime.Now;
            ApplyRelocatedJobPathsUnderLock(job, relocatedPaths);
            previousProducedItemCount = job.Parts.Sum(p => p.ItemCount);
            sourceFolderSnapshot = job.SourceFolderPath;
            outputFolderSnapshot = job.OutputFolderPath;
            maxPartDurSnapshot = job.MaxPartDurationSeconds;
            maxPartBytesSnapshot = job.MaxPartSizeBytes;
        }

        jobSegmentDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);
        string scratchDir = PortableEnvironment.ResolveFastScratchDirectory(job.JobId, jobSegmentDir);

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
                throw new InvalidOperationException("所選資料夾內沒有找到任何受支援的照片、影片、錄音或光碟映像檔案。");
            }

            int photoCnt = scannedItems.Count(i => i.Kind == MediaKind.Photo);
            int videoCnt = scannedItems.Count(i => i.Kind == MediaKind.Video);
            int audioCnt = scannedItems.Count(i => i.Kind == MediaKind.Audio);
            int discCnt = scannedItems.Count(i => i.IsInsideContainer);
            string detailCount = audioCnt > 0 || discCnt > 0
                ? $"（照片 {photoCnt}、影片 {videoCnt}、錄音 {audioCnt}{(discCnt > 0 ? $"，含光碟映像內 {discCnt} 筆" : string.Empty)}）"
                : string.Empty;
            EmitLog($"掃描完成：共找到 {scannedItems.Count} 個媒體項目{detailCount}，已嚴格依拍攝時間順序排列。");
            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        }

        // 關鍵修正：先執行 VerifyExistingSegmentsOnDisk 與 RecalculateJobCounters，
        // 再執行磁碟空間預檢與編碼器鎖定判斷（避免快取已清空時誤讀過期 CompletedItems）！
        List<MediaItem> pendingItems;
        string requestedEnc;
        VideoCodecFamily? lockedFamily;
        bool? locked10BitRequirement;
        List<int> deletedDeliveredParts = [];

        lock (_stateLock)
        {
            VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
            RecalculateJobCounters(job);
            deletedDeliveredParts = job.Parts
                .Where(p => p.IsFinalizedAndDelivered && p.LocalVideoDeletedByUser)
                .Select(p => p.PartNumber)
                .ToList();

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

        // 檢查輸出磁碟機與暫存磁碟機是否為 FAT32（單檔上限 4 GiB）或剩餘空間不足
        ValidateOutputDiskBeforeEncode(job, preset, jobSegmentDir);

        if (deletedDeliveredParts.Count > 0)
        {
            string delList = string.Join(", ", deletedDeliveredParts.Select(n => $"Part {n:D2}"));
            EmitLog($"♻️ [彈性空間調度] 偵測到已交付的 {delList} 本機影片已由您移除釋放硬碟空間，系統已鎖定其完成進度，直接接續製作剩餘 Part（絕不重做）！");
        }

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

        var (effectiveMaxPartDur, effectiveMaxPartBytes) = PartSplitterAndChapterService.ComputeEffectivePartLimits(job);
        using var rollingMergeGate = new SemaphoreSlim(1, 1);
        CancellationTokenSource? activePipelineCts = null;
        PauseAfterPartCompletedException? pauseAfterPartEx = null;

        async Task TryFlushReadyRollingPartsAsync(CancellationToken outerJobToken)
        {
            if (outerJobToken.IsCancellationRequested || pauseAfterPartEx != null)
                return;
            if (!rollingMergeGate.Wait(0))
                return;

            try
            {
                while (!outerJobToken.IsCancellationRequested && pauseAfterPartEx == null)
                {
                    List<MediaItem>? readyBucket = null;
                    int nextPartNo = 1;
                    bool hasAnySubfolders = false;
                    string? collisionTag = null;
                    HashSet<string>? sourcePathsSet = null;
                    HashSet<string>? ownPreviousPaths = null;
                    bool triggeredByLowDisk = false;
                    bool hasMoreUnmergedItemsAfterBucket = false;
                    bool jobPauseAfterEachPart = false;

                    var outVolNow = PortableEnvironment.GetVolumeSpaceInfo(outputFolderSnapshot);

                    lock (_stateLock)
                    {
                        if (!job.CleanCacheOnComplete || job.FailedItems > 0 || job.Items.Count < 2)
                            break;

                        jobPauseAfterEachPart = job.PauseAfterEachPart;

                        var rollingParts = job.Parts
                            .Where(p => p.IsFinalizedAndDelivered ||
                                        job.Items.Any(i => i.Index >= p.FirstItemIndex && i.Index <= p.LastItemIndex && i.SegmentCleanedAfterPartMerge))
                            .ToList();
                        if (job.Parts.Count > 0 && rollingParts.Count == 0)
                            break;

                        int nextStartIdx = rollingParts.Count > 0
                            ? rollingParts.Max(p => p.LastItemIndex) + 1
                            : 0;
                        if (nextStartIdx >= job.Items.Count)
                            break;

                        var bucket = new List<MediaItem>();
                        double curDur = 0.0;
                        long curBytes = 0L;
                        bool overflowTriggered = false;

                        for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
                        {
                            MediaItem cur = job.Items[idx];
                            if (cur.Status != SegmentStatus.Completed)
                                break;
                            if (cur.SegmentCleanedAfterPartMerge)
                                continue;

                            double itemDur = Math.Max(0.05, cur.EncodedDurationSeconds) + 0.005;
                            long itemBytes = Math.Max(512L, cur.EncodedSizeBytes);
                            long projectedBytes = PartSplitterAndChapterService.ProjectPartBytes(curBytes, itemBytes);

                            if (bucket.Count > 0 &&
                                (curDur + itemDur > effectiveMaxPartDur || projectedBytes > effectiveMaxPartBytes))
                            {
                                overflowTriggered = true;
                                break;
                            }

                            bucket.Add(cur);
                            curDur += itemDur;
                            curBytes += itemBytes;
                        }

                        if (bucket.Count == 0)
                            break;

                        int lastBucketIdx = bucket[^1].Index;
                        hasMoreUnmergedItemsAfterBucket = job.Items.Any(i => i.Index > lastBucketIdx && !i.SegmentCleanedAfterPartMerge);

                        // 觸發條件 1：標準達單 Part 時長或容量上限溢位
                        // 觸發條件 2：勾選「每完成 1 個 Part 自動暫停」且目前連續累積已達 >= 97% 單 Part 上限（不等下一筆巨檔先轉完！）
                        bool nearFullForPauseMode = jobPauseAfterEachPart &&
                                                    hasMoreUnmergedItemsAfterBucket &&
                                                    (curDur >= effectiveMaxPartDur * 0.98 ||
                                                     PartSplitterAndChapterService.ProjectPartBytes(curBytes, 0) >= (long)(effectiveMaxPartBytes * 0.97));

                        // 觸發條件 3：低空間防死鎖彈性提前成卷 — 若再繼續累積切片將導致剩餘空間不足以執行無損合併，提前封裝為 1 卷 Part 並清暫存！
                        if (!overflowTriggered && !nearFullForPauseMode && hasMoreUnmergedItemsAfterBucket && outVolNow.IsValid)
                        {
                            bool meaningfulBucket = curBytes >= 256L * 1024L * 1024L ||
                                                    (outVolNow.AvailableFreeBytes < 6L * 1024L * 1024L * 1024L && curBytes >= 32L * 1024L * 1024L);
                            long mergeHeadroomNeeded = (long)(curBytes * 1.12) + 3L * 1024L * 1024L * 1024L;
                            if (meaningfulBucket && outVolNow.AvailableFreeBytes <= mergeHeadroomNeeded)
                            {
                                triggeredByLowDisk = true;
                            }
                        }

                        if (!overflowTriggered && !nearFullForPauseMode && !triggeredByLowDisk)
                            break;

                        readyBucket = bucket;
                        nextPartNo = job.Parts.Count > 0 ? job.Parts.Max(p => p.PartNumber) + 1 : 1;
                        hasAnySubfolders = job.Items.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
                        collisionTag = job.LockedOutputCollisionTag;
                        if (collisionTag == null)
                        {
                            sourcePathsSet = new HashSet<string>(
                                job.Items.Select(i =>
                                    PortableEnvironment.StripExtendedPrefix(
                                        Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(i.IsInsideContainer ? i.ContainerSourcePath : i.FullPath)))),
                                StringComparer.OrdinalIgnoreCase);
                            ownPreviousPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (PartResult op in job.Parts)
                            {
                                if (!string.IsNullOrWhiteSpace(op.VideoOutputPath))
                                    ownPreviousPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(op.VideoOutputPath))));
                                if (!string.IsNullOrWhiteSpace(op.DescriptionOutputPath))
                                    ownPreviousPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(op.DescriptionOutputPath))));
                            }
                        }
                    }

                    if (readyBucket == null)
                        break;

                    bool willPauseAfterThisPart = (jobPauseAfterEachPart || triggeredByLowDisk) && hasMoreUnmergedItemsAfterBucket;
                    if (willPauseAfterThisPart)
                    {
                        // 立即停止生產者與其他 GPU 執行緒，避免在封裝本 Part 期間多轉一堆下一卷暫存檔浪費硬碟空間！
                        try { activePipelineCts?.Cancel(); } catch { }
                    }

                    if (collisionTag == null)
                    {
                        collisionTag = _partAssembler.ResolveOrReuseCollisionTag(
                            job, preset, expectedMinParts: Math.Max(2, nextPartNo + 1),
                            sourcePathsSet!, ownPreviousPaths!);
                        lock (_stateLock)
                        {
                            job.LockedOutputCollisionTag ??= collisionTag;
                            collisionTag = job.LockedOutputCollisionTag;
                        }
                    }

                    var rollingProgress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
                    {
                        EmitLog($"[分卷即時封裝] {p.Message}");
                    });

                    var producedParts = await _partAssembler.AssembleRollingPartBucketAsync(
                        job, preset, jobSegmentDir, readyBucket, nextPartNo, collisionTag,
                        hasAnySubfolders, rollingProgress, outerJobToken).ConfigureAwait(false);

                    if (producedParts.Count == 0)
                        break;

                    // Write-Ahead 斷電安全順序：成品 Part 已原子落地 -> 標記 IsFinalizedAndDelivered 與 SegmentCleanedAfterPartMerge 並刷盤保存檢查點 -> 才安全刪除該卷切片暫存！
                    lock (_stateLock)
                    {
                        foreach (PartResult pp in producedParts)
                        {
                            pp.IsFinalizedAndDelivered = true;
                        }
                        job.Parts.AddRange(producedParts);
                        foreach (MediaItem consumed in readyBucket)
                        {
                            consumed.SegmentCleanedAfterPartMerge = true;
                        }
                    }
                    await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

                    long reclaimedBytes = 0;
                    foreach (MediaItem consumed in readyBucket)
                    {
                        string segPath = Path.Combine(jobSegmentDir, consumed.SegmentFileName);
                        try
                        {
                            string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                            if (File.Exists(extSeg))
                            {
                                reclaimedBytes += new FileInfo(extSeg).Length;
                            }
                        }
                        catch { }
                        SegmentTranscoderService.SafeDeleteFile(segPath);
                    }

                    string reclaimedLabel = reclaimedBytes >= 1_000_000_000L
                        ? $"{reclaimedBytes / 1_000_000_000.0:F2} GB"
                        : $"{reclaimedBytes / 1_000_000.0:F1} MB";
                    string partNos = string.Join(", ", producedParts.Select(p => $"Part {p.PartNumber:D2}"));
                    EmitLog($"⚡ [分卷即時釋放] 已完成封裝 {partNos}（含 .srt 字幕與完整清單），並即時清除 {readyBucket.Count} 個已用完切片暫存（釋放 {reclaimedLabel}）！");
                    NotifyStateChanged();

                    foreach (PartResult pp in producedParts)
                    {
                        try { RollingPartFinalized?.Invoke(job, pp); } catch { }
                    }

                    if (willPauseAfterThisPart)
                    {
                        string reasonPrefix = triggeredByLowDisk
                            ? $"硬碟剩餘空間吃緊，已提前封裝 {partNos} 並清除暫存（釋放 {reclaimedLabel}）！"
                            : $"已完成封裝 {partNos} 並清除暫存（釋放 {reclaimedLabel}）！";
                        pauseAfterPartEx = new PauseAfterPartCompletedException(
                            $"{reasonPrefix}您現在可先上傳雲端並刪除本機 {partNos} 影片釋放空間，準備好後點擊「▶ 開始 / 繼續」將自動從下一卷接續（絕不重做已刪 Part）。");
                        break;
                    }
                }
            }
            finally
            {
                rollingMergeGate.Release();
            }
        }

        if (pendingItems.Count == 0 && job.CleanCacheOnComplete && job.PauseAfterEachPart && job.FailedItems == 0)
        {
            // 若前次暫停前已預先轉好足以跨越多卷的切片，續作時仍嚴格遵守「每完成 1 個 Part 自動暫停」逐卷封裝與釋放空間！
            await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
            if (pauseAfterPartEx != null)
            {
                ExceptionDispatchInfo.Capture(pauseAfterPartEx).Throw();
            }
        }

        if (pendingItems.Count > 0)
        {
            string? sharedSilentAudioPath = pendingItems.Any(x => x.Kind == MediaKind.Photo)
                ? await _transcoder.EnsureSharedSilentAudioAsync(preset, job.PhotoDurationSeconds, jobSegmentDir, ct).ConfigureAwait(false)
                : null;

            long totalRamBytes = hwSummary.TotalMemoryBytes > 0
                ? hwSummary.TotalMemoryBytes
                : DxgiGpuInspector.GetTotalPhysicalMemoryBytes();

            var sw = Stopwatch.StartNew();
            int newlyProcessed = 0;

            // 依據實體記憶體與目標解析度智慧調節 CPU 預解碼與 GPU 編碼並行度，兼顧頂級桌機極速與 8GB 筆電零 OOM！
            int encodeWorkers = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);
            if (preset.Is8K && totalRamBytes < 10L * 1024L * 1024L * 1024L)
            {
                encodeWorkers = 1;
            }

            int cpuPredecodeWorkers = (preset.Is8K, totalRamBytes) switch
            {
                (true, < 10L * 1024L * 1024L * 1024L) => Math.Clamp(Environment.ProcessorCount / 4, 1, 2),
                (true, < 20L * 1024L * 1024L * 1024L) => Math.Clamp(Environment.ProcessorCount / 3, 2, 4),
                _ => Math.Clamp(Environment.ProcessorCount / 3, 2, 6)
            };

            // 動態協調 Magick.NET OpenMP 執行緒配額，徹底根除 6 路 × 28 核心 = 168 執行緒爭搶！
            PhotoDecoderService.ConfigureMagickThreadBudget(cpuPredecodeWorkers);

            int maxPhotoBatchSize = preset.Is8K
                ? (totalRamBytes < 12L * 1024L * 1024L * 1024L ? 3 : 6)
                : 8;
            int channelCapacity = preset.Is8K
                ? (totalRamBytes < 12L * 1024L * 1024L * 1024L ? 4 : 8)
                : 10;

            double clampedPhotoDur = Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0);
            int photoTotalFrames = Math.Max(2, (int)Math.Round(clampedPhotoDur * preset.Fps));
            int photoUnitFrames = SegmentTranscoderService.ComputePhotoUnitFrames(preset, photoTotalFrames);
            bool canBatchPhotos = encoder.FfmpegEncoderName != "hevc_mf" &&
                                  photoUnitFrames > 0 &&
                                  preset.Fps % photoUnitFrames == 0;

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            activePipelineCts = pipelineCts;
            CancellationToken pipelineToken = pipelineCts.Token;

            var channel = Channel.CreateBounded<PreparedMediaWorkItem>(new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = false
            });

            async Task ProcessSinglePreparedWorkItemAsync(PreparedMediaWorkItem work)
            {
                MediaItem item = work.Item;
                try
                {
                    pipelineToken.ThrowIfCancellationRequested();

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
                        work.PreRenderedPixelFormat,
                        work.PreDecodedWidth,
                        work.PreDecodedHeight,
                        sharedSilentAudioPath,
                        hwSummary.PrimaryHardwareAdapterIndex,
                        encodeWorkers,
                        scratchDir).ConfigureAwait(false);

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
                    lock (_stateLock)
                    {
                        if (item.Status == SegmentStatus.Processing)
                            item.Status = SegmentStatus.Pending;
                    }
                    throw new OperationCanceledException(pipelineToken);
                }
                catch (Exception itemEx)
                {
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
                UpdateJobProgressTextUnderLock(job, encoder, preset, sw, doneNow, pendingItems.Count, item.FileName);
                NotifyStateChanged();
                await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                if (job.CleanCacheOnComplete)
                {
                    await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
                }
            }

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

                            PreparedMediaWorkItem prepared = _transcoder.PrepareWorkItemOnCpu(
                                item, preset, encoder, actualUse10Bit, jobSegmentDir, scratchDir, token);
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
                }, CancellationToken.None);

                var consumerTasks = Enumerable.Range(0, encodeWorkers).Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        while (await channel.Reader.WaitToReadAsync(pipelineToken).ConfigureAwait(false))
                        {
                            if (!channel.Reader.TryRead(out PreparedMediaWorkItem? firstWork) || firstWork == null)
                                continue;

                            if (canBatchPhotos &&
                                firstWork.Item.Kind == MediaKind.Photo &&
                                !string.IsNullOrEmpty(firstWork.PreRenderedCanvasPath) &&
                                !string.IsNullOrEmpty(firstWork.PreRenderedPixelFormat))
                            {
                                var photoBatch = new List<PreparedMediaWorkItem>(maxPhotoBatchSize) { firstWork };
                                PreparedMediaWorkItem? deferredNonBatch = null;

                                try
                                {
                                    while (photoBatch.Count < maxPhotoBatchSize)
                                    {
                                        if (channel.Reader.TryRead(out PreparedMediaWorkItem? nextWork) && nextWork != null)
                                        {
                                            if (nextWork.Item.Kind == MediaKind.Photo &&
                                                !string.IsNullOrEmpty(nextWork.PreRenderedCanvasPath) &&
                                                string.Equals(nextWork.PreRenderedPixelFormat, firstWork.PreRenderedPixelFormat, StringComparison.OrdinalIgnoreCase))
                                            {
                                                photoBatch.Add(nextWork);
                                            }
                                            else
                                            {
                                                deferredNonBatch = nextWork;
                                                break;
                                            }
                                        }
                                        else
                                        {
                                            // 短暫等候最多 80ms 湊批，避免剛解碼完的照片被拆成單張冷啟動
                                            using var waitBatchCts = CancellationTokenSource.CreateLinkedTokenSource(pipelineToken);
                                            waitBatchCts.CancelAfter(80);
                                            bool hasMore;
                                            try
                                            {
                                                hasMore = await channel.Reader.WaitToReadAsync(waitBatchCts.Token).ConfigureAwait(false);
                                            }
                                            catch (OperationCanceledException) when (!pipelineToken.IsCancellationRequested)
                                            {
                                                break;
                                            }
                                            if (!hasMore)
                                                break;
                                        }
                                    }

                                    if (photoBatch.Count >= 2)
                                    {
                                        bool batchSucceeded = false;
                                        try
                                        {
                                            pipelineToken.ThrowIfCancellationRequested();
                                            ThrowIfCriticalLowDisk(outputFolderSnapshot, jobSegmentDir);

                                            lock (_stateLock)
                                            {
                                                foreach (var pw in photoBatch)
                                                {
                                                    pw.Item.Status = SegmentStatus.Processing;
                                                    pw.Item.ErrorMessage = null;
                                                }
                                            }

                                            var batchOutcomes = await _transcoder.TryTranscodePhotoBatchAsync(
                                                photoBatch, preset, encoder, actualUse10Bit,
                                                job.PhotoDurationSeconds, jobSegmentDir, sharedSilentAudioPath,
                                                encodeWorkers, pipelineToken).ConfigureAwait(false);

                                            if (batchOutcomes != null && batchOutcomes.Count == photoBatch.Count)
                                            {
                                                batchSucceeded = true;
                                                lock (_stateLock)
                                                {
                                                    for (int bi = 0; bi < photoBatch.Count; bi++)
                                                    {
                                                        MediaItem bItem = photoBatch[bi].Item;
                                                        TranscodeOutcome outcome = batchOutcomes[bi];
                                                        bItem.SegmentFileName = outcome.SegmentFileName;
                                                        bItem.EncodedSizeBytes = outcome.EncodedSizeBytes;
                                                        bItem.EncodedDurationSeconds = outcome.EncodedDurationSeconds;
                                                        if (outcome.ResolvedSourceWidth > 0 && outcome.ResolvedSourceHeight > 0)
                                                        {
                                                            bItem.SourceWidth = outcome.ResolvedSourceWidth;
                                                            bItem.SourceHeight = outcome.ResolvedSourceHeight;
                                                        }
                                                        bItem.ErrorMessage = null;
                                                        bItem.Status = SegmentStatus.Completed;
                                                    }
                                                }

                                                foreach (var pw in photoBatch)
                                                {
                                                    SegmentTranscoderService.SafeDeleteFile(pw.PreRenderedCanvasPath);
                                                }

                                                int doneNow = Interlocked.Add(ref newlyProcessed, photoBatch.Count);
                                                UpdateJobProgressTextUnderLock(job, encoder, preset, sw, doneNow, pendingItems.Count, photoBatch[^1].Item.FileName);
                                                NotifyStateChanged();
                                                await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                                                if (job.CleanCacheOnComplete)
                                                {
                                                    await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
                                                }
                                            }
                                            else
                                            {
                                                lock (_stateLock)
                                                {
                                                    foreach (var pw in photoBatch)
                                                    {
                                                        if (pw.Item.Status == SegmentStatus.Processing)
                                                            pw.Item.Status = SegmentStatus.Pending;
                                                    }
                                                }
                                            }
                                        }
                                        catch (LowDiskAutoPauseException)
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var pw in photoBatch)
                                                {
                                                    if (pw.Item.Status == SegmentStatus.Processing)
                                                        pw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                            try { pipelineCts.Cancel(); } catch { }
                                            throw;
                                        }
                                        catch (Exception) when (pipelineToken.IsCancellationRequested)
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var pw in photoBatch)
                                                {
                                                    if (pw.Item.Status == SegmentStatus.Processing)
                                                        pw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                            throw new OperationCanceledException(pipelineToken);
                                        }
                                        catch
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var pw in photoBatch)
                                                {
                                                    if (pw.Item.Status == SegmentStatus.Processing)
                                                        pw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                        }

                                        if (!batchSucceeded)
                                        {
                                            foreach (var pw in photoBatch)
                                            {
                                                await ProcessSinglePreparedWorkItemAsync(pw).ConfigureAwait(false);
                                            }
                                        }
                                    }
                                    else
                                    {
                                        await ProcessSinglePreparedWorkItemAsync(photoBatch[0]).ConfigureAwait(false);
                                    }

                                    if (deferredNonBatch != null)
                                    {
                                        await ProcessSinglePreparedWorkItemAsync(deferredNonBatch).ConfigureAwait(false);
                                    }
                                }
                                finally
                                {
                                    foreach (var pw in photoBatch)
                                        SegmentTranscoderService.SafeDeleteFile(pw.PreRenderedCanvasPath);
                                    if (deferredNonBatch != null)
                                        SegmentTranscoderService.SafeDeleteFile(deferredNonBatch.PreRenderedCanvasPath);
                                }
                            }
                            else
                            {
                                await ProcessSinglePreparedWorkItemAsync(firstWork).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        try { pipelineCts.Cancel(); } catch { }
                        throw;
                    }
                }, CancellationToken.None)).ToArray();

                Task allPipelineTasks = Task.WhenAll([producerTask, .. consumerTasks]);
                try
                {
                    await allPipelineTasks.ConfigureAwait(false);
                }
                catch
                {
                    // 例外優先權仲裁：1. 外部取消 (Pause/Remove) -> 2. 磁碟空間不足保護 -> 3. 每 Part 自動暫停 -> 4. 其他例外
                    ct.ThrowIfCancellationRequested();
                    var lowDiskEx = allPipelineTasks.Exception?.Flatten().InnerExceptions.OfType<LowDiskAutoPauseException>().FirstOrDefault();
                    if (lowDiskEx != null)
                    {
                        ExceptionDispatchInfo.Capture(lowDiskEx).Throw();
                    }
                    if (pauseAfterPartEx != null)
                    {
                        ExceptionDispatchInfo.Capture(pauseAfterPartEx).Throw();
                    }
                    throw;
                }

                if (pauseAfterPartEx != null)
                {
                    ExceptionDispatchInfo.Capture(pauseAfterPartEx).Throw();
                }
            }
            finally
            {
                activePipelineCts = null;
                while (channel.Reader.TryRead(out var leftover))
                {
                    SegmentTranscoderService.SafeDeleteFile(leftover.PreRenderedCanvasPath);
                }
                PortableEnvironment.TryDeleteScratchDirectory(job.JobId);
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

        long remainingUnmergedSegmentsBytes;
        bool canReclaimPerPart;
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
            remainingUnmergedSegmentsBytes = job.Items
                .Where(x => x.Status == SegmentStatus.Completed && !x.SegmentCleanedAfterPartMerge)
                .Sum(x => x.EncodedSizeBytes);
            canReclaimPerPart = job.CleanCacheOnComplete && job.FailedItems == 0;
            job.Status = JobStatus.Merging;
            job.StatusDetail = "正在計算 YouTube 十進位 256GB / 12小時分 Part 並無損高速封裝...";
        }
        NotifyStateChanged();

        // 封裝前磁碟空間檢查：
        // 若開啟「合併完即清理暫存」且無失敗檔，僅需確保剩餘空間足以寫入「單一 Part」即可（因為每卷完成便會立即刪除該卷切片騰出空間！）。
        var outSpaceBeforeMerge = PortableEnvironment.GetVolumeSpaceInfo(outputFolderSnapshot);
        if (outSpaceBeforeMerge.IsValid && remainingUnmergedSegmentsBytes > 0)
        {
            long peakSingleMergeBytes = canReclaimPerPart
                ? Math.Min(remainingUnmergedSegmentsBytes, effectiveMaxPartBytes)
                : remainingUnmergedSegmentsBytes;
            long mergeNeedBytes = (long)(peakSingleMergeBytes * 1.01) + 64L * 1024 * 1024;
            if (outSpaceBeforeMerge.AvailableFreeBytes < mergeNeedBytes)
            {
                double needGb = mergeNeedBytes / 1_000_000_000.0;
                double freeGb = outSpaceBeforeMerge.AvailableFreeBytes / 1_000_000_000.0;
                throw new LowDiskAutoPauseException(
                    $"輸出磁碟 ({outSpaceBeforeMerge.VolumeRoot}) 剩餘空間不足（剩餘 {freeGb:F2} GB，單卷無損合併需至少 {needGb:F2} GB）。已安全保留所有切片進度，清理空間後點擊「開始 / 繼續」即可直接合併！");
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
            job,
            preset,
            jobSegmentDir,
            mergeProgress,
            ct,
            onIncrementalPartFinalizedAsync: async (finalizedPart, consumedBucket) =>
            {
                // 最終多 Part 合併期間：採 Write-Ahead 斷電安全順序，先將成品 Part 與清理旗標刷盤存檔，再立即刪除本卷已用完的切片暫存！
                lock (_stateLock)
                {
                    finalizedPart.IsFinalizedAndDelivered = true;
                    if (!job.Parts.Any(p => p.PartNumber == finalizedPart.PartNumber))
                    {
                        job.Parts.Add(finalizedPart);
                    }
                    foreach (MediaItem seg in consumedBucket)
                    {
                        MediaItem? ownerItem = job.Items.FirstOrDefault(x => x.Index == seg.Index);
                        if (ownerItem != null)
                        {
                            ownerItem.SegmentCleanedAfterPartMerge = true;
                        }
                    }
                }
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

                long freedBytes = 0;
                foreach (MediaItem seg in consumedBucket)
                {
                    string segPath = Path.Combine(jobSegmentDir, seg.SegmentFileName);
                    try
                    {
                        string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                        if (File.Exists(extSeg))
                            freedBytes += new FileInfo(extSeg).Length;
                    }
                    catch { }
                    SegmentTranscoderService.SafeDeleteFile(segPath);
                }

                if (freedBytes > 0)
                {
                    string freedLabel = freedBytes >= 1_000_000_000L
                        ? $"{freedBytes / 1_000_000_000.0:F2} GB"
                        : $"{freedBytes / 1_000_000.0:F1} MB";
                    EmitLog($"⚡ [分卷即時釋放] Part {finalizedPart.PartNumber:D2} 已封裝完成，立即清除本卷 {consumedBucket.Count} 個已用完切片（釋放 {freedLabel}）！");
                }
            }).ConfigureAwait(false);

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
            job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片、.srt 字幕備註與完整時間軸清單" +
                               (job.FailedItems > 0 ? $"（略過 {job.FailedItems} 個損毀檔，可按重試補轉）" : string.Empty);
        }

        EmitLog($"任務「{job.Title}」全部製作完成！共產出 {assembledParts.Count} 個 Part（含同名 .srt 字幕、完整時間軸 TXT/CSV 與 5000 字 YouTube 說明），輸出目錄：{outputFolderSnapshot}");
        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
        NotifyStateChanged();
        try
        {
            JobCompleted?.Invoke(job);
        }
        catch { }
    }

    private void UpdateJobProgressTextUnderLock(
        BoxJob job,
        HardwareEncoderInfo encoder,
        QualityPreset preset,
        Stopwatch sw,
        int doneNow,
        int totalPending,
        string lastFileName)
    {
        lock (_stateLock)
        {
            RecalculateJobCounters(job);
            double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
            double itemsPerSec = doneNow / elapsedSec;
            int remaining = Math.Max(0, totalPending - doneNow);
            string etaText = itemsPerSec > 0.01
                ? FormatEta(TimeSpan.FromSeconds(remaining / itemsPerSec))
                : "計算中";

            job.StatusDetail =
                $"[{encoder.FfmpegEncoderName} · {preset.TargetBitrateMbps}Mbps] 已處理 {job.CompletedItems}/{job.TotalItems} ({job.ProgressPercent:F1}%) ｜ 預估剩餘 {etaText} ｜ 目前：{lastFileName}";
        }
    }

    private sealed record RelocatedPathsPlan(
        string OldSource,
        string NewSource,
        uint? NewSourceSerial,
        string OldOutput,
        string NewOutput);

    private RelocatedPathsPlan ComputeRelocatedJobPathsOffLock(BoxJob job)
    {
        string oldSource;
        string oldOut;
        uint? srcSerial;
        uint? outSerial;
        List<(string RelativePath, long SourceFileSizeBytes)> sampleItems;

        lock (_stateLock)
        {
            oldSource = job.SourceFolderPath;
            oldOut = job.OutputFolderPath;
            srcSerial = job.SourceVolumeSerialNumber;
            outSerial = job.OutputVolumeSerialNumber;
            sampleItems = job.Items.Count > 0
                ? job.Items.Take(3).Append(job.Items[^1]).Distinct()
                    .Select(it => (it.RelativePath, it.SourceFileSizeBytes)).ToList()
                : [];
        }

        string newSource = PortableEnvironment.TryRelocatePortablePath(
            oldSource,
            isDirectory: true,
            expectedVolumeSerial: srcSerial);

        // 若為舊版未記錄 VolumeSerialNumber 之任務且有已掃描項目，抽樣驗證檔案路徑與精確位元組大小完全吻合才允許重定位
        if (string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(oldSource)) &&
            sampleItems.Count > 0 &&
            oldSource.Length >= 3 && oldSource[1] == ':')
        {
            string relativeTail = oldSource[3..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(relativeTail))
            {
                try
                {
                    foreach (DriveInfo drive in DriveInfo.GetDrives())
                    {
                        try
                        {
                            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
                                continue;

                            string candDir = Path.Combine(drive.RootDirectory.FullName, relativeTail);
                            if (!Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(candDir)))
                                continue;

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
                        catch { }
                    }
                }
                catch { }
            }
        }

        uint? newSrcSerial = srcSerial;
        if (!string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase))
        {
            newSource = PortableEnvironment.NormalizeDirectoryPath(newSource);
            if (PortableEnvironment.TryGetVolumeSerialNumber(newSource, out uint detectedSer))
            {
                newSrcSerial = detectedSer;
            }
        }

        string newOut = oldOut;
        if (!string.IsNullOrWhiteSpace(oldOut))
        {
            string relocatedOut = PortableEnvironment.TryRelocatePortablePath(
                oldOut,
                isDirectory: true,
                expectedVolumeSerial: outSerial);

            if (!string.Equals(oldOut, relocatedOut, StringComparison.OrdinalIgnoreCase))
            {
                newOut = PortableEnvironment.NormalizeDirectoryPath(relocatedOut);
            }
            else if (!Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(oldOut)) &&
                     oldOut.Length >= 3 && oldOut[1] == ':')
            {
                if (!string.Equals(oldSource, newSource, StringComparison.OrdinalIgnoreCase) &&
                    oldSource.Length >= 2 && newSource.Length >= 2 &&
                    char.ToUpperInvariant(oldOut[0]) == char.ToUpperInvariant(oldSource[0]))
                {
                    newOut = newSource[..2] + oldOut[2..];
                }
                else if (outSerial.HasValue && outSerial.Value != 0)
                {
                    string relocatedRoot = PortableEnvironment.TryRelocatePortablePath(
                        oldOut[..3],
                        isDirectory: true,
                        expectedVolumeSerial: outSerial);
                    if (relocatedRoot.Length >= 2 && relocatedRoot[1] == ':')
                    {
                        newOut = relocatedRoot[..2] + oldOut[2..];
                    }
                }
            }
        }

        return new RelocatedPathsPlan(oldSource, newSource, newSrcSerial, oldOut, newOut);
    }

    private static void ApplyRelocatedJobPathsUnderLock(BoxJob job, RelocatedPathsPlan plan)
    {
        if (!string.Equals(plan.OldSource, plan.NewSource, StringComparison.OrdinalIgnoreCase))
        {
            job.SourceFolderPath = plan.NewSource;
            job.SourceVolumeSerialNumber = plan.NewSourceSerial;

            if (plan.OldSource.Length >= 3 && plan.NewSource.Length >= 3 && plan.OldSource[1] == ':' && plan.NewSource[1] == ':')
            {
                string newDrivePrefix = plan.NewSource[..2];
                foreach (MediaItem item in job.Items)
                {
                    if (item.FullPath.Length >= 3 && item.FullPath[1] == ':' &&
                        char.ToUpperInvariant(item.FullPath[0]) == char.ToUpperInvariant(plan.OldSource[0]))
                    {
                        item.FullPath = newDrivePrefix + item.FullPath[2..];
                    }
                    if (item.ContainerSourcePath.Length >= 3 && item.ContainerSourcePath[1] == ':' &&
                        char.ToUpperInvariant(item.ContainerSourcePath[0]) == char.ToUpperInvariant(plan.OldSource[0]))
                    {
                        item.ContainerSourcePath = newDrivePrefix + item.ContainerSourcePath[2..];
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(plan.NewOutput) &&
            !string.Equals(plan.OldOutput, plan.NewOutput, StringComparison.OrdinalIgnoreCase))
        {
            job.OutputFolderPath = plan.NewOutput;
            if (plan.OldOutput.Length >= 3 && plan.NewOutput.Length >= 3 && plan.OldOutput[1] == ':' && plan.NewOutput[1] == ':')
            {
                string newOutPrefix = plan.NewOutput[..2];
                char oldOutDrive = char.ToUpperInvariant(plan.OldOutput[0]);
                foreach (PartResult pr in job.Parts)
                {
                    pr.VideoOutputPath = ReplaceDrivePrefixIfMatched(pr.VideoOutputPath, oldOutDrive, newOutPrefix);
                    pr.DescriptionOutputPath = ReplaceDrivePrefixIfMatched(pr.DescriptionOutputPath, oldOutDrive, newOutPrefix);
                    pr.SrtSubtitlePath = ReplaceDrivePrefixIfMatched(pr.SrtSubtitlePath, oldOutDrive, newOutPrefix);
                    pr.FullTimelineTxtPath = ReplaceDrivePrefixIfMatched(pr.FullTimelineTxtPath, oldOutDrive, newOutPrefix);
                    pr.FullTimelineCsvPath = ReplaceDrivePrefixIfMatched(pr.FullTimelineCsvPath, oldOutDrive, newOutPrefix);
                }
            }
        }
    }

    private static string ReplaceDrivePrefixIfMatched(string path, char oldDriveUpper, string newDrivePrefix)
    {
        if (!string.IsNullOrWhiteSpace(path) && path.Length >= 3 && path[1] == ':' &&
            char.ToUpperInvariant(path[0]) == oldDriveUpper)
        {
            return newDrivePrefix + path[2..];
        }
        return path;
    }

    private void ValidateOutputDiskBeforeEncode(BoxJob job, QualityPreset preset, string jobSegmentDir)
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
        double totalEstSeconds = itemsSnapshot
            .Where(i => i.Status != SegmentStatus.Completed)
            .Sum(i => i.Kind == MediaKind.Photo
                ? photoDur
                : Math.Max(0.5, i.ClipDurationSeconds ?? i.SourceDurationSeconds));

        if (vol.IsValid)
        {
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

        // 同步檢查切片快取磁碟剩餘空間（若快取與輸出位於不同磁碟）
        var cacheVol = PortableEnvironment.GetVolumeSpaceInfo(jobSegmentDir);
        if (cacheVol.IsValid && cacheVol.AvailableFreeBytes < CriticalLowDiskBytes && totalEstSeconds > 0.5)
        {
            double freeGb = cacheVol.AvailableFreeBytes / 1_000_000_000.0;
            throw new LowDiskAutoPauseException(
                $"切片暫存磁碟 ({cacheVol.VolumeRoot}) 可用空間僅剩 {freeGb:F2} GB（低於 1.5 GB 安全保護線），已自動暫停排程以保護硬碟與進度。");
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

        PortableEnvironment.TryDeleteScratchDirectory(job.JobId);
    }

    private static void VerifyExistingSegmentsOnDisk(BoxJob job, QualityPreset preset, string jobSegmentDir)
    {
        // 驗證滾動合併已完成之 Part 成品檔：
        // 關鍵支援「上傳雲端後刪除本機 Part 影片釋放硬碟空間再續作」：
        // 凡已標記 IsFinalizedAndDelivered 或已透過分卷合併清除暫存切片的 Part，即使使用者已將本機 .mp4 刪除騰出空間，仍鎖定進度絕不重轉！
        var validRollingPartIndices = new HashSet<int>();
        if (job.Parts.Count > 0)
        {
            var keptParts = new List<PartResult>(job.Parts.Count);
            foreach (PartResult pr in job.Parts.OrderBy(p => p.PartNumber))
            {
                bool partExists = !string.IsNullOrWhiteSpace(pr.VideoOutputPath) &&
                                  File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.VideoOutputPath)) &&
                                  new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(pr.VideoOutputPath)).Length > SegmentTranscoderService.MinValidSegmentBytes;
                bool hasCleanedSegmentsForPart = pr.FileSizeBytes > 0 &&
                                                 job.Items.Any(i => i.Index >= pr.FirstItemIndex && i.Index <= pr.LastItemIndex && i.SegmentCleanedAfterPartMerge);
                bool isDeliveredPart = pr.IsFinalizedAndDelivered || pr.LocalVideoDeletedByUser || hasCleanedSegmentsForPart;

                if (partExists || isDeliveredPart)
                {
                    if (isDeliveredPart)
                    {
                        pr.IsFinalizedAndDelivered = true;
                        if (!partExists)
                        {
                            pr.LocalVideoDeletedByUser = true;
                            pr.LocalVideoDeletedAt ??= DateTime.Now;
                        }
                    }

                    keptParts.Add(pr);
                    for (int idx = pr.FirstItemIndex; idx <= pr.LastItemIndex; idx++)
                    {
                        validRollingPartIndices.Add(idx);
                    }
                }
            }
            if (keptParts.Count != job.Parts.Count)
            {
                job.Parts = keptParts;
            }
        }

        foreach (MediaItem item in job.Items)
        {
            string expectedName = Path.ChangeExtension(item.SegmentFileName, preset.ContainerExtension);
            item.SegmentFileName = expectedName;

            if (item.Status == SegmentStatus.Completed)
            {
                if (item.SegmentCleanedAfterPartMerge && validRollingPartIndices.Contains(item.Index))
                {
                    // 本項目已於先前滾動分 Part 無損封裝進成品檔且成品健在，無須再要求暫存切片存在！
                    continue;
                }

                string extFullSegPath = PortableEnvironment.ToExtendedSyntaxPath(Path.Combine(jobSegmentDir, expectedName));
                var fi = new FileInfo(extFullSegPath);
                if (!fi.Exists || fi.Length <= SegmentTranscoderService.MinValidSegmentBytes || item.EncodedDurationSeconds <= 0.05)
                {
                    item.Status = SegmentStatus.Pending;
                    item.SegmentCleanedAfterPartMerge = false;
                }
                else
                {
                    item.EncodedSizeBytes = fi.Length;
                }
            }
        }
    }

    /// <summary>
    /// 查詢指定任務目前有多少筆已連續轉碼完成但尚未合併封裝的切片（供「手動立即封裝為一卷 Part 並清暫存」按鈕顯示與判斷）
    /// </summary>
    public (int SegmentCount, long TotalBytes) GetFlushableUnmergedSegmentsInfo(string jobId)
    {
        lock (_stateLock)
        {
            BoxJob? job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null || job.Items.Count == 0 || job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                return (0, 0);

            var deliveredParts = job.Parts
                .Where(p => p.IsFinalizedAndDelivered ||
                            job.Items.Any(i => i.Index >= p.FirstItemIndex && i.Index <= p.LastItemIndex && i.SegmentCleanedAfterPartMerge))
                .ToList();
            int nextStartIdx = deliveredParts.Count > 0 ? deliveredParts.Max(p => p.LastItemIndex) + 1 : 0;

            int count = 0;
            long bytes = 0;
            for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
            {
                MediaItem cur = job.Items[idx];
                if (cur.Status != SegmentStatus.Completed)
                    break;
                if (cur.SegmentCleanedAfterPartMerge)
                    continue;
                count++;
                bytes += Math.Max(512L, cur.EncodedSizeBytes);
            }
            return (count, bytes);
        }
    }

    /// <summary>
    /// 彈性空間調度（隨時手動提前成卷）：
    /// 在任務暫停期間，立即將目前已連續轉碼完成的暫存切片無損合併成一個完整 Part（含 .srt 字幕、YouTube 說明導航與完整清單），
    /// 寫入檢查點鎖定進度並立刻刪除這些已用完的暫存切片釋放空間，讓使用者可馬上上傳雲端並刪檔騰出空間後點「繼續」！
    /// </summary>
    public async Task<(bool Success, string Message, List<PartResult> CreatedParts)> FlushCompletedSegmentsToPartNowAsync(
        string jobId,
        CancellationToken ct = default)
    {
        await _controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BoxJob? job;
            QualityPreset preset;
            List<MediaItem> readyBucket = [];
            int nextPartNo = 1;
            bool hasAnySubfolders = false;
            string? collisionTag = null;
            HashSet<string>? sourcePathsSet = null;
            HashSet<string>? ownPreviousPaths = null;

            lock (_stateLock)
            {
                job = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (job == null)
                    return (false, "找不到指定的任務。", []);
                if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                    return (false, "請先點擊「⏸ 暫停」後，再手動提前封裝目前已轉好的切片。", []);

                preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
            }

            string jobSegmentDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);

            lock (_stateLock)
            {
                VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
                RecalculateJobCounters(job);

                var deliveredParts = job.Parts
                    .Where(p => p.IsFinalizedAndDelivered ||
                                job.Items.Any(i => i.Index >= p.FirstItemIndex && i.Index <= p.LastItemIndex && i.SegmentCleanedAfterPartMerge))
                    .ToList();
                int nextStartIdx = deliveredParts.Count > 0 ? deliveredParts.Max(p => p.LastItemIndex) + 1 : 0;

                for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
                {
                    MediaItem cur = job.Items[idx];
                    if (cur.Status != SegmentStatus.Completed)
                        break;
                    if (cur.SegmentCleanedAfterPartMerge)
                        continue;
                    readyBucket.Add(cur);
                }

                if (readyBucket.Count == 0)
                    return (false, "目前沒有可提前封裝的連續已完成切片。", []);

                nextPartNo = job.Parts.Count > 0 ? job.Parts.Max(p => p.PartNumber) + 1 : 1;
                hasAnySubfolders = job.Items.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
                collisionTag = job.LockedOutputCollisionTag;
                if (collisionTag == null)
                {
                    sourcePathsSet = new HashSet<string>(
                        job.Items.Select(i =>
                            PortableEnvironment.StripExtendedPrefix(
                                Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(i.IsInsideContainer ? i.ContainerSourcePath : i.FullPath)))),
                        StringComparer.OrdinalIgnoreCase);
                    ownPreviousPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (PartResult op in job.Parts)
                    {
                        if (!string.IsNullOrWhiteSpace(op.VideoOutputPath))
                            ownPreviousPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(op.VideoOutputPath))));
                        if (!string.IsNullOrWhiteSpace(op.DescriptionOutputPath))
                            ownPreviousPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(op.DescriptionOutputPath))));
                    }
                }
            }

            if (collisionTag == null)
            {
                collisionTag = _partAssembler.ResolveOrReuseCollisionTag(
                    job, preset, expectedMinParts: Math.Max(2, nextPartNo + 1),
                    sourcePathsSet!, ownPreviousPaths!);
                lock (_stateLock)
                {
                    job.LockedOutputCollisionTag ??= collisionTag;
                    collisionTag = job.LockedOutputCollisionTag;
                }
            }

            var progress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
            {
                lock (_stateLock) { job.StatusDetail = p.Message; }
                NotifyStateChanged();
            });

            var producedParts = await _partAssembler.AssembleRollingPartBucketAsync(
                job, preset, jobSegmentDir, readyBucket, nextPartNo, collisionTag,
                hasAnySubfolders, progress, ct).ConfigureAwait(false);

            if (producedParts.Count == 0)
                return (false, "封裝未產生任何 Part 檔案。", []);

            bool allItemsNowDelivered;
            lock (_stateLock)
            {
                foreach (PartResult pp in producedParts)
                    pp.IsFinalizedAndDelivered = true;
                job.Parts.AddRange(producedParts);
                foreach (MediaItem consumed in readyBucket)
                    consumed.SegmentCleanedAfterPartMerge = true;

                RecalculateJobCounters(job);
                allItemsNowDelivered = job.FailedItems == 0 &&
                                       job.Items.All(i => i.Status == SegmentStatus.Completed && i.SegmentCleanedAfterPartMerge);
            }

            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

            long reclaimedBytes = 0;
            foreach (MediaItem consumed in readyBucket)
            {
                string segPath = Path.Combine(jobSegmentDir, consumed.SegmentFileName);
                try
                {
                    string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                    if (File.Exists(extSeg))
                        reclaimedBytes += new FileInfo(extSeg).Length;
                }
                catch { }
                SegmentTranscoderService.SafeDeleteFile(segPath);
            }

            if (allItemsNowDelivered)
            {
                // 若剛才手動封裝的正好是最後一批項目，自動完成總集數同步並結案！
                var harmonized = await _partAssembler.AssembleAllPartsAsync(job, preset, jobSegmentDir, progress, ct).ConfigureAwait(false);
                if (job.CleanCacheOnComplete)
                    DeleteJobCacheDirectories(job);

                lock (_stateLock)
                {
                    job.Parts = harmonized;
                    job.Status = JobStatus.Completed;
                    job.CompletedAt = DateTime.Now;
                    job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片、.srt 字幕備註與完整時間軸清單";
                }
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                NotifyStateChanged();
                try { JobCompleted?.Invoke(job); } catch { }
            }
            else
            {
                string freedLabel = reclaimedBytes >= 1_000_000_000L
                    ? $"{reclaimedBytes / 1_000_000_000.0:F2} GB"
                    : $"{reclaimedBytes / 1_000_000.0:F1} MB";
                string partNames = string.Join(", ", producedParts.Select(p => $"Part {p.PartNumber:D2}"));
                lock (_stateLock)
                {
                    job.Status = JobStatus.Paused;
                    job.StatusDetail = $"已提前封裝 {partNames} 並釋放 {freedLabel} 暫存！上傳雲端並可安全刪除本機 {partNames} 後點擊「▶ 開始 / 繼續」製作下一卷。";
                }
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                NotifyStateChanged();
            }

            foreach (PartResult pp in producedParts)
            {
                try { RollingPartFinalized?.Invoke(job, pp); } catch { }
            }

            string reclaimedTxt = reclaimedBytes >= 1_000_000_000L
                ? $"{reclaimedBytes / 1_000_000_000.0:F2} GB"
                : $"{reclaimedBytes / 1_000_000.0:F1} MB";
            string createdLabels = string.Join(", ", producedParts.Select(p => $"Part {p.PartNumber:D2}"));
            string msg = $"已立即將 {readyBucket.Count} 筆已完成切片無損封裝為 {createdLabels}（含 .srt 與完整清單），並立刻刪除暫存釋放 {reclaimedTxt} 空間！";
            EmitLog($"📦 [手動提前成卷] {msg}");
            return (true, msg, producedParts);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>
    /// 彈性空間釋放：使用者將某一卷 Part 上傳雲端後，一鍵安全刪除該 Part 的本機大型影片檔（保留 .srt 字幕、YouTube 說明導航與完整清單），
    /// 並永久鎖定該卷交付進度，後續點擊「▶ 開始 / 繼續」將自動略過此卷直接接續製作下一卷！
    /// </summary>
    public async Task<(bool Success, string Message, long ReclaimedBytes)> DeleteLocalPartVideoKeepRecordsAsync(
        string jobId,
        int partNumber,
        CancellationToken ct = default)
    {
        await _controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BoxJob? job;
            PartResult? part;
            string videoPath;

            lock (_stateLock)
            {
                job = _jobs.FirstOrDefault(j => j.JobId == jobId);
                part = job?.Parts.FirstOrDefault(p => p.PartNumber == partNumber);
                if (job == null || part == null)
                    return (false, "找不到指定的任務或分卷 Part。", 0);
                if (part.YouTubeUploadStatus == YouTubeUploadStatus.Uploading)
                    return (false, "此 Part 正在透過 YouTube API 上傳中，請先暫停或等上傳完成後再刪除本機影片。", 0);

                videoPath = part.VideoOutputPath;
            }

            long freedBytes = 0;
            if (!string.IsNullOrWhiteSpace(videoPath))
            {
                string extVid = PortableEnvironment.ToExtendedSyntaxPath(videoPath);
                if (File.Exists(extVid))
                {
                    try { freedBytes = new FileInfo(extVid).Length; } catch { }
                    File.Delete(extVid);
                }
            }

            lock (_stateLock)
            {
                part.IsFinalizedAndDelivered = true;
                part.LocalVideoDeletedByUser = true;
                part.LocalVideoDeletedAt = DateTime.Now;
                // 同步確保此卷對應的 MediaItem 皆鎖定為已合併清理，杜絕任何重轉可能
                foreach (MediaItem item in job.Items)
                {
                    if (item.Index >= part.FirstItemIndex && item.Index <= part.LastItemIndex && item.Status == SegmentStatus.Completed)
                    {
                        item.SegmentCleanedAfterPartMerge = true;
                    }
                }
            }

            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
            NotifyStateChanged();

            string freedLabel = freedBytes >= 1_000_000_000L
                ? $"{freedBytes / 1_000_000_000.0:F2} GB"
                : $"{freedBytes / 1_000_000.0:F1} MB";
            string msg = freedBytes > 0
                ? $"已刪除 Part {partNumber:D2} 本機影片（立即釋放 {freedLabel} 硬碟空間），已保留 .srt 字幕、說明導航與完整清單並鎖定進度；點擊「▶ 開始 / 繼續」將直接接續下一卷！"
                : $"Part {partNumber:D2} 本機影片已不存在，已確認鎖定進度並保留字幕與清單。";
            EmitLog($"🗑️ [空間釋放] {msg}");
            return (true, msg, freedBytes);
        }
        catch (Exception ex)
        {
            return (false, $"刪除本機影片失敗（請確認沒有播放器正在開啟該檔案）：{ex.Message}", 0);
        }
        finally
        {
            _controlGate.Release();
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
