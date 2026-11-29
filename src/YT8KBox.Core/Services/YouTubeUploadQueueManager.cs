using System.Collections.Concurrent;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 多執行緒併發 YouTube API 極速上傳佇列管理服務：
/// 1. 支援 1～3 支影片同時透過 HTTP/2 大區塊（64/128 MB）並行串流上傳，完整吃滿高速光纖上傳頻寬。
/// 2. 獨立於本機影片轉碼佇列運作，支援「箱子封裝完成自動一鍵上傳」與隨時暫停／跨開機真‧斷點續傳（308 Resume Incomplete）。
/// 3. 上傳期間自動啟用 SystemSleepGuard 防止 Windows 休眠中斷長傳，並透過 JobQueueManager 原子持久化續傳 Session URI。
/// </summary>
public sealed class YouTubeUploadQueueManager : IDisposable
{
    private sealed record UploadTicket(BoxJob Job, PartResult Part);

    private readonly JobQueueManager _jobQueueManager;
    private readonly YouTubeUploadService _uploadService;
    private readonly Lock _queueLock = new();
    private readonly Queue<UploadTicket> _pendingQueue = new();
    private readonly HashSet<string> _queuedOrActiveKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, YouTubeUploadProgress> _activeProgress = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _uploadCts;
    private Task? _runnerTask;
    private int _activeWorkerCount;

    public YouTubeUploadService Service => _uploadService;

    public bool IsUploading
    {
        get
        {
            lock (_queueLock)
                return _runnerTask is { IsCompleted: false } || _activeWorkerCount > 0 || _pendingQueue.Count > 0;
        }
    }

    public double OverallProgressPercent { get; private set; }
    public string LiveStatusSummary { get; private set; } = "尚未啟動 YouTube 上傳";

    public event Action? UploadStateChanged;
    public event Action<string>? LogEmitted;

    public YouTubeUploadQueueManager(JobQueueManager jobQueueManager, YouTubeUploadService? uploadService = null)
    {
        _jobQueueManager = jobQueueManager;
        _uploadService = uploadService ?? new YouTubeUploadService();
        _jobQueueManager.JobCompleted += OnBoxJobCompleted;
        _jobQueueManager.RollingPartFinalized += OnRollingPartFinalized;
    }

    private void OnRollingPartFinalized(BoxJob job, PartResult part)
    {
        if (!_jobQueueManager.Settings.AutoUploadToYouTubeAfterMerge)
            return;

        if (!_uploadService.IsAuthenticated)
            return;

        var (ok, _) = EnqueuePartUpload(job, part);
        if (ok)
        {
            EmitLog($"🚀 [YouTube 邊做邊傳] {part.DisplayLabel} 已封裝並釋放暫存，立即排入極速上傳佇列！");
        }
    }

    private void OnBoxJobCompleted(BoxJob job)
    {
        if (!_jobQueueManager.Settings.AutoUploadToYouTubeAfterMerge)
            return;

        if (!_uploadService.IsAuthenticated)
        {
            EmitLog($"[YouTube 自動上傳] 任務「{job.Title}」已封裝完成，但尚未登入綁定 YouTube 帳號，略過自動上傳。");
            return;
        }

        int added = EnqueueJobAllParts(job);
        if (added > 0)
        {
            EmitLog($"🚀 [YouTube 自動上傳] 任務「{job.Title}」封裝完畢，已自動排入 {added} 卷影片極速上傳（隱私：{YouTubeUploadService.FormatPrivacyLabel(_jobQueueManager.Settings.YouTubePrivacyStatus)}）！");
        }
    }

    public (bool Enqueued, string Message) EnqueuePartUpload(BoxJob job, PartResult part)
    {
        if (!_uploadService.IsAuthenticated)
            return (false, "尚未登入綁定 Google／YouTube 帳號，請先匯入 client_secret.json 並點擊「登入綁定 YouTube」。");

        if (string.IsNullOrWhiteSpace(part.VideoOutputPath) ||
            !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(part.VideoOutputPath)))
        {
            return (false, $"找不到影片檔案：{part.VideoOutputPath}");
        }

        string key = MakeTicketKey(job.JobId, part.PartNumber);
        bool added = false;

        lock (_queueLock)
        {
            if (!_queuedOrActiveKeys.Contains(key))
            {
                _queuedOrActiveKeys.Add(key);
                _pendingQueue.Enqueue(new UploadTicket(job, part));
                added = true;
            }
        }

        if (!added)
            return (false, $"{part.DisplayLabel} 已在 YouTube 上傳排程或上傳中。");

        _jobQueueManager.MutateStateUnderLock(() =>
        {
            if (part.YouTubeUploadStatus != YouTubeUploadStatus.Completed)
            {
                part.YouTubeUploadStatus = YouTubeUploadStatus.Queued;
                part.YouTubeUploadError = null;
            }
        });
        _ = _jobQueueManager.PersistStateNowAsync(throttled: true);
        _jobQueueManager.NotifyExternalStateChanged();

        EnsureRunnerStarted();
        NotifyUploadChanged();
        return (true, $"已加入 YouTube 極速上傳排程：{part.DisplayLabel}");
    }

    public int EnqueueJobAllParts(BoxJob job)
    {
        if (!_uploadService.IsAuthenticated)
            return 0;

        int added = 0;
        List<PartResult> partsSnapshot = [];
        _jobQueueManager.MutateStateUnderLock(() => partsSnapshot = [.. job.Parts]);

        foreach (PartResult part in partsSnapshot)
        {
            if (part.YouTubeUploadStatus == YouTubeUploadStatus.Completed)
                continue;
            if (string.IsNullOrWhiteSpace(part.VideoOutputPath) ||
                !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(part.VideoOutputPath)))
                continue;

            var (ok, _) = EnqueuePartUpload(job, part);
            if (ok) added++;
        }

        return added;
    }

    public async Task PauseAllUploadsAsync()
    {
        CancellationTokenSource? ctsToCancel;
        Task? taskToAwait;
        List<UploadTicket> cancelledPending = [];

        lock (_queueLock)
        {
            ctsToCancel = _uploadCts;
            taskToAwait = _runnerTask;
            while (_pendingQueue.Count > 0)
            {
                UploadTicket t = _pendingQueue.Dequeue();
                cancelledPending.Add(t);
                _queuedOrActiveKeys.Remove(MakeTicketKey(t.Job.JobId, t.Part.PartNumber));
            }
        }

        if (cancelledPending.Count > 0)
        {
            _jobQueueManager.MutateStateUnderLock(() =>
            {
                foreach (var t in cancelledPending)
                {
                    if (t.Part.YouTubeUploadStatus == YouTubeUploadStatus.Queued)
                        t.Part.YouTubeUploadStatus = YouTubeUploadStatus.Paused;
                }
            });
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }

        if (taskToAwait != null)
        {
            try { await taskToAwait.ConfigureAwait(false); } catch { }
        }

        _activeProgress.Clear();
        LiveStatusSummary = "已暫停 YouTube 上傳（斷點進度已保存，隨時可一鍵接續）";
        await _jobQueueManager.PersistStateNowAsync(throttled: false).ConfigureAwait(false);
        _jobQueueManager.NotifyExternalStateChanged();
        NotifyUploadChanged();
    }

    private void EnsureRunnerStarted()
    {
        lock (_queueLock)
        {
            if (_runnerTask is { IsCompleted: false })
                return;

            _uploadCts?.Dispose();
            _uploadCts = new CancellationTokenSource();
            CancellationToken ct = _uploadCts.Token;
            _runnerTask = Task.Run(() => RunUploadLoopAsync(ct), CancellationToken.None);
        }
    }

    private async Task RunUploadLoopAsync(CancellationToken ct)
    {
        using var sleepGuard = SystemSleepGuard.Acquire();
        var runningTasks = new List<Task>();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int maxConcurrent = Math.Clamp(_jobQueueManager.Settings.YouTubeMaxConcurrentUploads, 1, 3);
                UploadTicket? next = null;

                lock (_queueLock)
                {
                    if (_activeWorkerCount < maxConcurrent && _pendingQueue.Count > 0)
                    {
                        next = _pendingQueue.Dequeue();
                        _activeWorkerCount++;
                    }
                    else if (_activeWorkerCount == 0 && _pendingQueue.Count == 0)
                    {
                        break;
                    }
                }

                if (next != null)
                {
                    UploadTicket ticket = next;
                    Task worker = Task.Run(() => ProcessSingleTicketAsync(ticket, ct), CancellationToken.None);
                    runningTasks.Add(worker);
                    continue;
                }

                runningTasks.RemoveAll(t => t.IsCompleted);
                if (runningTasks.Count > 0)
                {
                    await Task.WhenAny(runningTasks).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }

            if (runningTasks.Count > 0)
            {
                await Task.WhenAll(runningTasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (runningTasks.Count > 0)
            {
                try { await Task.WhenAll(runningTasks).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            _activeProgress.Clear();
            RecomputeAggregateSummary();
            NotifyUploadChanged();
        }
    }

    private async Task ProcessSingleTicketAsync(UploadTicket ticket, CancellationToken ct)
    {
        string key = MakeTicketKey(ticket.Job.JobId, ticket.Part.PartNumber);
        string privacy = YouTubeUploadService.NormalizePrivacyStatus(_jobQueueManager.Settings.YouTubePrivacyStatus);
        int chunkMb = Math.Clamp(_jobQueueManager.Settings.YouTubeUploadChunkMb, 16, 128);
        bool uploadSrt = _jobQueueManager.Settings.YouTubeUploadSrtCaption;

        try
        {
            _jobQueueManager.MutateStateUnderLock(() =>
            {
                ticket.Part.YouTubeUploadStatus = YouTubeUploadStatus.Uploading;
                ticket.Part.YouTubePrivacyStatus = privacy;
                ticket.Part.YouTubeUploadError = null;
            });
            _jobQueueManager.NotifyExternalStateChanged();
            NotifyUploadChanged();

            var progress = new Progress<YouTubeUploadProgress>(p =>
            {
                _activeProgress[key] = p;
                _jobQueueManager.MutateStateUnderLock(() =>
                {
                    ticket.Part.YouTubeUploadedBytes = p.UploadedBytes;
                });
                RecomputeAggregateSummary();
                NotifyUploadChanged();
            });

            YouTubeUploadOutcome outcome = await _uploadService.UploadPartAsync(
                job: ticket.Job,
                part: ticket.Part,
                privacyStatus: privacy,
                chunkSizeMb: chunkMb,
                uploadSrtCaption: uploadSrt,
                onSessionStateUpdated: (sessionUri, uploadedBytes) =>
                {
                    _jobQueueManager.MutateStateUnderLock(() =>
                    {
                        ticket.Part.YouTubeUploadSessionUri = sessionUri;
                        ticket.Part.YouTubeUploadedBytes = uploadedBytes;
                    });
                    _ = _jobQueueManager.PersistStateNowAsync(throttled: true);
                    _jobQueueManager.NotifyExternalStateChanged();
                },
                progress: progress,
                logCallback: EmitLog,
                ct: ct).ConfigureAwait(false);

            _jobQueueManager.MutateStateUnderLock(() =>
            {
                ticket.Part.YouTubeUploadStatus = YouTubeUploadStatus.Completed;
                ticket.Part.YouTubeUploadSessionUri = string.Empty;
                ticket.Part.YouTubeUploadedBytes = ticket.Part.FileSizeBytes;
                ticket.Part.YouTubeVideoId = outcome.VideoId;
                ticket.Part.YouTubeVideoUrl = outcome.VideoUrl;
                ticket.Part.YouTubePrivacyStatus = privacy;
                ticket.Part.YouTubeCaptionUploaded = outcome.CaptionUploaded;
                ticket.Part.YouTubeUploadError = outcome.CaptionWarning;
                ticket.Part.YouTubeUploadedAt = DateTime.Now;
            });

            await _jobQueueManager.PersistStateNowAsync(throttled: false).ConfigureAwait(false);
            EmitLog($"✅ [YouTube 上傳完成] 「{ticket.Job.Title}」{ticket.Part.DisplayLabel} -> {outcome.VideoUrl}（隱私：{YouTubeUploadService.FormatPrivacyLabel(privacy)}{(outcome.CaptionUploaded ? "，已自動掛載 SRT CC 字幕" : string.Empty)}）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _jobQueueManager.MutateStateUnderLock(() =>
            {
                if (ticket.Part.YouTubeUploadStatus == YouTubeUploadStatus.Uploading)
                    ticket.Part.YouTubeUploadStatus = YouTubeUploadStatus.Paused;
            });
            await _jobQueueManager.PersistStateNowAsync(throttled: false).ConfigureAwait(false);
            EmitLog($"⏸ [YouTube 上傳已暫停] 「{ticket.Job.Title}」{ticket.Part.DisplayLabel} 斷點已保留，下次可繼續。");
        }
        catch (Exception ex)
        {
            _jobQueueManager.MutateStateUnderLock(() =>
            {
                ticket.Part.YouTubeUploadStatus = YouTubeUploadStatus.Failed;
                ticket.Part.YouTubeUploadError = ex.Message;
            });
            await _jobQueueManager.PersistStateNowAsync(throttled: false).ConfigureAwait(false);
            EmitLog($"❌ [YouTube 上傳失敗] 「{ticket.Job.Title}」{ticket.Part.DisplayLabel}：{ex.Message}");
        }
        finally
        {
            _activeProgress.TryRemove(key, out _);
            lock (_queueLock)
            {
                _queuedOrActiveKeys.Remove(key);
                _activeWorkerCount = Math.Max(0, _activeWorkerCount - 1);
            }
            RecomputeAggregateSummary();
            _jobQueueManager.NotifyExternalStateChanged();
            NotifyUploadChanged();
        }
    }

    private void RecomputeAggregateSummary()
    {
        var snap = _activeProgress.Values.ToList();
        if (snap.Count == 0)
        {
            OverallProgressPercent = 0;
            LiveStatusSummary = _uploadService.IsAuthenticated
                ? "待命中（選取已完成的箱子即可一鍵極速上傳，或勾選自動上傳）"
                : "請先匯入 Google OAuth 金鑰並登入綁定 YouTube 帳號";
            return;
        }

        long sumUploaded = snap.Sum(x => x.UploadedBytes);
        long sumTotal = Math.Max(1L, snap.Sum(x => x.TotalBytes));
        double totalSpeedBps = snap.Sum(x => x.BytesPerSecond);
        double pct = Math.Clamp(sumUploaded * 100.0 / sumTotal, 0, 100);
        OverallProgressPercent = pct;

        double mbPerSec = totalSpeedBps / (1024.0 * 1024.0);
        double mbps = totalSpeedBps * 8.0 / 1_000_000.0;
        string etaStr = totalSpeedBps > 1024
            ? FormatShortEta(TimeSpan.FromSeconds(Math.Max(0, (sumTotal - sumUploaded) / totalSpeedBps)))
            : "計算中";

        string doneStr = sumTotal >= 1_000_000_000L
            ? $"{sumUploaded / 1_000_000_000.0:F2} / {sumTotal / 1_000_000_000.0:F2} GB"
            : $"{sumUploaded / 1_048_576.0:F1} / {sumTotal / 1_048_576.0:F1} MB";

        LiveStatusSummary = $"同時上傳 {snap.Count} 卷 ｜ {doneStr} ({pct:F1}%) ｜ 速度：{mbPerSec:F1} MB/s ({mbps:F0} Mbps) ｜ 剩餘：{etaStr}";
    }

    private static string FormatShortEta(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}時{ts.Minutes:D2}分";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}分{ts.Seconds:D2}秒";
        return $"{Math.Max(1, ts.Seconds)}秒";
    }

    private static string MakeTicketKey(string jobId, int partNumber) => $"{jobId}::P{partNumber}";

    private void EmitLog(string msg) => LogEmitted?.Invoke(msg);
    private void NotifyUploadChanged() => UploadStateChanged?.Invoke();

    public void Dispose()
    {
        _jobQueueManager.JobCompleted -= OnBoxJobCompleted;
        _jobQueueManager.RollingPartFinalized -= OnRollingPartFinalized;
        try { _uploadCts?.Cancel(); } catch { }
        _uploadCts?.Dispose();
        _uploadService.Dispose();
    }
}
