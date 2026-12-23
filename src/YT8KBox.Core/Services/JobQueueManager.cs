using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    public bool DirectMergeWhenRamFull { get; set; } = true;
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

    private static readonly JsonSerializerOptions CompactQueueJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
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
    private int _cachedTotalItemCount;
    private bool _workerDraining; // 佇列迴圈已決定退出（僅剩收尾），此時 IsRunning 視為 false 並允許新迴圈接手
    private volatile RamSegmentStore? _activeRamStore;
    private volatile RawFrameMemoryPool? _activeRawFramePool;
    private long _sessionSavedSsdWriteBytes;

    /// <summary>
    /// 僅供自動化測試覆寫 RamSegmentStore 容量上限（例如以 24 MiB 驗證滿水位自動直出成卷與溢流落盤保護）；正式執行維持 null 採自適應大記憶體配置。
    /// </summary>
    public long? TestRamStoreCustomBudgetBytes { get; set; }

    /// <summary>
    /// 僅供自動化測試覆寫背景 GPS 預查詢服務實例（正式執行維持 null，自動使用 TaiwanReverseGeocoderService.Default）。
    /// </summary>
    public TaiwanReverseGeocoderService? PreGeocodeServiceOverride { get; set; }

    /// <summary>
    /// 累計透過純 C# PureFmp4Muxer 零子程序封裝完成的切片數量
    /// </summary>
    public long TotalPureCSharpMuxCount => _transcoder.PureCSharpMuxCount;

    public (bool IsActive, long UsedBytes, long MaxBudgetBytes, int SegmentCount, long TotalSavedSsdWriteBytes, long SystemTotalRamBytes) GetRamCacheStatusSnapshot()
    {
        RamSegmentStore? store = _activeRamStore;
        RawFrameMemoryPool? rawPool = _activeRawFramePool;
        long activeSaved = (store?.TotalSavedSsdWriteBytes ?? 0L) +
                           (rawPool != null ? rawPool.TotalMemoryHits * (long)rawPool.BufferLengthBytes : 0L);
        long totalSaved = Interlocked.Read(ref _sessionSavedSsdWriteBytes) + activeSaved;
        var (sysTotal, _) = PortableEnvironment.GetSystemMemoryStatusBytes();

        if (store != null && !store.IsDisposed)
        {
            return (true, store.UsedBytes, store.MaxBudgetBytes, store.SegmentCount, totalSaved, sysTotal);
        }

        return (false, 0L, 0L, 0, totalSaved, sysTotal);
    }

    public string GetLiveRamCacheSummaryText()
    {
        var snap = GetRamCacheStatusSnapshot();
        string savedStr = snap.TotalSavedSsdWriteBytes >= 1_000_000_000L
            ? $"{snap.TotalSavedSsdWriteBytes / 1_000_000_000.0:F2} GB"
            : $"{snap.TotalSavedSsdWriteBytes / 1_000_000.0:F1} MB";

        if (snap.IsActive)
        {
            double usedGib = snap.UsedBytes / (1024.0 * 1024.0 * 1024.0);
            double maxGib = snap.MaxBudgetBytes / (1024.0 * 1024.0 * 1024.0);
            return $"🧠 RAM 零損池：{usedGib:F1} / {maxGib:F1} GiB（常駐 {snap.SegmentCount} 片）｜ 已省下 {savedStr} SSD 中繼寫入";
        }

        double sysGib = snap.SystemTotalRamBytes / (1024.0 * 1024.0 * 1024.0);
        if (sysGib >= 28.0)
        {
            string savedSuffix = snap.TotalSavedSsdWriteBytes > 0 ? $" ｜ 本次工作階段已省下 {savedStr} SSD 寫入" : string.Empty;
            return $"🧠 大記憶體零損加速就緒（偵測到 {sysGib:F0} GiB 實體記憶體，開始轉碼即自動啟用純 RAM 零中繼寫入池）{savedSuffix}";
        }

        return snap.TotalSavedSsdWriteBytes > 0
            ? $"🧠 記憶體影格池已省下 {savedStr} SSD 寫入"
            : string.Empty;
    }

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
                    job.StatusDetail = job.RebuildingPartNumber.HasValue
                        ? $"上次單獨重做 Part {job.RebuildingPartNumber.Value:D2} 未完成已安全保留斷點，點擊繼續即可接續重做"
                        : $"上次工作未完成已安全保留進度 ({job.CompletedItems}/{job.TotalItems})，隨時可繼續";
                }
            }

            _jobs = loadedJobs;
            Volatile.Write(ref _cachedTotalItemCount, _jobs.Sum(j => j.Items.Count));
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
            // 針對數萬筆大型任務動態拉長節流間隔，大幅減少 46MB+ queue_state.json 的頻繁重複落盤與 SSD 寫入損耗（重大檢查點一律以 throttled: false 立即落盤）
            int approxItems = Volatile.Read(ref _cachedTotalItemCount);
            bool hasActiveRamSegments = _activeRamStore is { IsDisposed: false, SegmentCount: > 0 };
            long minIntervalMs = (approxItems, hasActiveRamSegments) switch
            {
                (>= 3000, true) => 120000, // 純 RAM 常駐期間僅每 2 分鐘做背景快照，避免 46MB JSON 狂寫 SSD（成卷/暫停仍立即刷盤）
                (>= 500, true) => 45000,
                (_, true) => 15000,
                (>= 10000, false) => 25000,
                (>= 3000, false) => 15000,
                (>= 500, false) => 8000,
                _ => 1500
            };

            while (true)
            {
                long prevTick = Interlocked.Read(ref _lastThrottledSaveTick);
                if (nowTick - prevTick < minIntervalMs)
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
                int totalItems = 0;
                foreach (BoxJob j in _jobs)
                    totalItems += j.Items.Count;
                Volatile.Write(ref _cachedTotalItemCount, totalItems);

                // 超過 500 筆項目時改用精簡 JSON（省略縮排與 null 欄位），檔案體積直接減半、序列化鎖定時間與 SSD 寫入同步減半，且 100% 相容反序列化！
                var serializerOpts = totalItems >= 500 ? CompactQueueJsonOptions : JsonOptions;
                json = JsonSerializer.Serialize(_jobs, serializerOpts);
            }
            // 節流快照採原子 File.Move 替換主檔，不每次重複複製 46MB .bak 造成雙倍 SSD 磨耗；重大檢查點 (throttled=false) 則強制刷盤並更新 .bak 備援！
            PortableEnvironment.AtomicWriteAllText(
                PortableEnvironment.QueueStateFilePath,
                json,
                flushToDisk: !throttled,
                backupTargetPath: throttled ? null : PortableEnvironment.QueueStateBackupFilePath);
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
                    RamSegmentStore? activeStore = _activeRamStore;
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
                            else if (item.Status == SegmentStatus.Completed &&
                                     !item.SegmentCleanedAfterPartMerge &&
                                     activeStore != null &&
                                     activeStore.ContainsSegment(item.SegmentFileName))
                            {
                                // 系統強制關機僅有 1.5 秒視窗無法將數十 GB RAM 落盤，將僅存於記憶體尚未成卷的項目標回 Pending 以確保重開機 100% 一致
                                item.Status = SegmentStatus.Pending;
                            }
                        }
                        RecalculateJobCounters(job);
                    }
                    int totalItems = _jobs.Sum(j => j.Items.Count);
                    Volatile.Write(ref _cachedTotalItemCount, totalItems);
                    json = JsonSerializer.Serialize(_jobs, totalItems >= 500 ? CompactQueueJsonOptions : JsonOptions);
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
        bool pauseAfterEachPart = false,
        bool directMergeWhenRamFull = true)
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
            PauseAfterEachPart = pauseAfterEachPart,
            DirectMergeWhenRamFull = directMergeWhenRamFull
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

    private void StartOrResumeQueueUnderControlGate(bool resumePausedJobs = true)
    {
        UpdateSettings(s => s.WasManuallyPaused = false);

        lock (_stateLock)
        {
            if (resumePausedJobs)
            {
                foreach (BoxJob job in _jobs)
                {
                    if (job.Status == JobStatus.Paused)
                    {
                        job.Status = JobStatus.Pending;
                        job.StatusDetail = job.RebuildingPartNumber.HasValue
                            ? $"排隊接續單獨重做 Part {job.RebuildingPartNumber.Value:D2}..."
                            : (job.TotalItems > 0
                                ? $"排隊接續中 ({job.CompletedItems}/{job.TotalItems})"
                                : "排隊等待掃描中");
                    }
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
                        job.StatusDetail = job.RebuildingPartNumber.HasValue
                            ? $"已暫停單獨重做 Part {job.RebuildingPartNumber.Value:D2}，已完成切片已保留，點擊繼續可接續重做"
                            : (job.TotalItems > 0
                                ? $"已暫停 — 已完成 {job.CompletedItems}/{job.TotalItems}，下次開機或點擊繼續可立即接續"
                                : "已暫停排程 — 點擊開始可隨時啟動");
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
        List<PartResult>? finalizedPartRanges = null;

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
                finalizedPartRanges = [.. job.Parts];
            }
        }

        if (snapshotJob != null && completedPreset != null && completedChecks != null)
        {
            string segDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(snapshotJob);
            foreach (var entry in completedChecks)
            {
                if (entry.CleanedAfterMerge && finalizedPartRanges != null)
                {
                    var coveringPart = finalizedPartRanges.FirstOrDefault(p => p.ContainsItemIndex(entry.Index));
                    if (coveringPart != null &&
                        (coveringPart.IsFinalizedAndDelivered ||
                         coveringPart.LocalVideoDeletedByUser ||
                         (!string.IsNullOrWhiteSpace(coveringPart.VideoOutputPath) &&
                          File.Exists(PortableEnvironment.ToExtendedSyntaxPath(coveringPart.VideoOutputPath)))))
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

        int? rebuildPartNo;
        lock (_stateLock)
        {
            rebuildPartNo = job.RebuildingPartNumber;
        }
        if (rebuildPartNo.HasValue)
        {
            await ExecuteRebuildSinglePartAsync(job, rebuildPartNo.Value, preset, jobSegmentDir, scratchDir, outputFolderSnapshot, ct)
                .ConfigureAwait(false);
            return;
        }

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

        var (sysTotalRamBytes, sysSafeAvailRamBytes) = PortableEnvironment.GetSystemMemoryStatusBytes();
        long totalRamBytes = Math.Max(
            sysTotalRamBytes,
            hwSummary.TotalMemoryBytes > 0 ? hwSummary.TotalMemoryBytes : DxgiGpuInspector.GetTotalPhysicalMemoryBytes());

        var (effectiveMaxPartDur, effectiveMaxPartBytes) = PartSplitterAndChapterService.ComputeEffectivePartLimits(job);
        using var rollingMergeGate = new SemaphoreSlim(1, 1);
        var rollingTaskLock = new object();
        Task activeRollingMergeTask = Task.CompletedTask;
        CancellationTokenSource? activePipelineCts = null;
        PauseAfterPartCompletedException? pauseAfterPartEx = null;

        using RamSegmentStore? ramStore = CreateRamSegmentStoreForJob(totalRamBytes);
        bool flushRamToDiskOnExit = true;
        _activeRamStore = ramStore;

        if (ramStore != null)
        {
            string budgetStr = ramStore.MaxBudgetBytes >= 1024L * 1024L * 1024L
                ? $"{ramStore.MaxBudgetBytes / (1024.0 * 1024.0 * 1024.0):F1} GiB"
                : $"{ramStore.MaxBudgetBytes / (1024.0 * 1024.0):F1} MiB";
            string highStr = ramStore.HighWatermarkBytes >= 1024L * 1024L * 1024L
                ? $"{ramStore.HighWatermarkBytes / (1024.0 * 1024.0 * 1024.0):F1} GiB"
                : $"{ramStore.HighWatermarkBytes / (1024.0 * 1024.0):F1} MiB";
            string headroomStr = ramStore.MinSystemAvailableHeadroomBytes >= 1024L * 1024L * 1024L
                ? $"{ramStore.MinSystemAvailableHeadroomBytes / (1024.0 * 1024.0 * 1024.0):F0} GiB"
                : $"{ramStore.MinSystemAvailableHeadroomBytes / (1024.0 * 1024.0):F0} MiB";
            string modeLabel = job.DirectMergeWhenRamFull && job.CleanCacheOnComplete
                ? "RAM 達水位即直出無損封裝成卷（1.0× 寫入零 SSD 中繼檔）"
                : "大記憶體常駐緩衝（滿載自動順序落盤湊滿單卷上限）";
            EmitLog($"🧠 [極致大記憶體零損引擎] 已啟用純 RAM 切片暫存池（上限 {budgetStr}｜水位 {highStr}｜永久保留 ≥{headroomStr} 系統餘裕防 Swap）｜模式：{modeLabel}！");
            NotifyStateChanged();
        }

        try
        {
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
                    bool triggeredByCacheLowDisk = false;
                    bool triggeredByRamFullDirectMerge = false;
                    bool hasMoreUnmergedItemsAfterBucket = false;
                    bool jobPauseAfterEachPart = false;

                    var outVolNow = PortableEnvironment.GetVolumeSpaceInfo(outputFolderSnapshot);
                    var cacheVolNow = PortableEnvironment.GetVolumeSpaceInfo(jobSegmentDir);
                    bool sameVolume = outVolNow.IsValid && cacheVolNow.IsValid &&
                                      ((outVolNow.VolumeSerialNumber != 0 && outVolNow.VolumeSerialNumber == cacheVolNow.VolumeSerialNumber) ||
                                       string.Equals(outVolNow.VolumeRoot, cacheVolNow.VolumeRoot, StringComparison.OrdinalIgnoreCase));

                    // 若輸出磁碟當下剩餘空間小於單 Part 上限（例如先前已累積多卷未合併暫存），動態計算磁碟目前實際可安全完成無損合併的單卷上限，避免低空間死鎖！
                    long mergeSafetyReserveBytes = CriticalLowDiskBytes + 1024L * 1024L * 1024L;
                    long maxDiskMergeableBytes = outVolNow.IsValid && outVolNow.AvailableFreeBytes > mergeSafetyReserveBytes
                        ? (long)((outVolNow.AvailableFreeBytes - mergeSafetyReserveBytes) / 1.05)
                        : effectiveMaxPartBytes;

                    lock (_stateLock)
                    {
                        // 關鍵修正：不再因為任務內存在少數已略過的損毀檔 (FailedItems > 0) 就全面鎖死滾動分卷合併與空間釋放！
                        if (!job.CleanCacheOnComplete || job.Items.Count < 2)
                            break;

                        jobPauseAfterEachPart = job.PauseAfterEachPart;

                        var rollingParts = job.Parts
                            .Where(p => job.Items.Any(i => p.ContainsItemIndex(i.Index) && i.SegmentCleanedAfterPartMerge))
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
                        long ramBytesInBucket = 0L;
                        bool overflowTriggered = false;

                        for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
                        {
                            MediaItem cur = job.Items[idx];
                            if (cur.Status == SegmentStatus.Failed)
                                continue; // 已確定無法解碼並略過的損毀檔不應卡死後續所有已完成切片的提前合併！
                            if (cur.Status != SegmentStatus.Completed)
                                break; // 仍在 Pending / Processing 的項目必須維持嚴格時間軸順序等待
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

                            // 磁碟防死鎖動態切卷：當剩餘空間已無法容納整卷 250GB 合併時，在超出當下可安全合併容量前即刻切卷落地並清暫存！
                            if (bucket.Count > 0 &&
                                outVolNow.IsValid &&
                                maxDiskMergeableBytes < effectiveMaxPartBytes &&
                                curBytes >= 32L * 1024L * 1024L &&
                                (curBytes + itemBytes) > maxDiskMergeableBytes)
                            {
                                triggeredByLowDisk = true;
                                break;
                            }

                            bucket.Add(cur);
                            curDur += itemDur;
                            curBytes += itemBytes;
                            if (ramStore != null && ramStore.ContainsSegment(cur.SegmentFileName))
                            {
                                ramBytesInBucket += itemBytes;
                            }
                        }

                        if (bucket.Count == 0)
                            break;

                        int lastBucketIdx = bucket[^1].Index;
                        hasMoreUnmergedItemsAfterBucket = job.Items.Any(i =>
                            i.Index > lastBucketIdx &&
                            i.Status != SegmentStatus.Failed &&
                            !i.SegmentCleanedAfterPartMerge);

                        // 觸發條件 1：標準達單 Part 時長或容量上限溢位
                        // 觸發條件 2：勾選「每完成 1 個 Part 自動暫停」且目前連續累積已達 >= 97% 單 Part 上限（不等下一筆巨檔先轉完！）
                        bool nearFullForPauseMode = jobPauseAfterEachPart &&
                                                    hasMoreUnmergedItemsAfterBucket &&
                                                    (curDur >= effectiveMaxPartDur * 0.98 ||
                                                     PartSplitterAndChapterService.ProjectPartBytes(curBytes, 0) >= (long)(effectiveMaxPartBytes * 0.97));

                        // 觸發條件 3：低空間防死鎖彈性提前成卷 — 若再繼續累積切片將導致輸出碟剩餘空間不足以執行無損合併，提前封裝為 1 卷 Part 並清暫存！
                        if (!overflowTriggered && !nearFullForPauseMode && !triggeredByLowDisk && hasMoreUnmergedItemsAfterBucket && outVolNow.IsValid)
                        {
                            bool meaningfulBucket = curBytes >= 256L * 1024L * 1024L ||
                                                    (outVolNow.AvailableFreeBytes < 6L * 1024L * 1024L * 1024L && curBytes >= 32L * 1024L * 1024L);
                            long mergeHeadroomNeeded = (long)(curBytes * 1.12) + 3L * 1024L * 1024L * 1024L;
                            if (meaningfulBucket && outVolNow.AvailableFreeBytes <= mergeHeadroomNeeded)
                            {
                                triggeredByLowDisk = true;
                            }
                        }

                        // 觸發條件 4：跨磁碟暫存保護 — 若切片快取與輸出位於不同磁碟且暫存碟空間吃緊，立即先提前合併清空暫存碟（無需暫停）
                        if (!overflowTriggered && !nearFullForPauseMode && !triggeredByLowDisk && !sameVolume &&
                            hasMoreUnmergedItemsAfterBucket && cacheVolNow.IsValid)
                        {
                            long cacheThreshold = Math.Max(6L * 1024L * 1024L * 1024L, curBytes / 3);
                            if (curBytes >= 256L * 1024L * 1024L && cacheVolNow.AvailableFreeBytes <= cacheThreshold)
                            {
                                triggeredByCacheLowDisk = true;
                            }
                        }

                        // 觸發條件 5：極致大記憶體零中繼寫入 — RAM 暫存池達安全水位時，直接由記憶體單趟無損封裝落地為最終 Part 並即時歸還全部 RAM（1.0× SSD 寫入）！
                        if (!overflowTriggered && !nearFullForPauseMode && !triggeredByLowDisk && !triggeredByCacheLowDisk &&
                            ramStore != null && job.DirectMergeWhenRamFull && ramStore.IsHighWatermarkReached &&
                            hasMoreUnmergedItemsAfterBucket && ramBytesInBucket > 0)
                        {
                            triggeredByRamFullDirectMerge = true;
                        }

                        if (!overflowTriggered && !nearFullForPauseMode && !triggeredByLowDisk && !triggeredByCacheLowDisk && !triggeredByRamFullDirectMerge)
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
                        lock (_stateLock)
                        {
                            job.StatusDetail = $"[分卷即時封裝] {p.Message}";
                        }
                        EmitLog($"[分卷即時封裝] {p.Message}");
                        NotifyStateChanged();
                    });

                    var producedParts = await _partAssembler.AssembleRollingPartBucketAsync(
                        job, preset, jobSegmentDir, readyBucket, nextPartNo, collisionTag,
                        hasAnySubfolders, rollingProgress, outerJobToken, ramStore).ConfigureAwait(false);

                    if (producedParts.Count == 0)
                        break;

                    // Write-Ahead 斷電安全順序：成品 Part 已原子落地 -> 標記 IsFinalizedAndDelivered 與 SegmentCleanedAfterPartMerge 並刷盤保存檢查點 -> 才安全釋放 RAM 或刪除該卷切片暫存！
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

                    long diskReclaimedBytes = 0;
                    long ramReclaimedBytes = 0;
                    foreach (MediaItem consumed in readyBucket)
                    {
                        if (ramStore != null)
                        {
                            ramReclaimedBytes += ramStore.RemoveSegment(consumed.SegmentFileName);
                        }

                        string segPath = Path.Combine(jobSegmentDir, consumed.SegmentFileName);
                        try
                        {
                            string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                            if (File.Exists(extSeg))
                            {
                                diskReclaimedBytes += new FileInfo(extSeg).Length;
                            }
                        }
                        catch { }
                        SegmentTranscoderService.SafeDeleteFile(segPath);
                    }

                    if (ramStore != null && ramReclaimedBytes > 0)
                    {
                        ramStore.ClearSpillPressureFlag();
                        if (ramReclaimedBytes >= 128L * 1024L * 1024L)
                        {
                            ramStore.NotifyBulkMemoryFreed();
                        }
                    }

                    long totalReclaimed = diskReclaimedBytes + ramReclaimedBytes;
                    string reclaimedLabel = FormatBytesLabel(totalReclaimed);
                    string partNos = string.Join(", ", producedParts.Select(p => $"Part {p.PartNumber:D2}"));
                    if (ramReclaimedBytes > 0 && diskReclaimedBytes == 0)
                    {
                        EmitLog($"⚡ [分卷即時釋放・RAM直出成卷] 已將 {partNos} 由記憶體單趟無損封裝落地，即時歸還 {FormatBytesLabel(ramReclaimedBytes)} RAM（本卷 0 中繼檔，省下 {FormatBytesLabel(ramReclaimedBytes)} SSD 中繼寫入）！");
                    }
                    else if (ramReclaimedBytes > 0)
                    {
                        EmitLog($"⚡ [分卷即時釋放・RAM直出成卷] 已完成封裝 {partNos}，即時歸還 {FormatBytesLabel(ramReclaimedBytes)} RAM ＋ 清理 {FormatBytesLabel(diskReclaimedBytes)} 磁碟暫存！");
                    }
                    else
                    {
                        EmitLog($"⚡ [分卷即時釋放] 已完成封裝 {partNos}（含 .srt 字幕與完整清單），並即時清除 {readyBucket.Count} 個已用完切片暫存（釋放 {reclaimedLabel}）！");
                    }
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

        void TriggerOverlappedRollingMergeIfEligible(CancellationToken outerJobToken)
        {
            if (outerJobToken.IsCancellationRequested || pauseAfterPartEx != null)
                return;

            lock (rollingTaskLock)
            {
                if (!activeRollingMergeTask.IsCompleted)
                    return;

                activeRollingMergeTask = Task.Run(async () =>
                {
                    try
                    {
                        await TryFlushReadyRollingPartsAsync(outerJobToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (outerJobToken.IsCancellationRequested)
                    {
                        // 外部暫停／取消由主流程統一處理
                    }
                    catch
                    {
                        try { activePipelineCts?.Cancel(); } catch { }
                        throw;
                    }
                }, CancellationToken.None);
            }
        }

        async Task AwaitActiveRollingMergeAsync()
        {
            Task toWait;
            lock (rollingTaskLock)
            {
                toWait = activeRollingMergeTask;
            }
            if (!toWait.IsCompleted)
            {
                await toWait.ConfigureAwait(false);
            }
            else if (toWait.IsFaulted)
            {
                await toWait.ConfigureAwait(false);
            }
        }

        async Task ManageRamPressureBeforeNextEncodeAsync(CancellationToken outerJobToken)
        {
            if (ramStore == null || !ramStore.IsHighWatermarkReached || outerJobToken.IsCancellationRequested)
                return;

            // 若背景非阻塞滾動合併正在進行中，先等候該合併完成並歸還數十 GB RAM，避免白白溢流落盤！
            Task inFlightMerge;
            lock (rollingTaskLock)
            {
                inFlightMerge = activeRollingMergeTask;
            }
            if (!inFlightMerge.IsCompleted)
            {
                try { await inFlightMerge.WaitAsync(outerJobToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (outerJobToken.IsCancellationRequested) { throw; }
                catch { throw; }

                if (!ramStore.IsHighWatermarkReached || outerJobToken.IsCancellationRequested)
                    return;
            }

            bool directMergeEnabled;
            lock (_stateLock)
            {
                directMergeEnabled = job.DirectMergeWhenRamFull && job.CleanCacheOnComplete;
            }

            if (directMergeEnabled)
            {
                await TryFlushReadyRollingPartsAsync(outerJobToken).ConfigureAwait(false);
                if (!ramStore.IsHighWatermarkReached || outerJobToken.IsCancellationRequested)
                    return;

                // 若另一條並行 GPU 執行緒正在收尾首筆頭端項目（尚在 Processing），短暫禮讓等候頭端完成即可整批由 RAM 直出成卷，避免白白落盤！
                int waitAttempts = 0;
                while (ramStore.IsHighWatermarkReached &&
                       ramStore.UsedBytes < (long)(ramStore.MaxBudgetBytes * 0.94) &&
                       !outerJobToken.IsCancellationRequested &&
                       waitAttempts < 200)
                {
                    bool headIsInFlight;
                    lock (_stateLock)
                    {
                        headIsInFlight = job.Items.Any(i => i.Status == SegmentStatus.Processing);
                    }
                    if (!headIsInFlight)
                        break;

                    await Task.Delay(150, outerJobToken).ConfigureAwait(false);
                    waitAttempts++;
                    await TryFlushReadyRollingPartsAsync(outerJobToken).ConfigureAwait(false);
                }

                if (!ramStore.IsHighWatermarkReached || outerJobToken.IsCancellationRequested)
                    return;
            }

            // 若使用者關閉「RAM 滿即成卷」以湊滿 250GB，或首筆超長巨檔仍在編碼導致記憶體逼近 94% 硬上限，順序落盤最舊切片釋放記憶體防 Swap！
            await rollingMergeGate.WaitAsync(outerJobToken).ConfigureAwait(false);
            try
            {
                if (!ramStore.IsHighWatermarkReached)
                    return;
                await SpillOldestRamSegmentsToDiskAsync(ramStore, jobSegmentDir, targetUsedBytes: (long)(ramStore.MaxBudgetBytes * 0.40), outerJobToken).ConfigureAwait(false);
            }
            finally
            {
                rollingMergeGate.Release();
            }
        }

        if (job.CleanCacheOnComplete)
        {
            // 無論尚有多少待轉檔項目，只要暫存區已有足以成卷的連續已完成切片（例如先前累積的大量暫存），啟動續作時先立即分卷封裝並清暫存，優先騰出硬碟空間！
            await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
            if (pauseAfterPartEx != null)
            {
                ExceptionDispatchInfo.Capture(pauseAfterPartEx).Throw();
            }
        }

        if (pendingItems.Count > 0)
        {
            bool hasPendingPhotosOrAudio = pendingItems.Any(x => x.Kind is MediaKind.Photo or MediaKind.Audio || !x.HasVideoStream);
            string? sharedSilentAudioPath = pendingItems.Any(x => x.Kind == MediaKind.Photo)
                ? await _transcoder.EnsureSharedSilentAudioAsync(preset, job.PhotoDurationSeconds, jobSegmentDir, ct, ramStore).ConfigureAwait(false)
                : null;

            // 大記憶體零 SSD 寫入 Raw YUV 緩衝池：32GB~128GB+ 主機全程於 RAM 中完成照片/卡片 YUV 渲染與 pipe 傳送，省去數 TB 暫存寫入損耗！
            string targetRawPixFmt = SegmentTranscoderService.GetTargetPixelFormat(encoder, actualUse10Bit);
            long singleRawFrameBytes = PhotoDecoderService.ComputeRawYuvFrameByteLength(preset.Width, preset.Height, targetRawPixFmt);
            using RawFrameMemoryPool? rawFramePool = hasPendingPhotosOrAudio && singleRawFrameBytes <= int.MaxValue
                ? RawFrameMemoryPool.CreateAdaptive((int)singleRawFrameBytes, totalRamBytes)
                : null;
            _activeRawFramePool = rawFramePool;

            var sw = Stopwatch.StartNew();
            int newlyProcessed = 0;

            // 依據實體記憶體、即時可用 Commit 記憶體與目標解析度智慧調節 CPU 預解碼與 GPU 編碼並行度：
            // Intel QSV 雙 VDENC 於 >= 48 GiB 且可用 Commit >= 24 GiB 主機自動開啟 3 路並行，重疊啟動／封裝空窗並打滿雙硬體管線！
            int encodeWorkers = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);
            if (encoder.Vendor == GpuVendor.Intel &&
                totalRamBytes >= 48L * 1024L * 1024L * 1024L &&
                (sysSafeAvailRamBytes == 0 || sysSafeAvailRamBytes >= 24L * 1024L * 1024L * 1024L))
            {
                encodeWorkers = Math.Max(encodeWorkers, 3);
            }
            if (preset.Is8K && (totalRamBytes < 10L * 1024L * 1024L * 1024L ||
                                (sysSafeAvailRamBytes > 0 && sysSafeAvailRamBytes < 14L * 1024L * 1024L * 1024L)))
            {
                encodeWorkers = 1;
            }

            int cpuPredecodeWorkers = (preset.Is8K, totalRamBytes, rawFramePool != null) switch
            {
                (true, < 10L * 1024L * 1024L * 1024L, _) => Math.Clamp(Environment.ProcessorCount / 4, 1, 2),
                (true, < 20L * 1024L * 1024L * 1024L, _) => Math.Clamp(Environment.ProcessorCount / 3, 2, 4),
                (true, >= 48L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 2, 4, 12),
                (true, >= 24L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 3, 3, 8),
                (false, >= 32L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 2, 4, 12),
                _ => Math.Clamp(Environment.ProcessorCount / 3, 2, 6)
            };

            // 動態協調 Magick.NET OpenMP 執行緒配額，徹底根除多路並行爭搶！
            PhotoDecoderService.ConfigureMagickThreadBudget(cpuPredecodeWorkers);

            int maxPhotoBatchSize = preset.Is8K
                ? (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 64L * 1024L * 1024L * 1024L, true) => 16,
                    (>= 32L * 1024L * 1024L * 1024L, true) => 10,
                    (< 12L * 1024L * 1024L * 1024L, _) => 3,
                    _ => 6
                }
                : (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 32L * 1024L * 1024L * 1024L, true) => 20,
                    (>= 16L * 1024L * 1024L * 1024L, true) => 12,
                    _ => 8
                };

            int channelCapacity = preset.Is8K
                ? (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 64L * 1024L * 1024L * 1024L, true) => 24,
                    (>= 32L * 1024L * 1024L * 1024L, true) => 16,
                    (< 12L * 1024L * 1024L * 1024L, _) => 4,
                    _ => 8
                }
                : (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 32L * 1024L * 1024L * 1024L, true) => 40,
                    (>= 16L * 1024L * 1024L * 1024L, true) => 20,
                    _ => 10
                };

            if (rawFramePool != null)
            {
                double poolGb = rawFramePool.MaxBudgetBytes / (1024.0 * 1024.0 * 1024.0);
                EmitLog($"🧠 [大記憶體零損加速] 已啟用純 RAM 影格緩衝池（上限 {poolGb:F1} GiB，可常駐 {rawFramePool.MaxBufferCount} 幀｜CPU 預解碼 {cpuPredecodeWorkers} 路｜GPU 熱啟動批次 {maxPhotoBatchSize} 張｜管線深度 {channelCapacity}），照片直傳編碼 0 SSD 寫入！");
            }

            double clampedPhotoDur = Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0);
            int photoTotalFrames = Math.Max(2, (int)Math.Round(clampedPhotoDur * preset.Fps));
            int photoUnitFrames = SegmentTranscoderService.ComputePhotoUnitFrames(preset, photoTotalFrames);
            bool canBatchPhotos = encoder.FfmpegEncoderName != "hevc_mf" &&
                                  photoUnitFrames > 0 &&
                                  preset.Fps % photoUnitFrames == 0;

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            activePipelineCts = pipelineCts;
            CancellationToken pipelineToken = pipelineCts.Token;

            // Intel UHD 770 具備 2 組實體 VDENC 媒體引擎：照片與錄音批次維持全速 3 路並行重疊空窗，
            // 大型 8K 影片則透過雙引擎閘門對齊實體 2 路 VDENC，避免 3 支 4K→8K 長片互搶顯存與頻寬造成掉速！
            using SemaphoreSlim? heavy8kVideoGate = (encodeWorkers >= 3 && preset.Is8K && encoder.Vendor == GpuVendor.Intel)
                ? new SemaphoreSlim(2, 2)
                : null;

            var channel = Channel.CreateBounded<PreparedMediaWorkItem>(new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = false
            });

            async Task ProcessSinglePreparedWorkItemAsync(PreparedMediaWorkItem work)
            {
                MediaItem item = work.Item;
                bool acquiredVideoGate = false;
                try
                {
                    pipelineToken.ThrowIfCancellationRequested();

                    if ((item.Index & 3) == 0)
                    {
                        ThrowIfCriticalLowDisk(outputFolderSnapshot, jobSegmentDir);
                    }

                    await ManageRamPressureBeforeNextEncodeAsync(pipelineToken).ConfigureAwait(false);

                    if (heavy8kVideoGate != null && item.Kind == MediaKind.Video && !item.IsAnimatedImage)
                    {
                        await heavy8kVideoGate.WaitAsync(pipelineToken).ConfigureAwait(false);
                        acquiredVideoGate = true;
                    }

                    lock (_stateLock)
                    {
                        item.Status = SegmentStatus.Processing;
                        item.ErrorMessage = null;
                    }

                    // 開始轉碼長影片時立即刷新進度列顯示目前正在處理的影片檔名與時長，避免畫面看起來停留在上一張照片！
                    if (item.Kind == MediaKind.Video && !item.IsAnimatedImage)
                    {
                        string durTag = item.SourceDurationSeconds >= 1.0
                            ? $" ({FormatEta(TimeSpan.FromSeconds(item.SourceDurationSeconds))})"
                            : string.Empty;
                        UpdateJobProgressTextUnderLock(job, encoder, preset, sw, Volatile.Read(ref newlyProcessed), pendingItems.Count, $"🎬 轉碼影片：{item.FileName}{durTag}");
                        NotifyStateChanged();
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
                        scratchDir,
                        work.PreRenderedRawYuvBuffer,
                        rawFramePool,
                        work.PreDecodeFailed,
                        work.PreDecodeDiagnostic,
                        work.IsKnownCorruptNonImage,
                        ramStore).ConfigureAwait(false);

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
                    if (acquiredVideoGate)
                        heavy8kVideoGate!.Release();
                    work.ReleasePreRenderedResources();
                }

                int doneNow = Interlocked.Increment(ref newlyProcessed);
                UpdateJobProgressTextUnderLock(job, encoder, preset, sw, doneNow, pendingItems.Count, item.FileName);
                NotifyStateChanged();
                await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                if (job.CleanCacheOnComplete)
                {
                    if (job.PauseAfterEachPart)
                        await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
                    else
                        TriggerOverlappedRollingMergeIfEligible(ct);
                }
            }

            // 零等待管線：背景 GPS 台灣地址預查詢任務（在 GPU 忙於編碼期間按 Part 順序偷偷預熱 data/geocode_cache.json，成卷產 SRT 瞬間 0 秒命中！）
            using var preGeocodeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task preGeocodeTask = StartBackgroundGpsPreGeocoderAsync(job, preGeocodeCts.Token);

            try
            {
                // 嚴格時間軸保序滑動視窗預解碼生產者：
                // 保持多核心 CPU 滿載並行解碼照片，但嚴格依 Index 順序送入 Channel，徹底杜絕影片搶跑超車打碎照片批次與卡住 RAM 直出成卷！
                var producerTask = Task.Run(async () =>
                {
                    using var decodeGate = new SemaphoreSlim(cpuPredecodeWorkers, cpuPredecodeWorkers);
                    int maxWindow = Math.Min(Math.Max(cpuPredecodeWorkers * 2, 12), Math.Max(12, channelCapacity));
                    var inFlight = new Queue<Task<PreparedMediaWorkItem>>(maxWindow);
                    int nextToLaunch = 0;

                    void LaunchUpToWindow()
                    {
                        while (nextToLaunch < pendingItems.Count && inFlight.Count < maxWindow)
                        {
                            MediaItem curItem = pendingItems[nextToLaunch++];
                            inFlight.Enqueue(Task.Run(async () =>
                            {
                                await decodeGate.WaitAsync(pipelineToken).ConfigureAwait(false);
                                try
                                {
                                    return _transcoder.PrepareWorkItemOnCpu(
                                        curItem, preset, encoder, actualUse10Bit, jobSegmentDir, scratchDir, pipelineToken, rawFramePool, ramStore);
                                }
                                finally
                                {
                                    decodeGate.Release();
                                }
                            }, CancellationToken.None));
                        }
                    }

                    try
                    {
                        LaunchUpToWindow();
                        while (inFlight.Count > 0)
                        {
                            Task<PreparedMediaWorkItem> headTask = inFlight.Dequeue();
                            PreparedMediaWorkItem prepared = await headTask.ConfigureAwait(false);
                            LaunchUpToWindow();
                            try
                            {
                                await channel.Writer.WriteAsync(prepared, pipelineToken).ConfigureAwait(false);
                            }
                            catch
                            {
                                prepared.ReleasePreRenderedResources();
                                throw;
                            }
                        }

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
                    finally
                    {
                        while (inFlight.Count > 0)
                        {
                            try
                            {
                                var dropped = await inFlight.Dequeue().ConfigureAwait(false);
                                dropped.ReleasePreRenderedResources();
                            }
                            catch { }
                        }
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
                                firstWork.HasPreRenderedRawYuv)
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
                                                nextWork.HasPreRenderedRawYuv &&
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
                                            await ManageRamPressureBeforeNextEncodeAsync(pipelineToken).ConfigureAwait(false);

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
                                                encodeWorkers, pipelineToken, ramStore).ConfigureAwait(false);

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
                                                    pw.ReleasePreRenderedResources();
                                                }

                                                int doneNow = Interlocked.Add(ref newlyProcessed, photoBatch.Count);
                                                UpdateJobProgressTextUnderLock(job, encoder, preset, sw, doneNow, pendingItems.Count, photoBatch[^1].Item.FileName);
                                                NotifyStateChanged();
                                                await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                                                if (job.CleanCacheOnComplete)
                                                {
                                                    if (job.PauseAfterEachPart)
                                                        await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
                                                    else
                                                        TriggerOverlappedRollingMergeIfEligible(ct);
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
                                            // 若批次因記憶體逼近水位而回退，先立即釋放記憶體壓力再逐筆安全處理
                                            await ManageRamPressureBeforeNextEncodeAsync(pipelineToken).ConfigureAwait(false);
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
                                        pw.ReleasePreRenderedResources();
                                    deferredNonBatch?.ReleasePreRenderedResources();
                                }
                            }
                            else if (canBatchPhotos &&
                                     ramStore != null &&
                                     rawFramePool != null &&
                                     !preset.AudioCodec.Equals("pcm_s24le", StringComparison.OrdinalIgnoreCase) &&
                                     firstWork.Item.Kind == MediaKind.Audio &&
                                     firstWork.Item.HasAudioStream &&
                                     (!firstWork.Item.IsInsideContainer || firstWork.Item.CanUseZeroCopySubfile))
                            {
                                // 熱啟動批次錄音卡片編碼：連續錄音檔合併成單一 GPU Session ＋ 純 C# 零子程序封裝，對數千筆錄音檔提速 2~3 倍！
                                int maxAudioBatch = Math.Clamp(Math.Min(maxPhotoBatchSize, rawFramePool.MaxBufferCount), 2, 12);
                                var audioBatch = new List<PreparedMediaWorkItem>(maxAudioBatch) { firstWork };
                                PreparedMediaWorkItem? deferredAfterAudio = null;

                                try
                                {
                                    while (audioBatch.Count < maxAudioBatch)
                                    {
                                        if (channel.Reader.TryRead(out PreparedMediaWorkItem? nextWork) && nextWork != null)
                                        {
                                            if (nextWork.Item.Kind == MediaKind.Audio &&
                                                nextWork.Item.HasAudioStream &&
                                                (!nextWork.Item.IsInsideContainer || nextWork.Item.CanUseZeroCopySubfile))
                                            {
                                                audioBatch.Add(nextWork);
                                            }
                                            else
                                            {
                                                deferredAfterAudio = nextWork;
                                                break;
                                            }
                                        }
                                        else
                                        {
                                            using var waitAudCts = CancellationTokenSource.CreateLinkedTokenSource(pipelineToken);
                                            waitAudCts.CancelAfter(50);
                                            bool hasMore;
                                            try
                                            {
                                                hasMore = await channel.Reader.WaitToReadAsync(waitAudCts.Token).ConfigureAwait(false);
                                            }
                                            catch (OperationCanceledException) when (!pipelineToken.IsCancellationRequested)
                                            {
                                                break;
                                            }
                                            if (!hasMore)
                                                break;
                                        }
                                    }

                                    if (audioBatch.Count >= 2)
                                    {
                                        bool audBatchOk = false;
                                        try
                                        {
                                            pipelineToken.ThrowIfCancellationRequested();
                                            ThrowIfCriticalLowDisk(outputFolderSnapshot, jobSegmentDir);
                                            await ManageRamPressureBeforeNextEncodeAsync(pipelineToken).ConfigureAwait(false);

                                            lock (_stateLock)
                                            {
                                                foreach (var aw in audioBatch)
                                                {
                                                    aw.Item.Status = SegmentStatus.Processing;
                                                    aw.Item.ErrorMessage = null;
                                                }
                                            }

                                            var audItems = audioBatch.Select(x => x.Item).ToList();
                                            var audOutcomes = await _transcoder.TryTranscodeAudioBatchAsync(
                                                audItems, preset, encoder, actualUse10Bit,
                                                jobSegmentDir, encodeWorkers, rawFramePool, ramStore, pipelineToken).ConfigureAwait(false);

                                            if (audOutcomes != null && audOutcomes.Count == audioBatch.Count)
                                            {
                                                audBatchOk = true;
                                                lock (_stateLock)
                                                {
                                                    for (int bi = 0; bi < audioBatch.Count; bi++)
                                                    {
                                                        MediaItem aItem = audioBatch[bi].Item;
                                                        TranscodeOutcome outcome = audOutcomes[bi];
                                                        aItem.SegmentFileName = outcome.SegmentFileName;
                                                        aItem.EncodedSizeBytes = outcome.EncodedSizeBytes;
                                                        aItem.EncodedDurationSeconds = outcome.EncodedDurationSeconds;
                                                        aItem.ErrorMessage = null;
                                                        aItem.Status = SegmentStatus.Completed;
                                                    }
                                                }

                                                int doneNow = Interlocked.Add(ref newlyProcessed, audioBatch.Count);
                                                UpdateJobProgressTextUnderLock(job, encoder, preset, sw, doneNow, pendingItems.Count, audioBatch[^1].Item.FileName);
                                                NotifyStateChanged();
                                                await SaveQueueStateAsync(throttled: true).ConfigureAwait(false);
                                                if (job.CleanCacheOnComplete)
                                                {
                                                    if (job.PauseAfterEachPart)
                                                        await TryFlushReadyRollingPartsAsync(ct).ConfigureAwait(false);
                                                    else
                                                        TriggerOverlappedRollingMergeIfEligible(ct);
                                                }
                                            }
                                            else
                                            {
                                                lock (_stateLock)
                                                {
                                                    foreach (var aw in audioBatch)
                                                    {
                                                        if (aw.Item.Status == SegmentStatus.Processing)
                                                            aw.Item.Status = SegmentStatus.Pending;
                                                    }
                                                }
                                            }
                                        }
                                        catch (LowDiskAutoPauseException)
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var aw in audioBatch)
                                                {
                                                    if (aw.Item.Status == SegmentStatus.Processing)
                                                        aw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                            try { pipelineCts.Cancel(); } catch { }
                                            throw;
                                        }
                                        catch (Exception) when (pipelineToken.IsCancellationRequested)
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var aw in audioBatch)
                                                {
                                                    if (aw.Item.Status == SegmentStatus.Processing)
                                                        aw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                            throw new OperationCanceledException(pipelineToken);
                                        }
                                        catch
                                        {
                                            lock (_stateLock)
                                            {
                                                foreach (var aw in audioBatch)
                                                {
                                                    if (aw.Item.Status == SegmentStatus.Processing)
                                                        aw.Item.Status = SegmentStatus.Pending;
                                                }
                                            }
                                        }

                                        if (!audBatchOk)
                                        {
                                            await ManageRamPressureBeforeNextEncodeAsync(pipelineToken).ConfigureAwait(false);
                                            foreach (var aw in audioBatch)
                                            {
                                                await ProcessSinglePreparedWorkItemAsync(aw).ConfigureAwait(false);
                                            }
                                        }
                                    }
                                    else
                                    {
                                        await ProcessSinglePreparedWorkItemAsync(audioBatch[0]).ConfigureAwait(false);
                                    }

                                    if (deferredAfterAudio != null)
                                    {
                                        await ProcessSinglePreparedWorkItemAsync(deferredAfterAudio).ConfigureAwait(false);
                                    }
                                }
                                finally
                                {
                                    foreach (var aw in audioBatch)
                                        aw.ReleasePreRenderedResources();
                                    deferredAfterAudio?.ReleasePreRenderedResources();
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
                    await AwaitActiveRollingMergeAsync().ConfigureAwait(false);
                }
                catch
                {
                    try { await AwaitActiveRollingMergeAsync().ConfigureAwait(false); } catch { }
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
                try { await preGeocodeCts.CancelAsync().ConfigureAwait(false); } catch { }
                try { await preGeocodeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                try { await AwaitActiveRollingMergeAsync().ConfigureAwait(false); } catch { }
                activePipelineCts = null;
                while (channel.Reader.TryRead(out var leftover))
                {
                    leftover.ReleasePreRenderedResources();
                }
                if (rawFramePool != null && rawFramePool.TotalMemoryHits > 0)
                {
                    long rawSavedBytes = rawFramePool.TotalMemoryHits * (long)rawFramePool.BufferLengthBytes;
                    Interlocked.Add(ref _sessionSavedSsdWriteBytes, rawSavedBytes);
                    double savedGb = rawSavedBytes / 1_000_000_000.0;
                    EmitLog($"🧠 [大記憶體減損統計] 本輪共 {rawFramePool.TotalMemoryHits} 張影格全程於記憶體直出編碼，成功省下約 {savedGb:F2} GB SSD 寫入損耗！");
                }
                _activeRawFramePool = null;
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
            canReclaimPerPart = job.CleanCacheOnComplete;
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
                // 最終多 Part 合併期間：採 Write-Ahead 斷電安全順序，先將成品 Part 與清理旗標刷盤存檔，再立即釋放 RAM 並刪除本卷已用完的切片暫存！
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

                long freedDiskBytes = 0;
                long freedRamBytes = 0;
                foreach (MediaItem seg in consumedBucket)
                {
                    if (ramStore != null)
                        freedRamBytes += ramStore.RemoveSegment(seg.SegmentFileName);

                    string segPath = Path.Combine(jobSegmentDir, seg.SegmentFileName);
                    try
                    {
                        string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                        if (File.Exists(extSeg))
                            freedDiskBytes += new FileInfo(extSeg).Length;
                    }
                    catch { }
                    SegmentTranscoderService.SafeDeleteFile(segPath);
                }

                if (ramStore != null && freedRamBytes >= 128L * 1024L * 1024L)
                {
                    ramStore.NotifyBulkMemoryFreed();
                }

                if (freedDiskBytes > 0 || freedRamBytes > 0)
                {
                    string freedSummary = freedRamBytes > 0 && freedDiskBytes == 0
                        ? $"歸還 {FormatBytesLabel(freedRamBytes)} RAM（零 SSD 中繼檔）"
                        : (freedRamBytes > 0
                            ? $"歸還 {FormatBytesLabel(freedRamBytes)} RAM ＋ 清理 {FormatBytesLabel(freedDiskBytes)} 磁碟暫存"
                            : $"釋放 {FormatBytesLabel(freedDiskBytes)}");
                    EmitLog($"⚡ [分卷即時釋放] Part {finalizedPart.PartNumber:D2} 已封裝完成，立即清理本卷 {consumedBucket.Count} 個已用完切片（{freedSummary}）！");
                }
            },
            ramStore: ramStore).ConfigureAwait(false);

        // 單卷小任務若含失敗檔時保留切片快取以便重試補轉；多卷大型任務因已分卷逐卷交付並釋放，完卷後亦正常清理殘留快取！
        bool shouldCleanCache;
        lock (_stateLock)
        {
            RecalculateJobCounters(job);
            shouldCleanCache = job.CleanCacheOnComplete && (job.FailedItems == 0 || assembledParts.Count > 1);
        }

        if (shouldCleanCache)
        {
            flushRamToDiskOnExit = false;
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
        finally
        {
            if (ramStore != null)
            {
                if (flushRamToDiskOnExit && ramStore.SegmentCount > 0)
                {
                    await FlushRemainingRamSegmentsToDiskAsync(job, ramStore, jobSegmentDir, isRebuildMode: false).ConfigureAwait(false);
                }

                long savedBySegStore = ramStore.TotalSavedSsdWriteBytes;
                if (savedBySegStore > 0)
                {
                    Interlocked.Add(ref _sessionSavedSsdWriteBytes, savedBySegStore);
                    EmitLog($"🧠 [RAM 切片池減損總結] 本次執行共透過大記憶體直出省下 {FormatBytesLabel(savedBySegStore)} SSD 中繼寫入損耗！");
                }
            }
            _activeRamStore = null;
            _activeRawFramePool = null;
        }
    }

    /// <summary>
    /// 單獨重做指定分卷 Part（例如某卷已刪檔但 YouTube 處理中斷失敗時，僅重新轉碼與封裝該卷項目，100% 不動其他分卷與主任務進度！）：
    /// 採用獨立隔離暫存目錄 rebuild_pXXXX，支援隨時暫停、斷點續傳、大記憶體零 SSD 寫入加速與單趟 -moov_size 快速合併。
    /// </summary>
    private async Task ExecuteRebuildSinglePartAsync(
        BoxJob job,
        int partNumber,
        QualityPreset preset,
        string jobSegmentDir,
        string scratchDir,
        string outputFolderSnapshot,
        CancellationToken ct)
    {
        PartResult? targetPart;
        List<MediaItem> rebuildItems;
        string requestedEnc;
        VideoCodecFamily? lockedFamily;
        bool? locked10BitRequirement;
        bool hasAnySubfolders;

        lock (_stateLock)
        {
            targetPart = job.Parts.FirstOrDefault(p => p.PartNumber == partNumber);
            if (targetPart == null)
            {
                job.RebuildingPartNumber = null;
                throw new InvalidOperationException($"找不到要重做的分卷 Part {partNumber:D2}。");
            }

            rebuildItems = job.Items
                .Where(i => targetPart.ContainsItemIndex(i.Index) && i.Status == SegmentStatus.Completed)
                .OrderBy(i => i.Index)
                .Select(i => i.CloneForRebuild())
                .ToList();

            if (rebuildItems.Count == 0)
            {
                job.RebuildingPartNumber = null;
                throw new InvalidOperationException($"Part {partNumber:D2} 沒有可重做的有效來源項目。");
            }

            requestedEnc = !string.IsNullOrEmpty(job.LockedFfmpegEncoder)
                ? job.LockedFfmpegEncoder
                : job.PreferredEncoderId;
            lockedFamily = job.LockedCodecFamily;
            locked10BitRequirement = !string.IsNullOrEmpty(job.LockedFfmpegEncoder) ? job.LockedUse10Bit : null;
            hasAnySubfolders = job.Items.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
            job.Status = JobStatus.Processing;
            job.StatusDetail = $"[重做 Part {partNumber:D2}] 正在檢查來源與既有斷點切片 ({rebuildItems.Count} 個項目)...";
        }
        NotifyStateChanged();

        string rebuildSegDir = Path.Combine(jobSegmentDir, $"rebuild_p{partNumber:D4}");
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(rebuildSegDir));
        CleanupInterruptedTempFiles(rebuildSegDir, outputFolderSnapshot, job.JobId);

        // 斷點檢查：若先前重做此 Part 曾暫停，沿用 rebuild_pXXXX 內已完成的切片免重轉
        int alreadyDoneCount = 0;
        var pendingRebuildItems = new List<MediaItem>(rebuildItems.Count);
        foreach (MediaItem w in rebuildItems)
        {
            string expectedSegName = Path.ChangeExtension(w.SegmentFileName, preset.ContainerExtension);
            w.SegmentFileName = expectedSegName;
            string segPath = Path.Combine(rebuildSegDir, expectedSegName);
            string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
            var fi = new FileInfo(extSeg);
            if (fi.Exists && fi.Length > SegmentTranscoderService.MinValidSegmentBytes)
            {
                double probedDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(segPath, ct).ConfigureAwait(false);
                if (probedDur > 0.05)
                {
                    w.EncodedSizeBytes = fi.Length;
                    w.EncodedDurationSeconds = probedDur;
                    w.Status = SegmentStatus.Completed;
                    alreadyDoneCount++;
                    continue;
                }
            }
            pendingRebuildItems.Add(w);
        }

        // 確認待重做的原始來源檔皆存在
        foreach (MediaItem w in pendingRebuildItems)
        {
            string physSrc = w.IsInsideContainer ? w.ContainerSourcePath : w.FullPath;
            if (!File.Exists(PortableEnvironment.ToExtendedSyntaxPath(physSrc)))
            {
                throw new InvalidOperationException($"重做 Part {partNumber:D2} 失敗：找不到原始來源檔案「{w.FileName}」({physSrc})，請確認來源硬碟已連接。");
            }
        }

        ThrowIfCriticalLowDisk(outputFolderSnapshot, rebuildSegDir);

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
            actualUse10Bit = (!string.IsNullOrEmpty(job.LockedFfmpegEncoder) ? job.LockedUse10Bit : preset.Use10Bit)
                             && encoder.Supports10BitForPreset(preset);
        }

        var (sysTotalRamBytes, sysSafeAvailRamBytes) = PortableEnvironment.GetSystemMemoryStatusBytes();
        long totalRamBytes = Math.Max(
            sysTotalRamBytes,
            hwSummary.TotalMemoryBytes > 0 ? hwSummary.TotalMemoryBytes : DxgiGpuInspector.GetTotalPhysicalMemoryBytes());

        using RamSegmentStore? ramStore = CreateRamSegmentStoreForJob(totalRamBytes);
        using var rebuildSpillGate = new SemaphoreSlim(1, 1);
        bool flushRamToDiskOnExit = true;
        _activeRamStore = ramStore;

        EmitLog($"🔄 [單卷重做 Part {partNumber:D2}] 啟動獨立重做（共 {rebuildItems.Count} 個項目，已斷點接續 {alreadyDoneCount} 筆，尚需轉碼 {pendingRebuildItems.Count} 筆，編碼器：{encoder.DisplayName}{(ramStore != null ? "｜純 RAM 零中繼寫入" : string.Empty)}）...");

        try
        {
        if (pendingRebuildItems.Count > 0)
        {
            bool hasPhotosOrAudio = pendingRebuildItems.Any(x => x.Kind is MediaKind.Photo or MediaKind.Audio || !x.HasVideoStream);
            string? sharedSilentAudioPath = pendingRebuildItems.Any(x => x.Kind == MediaKind.Photo)
                ? await _transcoder.EnsureSharedSilentAudioAsync(preset, job.PhotoDurationSeconds, rebuildSegDir, ct, ramStore).ConfigureAwait(false)
                : null;

            string targetRawPixFmt = SegmentTranscoderService.GetTargetPixelFormat(encoder, actualUse10Bit);
            long singleRawFrameBytes = PhotoDecoderService.ComputeRawYuvFrameByteLength(preset.Width, preset.Height, targetRawPixFmt);
            using RawFrameMemoryPool? rawFramePool = hasPhotosOrAudio && singleRawFrameBytes <= int.MaxValue
                ? RawFrameMemoryPool.CreateAdaptive((int)singleRawFrameBytes, totalRamBytes)
                : null;
            _activeRawFramePool = rawFramePool;

            int encodeWorkers = Math.Clamp(encoder.RecommendedParallelWorkers, 1, 4);
            if (encoder.Vendor == GpuVendor.Intel &&
                totalRamBytes >= 48L * 1024L * 1024L * 1024L &&
                (sysSafeAvailRamBytes == 0 || sysSafeAvailRamBytes >= 24L * 1024L * 1024L * 1024L))
            {
                encodeWorkers = Math.Max(encodeWorkers, 3);
            }
            if (preset.Is8K && (totalRamBytes < 10L * 1024L * 1024L * 1024L ||
                                (sysSafeAvailRamBytes > 0 && sysSafeAvailRamBytes < 14L * 1024L * 1024L * 1024L)))
                encodeWorkers = 1;

            int cpuPredecodeWorkers = (preset.Is8K, totalRamBytes, rawFramePool != null) switch
            {
                (true, < 10L * 1024L * 1024L * 1024L, _) => Math.Clamp(Environment.ProcessorCount / 4, 1, 2),
                (true, < 20L * 1024L * 1024L * 1024L, _) => Math.Clamp(Environment.ProcessorCount / 3, 2, 4),
                (true, >= 48L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 2, 4, 12),
                (true, >= 24L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 3, 3, 8),
                (false, >= 32L * 1024L * 1024L * 1024L, true) => Math.Clamp(Environment.ProcessorCount / 2, 4, 12),
                _ => Math.Clamp(Environment.ProcessorCount / 3, 2, 6)
            };
            PhotoDecoderService.ConfigureMagickThreadBudget(cpuPredecodeWorkers);

            int maxPhotoBatchSize = preset.Is8K
                ? (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 64L * 1024L * 1024L * 1024L, true) => 16,
                    (>= 32L * 1024L * 1024L * 1024L, true) => 10,
                    (< 12L * 1024L * 1024L * 1024L, _) => 3,
                    _ => 6
                }
                : (totalRamBytes, rawFramePool != null) switch
                {
                    (>= 32L * 1024L * 1024L * 1024L, true) => 20,
                    (>= 16L * 1024L * 1024L * 1024L, true) => 12,
                    _ => 8
                };

            int channelCapacity = Math.Clamp(maxPhotoBatchSize * 3 / 2, 4, 24);
            double clampedPhotoDur = Math.Clamp(job.PhotoDurationSeconds, 0.5, 600.0);
            int photoTotalFrames = Math.Max(2, (int)Math.Round(clampedPhotoDur * preset.Fps));
            int photoUnitFrames = SegmentTranscoderService.ComputePhotoUnitFrames(preset, photoTotalFrames);
            bool canBatchPhotos = encoder.FfmpegEncoderName != "hevc_mf" &&
                                  photoUnitFrames > 0 &&
                                  preset.Fps % photoUnitFrames == 0;

            var sw = Stopwatch.StartNew();
            int newlyDone = 0;

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken pToken = pipelineCts.Token;
            using SemaphoreSlim? heavy8kRebuildVideoGate = (encodeWorkers >= 3 && preset.Is8K && encoder.Vendor == GpuVendor.Intel)
                ? new SemaphoreSlim(2, 2)
                : null;
            var channel = Channel.CreateBounded<PreparedMediaWorkItem>(new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = false
            });

            void ReportRebuildProgress(string lastFile)
            {
                int totalDone = alreadyDoneCount + Volatile.Read(ref newlyDone);
                double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                int doneSinceStart = Volatile.Read(ref newlyDone);
                int remaining = Math.Max(0, pendingRebuildItems.Count - doneSinceStart);
                string eta = doneSinceStart > 0 && (doneSinceStart / elapsedSec) > 0.005
                    ? FormatEta(TimeSpan.FromSeconds(remaining / (doneSinceStart / elapsedSec)))
                    : "計算中";
                lock (_stateLock)
                {
                    job.StatusDetail = $"[🔄 重做 Part {partNumber:D2}] 已完成 {totalDone}/{rebuildItems.Count} ｜ 預估剩餘 {eta} ｜ 目前：{lastFile}";
                }
                NotifyStateChanged();
            }

            async Task ManageRebuildRamPressureAsync(CancellationToken token)
            {
                if (ramStore == null || !ramStore.IsHighWatermarkReached || token.IsCancellationRequested)
                    return;

                await rebuildSpillGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!ramStore.IsHighWatermarkReached)
                        return;
                    await SpillOldestRamSegmentsToDiskAsync(ramStore, rebuildSegDir, (long)(ramStore.MaxBudgetBytes * 0.40), token).ConfigureAwait(false);
                }
                finally
                {
                    rebuildSpillGate.Release();
                }
            }

            async Task ProcessRebuildSingleAsync(PreparedMediaWorkItem work)
            {
                MediaItem item = work.Item;
                bool acquiredGate = false;
                try
                {
                    pToken.ThrowIfCancellationRequested();
                    ThrowIfCriticalLowDisk(outputFolderSnapshot, rebuildSegDir);
                    await ManageRebuildRamPressureAsync(pToken).ConfigureAwait(false);

                    if (heavy8kRebuildVideoGate != null && item.Kind == MediaKind.Video && !item.IsAnimatedImage)
                    {
                        await heavy8kRebuildVideoGate.WaitAsync(pToken).ConfigureAwait(false);
                        acquiredGate = true;
                        ReportRebuildProgress($"🎬 轉碼影片：{item.FileName}");
                    }

                    TranscodeOutcome outcome = await _transcoder.TranscodeItemAsync(
                        item, preset, encoder, actualUse10Bit, job.PhotoDurationSeconds,
                        rebuildSegDir, pToken,
                        work.PreRenderedCanvasPath, work.PreRenderedPixelFormat,
                        work.PreDecodedWidth, work.PreDecodedHeight,
                        sharedSilentAudioPath, hwSummary.PrimaryHardwareAdapterIndex,
                        encodeWorkers, scratchDir,
                        work.PreRenderedRawYuvBuffer, rawFramePool,
                        work.PreDecodeFailed, work.PreDecodeDiagnostic, work.IsKnownCorruptNonImage,
                        ramStore).ConfigureAwait(false);

                    item.SegmentFileName = outcome.SegmentFileName;
                    item.EncodedSizeBytes = outcome.EncodedSizeBytes;
                    item.EncodedDurationSeconds = outcome.EncodedDurationSeconds;
                    item.Status = SegmentStatus.Completed;
                }
                catch (LowDiskAutoPauseException)
                {
                    try { pipelineCts.Cancel(); } catch { }
                    throw;
                }
                catch (Exception) when (pToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(pToken);
                }
                catch (Exception ex)
                {
                    item.Status = SegmentStatus.Failed;
                    item.ErrorMessage = ex.Message;
                    EmitLog($"[警告] 重做 Part {partNumber:D2} 時略過異常檔 ({item.FileName})：{ex.Message}");
                }
                finally
                {
                    if (acquiredGate)
                        heavy8kRebuildVideoGate!.Release();
                    work.ReleasePreRenderedResources();
                }

                Interlocked.Increment(ref newlyDone);
                ReportRebuildProgress(item.FileName);
            }

            try
            {
                var producerTask = Task.Run(async () =>
                {
                    using var decodeGate = new SemaphoreSlim(cpuPredecodeWorkers, cpuPredecodeWorkers);
                    int maxWindow = Math.Min(Math.Max(cpuPredecodeWorkers * 2, 12), Math.Max(12, channelCapacity));
                    var inFlight = new Queue<Task<PreparedMediaWorkItem>>(maxWindow);
                    int nextToLaunch = 0;

                    void LaunchUpToWindow()
                    {
                        while (nextToLaunch < pendingRebuildItems.Count && inFlight.Count < maxWindow)
                        {
                            MediaItem curItem = pendingRebuildItems[nextToLaunch++];
                            inFlight.Enqueue(Task.Run(async () =>
                            {
                                await decodeGate.WaitAsync(pToken).ConfigureAwait(false);
                                try
                                {
                                    return _transcoder.PrepareWorkItemOnCpu(
                                        curItem, preset, encoder, actualUse10Bit, rebuildSegDir, scratchDir, pToken, rawFramePool, ramStore);
                                }
                                finally
                                {
                                    decodeGate.Release();
                                }
                            }, CancellationToken.None));
                        }
                    }

                    try
                    {
                        LaunchUpToWindow();
                        while (inFlight.Count > 0)
                        {
                            var prepared = await inFlight.Dequeue().ConfigureAwait(false);
                            LaunchUpToWindow();
                            try
                            {
                                await channel.Writer.WriteAsync(prepared, pToken).ConfigureAwait(false);
                            }
                            catch
                            {
                                prepared.ReleasePreRenderedResources();
                                throw;
                            }
                        }
                        channel.Writer.TryComplete();
                    }
                    catch (OperationCanceledException) when (pToken.IsCancellationRequested)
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
                    finally
                    {
                        while (inFlight.Count > 0)
                        {
                            try
                            {
                                var dropped = await inFlight.Dequeue().ConfigureAwait(false);
                                dropped.ReleasePreRenderedResources();
                            }
                            catch { }
                        }
                    }
                }, CancellationToken.None);

                var consumerTasks = Enumerable.Range(0, encodeWorkers).Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        while (await channel.Reader.WaitToReadAsync(pToken).ConfigureAwait(false))
                        {
                            if (!channel.Reader.TryRead(out PreparedMediaWorkItem? firstWork) || firstWork == null)
                                continue;

                            if (canBatchPhotos && firstWork.Item.Kind == MediaKind.Photo && firstWork.HasPreRenderedRawYuv)
                            {
                                var photoBatch = new List<PreparedMediaWorkItem>(maxPhotoBatchSize) { firstWork };
                                PreparedMediaWorkItem? deferredNonBatch = null;
                                try
                                {
                                    while (photoBatch.Count < maxPhotoBatchSize)
                                    {
                                        if (channel.Reader.TryRead(out PreparedMediaWorkItem? nextWork) && nextWork != null)
                                        {
                                            if (nextWork.Item.Kind == MediaKind.Photo && nextWork.HasPreRenderedRawYuv &&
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
                                            using var waitBatchCts = CancellationTokenSource.CreateLinkedTokenSource(pToken);
                                            waitBatchCts.CancelAfter(80);
                                            bool hasMore;
                                            try { hasMore = await channel.Reader.WaitToReadAsync(waitBatchCts.Token).ConfigureAwait(false); }
                                            catch (OperationCanceledException) when (!pToken.IsCancellationRequested) { break; }
                                            if (!hasMore) break;
                                        }
                                    }

                                    if (photoBatch.Count >= 2)
                                    {
                                        pToken.ThrowIfCancellationRequested();
                                        ThrowIfCriticalLowDisk(outputFolderSnapshot, rebuildSegDir);
                                        await ManageRebuildRamPressureAsync(pToken).ConfigureAwait(false);
                                        var batchOutcomes = await _transcoder.TryTranscodePhotoBatchAsync(
                                            photoBatch, preset, encoder, actualUse10Bit,
                                            job.PhotoDurationSeconds, rebuildSegDir, sharedSilentAudioPath,
                                            encodeWorkers, pToken, ramStore).ConfigureAwait(false);

                                        if (batchOutcomes != null && batchOutcomes.Count == photoBatch.Count)
                                        {
                                            for (int bi = 0; bi < photoBatch.Count; bi++)
                                            {
                                                MediaItem bItem = photoBatch[bi].Item;
                                                bItem.SegmentFileName = batchOutcomes[bi].SegmentFileName;
                                                bItem.EncodedSizeBytes = batchOutcomes[bi].EncodedSizeBytes;
                                                bItem.EncodedDurationSeconds = batchOutcomes[bi].EncodedDurationSeconds;
                                                bItem.Status = SegmentStatus.Completed;
                                                photoBatch[bi].ReleasePreRenderedResources();
                                            }
                                            Interlocked.Add(ref newlyDone, photoBatch.Count);
                                            ReportRebuildProgress(photoBatch[^1].Item.FileName);
                                        }
                                        else
                                        {
                                            await ManageRebuildRamPressureAsync(pToken).ConfigureAwait(false);
                                            foreach (var pw in photoBatch)
                                                await ProcessRebuildSingleAsync(pw).ConfigureAwait(false);
                                        }
                                    }
                                    else
                                    {
                                        await ProcessRebuildSingleAsync(photoBatch[0]).ConfigureAwait(false);
                                    }

                                    if (deferredNonBatch != null)
                                        await ProcessRebuildSingleAsync(deferredNonBatch).ConfigureAwait(false);
                                }
                                finally
                                {
                                    foreach (var pw in photoBatch) pw.ReleasePreRenderedResources();
                                    deferredNonBatch?.ReleasePreRenderedResources();
                                }
                            }
                            else
                            {
                                await ProcessRebuildSingleAsync(firstWork).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        try { pipelineCts.Cancel(); } catch { }
                        throw;
                    }
                }, CancellationToken.None)).ToArray();

                Task allTasks = Task.WhenAll([producerTask, .. consumerTasks]);
                try
                {
                    await allTasks.ConfigureAwait(false);
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    var lowDiskEx = allTasks.Exception?.Flatten().InnerExceptions.OfType<LowDiskAutoPauseException>().FirstOrDefault();
                    if (lowDiskEx != null)
                        ExceptionDispatchInfo.Capture(lowDiskEx).Throw();
                    throw;
                }
            }
            finally
            {
                while (channel.Reader.TryRead(out var leftover))
                    leftover.ReleasePreRenderedResources();
                if (rawFramePool != null && rawFramePool.TotalMemoryHits > 0)
                {
                    Interlocked.Add(ref _sessionSavedSsdWriteBytes, rawFramePool.TotalMemoryHits * (long)rawFramePool.BufferLengthBytes);
                }
                _activeRawFramePool = null;
                PortableEnvironment.TryDeleteScratchDirectory(job.JobId);
            }
        }

        ct.ThrowIfCancellationRequested();

        var completedRebuildItems = rebuildItems
            .Where(x => x.Status == SegmentStatus.Completed)
            .OrderBy(x => x.Index)
            .ToList();
        if (completedRebuildItems.Count == 0)
        {
            throw new InvalidOperationException($"重做 Part {partNumber:D2} 失敗：本卷所有項目皆無法完成轉碼。");
        }

        lock (_stateLock)
        {
            job.Status = JobStatus.Merging;
            job.StatusDetail = $"[🔄 重做 Part {partNumber:D2}] 正在單趟無損封裝主影片與字幕清單 ({completedRebuildItems.Count} 個項目)...";
        }
        NotifyStateChanged();

        var mergeProgress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
        {
            lock (_stateLock) { job.StatusDetail = $"[🔄 重做 Part {partNumber:D2}] {p.Message}"; }
            NotifyStateChanged();
        });

        var rebuiltParts = await _partAssembler.AssembleSingleRebuiltPartAsync(
            job, targetPart, preset, rebuildSegDir, completedRebuildItems, hasAnySubfolders, mergeProgress, ct, ramStore).ConfigureAwait(false);
        if (rebuiltParts.Count == 0)
        {
            throw new InvalidOperationException($"重做 Part {partNumber:D2} 封裝未產出影片檔案。");
        }

        flushRamToDiskOnExit = false;

        PartResult primaryRebuilt = rebuiltParts[0];
        bool jobAllDelivered;
        lock (_stateLock)
        {
            targetPart.VideoOutputPath = primaryRebuilt.VideoOutputPath;
            targetPart.DescriptionOutputPath = primaryRebuilt.DescriptionOutputPath;
            targetPart.SrtSubtitlePath = primaryRebuilt.SrtSubtitlePath;
            targetPart.FullTimelineTxtPath = primaryRebuilt.FullTimelineTxtPath;
            targetPart.FullTimelineCsvPath = primaryRebuilt.FullTimelineCsvPath;
            targetPart.FileSizeBytes = primaryRebuilt.FileSizeBytes;
            targetPart.TotalDurationSeconds = primaryRebuilt.TotalDurationSeconds;
            targetPart.ItemCount = primaryRebuilt.ItemCount;
            targetPart.YouTubeDescription = primaryRebuilt.YouTubeDescription;
            targetPart.IsFinalizedAndDelivered = true;
            targetPart.LocalVideoDeletedByUser = false;
            targetPart.LocalVideoDeletedAt = null;
            targetPart.YouTubeUploadStatus = YouTubeUploadStatus.NotUploaded;
            targetPart.YouTubeUploadSessionUri = string.Empty;
            targetPart.YouTubeUploadedBytes = 0;
            targetPart.YouTubeVideoId = string.Empty;
            targetPart.YouTubeVideoUrl = string.Empty;
            targetPart.YouTubeCaptionUploaded = false;
            targetPart.YouTubeUploadError = null;
            targetPart.YouTubeUploadedAt = null;

            job.RebuildingPartNumber = null;
            RecalculateJobCounters(job);
            jobAllDelivered = job.CompletedItems > 0 &&
                              job.Items.All(i => i.Status == SegmentStatus.Failed ||
                                                 (i.Status == SegmentStatus.Completed && i.SegmentCleanedAfterPartMerge));

            string szLabel = FormatBytesLabel(primaryRebuilt.FileSizeBytes);

            if (jobAllDelivered)
            {
                job.Status = JobStatus.Completed;
                job.StatusDetail = $"✅ 已單獨重做完成 Part {partNumber:D2}（{szLabel}）！全任務已完成 ({job.Parts.Count} Parts)。";
            }
            else
            {
                job.Status = JobStatus.Paused;
                job.StatusDetail = $"✅ 已單獨重做完成 Part {partNumber:D2}（{szLabel}）並清除重做暫存！可先重新上傳此卷，準備好後點「▶ 開始 / 繼續」接續原進度。";
            }
        }

        await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

        // 立刻刪除獨立重做暫存目錄，釋放全部暫存空間
        try
        {
            string extRebuildDir = PortableEnvironment.ToExtendedSyntaxPath(rebuildSegDir);
            if (Directory.Exists(extRebuildDir))
                Directory.Delete(extRebuildDir, recursive: true);
        }
        catch { }

        if (!jobAllDelivered)
        {
            UpdateSettings(s => s.WasManuallyPaused = true);
        }

        string finalSz = FormatBytesLabel(primaryRebuilt.FileSizeBytes);
        string splitNote = rebuiltParts.Count > 1
            ? $"（因超限已安全切分為 {rebuiltParts.Count} 個補卷檔案）"
            : string.Empty;
        EmitLog($"✅ [單卷重做完成] 已重新產出 Part {partNumber:D2}（{finalSz}{splitNote}，含 .srt 與完整清單）並立刻刪除重做暫存！輸出檔案：{primaryRebuilt.VideoOutputPath}");
        NotifyStateChanged();
        try { RollingPartFinalized?.Invoke(job, targetPart); } catch { }
        }
        finally
        {
            if (ramStore != null)
            {
                if (flushRamToDiskOnExit && ramStore.SegmentCount > 0)
                {
                    await FlushRemainingRamSegmentsToDiskAsync(job, ramStore, rebuildSegDir, isRebuildMode: true).ConfigureAwait(false);
                }

                long savedByRebuildRam = ramStore.TotalSavedSsdWriteBytes;
                if (savedByRebuildRam > 0)
                {
                    Interlocked.Add(ref _sessionSavedSsdWriteBytes, savedByRebuildRam);
                }
            }
            _activeRamStore = null;
            _activeRawFramePool = null;
        }
    }

    /// <summary>
    /// 零等待管線：在 GPU 編碼期間以低優先權背景順序掃描未合併項目的 GPS 座標並預熱台灣郵政地址快取 (data/geocode_cache.json)，
    /// 讓後續成卷產生 SRT 字幕時直接 100% 命中快取、零網路等待！
    /// </summary>
    private Task StartBackgroundGpsPreGeocoderAsync(BoxJob job, CancellationToken ct)
    {
        TaiwanReverseGeocoderService geocoder = PreGeocodeServiceOverride ?? TaiwanReverseGeocoderService.Default;
        List<(double? Lat, double? Lon, MediaKind Kind, bool IsInsideContainer, string FullPath, string? ResolvedAddr)> snapshot;

        lock (_stateLock)
        {
            snapshot = job.Items
                .Where(i => !i.SegmentCleanedAfterPartMerge && i.Status != SegmentStatus.Failed)
                .OrderBy(i => i.Index)
                .Select(i => (i.GpsLatitude, i.GpsLongitude, i.Kind, i.IsInsideContainer, i.FullPath, i.ResolvedLocationAddress))
                .ToList();
        }

        if (snapshot.Count == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            try
            {
                var pendingBatch = new List<(double Lat, double Lon)>(24);
                var seenGridKeys = new HashSet<string>(StringComparer.Ordinal);

                foreach (var entry in snapshot)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    double lat = 0, lon = 0;
                    bool hasGps = false;

                    if (entry.Lat.HasValue && entry.Lon.HasValue &&
                        TaiwanReverseGeocoderService.IsValidGpsCoordinate(entry.Lat.Value, entry.Lon.Value))
                    {
                        lat = entry.Lat.Value;
                        lon = entry.Lon.Value;
                        hasGps = true;
                    }
                    else if (entry.Kind == MediaKind.Photo &&
                             !entry.IsInsideContainer &&
                             string.IsNullOrWhiteSpace(entry.ResolvedAddr) &&
                             !string.IsNullOrWhiteSpace(entry.FullPath))
                    {
                        hasGps = MediaRichMetadataService.TryQuickReadPhotoGps(entry.FullPath, out lat, out lon);
                    }

                    if (!hasGps)
                        continue;

                    string gridKey = TaiwanReverseGeocoderService.BuildGridCacheKey(lat, lon);
                    if (!seenGridKeys.Add(gridKey))
                        continue;
                    if (geocoder.TryGetCachedAddress(lat, lon, out _))
                        continue;

                    pendingBatch.Add((lat, lon));
                    if (pendingBatch.Count >= 12)
                    {
                        await geocoder.ResolveBatchAsync(pendingBatch, null, ct).ConfigureAwait(false);
                        pendingBatch.Clear();
                    }
                }

                if (pendingBatch.Count > 0 && !ct.IsCancellationRequested)
                {
                    await geocoder.ResolveBatchAsync(pendingBatch, null, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常結束或暫停取消
            }
            catch
            {
                // 背景預查詢任何異常皆靜默略過，絕不影響轉碼主流程
            }
        }, CancellationToken.None);
    }

    private RamSegmentStore? CreateRamSegmentStoreForJob(long totalRamBytes)
    {
        if (TestRamStoreCustomBudgetBytes.HasValue && TestRamStoreCustomBudgetBytes.Value > 0)
        {
            return RamSegmentStore.CreateWithCustomBudget(TestRamStoreCustomBudgetBytes.Value, minHeadroomBytes: 512L * 1024L * 1024L);
        }
        return RamSegmentStore.CreateAdaptive(totalRamBytes);
    }

    private async Task SpillOldestRamSegmentsToDiskAsync(
        RamSegmentStore ramStore,
        string targetSegmentDir,
        long targetUsedBytes,
        CancellationToken ct)
    {
        var orderedNames = ramStore.GetOrderedSegmentNamesSnapshot();
        if (orderedNames.Count == 0)
            return;

        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(targetSegmentDir));
        int spilledCount = 0;
        long spilledBytes = 0;

        foreach (string segName in orderedNames)
        {
            ramStore.InvalidateSystemMemoryCache();
            if (ramStore.UsedBytes <= targetUsedBytes && !ramStore.IsHighWatermarkReached)
                break;

            if (!ramStore.TryLeaseSegment(segName, out RamBlobLease? lease) || lease == null)
                continue;

            long segLength;
            string destPath = Path.Combine(targetSegmentDir, segName);
            string tmpPath = Path.Combine(targetSegmentDir, $".spill_{Guid.NewGuid().ToString("N")[..8]}_{segName}");
            bool wroteFile = false;

            try
            {
                using (lease)
                {
                    segLength = lease.Blob.Length;
                    var cacheVol = PortableEnvironment.GetVolumeSpaceInfo(targetSegmentDir);
                    if (cacheVol.IsValid && cacheVol.AvailableFreeBytes < CriticalLowDiskBytes + segLength)
                        break;

                    await lease.Blob.WriteToFileAsync(tmpPath, ct).ConfigureAwait(false);
                    File.Move(
                        PortableEnvironment.ToExtendedSyntaxPath(tmpPath),
                        PortableEnvironment.ToExtendedSyntaxPath(destPath),
                        overwrite: true);
                    wroteFile = true;
                }

                // 必須先離開 using (lease) 釋放參考計數，再呼叫 RemoveSegment 觸發 VirtualFree 即時歸還 OS 實體與 Commit 記憶體！
                if (wroteFile)
                {
                    ramStore.RemoveSegment(segName);
                    ramStore.RecordSpilledBytes(segLength, markSpillPressure: false);
                    spilledCount++;
                    spilledBytes += segLength;
                }
            }
            catch
            {
                SegmentTranscoderService.SafeDeleteFile(tmpPath);
                throw;
            }
        }

        if (spilledCount > 0)
        {
            ramStore.ClearSpillPressureFlag();
            ramStore.NotifyBulkMemoryFreed();
            EmitLog($"💾 [RAM 滿載順序落盤] 已將 {spilledCount} 筆最舊已完成切片（{FormatBytesLabel(spilledBytes)}）順序寫入暫存區並立即 VirtualFree 歸還系統記憶體，確保零 Swap 順暢運行。");
            NotifyStateChanged();
        }
    }

    private async Task FlushRemainingRamSegmentsToDiskAsync(
        BoxJob job,
        RamSegmentStore ramStore,
        string targetSegmentDir,
        bool isRebuildMode)
    {
        var remainingNames = ramStore.GetOrderedSegmentNamesSnapshot();
        if (remainingNames.Count == 0)
            return;

        EmitLog($"💾 [暫停安全落盤] 正在將記憶體中尚未成卷的 {remainingNames.Count} 筆已完成切片順序寫入磁碟檢查點（確保續傳零重轉）...");
        lock (_stateLock)
        {
            job.StatusDetail = $"正在將記憶體中的 {remainingNames.Count} 筆已完成切片安全寫入磁碟檢查點...";
        }
        NotifyStateChanged();

        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(targetSegmentDir));
        int flushedCount = 0;
        long flushedBytes = 0;
        var unflushedSegNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string segName in remainingNames)
        {
            if (!ramStore.TryLeaseSegment(segName, out RamBlobLease? lease) || lease == null)
                continue;

            long segLength = 0;
            bool diskInsufficient = false;
            bool wroteFile = false;
            string destPath = Path.Combine(targetSegmentDir, segName);
            string tmpPath = Path.Combine(targetSegmentDir, $".flush_{Guid.NewGuid().ToString("N")[..8]}_{segName}");

            try
            {
                using (lease)
                {
                    segLength = lease.Blob.Length;
                    var cacheVol = PortableEnvironment.GetVolumeSpaceInfo(targetSegmentDir);
                    if (cacheVol.IsValid && cacheVol.AvailableFreeBytes < CriticalLowDiskBytes + segLength)
                    {
                        diskInsufficient = true;
                    }
                    else
                    {
                        await lease.Blob.WriteToFileAsync(tmpPath, CancellationToken.None).ConfigureAwait(false);
                        File.Move(
                            PortableEnvironment.ToExtendedSyntaxPath(tmpPath),
                            PortableEnvironment.ToExtendedSyntaxPath(destPath),
                            overwrite: true);
                        wroteFile = true;
                    }
                }

                if (diskInsufficient)
                {
                    unflushedSegNames.Add(segName);
                    continue;
                }

                if (wroteFile)
                {
                    ramStore.RemoveSegment(segName);
                    flushedCount++;
                    flushedBytes += segLength;
                }
            }
            catch
            {
                SegmentTranscoderService.SafeDeleteFile(tmpPath);
                unflushedSegNames.Add(segName);
            }
        }

        if (!isRebuildMode && unflushedSegNames.Count > 0)
        {
            lock (_stateLock)
            {
                foreach (MediaItem item in job.Items)
                {
                    if (item.Status == SegmentStatus.Completed &&
                        !item.SegmentCleanedAfterPartMerge &&
                        unflushedSegNames.Contains(item.SegmentFileName))
                    {
                        item.Status = SegmentStatus.Pending;
                    }
                }
                RecalculateJobCounters(job);
            }
        }

        if (flushedCount > 0)
        {
            EmitLog($"💾 [暫停安全落盤完成] 已保存 {flushedCount} 筆切片（{FormatBytesLabel(flushedBytes)}）至磁碟檢查點{(unflushedSegNames.Count > 0 ? $"（另有 {unflushedSegNames.Count} 筆因磁碟空間不足已退回待處理）" : string.Empty)}！");
        }
    }

    private static string FormatBytesLabel(long bytes) =>
        bytes >= 1_000_000_000L
            ? $"{bytes / 1_000_000_000.0:F2} GB"
            : $"{bytes / 1_000_000.0:F1} MB";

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

            // 若其他並行執行緒尚有大型影片正在轉碼中，於尾端附註提示，避免畫面看似停留在某張照片！
            string activeVideoHint = string.Empty;
            if (!lastFileName.StartsWith("🎬", StringComparison.Ordinal))
            {
                MediaItem? runningVid = job.Items.FirstOrDefault(i => i.Status == SegmentStatus.Processing && i.Kind == MediaKind.Video && !i.IsAnimatedImage);
                if (runningVid != null)
                {
                    activeVideoHint = $" ｜ 🎬 並行影片：{runningVid.FileName}";
                }
            }

            job.StatusDetail =
                $"[{encoder.FfmpegEncoderName} · {preset.TargetBitrateMbps}Mbps] 已處理 {job.CompletedItems}/{job.TotalItems} ({job.ProgressPercent:F1}%) ｜ 預估剩餘 {etaText} ｜ 目前：{lastFileName}{activeVideoHint}";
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
                foreach (FileInfo f in di.EnumerateFiles(".spill_*"))
                {
                    try { f.Delete(); } catch { }
                }
                foreach (FileInfo f in di.EnumerateFiles(".flush_*"))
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
                                                 job.Items.Any(i => pr.ContainsItemIndex(i.Index) && i.SegmentCleanedAfterPartMerge);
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
                        if (pr.ContainsItemIndex(idx))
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
                .Where(p => job.Items.Any(i => p.ContainsItemIndex(i.Index) && i.SegmentCleanedAfterPartMerge))
                .ToList();
            int nextStartIdx = deliveredParts.Count > 0 ? deliveredParts.Max(p => p.LastItemIndex) + 1 : 0;

            int count = 0;
            long bytes = 0;
            for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
            {
                MediaItem cur = job.Items[idx];
                if (cur.Status == SegmentStatus.Failed)
                    continue;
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
    /// 在任務暫停期間，將目前已連續轉碼完成的暫存切片（自動跳過已略過的損毀檔）逐卷無損合併為完整 Part（含 .srt 字幕、YouTube 說明導航與完整清單），
    /// 每合併完 1 卷即刻寫入檢查點鎖定進度並立刻刪除該卷暫存切片釋放空間（即使累積數 TB 也能逐卷零膨脹釋放！），
    /// 讓使用者可馬上上傳雲端並刪檔騰出空間後點「繼續」。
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
            bool pauseAfterSinglePart;

            lock (_stateLock)
            {
                job = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (job == null)
                    return (false, "找不到指定的任務。", []);
                if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                    return (false, "請先點擊「⏸ 暫停」後，再手動提前封裝目前已轉好的切片。", []);

                preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
                pauseAfterSinglePart = job.PauseAfterEachPart;
            }

            string jobSegmentDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job);
            var (effectiveMaxPartDur, effectiveMaxPartBytes) = PartSplitterAndChapterService.ComputeEffectivePartLimits(job);

            lock (_stateLock)
            {
                VerifyExistingSegmentsOnDisk(job, preset, jobSegmentDir);
                RecalculateJobCounters(job);
            }

            var allCreatedParts = new List<PartResult>();
            int totalConsumedSegments = 0;
            long totalReclaimedBytes = 0;
            bool stoppedEarlyByLowDisk = false;

            while (!ct.IsCancellationRequested)
            {
                List<MediaItem> partBucket = [];
                int nextPartNo = 1;
                bool hasAnySubfolders = false;
                string? collisionTag = null;
                HashSet<string>? sourcePathsSet = null;
                HashSet<string>? ownPreviousPaths = null;
                bool hitDiskCapThisPart = false;

                var outVolNow = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
                long mergeSafetyReserveBytes = CriticalLowDiskBytes + 1024L * 1024L * 1024L;
                long maxDiskMergeableBytes = outVolNow.IsValid && outVolNow.AvailableFreeBytes > mergeSafetyReserveBytes
                    ? (long)((outVolNow.AvailableFreeBytes - mergeSafetyReserveBytes) / 1.05)
                    : effectiveMaxPartBytes;

                lock (_stateLock)
                {
                    var deliveredParts = job.Parts
                        .Where(p => job.Items.Any(i => p.ContainsItemIndex(i.Index) && i.SegmentCleanedAfterPartMerge))
                        .ToList();
                    int nextStartIdx = deliveredParts.Count > 0 ? deliveredParts.Max(p => p.LastItemIndex) + 1 : 0;

                    double curDur = 0.0;
                    long curBytes = 0L;
                    for (int idx = nextStartIdx; idx < job.Items.Count; idx++)
                    {
                        MediaItem cur = job.Items[idx];
                        if (cur.Status == SegmentStatus.Failed)
                            continue;
                        if (cur.Status != SegmentStatus.Completed)
                            break;
                        if (cur.SegmentCleanedAfterPartMerge)
                            continue;

                        double itemDur = Math.Max(0.05, cur.EncodedDurationSeconds) + 0.005;
                        long itemBytes = Math.Max(512L, cur.EncodedSizeBytes);
                        long projectedBytes = PartSplitterAndChapterService.ProjectPartBytes(curBytes, itemBytes);

                        // 逐卷切分：每輪只封裝 1 卷並立即刪除該卷切片暫存，徹底杜絕多 TB 堆積一次合併撐爆硬碟！
                        if (partBucket.Count > 0 &&
                            (curDur + itemDur > effectiveMaxPartDur || projectedBytes > effectiveMaxPartBytes))
                        {
                            break;
                        }

                        if (partBucket.Count > 0 &&
                            outVolNow.IsValid &&
                            maxDiskMergeableBytes < effectiveMaxPartBytes &&
                            curBytes >= 32L * 1024L * 1024L &&
                            (curBytes + itemBytes) > maxDiskMergeableBytes)
                        {
                            hitDiskCapThisPart = true;
                            break;
                        }

                        partBucket.Add(cur);
                        curDur += itemDur;
                        curBytes += itemBytes;
                    }

                    if (partBucket.Count == 0)
                        break;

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

                if (partBucket.Count == 0)
                    break;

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

                List<PartResult> producedParts;
                try
                {
                    producedParts = await _partAssembler.AssembleRollingPartBucketAsync(
                        job, preset, jobSegmentDir, partBucket, nextPartNo, collisionTag,
                        hasAnySubfolders, progress, ct).ConfigureAwait(false);
                }
                catch (LowDiskAutoPauseException) when (allCreatedParts.Count > 0)
                {
                    stoppedEarlyByLowDisk = true;
                    break;
                }

                if (producedParts.Count == 0)
                    break;

                lock (_stateLock)
                {
                    foreach (PartResult pp in producedParts)
                        pp.IsFinalizedAndDelivered = true;
                    job.Parts.AddRange(producedParts);
                    foreach (MediaItem consumed in partBucket)
                        consumed.SegmentCleanedAfterPartMerge = true;

                    RecalculateJobCounters(job);
                }

                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);

                long partReclaimedBytes = 0;
                foreach (MediaItem consumed in partBucket)
                {
                    string segPath = Path.Combine(jobSegmentDir, consumed.SegmentFileName);
                    try
                    {
                        string extSeg = PortableEnvironment.ToExtendedSyntaxPath(segPath);
                        if (File.Exists(extSeg))
                            partReclaimedBytes += new FileInfo(extSeg).Length;
                    }
                    catch { }
                    SegmentTranscoderService.SafeDeleteFile(segPath);
                }

                allCreatedParts.AddRange(producedParts);
                totalConsumedSegments += partBucket.Count;
                totalReclaimedBytes += partReclaimedBytes;

                string partFreedLabel = partReclaimedBytes >= 1_000_000_000L
                    ? $"{partReclaimedBytes / 1_000_000_000.0:F2} GB"
                    : $"{partReclaimedBytes / 1_000_000.0:F1} MB";
                string partNosNow = string.Join(", ", producedParts.Select(p => $"Part {p.PartNumber:D2}"));
                EmitLog($"⚡ [手動逐卷釋放] 已封裝 {partNosNow} 並立即清除 {partBucket.Count} 個暫存切片（釋放 {partFreedLabel}）！");
                NotifyStateChanged();

                foreach (PartResult pp in producedParts)
                {
                    try { RollingPartFinalized?.Invoke(job, pp); } catch { }
                }

                if (pauseAfterSinglePart || hitDiskCapThisPart)
                {
                    stoppedEarlyByLowDisk = hitDiskCapThisPart;
                    break;
                }
            }

            if (allCreatedParts.Count == 0)
                return (false, "目前沒有可提前封裝的連續已完成切片。", []);

            bool allItemsNowDelivered;
            int failedCountNow;
            lock (_stateLock)
            {
                RecalculateJobCounters(job);
                failedCountNow = job.FailedItems;
                allItemsNowDelivered = job.CompletedItems > 0 &&
                                       job.Items.All(i => i.Status == SegmentStatus.Failed ||
                                                          (i.Status == SegmentStatus.Completed && i.SegmentCleanedAfterPartMerge));
            }

            if (allItemsNowDelivered)
            {
                // 若剛才手動封裝的正好是最後一批項目，自動完成總集數同步並結案！
                var progress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
                {
                    lock (_stateLock) { job.StatusDetail = p.Message; }
                    NotifyStateChanged();
                });
                var harmonized = await _partAssembler.AssembleAllPartsAsync(job, preset, jobSegmentDir, progress, ct).ConfigureAwait(false);
                if (job.CleanCacheOnComplete && (failedCountNow == 0 || harmonized.Count > 1))
                    DeleteJobCacheDirectories(job);

                lock (_stateLock)
                {
                    job.Parts = harmonized;
                    job.Status = JobStatus.Completed;
                    job.CompletedAt = DateTime.Now;
                    job.StatusDetail = $"已完成！共輸出 {job.Parts.Count} 個箱子影片、.srt 字幕備註與完整時間軸清單" +
                                       (job.FailedItems > 0 ? $"（略過 {job.FailedItems} 個損毀檔，可按重試補轉）" : string.Empty);
                }
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                NotifyStateChanged();
                try { JobCompleted?.Invoke(job); } catch { }
            }
            else
            {
                string freedLabel = totalReclaimedBytes >= 1_000_000_000L
                    ? $"{totalReclaimedBytes / 1_000_000_000.0:F2} GB"
                    : $"{totalReclaimedBytes / 1_000_000.0:F1} MB";
                string partNames = allCreatedParts.Count <= 3
                    ? string.Join(", ", allCreatedParts.Select(p => $"Part {p.PartNumber:D2}"))
                    : $"Part {allCreatedParts[0].PartNumber:D2}～Part {allCreatedParts[^1].PartNumber:D2}（共 {allCreatedParts.Count} 卷）";
                string lowDiskHint = stoppedEarlyByLowDisk ? "（磁碟剩餘空間吃緊已先行停住）" : string.Empty;
                lock (_stateLock)
                {
                    job.Status = JobStatus.Paused;
                    job.StatusDetail = $"已提前封裝 {partNames} 並釋放 {freedLabel} 暫存{lowDiskHint}！上傳雲端並可安全刪除本機成品後點擊「▶ 開始 / 繼續」製作下一卷。";
                }
                await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
                NotifyStateChanged();
            }

            string reclaimedTxt = totalReclaimedBytes >= 1_000_000_000L
                ? $"{totalReclaimedBytes / 1_000_000_000.0:F2} GB"
                : $"{totalReclaimedBytes / 1_000_000.0:F1} MB";
            string createdLabels = allCreatedParts.Count <= 4
                ? string.Join(", ", allCreatedParts.Select(p => $"Part {p.PartNumber:D2}"))
                : $"Part {allCreatedParts[0].PartNumber:D2}～Part {allCreatedParts[^1].PartNumber:D2}（共 {allCreatedParts.Count} 卷）";
            string msg = $"已立即將 {totalConsumedSegments} 筆已完成切片逐卷無損封裝為 {createdLabels}（含 .srt 與完整清單），並立刻刪除暫存釋放 {reclaimedTxt} 空間！";
            EmitLog($"📦 [手動提前成卷] {msg}");
            return (true, msg, allCreatedParts);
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
                    if (part.ContainsItemIndex(item.Index) && item.Status == SegmentStatus.Completed)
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

    /// <summary>
    /// 請求單獨重做指定分卷 Part（例如已刪除本機影片後才發現 YouTube 處理失敗）：
    /// 驗證該 Part 所有原始來源檔案皆存在後，啟動獨立重做流程（僅重轉該卷項目，支援暫停續傳與大記憶體加速，絕不影響其他分卷與主任務進度）。
    /// </summary>
    public async Task<(bool Success, string Message)> RequestRebuildSpecificPartAsync(
        string jobId,
        int partNumber,
        CancellationToken ct = default)
    {
        await _controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task? draining = GetDrainingWorkerTask();
            if (draining != null)
            {
                try { await draining.ConfigureAwait(false); } catch { }
            }

            BoxJob? job;
            PartResult? targetPart;
            List<MediaItem> partItems;

            lock (_stateLock)
            {
                job = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (job == null)
                    return (false, "找不到指定的任務。");
                if (job.Status is JobStatus.Scanning or JobStatus.Processing or JobStatus.Merging)
                    return (false, "請先點擊「⏸ 暫停」後，再指定重做單一 Part。");

                targetPart = job.Parts.FirstOrDefault(p => p.PartNumber == partNumber);
                if (targetPart == null)
                    return (false, $"找不到分卷 Part {partNumber:D2}。");
                if (targetPart.YouTubeUploadStatus == YouTubeUploadStatus.Uploading)
                    return (false, $"Part {partNumber:D2} 正在上傳 YouTube 中，請先暫停上傳再重做。");

                partItems = job.Items
                    .Where(i => targetPart.ContainsItemIndex(i.Index) && i.Status == SegmentStatus.Completed)
                    .OrderBy(i => i.Index)
                    .ToList();
                if (partItems.Count == 0)
                    return (false, $"Part {partNumber:D2} 沒有可重做的來源媒體項目。");
            }

            // 鎖外執行外接硬碟重定位並核對所有原始來源檔是否健在
            var relocatedPaths = ComputeRelocatedJobPathsOffLock(job);
            string oldDriveChar = relocatedPaths.OldSource.Length >= 3 && relocatedPaths.OldSource[1] == ':'
                ? relocatedPaths.OldSource[..2] : string.Empty;
            string newDrivePrefix = relocatedPaths.NewSource.Length >= 3 && relocatedPaths.NewSource[1] == ':'
                ? relocatedPaths.NewSource[..2] : string.Empty;

            int missingCount = 0;
            string firstMissing = string.Empty;
            foreach (MediaItem item in partItems)
            {
                string physSrc = item.IsInsideContainer ? item.ContainerSourcePath : item.FullPath;
                if (!string.IsNullOrEmpty(oldDriveChar) && !string.IsNullOrEmpty(newDrivePrefix) &&
                    !string.Equals(oldDriveChar, newDrivePrefix, StringComparison.OrdinalIgnoreCase) &&
                    physSrc.StartsWith(oldDriveChar, StringComparison.OrdinalIgnoreCase))
                {
                    physSrc = newDrivePrefix + physSrc[2..];
                }

                if (!File.Exists(PortableEnvironment.ToExtendedSyntaxPath(physSrc)))
                {
                    missingCount++;
                    if (string.IsNullOrEmpty(firstMissing))
                        firstMissing = item.FileName;
                }
            }

            if (missingCount > 0)
            {
                return (false, $"無法重做 Part {partNumber:D2}：找不到 {missingCount} 個原始來源檔案（例如：{firstMissing}）。請確認原始照片／影片所在的資料夾或硬碟仍在線。");
            }

            lock (_stateLock)
            {
                ApplyRelocatedJobPathsUnderLock(job, relocatedPaths);
                job.RebuildingPartNumber = partNumber;
                job.LastError = null;
                job.Status = JobStatus.Pending;
                job.StatusDetail = $"排隊單獨重做 Part {partNumber:D2}（共 {partItems.Count} 個項目，不影響其他分卷）...";
            }

            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
            StartOrResumeQueueUnderControlGate(resumePausedJobs: false);

            string msg = $"已開始單獨重做 Part {partNumber:D2}（共 {partItems.Count} 個項目）！期間支援隨時暫停續傳，完成後將自動清理暫存並停住供您重新上傳（絕不影響其他分卷）。";
            EmitLog($"🔄 [單卷重做] {msg}");
            return (true, msg);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>
    /// 免重轉影片，立即針對任一已成卷 Part 重新補讀完整 EXIF／GPS 並查詢台灣標準格式地址，升級該卷之 .srt 字幕、完整時間軸 TXT/CSV 與 YouTube 說明（即使本機主影片已上傳刪除亦可用！）
    /// </summary>
    public async Task<(bool Success, string Message, PartSplitterAndChapterService.SidecarWriteOutcome? Outcome)> RegeneratePartSidecarsWithFullMetadataAsync(
        string jobId,
        int partNumber,
        CancellationToken ct = default,
        TaiwanReverseGeocoderService? geocoderOverride = null)
    {
        BoxJob? job;
        PartResult? targetPart;
        List<MediaItem> partItems;
        bool hasAnySubfolders;

        lock (_stateLock)
        {
            job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job == null)
                return (false, "找不到指定的任務。", null);

            targetPart = job.Parts.FirstOrDefault(p => p.PartNumber == partNumber);
            if (targetPart == null)
                return (false, $"找不到分卷 Part {partNumber:D2}。", null);

            partItems = job.Items
                .Where(i => targetPart.ContainsItemIndex(i.Index) && i.Status == SegmentStatus.Completed)
                .OrderBy(i => i.Index)
                .ToList();
            if (partItems.Count == 0)
                return (false, $"Part {partNumber:D2} 沒有可產生字幕的已完成媒體項目。", null);

            hasAnySubfolders = job.Items.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
        }

        // 先在鎖外重定位外接硬碟路徑，避免鎖定 UI 執行緒
        var relocated = ComputeRelocatedJobPathsOffLock(job);
        lock (_stateLock)
        {
            ApplyRelocatedJobPathsUnderLock(job, relocated);
        }

        EmitLog($"✨ [SRT 詳細資訊升級] 開始針對 Part {partNumber:D2}（共 {partItems.Count} 個項目）補讀完整 EXIF 與查詢台灣格式 GPS 地址...");
        var progress = new Progress<(int CurrentPart, int TotalParts, string Message)>(p =>
        {
            EmitLog($"✨ [SRT 升級 Part {partNumber:D2}] {p.Message}");
        });

        try
        {
            var outcome = await _partAssembler.RegeneratePartSidecarsAsync(
                job, targetPart, partItems, hasAnySubfolders, progress, ct, geocoderOverride).ConfigureAwait(false);

            lock (_stateLock)
            {
                targetPart.DescriptionOutputPath = outcome.DescPath;
                targetPart.SrtSubtitlePath = outcome.SrtPath;
                targetPart.FullTimelineTxtPath = outcome.TxtPath;
                targetPart.FullTimelineCsvPath = outcome.CsvPath;
                targetPart.YouTubeDescription = outcome.YouTubeDescription;
            }

            await SaveQueueStateAsync(throttled: false).ConfigureAwait(false);
            NotifyStateChanged();

            string msg = $"已完成 Part {partNumber:D2} 完整典藏版 SRT 字幕與時間軸清單升級！共解析 {outcome.EnrichedItemCount} 筆完整 EXIF／媒體標籤、偵測 {outcome.GpsItemCount} 筆 GPS 座標並轉換 {outcome.ResolvedTaiwanAddressCount} 筆台灣格式地址。\n字幕檔：{outcome.SrtPath}";
            EmitLog($"✅ [SRT 詳細資訊升級完成] {msg.Replace("\n", " ")}");
            return (true, msg, outcome);
        }
        catch (Exception ex)
        {
            EmitLog($"[警告] 升級 Part {partNumber:D2} 詳細 SRT 失敗：{ex.Message}");
            return (false, $"升級 Part {partNumber:D2} 詳細 SRT 失敗：{ex.Message}", null);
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
