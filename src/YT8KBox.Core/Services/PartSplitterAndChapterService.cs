using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 自動分 PART 封裝與 YouTube 5000 字內時間導航目錄產生服務：
/// 1. 嚴格對齊 YouTube 十進位 256 GB (256,000,000,000 Bytes) 與 12 小時 (43,200 秒) 硬上限，並內建合併後守門員 (Post-Merge Gatekeeper) 自動二次對半重切保護（含單一巨型項目強制關鍵幀切分）。
/// 2. 單一超大/超時長影片採用 FFmpeg -f segment 單趟無損關鍵幀切分（同時支援目錄含 '%' 跳脫），杜絕邊界重複影格與 VBR 容量溢位。
/// 3. 自動產生嚴格小於 5,000 字元與 5,000 UTF-8 Bytes 的 YouTube 說明欄時間導航目錄：
///    支援線性時長漂移夾限校正、YouTube 章節 >=10 秒自動聚合格規化、少於 3 個子資料夾時自動展開湊滿 3 章、片尾時間戳不越界保護，以及跨任務同名防撞與白名單舊檔清理。
/// </summary>
public sealed class PartSplitterAndChapterService
{
    public const int YouTubeHardLimitChars = 5000;
    private const int SafeMaxDescriptionBudget = 4900;
    private const long CriticalLowDiskBytes = 1536L * 1024L * 1024L;

    private readonly TaiwanReverseGeocoderService _geocoder;

    public PartSplitterAndChapterService(TaiwanReverseGeocoderService? geocoder = null)
    {
        _geocoder = geocoder ?? TaiwanReverseGeocoderService.Default;
    }

    public sealed record PlannedPart(
        int PartNumber,
        List<MediaItem> Items,
        double TotalDurationSeconds,
        long EstimatedSizeBytes);

    /// <summary>
    /// 依據已完成切片的實際大小與秒數規劃 Part 切分清單（嚴格受限於十進位 254 GB 與 11h55m 安全上限）
    /// </summary>
    public List<PlannedPart> PlanParts(
        IReadOnlyList<MediaItem> completedItems,
        double maxPartDurationSeconds,
        long maxPartSizeBytes)
    {
        double effectiveMaxDuration = Math.Clamp(maxPartDurationSeconds, 2.0, BoxJob.SafeHardMaxPartSeconds);
        long effectiveMaxBytes = Math.Clamp(maxPartSizeBytes, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);

        var parts = new List<PlannedPart>();
        var currentBucket = new List<MediaItem>();
        double currentDur = 0.0;
        long currentBytes = 0L;

        foreach (MediaItem item in completedItems)
        {
            double itemDur = Math.Max(0.05, item.EncodedDurationSeconds) + 0.005;
            long itemBytes = Math.Max(512L, item.EncodedSizeBytes);

            // 預留 0.5% MP4/MOV 容器索引表 + 4MB faststart moov 標頭空間
            long projectedBytes = (long)((currentBytes + itemBytes) * 1.005) + 4L * 1024L * 1024L;

            if (currentBucket.Count > 0 &&
                (currentDur + itemDur > effectiveMaxDuration || projectedBytes > effectiveMaxBytes))
            {
                parts.Add(new PlannedPart(parts.Count + 1, currentBucket, currentDur, currentBytes));
                currentBucket = [];
                currentDur = 0.0;
                currentBytes = 0L;
            }

            currentBucket.Add(item);
            currentDur += itemDur;
            currentBytes += itemBytes;
        }

        if (currentBucket.Count > 0)
        {
            parts.Add(new PlannedPart(parts.Count + 1, currentBucket, currentDur, currentBytes));
        }

        return parts;
    }

    /// <summary>
    /// 統一計算本任務的實際單 Part 時長上限與容量上限（含 FAT32 3.8 GiB 安全夾限），供滾動合併與最終合併共享一致標準
    /// </summary>
    public static (double EffectiveMaxDuration, long EffectiveMaxBytes) ComputeEffectivePartLimits(BoxJob job)
    {
        long effectiveMaxBytes = Math.Clamp(job.MaxPartSizeBytes, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);
        var outVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
        if (outVol.IsValid && outVol.IsFat32)
        {
            // FAT32 檔案系統單檔硬上限為 4 GiB - 1 Byte，強制夾限至 3.8 GiB 安全切分，杜絕封裝中途因 File too large 失敗！
            effectiveMaxBytes = Math.Min(effectiveMaxBytes, 3900L * 1024L * 1024L);
        }
        double effectiveMaxDuration = Math.Clamp(job.MaxPartDurationSeconds, 2.0, BoxJob.SafeHardMaxPartSeconds);
        return (effectiveMaxDuration, effectiveMaxBytes);
    }

    /// <summary>
    /// 檢查單一 Part 的預估容量投影（與 PlanParts 100% 一致）
    /// </summary>
    public static long ProjectPartBytes(long currentBytes, long nextItemBytes) =>
        (long)((currentBytes + Math.Max(512L, nextItemBytes)) * 1.005) + 4L * 1024L * 1024L;

    /// <summary>
    /// 為滾動多 Part 封裝鎖定唯一的防撞檔名後綴，確保跨 Part 與斷點續傳後檔名完全一致
    /// </summary>
    public string ResolveOrReuseCollisionTag(
        BoxJob job,
        QualityPreset preset,
        int expectedMinParts,
        HashSet<string> sourcePathsSet,
        HashSet<string> ownPreviousPaths)
    {
        if (job.LockedOutputCollisionTag != null)
            return job.LockedOutputCollisionTag;

        string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
        string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
            string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
            maxTextElements: 100);
        string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";
        int checkParts = Math.Max(expectedMinParts, 2);
        int partDigits = Math.Max(2, checkParts.ToString(CultureInfo.InvariantCulture).Length);

        return ResolveNonCollidingSuffix(
            job.OutputFolderPath,
            safeBaseName,
            boxTag,
            preset.ContainerExtension,
            checkParts,
            partDigits,
            sourcePathsSet,
            ownPreviousPaths,
            checkAlsoSinglePart: expectedMinParts <= 1);
    }

    /// <summary>
    /// 滾動分 Part 封裝（邊轉碼、邊合併單一已滿 Part）：
    /// 立即將已連續完成的單一 Part 切片無損封裝至最終輸出檔並通過 256GB / 12小時 Post-Merge Gatekeeper 驗證，
    /// 由呼叫端寫入持久化檢查點後立即刪除本 Part 切片暫存，大幅降低巨型典藏箱所需的暫存硬碟空間！
    /// </summary>
    public async Task<List<PartResult>> AssembleRollingPartBucketAsync(
        BoxJob job,
        QualityPreset preset,
        string jobSegmentDir,
        IReadOnlyList<MediaItem> bucketItems,
        int startingPartNumber,
        string collisionTag,
        bool hasAnySubfoldersInRoot,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default,
        RamSegmentStore? ramStore = null)
    {
        if (bucketItems.Count == 0)
            return [];

        var (effectiveMaxDuration, effectiveMaxBytes) = ComputeEffectivePartLimits(job);
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(job.OutputFolderPath));

        string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
        string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
            string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
            maxTextElements: 100);
        string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";

        var sizeSafeItems = await SplitOversizedSingleSegmentsIfNeededAsync(
            bucketItems.ToList(), preset, jobSegmentDir, effectiveMaxBytes, effectiveMaxDuration, ct, ramStore).ConfigureAwait(false);
        var planned = PlanParts(sizeSafeItems, effectiveMaxDuration, effectiveMaxBytes);
        var dynamicBuckets = planned.Select(p => p.Items).ToList();

        var produced = new List<PartResult>(dynamicBuckets.Count);
        int currentPartNo = startingPartNumber;
        int bucketIdx = 0;

        while (bucketIdx < dynamicBuckets.Count)
        {
            ct.ThrowIfCancellationRequested();
            List<MediaItem> bucket = dynamicBuckets[bucketIdx];

            var (tempVideoPath, actualBytes, actualDur, splitOccurred) = await MergeAndGatekeepSingleBucketAsync(
                job, preset, jobSegmentDir, dynamicBuckets, bucketIdx, currentPartNo,
                Math.Max(currentPartNo + 1, startingPartNumber + dynamicBuckets.Count),
                effectiveMaxDuration, effectiveMaxBytes, progress, ct, ramStore).ConfigureAwait(false);

            if (splitOccurred)
            {
                continue;
            }

            try
            {
                int partDigits = Math.Max(2, currentPartNo.ToString(CultureInfo.InvariantCulture).Length);
                string stem = $"{safeBaseName}_{boxTag}箱{collisionTag}_Part{currentPartNo.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}";
                string finalVideoPath = Path.Combine(job.OutputFolderPath, stem + preset.ContainerExtension);

                MoveFileExtendedWithRetry(tempVideoPath, finalVideoPath);

                int interimTotal = Math.Max(2, currentPartNo);
                var sidecars = await WritePartMetadataSidecarsAsync(
                    outputFolder: job.OutputFolderPath,
                    stem: stem,
                    boxTitle: safeBaseName,
                    rootFolderDisplayName: rootFolderName,
                    partNumber: currentPartNo,
                    totalParts: interimTotal,
                    partItems: bucket,
                    useSubfolderMode: hasAnySubfoldersInRoot,
                    videoFileSizeBytes: actualBytes,
                    actualPartDurationSeconds: actualDur,
                    progress: progress,
                    ct: ct).ConfigureAwait(false);

                produced.Add(new PartResult
                {
                    PartNumber = currentPartNo,
                    TotalParts = interimTotal,
                    VideoOutputPath = finalVideoPath,
                    DescriptionOutputPath = sidecars.DescPath,
                    SrtSubtitlePath = sidecars.SrtPath,
                    FullTimelineTxtPath = sidecars.TxtPath,
                    FullTimelineCsvPath = sidecars.CsvPath,
                    FileSizeBytes = actualBytes,
                    TotalDurationSeconds = actualDur,
                    ItemCount = bucket.Count,
                    FirstItemIndex = bucket[0].Index,
                    LastItemIndex = bucket[^1].Index,
                    SkippedItemIndices = ComputeSkippedIndicesInBucket(bucket),
                    EarliestCaptureTime = bucket.Min(x => x.CaptureTime),
                    LatestCaptureTime = bucket.Max(x => x.CaptureTime),
                    YouTubeDescription = sidecars.YouTubeDescription,
                    IsFinalizedAndDelivered = true
                });

                currentPartNo++;
                bucketIdx++;
            }
            catch
            {
                SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
                throw;
            }
        }

        return produced;
    }

    /// <summary>
    /// 單獨重做指定分卷（例如某卷 Part 上傳 YouTube 處理失敗且本機影片已刪除）：
    /// 嚴格沿用原 Part 檔名與總集數標記、通過 256GB / 12小時守門員並以單趟 -moov_size 無損落地，同步刷新 .srt 與完整清單，絕不影響其他分卷！
    /// </summary>
    public async Task<List<PartResult>> AssembleSingleRebuiltPartAsync(
        BoxJob job,
        PartResult targetPart,
        QualityPreset preset,
        string rebuildSegmentDir,
        IReadOnlyList<MediaItem> rebuiltItems,
        bool hasAnySubfoldersInRoot,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default,
        RamSegmentStore? ramStore = null)
    {
        if (rebuiltItems.Count == 0)
            return [];

        var (effectiveMaxDuration, effectiveMaxBytes) = ComputeEffectivePartLimits(job);
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(job.OutputFolderPath));

        string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
        string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
            string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
            maxTextElements: 100);
        string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";

        int displayTotalParts = Math.Max(targetPart.TotalParts, job.Parts.Count);
        int partDigits = Math.Max(2, Math.Max(displayTotalParts, targetPart.PartNumber).ToString(CultureInfo.InvariantCulture).Length);
        string baseStem = !string.IsNullOrWhiteSpace(targetPart.VideoOutputPath)
            ? Path.GetFileNameWithoutExtension(targetPart.VideoOutputPath)
            : $"{safeBaseName}_{boxTag}箱{job.LockedOutputCollisionTag ?? string.Empty}_Part{targetPart.PartNumber.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}";

        var sizeSafeItems = await SplitOversizedSingleSegmentsIfNeededAsync(
            rebuiltItems.ToList(), preset, rebuildSegmentDir, effectiveMaxBytes, effectiveMaxDuration, ct, ramStore).ConfigureAwait(false);
        var planned = PlanParts(sizeSafeItems, effectiveMaxDuration, effectiveMaxBytes);
        var dynamicBuckets = planned.Select(p => p.Items).ToList();

        var produced = new List<PartResult>(dynamicBuckets.Count);
        int bucketIdx = 0;

        while (bucketIdx < dynamicBuckets.Count)
        {
            ct.ThrowIfCancellationRequested();
            List<MediaItem> bucket = dynamicBuckets[bucketIdx];

            var (tempVideoPath, actualBytes, actualDur, splitOccurred) = await MergeAndGatekeepSingleBucketAsync(
                job, preset, rebuildSegmentDir, dynamicBuckets, bucketIdx, targetPart.PartNumber,
                Math.Max(1, displayTotalParts),
                effectiveMaxDuration, effectiveMaxBytes, progress, ct, ramStore).ConfigureAwait(false);

            if (splitOccurred)
                continue;

            try
            {
                string stem = dynamicBuckets.Count == 1
                    ? baseStem
                    : $"{baseStem}_重做{(char)('A' + Math.Min(bucketIdx, 25))}";
                string finalVideoPath = Path.Combine(job.OutputFolderPath, stem + preset.ContainerExtension);

                MoveFileExtendedWithRetry(tempVideoPath, finalVideoPath);

                var sidecars = await WritePartMetadataSidecarsAsync(
                    outputFolder: job.OutputFolderPath,
                    stem: stem,
                    boxTitle: safeBaseName,
                    rootFolderDisplayName: rootFolderName,
                    partNumber: targetPart.PartNumber,
                    totalParts: displayTotalParts,
                    partItems: bucket,
                    useSubfolderMode: hasAnySubfoldersInRoot,
                    videoFileSizeBytes: actualBytes,
                    actualPartDurationSeconds: actualDur,
                    progress: progress,
                    ct: ct).ConfigureAwait(false);

                produced.Add(new PartResult
                {
                    PartNumber = targetPart.PartNumber,
                    TotalParts = displayTotalParts,
                    VideoOutputPath = finalVideoPath,
                    DescriptionOutputPath = sidecars.DescPath,
                    SrtSubtitlePath = sidecars.SrtPath,
                    FullTimelineTxtPath = sidecars.TxtPath,
                    FullTimelineCsvPath = sidecars.CsvPath,
                    FileSizeBytes = actualBytes,
                    TotalDurationSeconds = actualDur,
                    ItemCount = bucket.Count,
                    FirstItemIndex = bucket[0].Index,
                    LastItemIndex = bucket[^1].Index,
                    SkippedItemIndices = ComputeSkippedIndicesInBucket(bucket),
                    EarliestCaptureTime = bucket.Min(x => x.CaptureTime),
                    LatestCaptureTime = bucket.Max(x => x.CaptureTime),
                    YouTubeDescription = sidecars.YouTubeDescription,
                    IsFinalizedAndDelivered = true,
                    LocalVideoDeletedByUser = false,
                    LocalVideoDeletedAt = null
                });

                bucketIdx++;
            }
            catch
            {
                SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
                throw;
            }
        }

        return produced;
    }

    /// <summary>
    /// 無損快速合併各個 Part 切片（支援無縫銜接滾動已完成 Part，且多 Part 時每合併完一卷即刻透過回呼釋放該卷切片空間），
    /// 並於全部分卷就緒後統一對齊 Part X / 共 N 集之 5000 字內 YouTube 說明導航文字檔。
    /// </summary>
    public async Task<List<PartResult>> AssembleAllPartsAsync(
        BoxJob job,
        QualityPreset preset,
        string jobSegmentDir,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default,
        Func<PartResult, IReadOnlyList<MediaItem>, Task>? onIncrementalPartFinalizedAsync = null,
        RamSegmentStore? ramStore = null)
    {
        var allCompletedItems = job.Items
            .Where(x => x.Status == SegmentStatus.Completed)
            .OrderBy(x => x.Index)
            .ToList();

        if (allCompletedItems.Count == 0)
        {
            throw new InvalidOperationException("沒有已完成的媒體切片可供封裝。");
        }

        // 找出滾動階段已封裝交付之既有 Part（關鍵：即使使用者上傳雲端後已手動刪除本機 .mp4 釋放硬碟空間，只要已標記交付/清暫存，仍完整保留不重轉！）
        var existingRollingParts = job.Parts
            .Where(p =>
            {
                bool hasCleanedItems = allCompletedItems.Any(i => p.ContainsItemIndex(i.Index) && i.SegmentCleanedAfterPartMerge);
                if (!hasCleanedItems)
                    return false;

                if (p.IsFinalizedAndDelivered || p.LocalVideoDeletedByUser)
                    return true;

                return !string.IsNullOrWhiteSpace(p.VideoOutputPath) &&
                       File.Exists(PortableEnvironment.ToExtendedSyntaxPath(p.VideoOutputPath)) &&
                       new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(p.VideoOutputPath)).Length > SegmentTranscoderService.MinValidSegmentBytes;
            })
            .OrderBy(p => p.PartNumber)
            .ToList();

        var coveredByRolling = new HashSet<int>();
        foreach (PartResult rp in existingRollingParts)
        {
            rp.IsFinalizedAndDelivered = true;
            if (!string.IsNullOrWhiteSpace(rp.VideoOutputPath) &&
                !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(rp.VideoOutputPath)))
            {
                rp.LocalVideoDeletedByUser = true;
                rp.LocalVideoDeletedAt ??= DateTime.Now;
            }
            for (int idx = rp.FirstItemIndex; idx <= rp.LastItemIndex; idx++)
            {
                if (rp.ContainsItemIndex(idx))
                    coveredByRolling.Add(idx);
            }
        }

        var remainingItems = existingRollingParts.Count > 0
            ? allCompletedItems.Where(x => !(x.SegmentCleanedAfterPartMerge && coveredByRolling.Contains(x.Index))).ToList()
            : allCompletedItems;

        var (effectiveMaxDuration, effectiveMaxBytes) = ComputeEffectivePartLimits(job);

        CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);

        try
        {
            bool hasAnySubfoldersInRoot = allCompletedItems.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
            Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(job.OutputFolderPath));

            string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
            string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
                string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
                maxTextElements: 100);
            string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";

            var sourcePathsSet = new HashSet<string>(
                job.Items.Select(i => i.IsInsideContainer ? NormalizeCleanFullPath(i.ContainerSourcePath) : NormalizeCleanFullPath(i.FullPath)),
                StringComparer.OrdinalIgnoreCase);

            var ownPreviousPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PartResult oldPart in job.Parts)
            {
                AddPartPathsToSet(ownPreviousPaths, oldPart);
            }

            var finalParts = new List<PartResult>(existingRollingParts);
            var writtenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PartResult rp in existingRollingParts)
            {
                AddPartPathsToSet(writtenPaths, rp);
            }

            if (remainingItems.Count > 0)
            {
                var sizeSafeItems = await SplitOversizedSingleSegmentsIfNeededAsync(
                    remainingItems, preset, jobSegmentDir, effectiveMaxBytes, effectiveMaxDuration, ct, ramStore).ConfigureAwait(false);

                var initialPlanned = PlanParts(sizeSafeItems, effectiveMaxDuration, effectiveMaxBytes);
                var dynamicBuckets = initialPlanned.Select(p => p.Items).ToList();

                int projectedTotalParts = existingRollingParts.Count + dynamicBuckets.Count;
                bool isMultiPartOutput = projectedTotalParts > 1;
                string collisionTag = job.LockedOutputCollisionTag ?? ResolveNonCollidingSuffix(
                    job.OutputFolderPath,
                    safeBaseName,
                    boxTag,
                    preset.ContainerExtension,
                    Math.Max(projectedTotalParts, 2),
                    Math.Max(2, projectedTotalParts.ToString(CultureInfo.InvariantCulture).Length),
                    sourcePathsSet,
                    ownPreviousPaths,
                    checkAlsoSinglePart: !isMultiPartOutput);

                bool canImmediateFinalizeAndClean = isMultiPartOutput && job.CleanCacheOnComplete;
                int nextPartNo = existingRollingParts.Count + 1;
                int bucketIdx = 0;

                if (canImmediateFinalizeAndClean)
                {
                    // 多 Part 即時釋放模式：每合併完一卷箱子即刻移至最終路徑、寫入檢查點並清除本卷切片暫存，無須等待全部分卷才釋放空間！
                    while (bucketIdx < dynamicBuckets.Count)
                    {
                        ct.ThrowIfCancellationRequested();
                        List<MediaItem> bucket = dynamicBuckets[bucketIdx];
                        int estTotal = existingRollingParts.Count + dynamicBuckets.Count;

                        var (tempVideoPath, actualBytes, actualDur, splitOccurred) = await MergeAndGatekeepSingleBucketAsync(
                            job, preset, jobSegmentDir, dynamicBuckets, bucketIdx, nextPartNo, estTotal,
                            effectiveMaxDuration, effectiveMaxBytes, progress, ct, ramStore).ConfigureAwait(false);

                        if (splitOccurred)
                            continue;

                        try
                        {
                            int partDigits = Math.Max(2, Math.Max(estTotal, nextPartNo).ToString(CultureInfo.InvariantCulture).Length);
                            string stem = $"{safeBaseName}_{boxTag}箱{collisionTag}_Part{nextPartNo.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}";
                            string finalVideoPath = Path.Combine(job.OutputFolderPath, stem + preset.ContainerExtension);

                            MoveFileExtendedWithRetry(tempVideoPath, finalVideoPath);

                            var sidecars = await WritePartMetadataSidecarsAsync(
                                outputFolder: job.OutputFolderPath,
                                stem: stem,
                                boxTitle: safeBaseName,
                                rootFolderDisplayName: rootFolderName,
                                partNumber: nextPartNo,
                                totalParts: estTotal,
                                partItems: bucket,
                                useSubfolderMode: hasAnySubfoldersInRoot,
                                videoFileSizeBytes: actualBytes,
                                actualPartDurationSeconds: actualDur,
                                progress: progress,
                                ct: ct).ConfigureAwait(false);

                            var partResult = new PartResult
                            {
                                PartNumber = nextPartNo,
                                TotalParts = estTotal,
                                VideoOutputPath = finalVideoPath,
                                DescriptionOutputPath = sidecars.DescPath,
                                SrtSubtitlePath = sidecars.SrtPath,
                                FullTimelineTxtPath = sidecars.TxtPath,
                                FullTimelineCsvPath = sidecars.CsvPath,
                                FileSizeBytes = actualBytes,
                                TotalDurationSeconds = actualDur,
                                ItemCount = bucket.Count,
                                FirstItemIndex = bucket[0].Index,
                                LastItemIndex = bucket[^1].Index,
                                SkippedItemIndices = ComputeSkippedIndicesInBucket(bucket),
                                EarliestCaptureTime = bucket.Min(x => x.CaptureTime),
                                LatestCaptureTime = bucket.Max(x => x.CaptureTime),
                                YouTubeDescription = sidecars.YouTubeDescription,
                                IsFinalizedAndDelivered = true
                            };

                            finalParts.Add(partResult);
                            AddPartPathsToSet(writtenPaths, partResult);

                            if (onIncrementalPartFinalizedAsync != null)
                            {
                                await onIncrementalPartFinalizedAsync(partResult, bucket).ConfigureAwait(false);
                            }

                            nextPartNo++;
                            bucketIdx++;
                        }
                        catch
                        {
                            SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
                            throw;
                        }
                    }
                }
                else
                {
                    // 單 Part 或保留快取模式（維持原有原子暫存與兩階段移動邏輯）
                    var stagedOutputs = new List<(List<MediaItem> Items, string TempMergedVideoPath, long FileSize, double ActualDuration)>();
                    while (bucketIdx < dynamicBuckets.Count)
                    {
                        ct.ThrowIfCancellationRequested();
                        List<MediaItem> bucket = dynamicBuckets[bucketIdx];
                        int displayPartNo = existingRollingParts.Count + bucketIdx + 1;
                        int displayTotal = existingRollingParts.Count + dynamicBuckets.Count;

                        var (tempVideoPath, actualBytes, actualDur, splitOccurred) = await MergeAndGatekeepSingleBucketAsync(
                            job, preset, jobSegmentDir, dynamicBuckets, bucketIdx, displayPartNo, displayTotal,
                            effectiveMaxDuration, effectiveMaxBytes, progress, ct, ramStore).ConfigureAwait(false);

                        if (splitOccurred)
                            continue;

                        stagedOutputs.Add((bucket, tempVideoPath, actualBytes, actualDur));
                        bucketIdx++;
                    }

                    int finalTotalParts = existingRollingParts.Count + stagedOutputs.Count;
                    int partDigits = Math.Max(2, finalTotalParts.ToString(CultureInfo.InvariantCulture).Length);

                    string finalCollisionTag = job.LockedOutputCollisionTag ?? ResolveNonCollidingSuffix(
                        job.OutputFolderPath,
                        safeBaseName,
                        boxTag,
                        preset.ContainerExtension,
                        finalTotalParts,
                        partDigits,
                        sourcePathsSet,
                        ownPreviousPaths,
                        checkAlsoSinglePart: finalTotalParts <= 1);

                    try
                    {
                        for (int i = 0; i < stagedOutputs.Count; i++)
                        {
                            var staged = stagedOutputs[i];
                            int partNo = existingRollingParts.Count + i + 1;
                            string partSuffix = finalTotalParts > 1
                                ? $"_Part{partNo.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}"
                                : string.Empty;

                            string stem = $"{safeBaseName}_{boxTag}箱{finalCollisionTag}{partSuffix}";
                            string finalVideoPath = Path.Combine(job.OutputFolderPath, stem + preset.ContainerExtension);

                            MoveFileExtendedWithRetry(staged.TempMergedVideoPath, finalVideoPath);

                            var sidecars = await WritePartMetadataSidecarsAsync(
                                outputFolder: job.OutputFolderPath,
                                stem: stem,
                                boxTitle: safeBaseName,
                                rootFolderDisplayName: rootFolderName,
                                partNumber: partNo,
                                totalParts: finalTotalParts,
                                partItems: staged.Items,
                                useSubfolderMode: hasAnySubfoldersInRoot,
                                videoFileSizeBytes: staged.FileSize,
                                actualPartDurationSeconds: staged.ActualDuration,
                                progress: progress,
                                ct: ct).ConfigureAwait(false);

                            var builtPart = new PartResult
                            {
                                PartNumber = partNo,
                                TotalParts = finalTotalParts,
                                VideoOutputPath = finalVideoPath,
                                DescriptionOutputPath = sidecars.DescPath,
                                SrtSubtitlePath = sidecars.SrtPath,
                                FullTimelineTxtPath = sidecars.TxtPath,
                                FullTimelineCsvPath = sidecars.CsvPath,
                                FileSizeBytes = staged.FileSize,
                                TotalDurationSeconds = staged.ActualDuration,
                                ItemCount = staged.Items.Count,
                                FirstItemIndex = staged.Items[0].Index,
                                LastItemIndex = staged.Items[^1].Index,
                                SkippedItemIndices = ComputeSkippedIndicesInBucket(staged.Items),
                                EarliestCaptureTime = staged.Items.Min(x => x.CaptureTime),
                                LatestCaptureTime = staged.Items.Max(x => x.CaptureTime),
                                YouTubeDescription = sidecars.YouTubeDescription,
                                IsFinalizedAndDelivered = true
                            };

                            AddPartPathsToSet(writtenPaths, builtPart);
                            finalParts.Add(builtPart);
                        }
                    }
                    finally
                    {
                        foreach (var staged in stagedOutputs)
                        {
                            SegmentTranscoderService.SafeDeleteFile(staged.TempMergedVideoPath);
                        }
                    }
                }
            }

            // 統一校正全部 Part 的最終總集數 (Part X / 共 M 集)、補齊 3 位數檔名（若超過 99 集）並重新產生精確 YouTube 說明導航
            int finalTotal = finalParts.Count;
            int finalDigits = Math.Max(2, finalTotal.ToString(CultureInfo.InvariantCulture).Length);
            string effectiveCollision = job.LockedOutputCollisionTag ?? string.Empty;

            for (int i = 0; i < finalTotal; i++)
            {
                PartResult pr = finalParts[i];
                pr.PartNumber = i + 1;
                bool needsDescRefresh = pr.TotalParts != finalTotal;
                pr.TotalParts = finalTotal;

                bool videoExistsOnDisk = !string.IsNullOrWhiteSpace(pr.VideoOutputPath) &&
                                         File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.VideoOutputPath));
                if (!videoExistsOnDisk && pr.IsFinalizedAndDelivered)
                {
                    pr.LocalVideoDeletedByUser = true;
                    pr.LocalVideoDeletedAt ??= DateTime.Now;
                }

                // 若總集數 >= 100 而前期滾動檔名為 2 位數 (_Part01)，無損更名為 3 位數 (_Part001)（若使用者已刪除本機影片則不強迫重建已刪檔案）
                if (finalTotal > 1 && finalDigits > 2 && videoExistsOnDisk)
                {
                    string expectedPartTag = $"_Part{pr.PartNumber.ToString($"D{finalDigits}", CultureInfo.InvariantCulture)}";
                    if (!Path.GetFileNameWithoutExtension(pr.VideoOutputPath).EndsWith(expectedPartTag, StringComparison.OrdinalIgnoreCase))
                    {
                        string newStem = $"{safeBaseName}_{boxTag}箱{effectiveCollision}{expectedPartTag}";
                        string newVid = Path.Combine(job.OutputFolderPath, newStem + preset.ContainerExtension);
                        string newDesc = Path.Combine(job.OutputFolderPath, newStem + "_YouTube說明導航.txt");
                        string newSrt = Path.Combine(job.OutputFolderPath, newStem + ".srt");
                        string newTxt = Path.Combine(job.OutputFolderPath, newStem + "_完整時間軸清單.txt");
                        string newCsv = Path.Combine(job.OutputFolderPath, newStem + "_完整時間軸清單.csv");
                        MoveFileExtendedWithRetry(pr.VideoOutputPath, newVid);
                        pr.VideoOutputPath = newVid;
                        SafeDeleteSidecarIfExists(pr.DescriptionOutputPath);
                        SafeDeleteSidecarIfExists(pr.SrtSubtitlePath);
                        SafeDeleteSidecarIfExists(pr.FullTimelineTxtPath);
                        SafeDeleteSidecarIfExists(pr.FullTimelineCsvPath);
                        pr.DescriptionOutputPath = newDesc;
                        pr.SrtSubtitlePath = newSrt;
                        pr.FullTimelineTxtPath = newTxt;
                        pr.FullTimelineCsvPath = newCsv;
                        needsDescRefresh = true;
                    }
                }

                bool missingSidecar = videoExistsOnDisk &&
                                      (string.IsNullOrWhiteSpace(pr.SrtSubtitlePath) ||
                                       !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.SrtSubtitlePath)) ||
                                       string.IsNullOrWhiteSpace(pr.FullTimelineTxtPath) ||
                                       !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.FullTimelineTxtPath)) ||
                                       string.IsNullOrWhiteSpace(pr.FullTimelineCsvPath) ||
                                       !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.FullTimelineCsvPath)));

                bool descStillOnDisk = !string.IsNullOrWhiteSpace(pr.DescriptionOutputPath) &&
                                       File.Exists(PortableEnvironment.ToExtendedSyntaxPath(pr.DescriptionOutputPath));

                if ((needsDescRefresh || missingSidecar) && !string.IsNullOrWhiteSpace(pr.VideoOutputPath))
                {
                    var partItems = allCompletedItems
                        .Where(x => pr.ContainsItemIndex(x.Index))
                        .ToList();
                    if (partItems.Count > 0)
                    {
                        if (videoExistsOnDisk)
                        {
                            string currentStem = Path.GetFileNameWithoutExtension(pr.VideoOutputPath);
                            var sidecars = await WritePartMetadataSidecarsAsync(
                                outputFolder: job.OutputFolderPath,
                                stem: currentStem,
                                boxTitle: safeBaseName,
                                rootFolderDisplayName: rootFolderName,
                                partNumber: pr.PartNumber,
                                totalParts: finalTotal,
                                partItems: partItems,
                                useSubfolderMode: hasAnySubfoldersInRoot,
                                videoFileSizeBytes: pr.FileSizeBytes,
                                actualPartDurationSeconds: pr.TotalDurationSeconds,
                                progress: progress,
                                ct: ct).ConfigureAwait(false);
                            pr.DescriptionOutputPath = sidecars.DescPath;
                            pr.SrtSubtitlePath = sidecars.SrtPath;
                            pr.FullTimelineTxtPath = sidecars.TxtPath;
                            pr.FullTimelineCsvPath = sidecars.CsvPath;
                            pr.YouTubeDescription = sidecars.YouTubeDescription;
                        }
                        else
                        {
                            // 本機主影片已由使用者上傳後刪除：僅同步更新記憶體與仍存在的說明檔（絕不重建已刪的主影片）
                            string refreshedDesc = GenerateYouTubeDescription(
                                boxTitle: safeBaseName,
                                rootFolderDisplayName: rootFolderName,
                                partNumber: pr.PartNumber,
                                totalParts: finalTotal,
                                partItems: partItems,
                                useSubfolderMode: hasAnySubfoldersInRoot,
                                actualPartDurationSeconds: pr.TotalDurationSeconds);
                            pr.YouTubeDescription = refreshedDesc;
                            if (descStillOnDisk)
                            {
                                PortableEnvironment.AtomicWriteAllText(pr.DescriptionOutputPath, refreshedDesc);
                            }
                        }
                    }
                }

                AddPartPathsToSet(writtenPaths, pr);
            }

            // 僅刪除本任務自身先前產出過（位於 ownPreviousPaths 白名單內）且不在本次新產出清單內的舊檔案，100% 不誤傷其他任務成品！
            foreach (string oldOwnPath in ownPreviousPaths)
            {
                if (!writtenPaths.Contains(oldOwnPath) && !sourcePathsSet.Contains(oldOwnPath))
                {
                    SegmentTranscoderService.SafeDeleteFile(oldOwnPath);
                }
            }

            return finalParts;
        }
        finally
        {
            CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);
        }
    }

    private static async Task<(string TempVideoPath, long ActualBytes, double ActualDuration, bool SplitOccurred)> MergeAndGatekeepSingleBucketAsync(
        BoxJob job,
        QualityPreset preset,
        string jobSegmentDir,
        List<List<MediaItem>> dynamicBuckets,
        int bucketIdx,
        int displayPartNo,
        int displayTotal,
        double effectiveMaxDuration,
        long effectiveMaxBytes,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress,
        CancellationToken ct,
        RamSegmentStore? ramStore = null)
    {
        List<MediaItem> bucket = dynamicBuckets[bucketIdx];

        // 執行期磁碟空間檢查：僅需確認夠寫入「當前這一卷 Part」（不再強迫預留全部分卷加總空間！）
        long bucketEstBytes = bucket.Sum(x => Math.Max(512L, x.EncodedSizeBytes));
        bool isIsoBmffContainer = preset.ContainerExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                                  preset.ContainerExtension.Equals(".mov", StringComparison.OrdinalIgnoreCase);
        long reservedMoovBytes = 0L;
        if (isIsoBmffContainer)
        {
            double estTotalDurSec = bucket.Sum(x => Math.Max(0.1, x.EncodedDurationSeconds));
            long estVideoFrames = (long)Math.Ceiling(estTotalDurSec * Math.Max(1, preset.Fps));
            long estAudioFrames = (long)Math.Ceiling(estTotalDurSec * (Math.Max(8000, preset.AudioSampleRate) / 1024.0));
            // 單趟快啟預留 moov 標頭空間（約 2.5 倍安全餘裕），徹底消除 -movflags +faststart 對 250GB 檔案二次重讀重寫（省 250GB SSD 寫入並提速約 2 倍！）
            reservedMoovBytes = Math.Clamp(
                (estVideoFrames + estAudioFrames) * 32L + 512L * 1024L,
                512L * 1024L,
                160L * 1024L * 1024L);
        }

        var outVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
        if (outVol.IsValid && outVol.AvailableFreeBytes < (long)(bucketEstBytes * 1.01) + reservedMoovBytes + CriticalLowDiskBytes)
        {
            double freeGb = outVol.AvailableFreeBytes / 1_000_000_000.0;
            double needGb = ((long)(bucketEstBytes * 1.01) + reservedMoovBytes + CriticalLowDiskBytes) / 1_000_000_000.0;
            throw new LowDiskAutoPauseException(
                $"輸出磁碟 ({outVol.VolumeRoot}) 在封裝第 {displayPartNo} 卷時空間不足（剩餘 {freeGb:F2} GB，需至少 {needGb:F2} GB），已自動暫停並完整保存所有切片！");
        }

        int ramSourceCount = 0;
        var concatSb = new StringBuilder();
        foreach (MediaItem seg in bucket)
        {
            string segUrl;
            double? fragmentedVideoDur = null;
            if (ramStore != null &&
                ramStore.TryLeaseSegment(seg.SegmentFileName, out RamBlobLease? ramLease) &&
                ramLease != null)
            {
                using (ramLease)
                {
                    segUrl = ramStore.BuildSegmentHttpUrl(seg.SegmentFileName);
                    ramSourceCount++;
                    if (RamSegmentStore.TryReadIsoBmffDurations(ramLease.Blob, out _, out double vidDur, out bool isFrag) &&
                        isFrag && vidDur > 0.01)
                    {
                        fragmentedVideoDur = vidDur;
                    }
                }
            }
            else
            {
                string segFullPath = Path.Combine(jobSegmentDir, seg.SegmentFileName);
                segUrl = PortableEnvironment.ToFfmpegFileUrl(segFullPath);
                if (isIsoBmffContainer)
                {
                    try
                    {
                        using var segFs = PortableEnvironment.OpenExtendedFileStream(segFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        if (RamSegmentStore.TryReadIsoBmffDurations(segFs, out _, out double diskVidDur, out bool isDiskFrag) &&
                            isDiskFrag && diskVidDur > 0.01)
                        {
                            fragmentedVideoDur = diskVidDur;
                        }
                    }
                    catch { }
                }
            }
            string escaped = segUrl.Replace("'", "'\\''");
            concatSb.Append("file '").Append(escaped).Append('\'').Append('\n');
            if (fragmentedVideoDur.HasValue)
            {
                // 分段 fMP4 的 format.duration 會計入 AAC 1024-sample priming 尾差 (+21.333ms)；
                // 顯式指定精確視訊軌 duration 可讓 concat 鎖定嚴格 60/1 fps 零漂移與零 DTS 警告！
                concatSb.Append("duration ").Append(fragmentedVideoDur.Value.ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        string ramNote = ramSourceCount == bucket.Count
            ? "（純 RAM 直出，0 中繼檔）"
            : (ramSourceCount > 0 ? $"（含 {ramSourceCount} 筆 RAM 直出切片）" : string.Empty);
        progress?.Report((displayPartNo, displayTotal, $"正在單趟無損封裝第 {displayPartNo}/{displayTotal} 部箱子 ({bucket.Count} 個項目){ramNote}..."));

        string tempVideoPath = Path.Combine(job.OutputFolderPath, $".merging_{job.JobId}_p{displayPartNo:D4}_{Guid.NewGuid().ToString("N")[..6]}{preset.ContainerExtension}");
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir));
        string concatListPath = Path.Combine(jobSegmentDir, $"concat_part_{displayPartNo:D4}_{Guid.NewGuid().ToString("N")[..6]}.txt");
        PortableEnvironment.AtomicWriteAllText(concatListPath, concatSb.ToString());

        string protocolWhitelist = ramSourceCount > 0 ? "file,http,tcp,crypto,data" : "file,crypto,data";

        List<string> BuildConcatMergeArgs(bool useSinglePassReservedMoov)
        {
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "concat",
                "-safe", "0",
                "-protocol_whitelist", protocolWhitelist,
                "-i", PortableEnvironment.ToFfmpegFileUrl(concatListPath),
                "-c", "copy"
            };

            if (isIsoBmffContainer)
            {
                if (useSinglePassReservedMoov && reservedMoovBytes > 0)
                {
                    args.AddRange(["-moov_size", reservedMoovBytes.ToString(CultureInfo.InvariantCulture)]);
                }
                else
                {
                    args.AddRange(["-movflags", "+faststart"]);
                }
            }

            args.Add(PortableEnvironment.ToFfmpegFileUrl(tempVideoPath));
            return args;
        }

        ProcessRunResult mergeRes;
        string extTempVideo = PortableEnvironment.ToExtendedSyntaxPath(tempVideoPath);
        try
        {
            mergeRes = await ProcessRunner.RunAsync(
                PortableEnvironment.FfmpegPath,
                BuildConcatMergeArgs(useSinglePassReservedMoov: isIsoBmffContainer),
                ct).ConfigureAwait(false);

            // 若極端影格密度導致預留 moov 空間不足，自動無縫退回標準 +faststart 確保 100% 封裝成功！
            if ((mergeRes.ExitCode != 0 || !File.Exists(extTempVideo)) && isIsoBmffContainer && !ct.IsCancellationRequested)
            {
                var midVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
                if (!midVol.IsValid || midVol.AvailableFreeBytes >= CriticalLowDiskBytes)
                {
                    SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
                    mergeRes = await ProcessRunner.RunAsync(
                        PortableEnvironment.FfmpegPath,
                        BuildConcatMergeArgs(useSinglePassReservedMoov: false),
                        ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            SegmentTranscoderService.SafeDeleteFile(concatListPath);
        }

        if (mergeRes.ExitCode != 0 || !File.Exists(extTempVideo))
        {
            SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
            var postFailVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
            if (postFailVol.IsValid && postFailVol.AvailableFreeBytes < CriticalLowDiskBytes)
            {
                double freeGb = postFailVol.AvailableFreeBytes / 1_000_000_000.0;
                throw new LowDiskAutoPauseException(
                    $"輸出磁碟 ({postFailVol.VolumeRoot}) 空間已耗盡（剩餘 {freeGb:F2} GB），已自動暫停並完整保存所有切片！");
            }
            throw new InvalidOperationException($"Part {displayPartNo} 無損封裝失敗：{mergeRes.StandardError}");
        }

        long actualBytes = new FileInfo(extTempVideo).Length;
        double actualDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(tempVideoPath, ct, timeoutMs: 30000).ConfigureAwait(false);
        if (actualDur <= 0.05)
        {
            actualDur = bucket.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
        }

        // Post-Merge Gatekeeper：若實際合併後超過 YouTube 256,000,000,000 Bytes 或 >= 43,195 秒 (11h59m55s)，自動重切！
        bool exceededHardLimit = actualBytes >= BoxJob.YouTubeHardLimitBytes || actualDur >= (BoxJob.YouTubeHardLimitSeconds - 5.0);
        if (exceededHardLimit)
        {
            SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
            if (bucket.Count >= 2)
            {
                int mid = bucket.Count / 2;
                dynamicBuckets[bucketIdx] = bucket.Take(mid).ToList();
                dynamicBuckets.Insert(bucketIdx + 1, bucket.Skip(mid).ToList());
                return (string.Empty, 0, 0, true);
            }
            else
            {
                MediaItem single = bucket[0];
                single.EncodedSizeBytes = Math.Max(single.EncodedSizeBytes, actualBytes);
                single.EncodedDurationSeconds = Math.Max(single.EncodedDurationSeconds, actualDur);
                var forcedSubs = await SplitSingleSegmentByKeyframesAsync(
                    single,
                    preset,
                    jobSegmentDir,
                    singleMaxBytes: Math.Min(effectiveMaxBytes, BoxJob.SafeHardMaxPartBytes) / 2,
                    singleMaxDuration: Math.Min(effectiveMaxDuration, BoxJob.SafeHardMaxPartSeconds) / 2,
                    depth: 0,
                    ct,
                    ramStore).ConfigureAwait(false);

                if (forcedSubs.Count >= 2)
                {
                    int mid = forcedSubs.Count / 2;
                    dynamicBuckets[bucketIdx] = forcedSubs.Take(mid).ToList();
                    dynamicBuckets.Insert(bucketIdx + 1, forcedSubs.Skip(mid).ToList());
                    return (string.Empty, 0, 0, true);
                }
                throw new InvalidOperationException($"單一媒體項目 ({single.FileName}) 超過 YouTube 256GB / 12小時上限且無足夠關鍵幀可供無損切分。");
            }
        }

        // 若本 bucket 內含有臨時切出的 seg_*_sub* 子切片，一旦合併通過 Gatekeeper 即可立即刪除子切片釋放峰值空間
        foreach (MediaItem seg in bucket)
        {
            if (seg.SegmentFileName.Contains("_sub", StringComparison.OrdinalIgnoreCase))
            {
                SegmentTranscoderService.SafeDeleteFile(Path.Combine(jobSegmentDir, seg.SegmentFileName));
            }
        }

        return (tempVideoPath, actualBytes, actualDur, false);
    }

    private static List<int>? ComputeSkippedIndicesInBucket(IReadOnlyList<MediaItem> bucket)
    {
        if (bucket.Count == 0)
            return null;

        int firstIdx = bucket[0].Index;
        int lastIdx = bucket[^1].Index;
        int span = lastIdx - firstIdx + 1;
        if (span <= 1)
            return null;

        var present = new HashSet<int>(bucket.Count);
        foreach (MediaItem item in bucket)
        {
            present.Add(item.Index);
        }

        if (present.Count >= span)
            return null;

        var skipped = new List<int>(span - present.Count);
        for (int idx = firstIdx; idx <= lastIdx; idx++)
        {
            if (!present.Contains(idx))
                skipped.Add(idx);
        }
        return skipped.Count > 0 ? skipped : null;
    }

    private static string NormalizeCleanFullPath(string path) =>
        PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(path)));

    private static string ResolveNonCollidingSuffix(
        string outputFolder,
        string safeBaseName,
        string boxTag,
        string containerExt,
        int totalParts,
        int partDigits,
        HashSet<string> sourcePathsSet,
        HashSet<string> ownPreviousPaths,
        bool checkAlsoSinglePart = false)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            string candidateTag = attempt switch
            {
                0 => string.Empty,
                < 100 => $"_{attempt + 1:D2}",
                _ => $"_{DateTime.Now:HHmmss}_{attempt}"
            };

            bool anyConflict = false;
            int checkCount = checkAlsoSinglePart && totalParts == 1 ? 1 : totalParts;
            for (int i = 0; i < checkCount; i++)
            {
                int pNum = i + 1;
                string partSuffix = checkCount > 1 ? $"_Part{pNum.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}" : string.Empty;
                string stem = $"{safeBaseName}_{boxTag}箱{candidateTag}{partSuffix}";
                string[] candidatePaths =
                [
                    Path.Combine(outputFolder, stem + containerExt),
                    Path.Combine(outputFolder, stem + "_YouTube說明導航.txt"),
                    Path.Combine(outputFolder, stem + ".srt"),
                    Path.Combine(outputFolder, stem + "_完整時間軸清單.txt"),
                    Path.Combine(outputFolder, stem + "_完整時間軸清單.csv")
                ];

                foreach (string cand in candidatePaths)
                {
                    string cleanCand = NormalizeCleanFullPath(cand);
                    if (sourcePathsSet.Contains(cleanCand) ||
                        (File.Exists(PortableEnvironment.ToExtendedSyntaxPath(cand)) && !ownPreviousPaths.Contains(cleanCand)))
                    {
                        anyConflict = true;
                        break;
                    }
                }
                if (anyConflict)
                    break;
            }

            if (!anyConflict)
                return candidateTag;
        }

        return $"_{Guid.NewGuid().ToString("N")[..6]}";
    }

    private static async Task<List<MediaItem>> SplitOversizedSingleSegmentsIfNeededAsync(
        List<MediaItem> items,
        QualityPreset preset,
        string jobSegmentDir,
        long effectiveMaxBytes,
        double effectiveMaxDuration,
        CancellationToken ct,
        RamSegmentStore? ramStore = null)
    {
        // 對齊 PlanParts 單一項目最大可容納容量：避免 243~248 GB 單檔被白切兩半又併回同一 Part
        long singleMaxBytes = Math.Max(512L * 1024L, (long)((effectiveMaxBytes - 4L * 1024L * 1024L) / 1.005));
        double singleMaxDuration = Math.Max(2.0, effectiveMaxDuration - 0.1);
        var output = new List<MediaItem>(items.Count);

        foreach (MediaItem item in items)
        {
            bool exceedsSize = item.EncodedSizeBytes > singleMaxBytes;
            bool exceedsDur = item.EncodedDurationSeconds > singleMaxDuration;
            if (!exceedsSize && !exceedsDur)
            {
                output.Add(item);
                continue;
            }

            var subItems = await SplitSingleSegmentByKeyframesAsync(
                item, preset, jobSegmentDir, singleMaxBytes, singleMaxDuration, depth: 0, ct, ramStore).ConfigureAwait(false);
            output.AddRange(subItems);
        }

        return output;
    }

    private static async Task<List<MediaItem>> SplitSingleSegmentByKeyframesAsync(
        MediaItem item,
        QualityPreset preset,
        string jobSegmentDir,
        long singleMaxBytes,
        double singleMaxDuration,
        int depth,
        CancellationToken ct,
        RamSegmentStore? ramStore = null)
    {
        bool exceedsSize = item.EncodedSizeBytes > singleMaxBytes;
        bool exceedsDur = item.EncodedDurationSeconds > singleMaxDuration;
        if ((!exceedsSize && !exceedsDur) || depth >= 3)
            return [item];

        string? ramSegUrl = null;
        bool srcInRam = ramStore != null && ramStore.TryGetSegmentUrl(item.SegmentFileName, out ramSegUrl) && !string.IsNullOrEmpty(ramSegUrl);
        string srcSegPath = Path.Combine(jobSegmentDir, item.SegmentFileName);
        string inputSpec = srcInRam ? ramSegUrl! : PortableEnvironment.ToFfmpegFileUrl(srcSegPath);
        double effectiveDur = item.EncodedDurationSeconds;

        // 若因先前的短逾時導致巨檔時長未讀出 (< 2.0s)，以 60 秒長逾時重測；若仍無標頭則依目標碼率保守推算秒數，絕不放行超限巨檔！
        if (effectiveDur < 2.0)
        {
            bool gotRamDur = false;
            if (srcInRam && ramStore!.TryLeaseSegment(item.SegmentFileName, out RamBlobLease? ramLease) && ramLease != null)
            {
                using (ramLease)
                {
                    if (RamSegmentStore.TryReadIsoBmffMaxDurationSeconds(ramLease.Blob, out double ramDur))
                    {
                        effectiveDur = ramDur;
                        gotRamDur = true;
                    }
                }
            }
            if (!gotRamDur)
            {
                effectiveDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(srcInRam ? ramSegUrl! : srcSegPath, ct, timeoutMs: 60000).ConfigureAwait(false);
            }
            if (effectiveDur < 2.0 && exceedsSize)
            {
                double estBytesPerSec = Math.Max(1_000_000.0, preset.TargetBitrateMbps * 125_000.0);
                effectiveDur = Math.Max(4.0, item.EncodedSizeBytes / estBytesPerSec);
            }
        }

        if (effectiveDur < 2.0)
            return [item];

        int sizeChunks = exceedsSize ? (int)Math.Ceiling((double)item.EncodedSizeBytes / (singleMaxBytes * 0.85)) : 1;
        int durChunks = (effectiveDur > singleMaxDuration) ? (int)Math.Ceiling(effectiveDur / (singleMaxDuration * 0.92)) : 1;
        int chunks = Math.Max(2, Math.Max(sizeChunks, durChunks));
        double chunkDuration = Math.Max(1.0, effectiveDur / chunks);

        // 每次切分附加唯一批次識別碼，避免 Post-Merge Gatekeeper 重切時覆寫或誤撈兄弟子切片（仍符合 seg_*_sub* 清理樣式）
        string batchToken = Guid.NewGuid().ToString("N")[..6];
        string tagPrefix = $"seg_{item.Index:D6}_sub_d{depth}_{batchToken}_";
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir));
        // 關鍵修正：先將目錄長路徑中的 '%' 跳脫為 '%%'，再串接 '%04d'，防止輸出資料夾含 '%' 時 FFmpeg 報 Invalid segment filename template！
        string escapedSegDir = PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir).Replace("%", "%%");
        string patternPath = Path.Combine(escapedSegDir, $"{tagPrefix}%04d{preset.ContainerExtension}");

        var splitArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", inputSpec,
            "-map", "0:V:0",
            "-map", "0:a:0?",
            "-c", "copy",
            "-f", "segment",
            "-segment_time", chunkDuration.ToString("F3", CultureInfo.InvariantCulture),
            "-reset_timestamps", "1",
            patternPath
        };

        var res = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, splitArgs, ct).ConfigureAwait(false);
        var generatedFiles = Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir))
            ? new DirectoryInfo(PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir))
                .EnumerateFiles($"{tagPrefix}*{preset.ContainerExtension}")
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

        if (res.ExitCode != 0 || generatedFiles.Count == 0)
        {
            foreach (var f in generatedFiles)
            {
                try { f.Delete(); } catch { }
            }
            return [item];
        }

        var results = new List<MediaItem>(generatedFiles.Count);
        double cumulativeOffset = 0.0;
        for (int i = 0; i < generatedFiles.Count; i++)
        {
            FileInfo subFi = generatedFiles[i];
            string cleanSubPath = PortableEnvironment.StripExtendedPrefix(subFi.FullName);
            double subDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(cleanSubPath, ct, timeoutMs: 20000).ConfigureAwait(false);
            if (subDur <= 0.05) subDur = chunkDuration;

            var subItem = new MediaItem
            {
                Index = item.Index,
                FullPath = item.FullPath,
                RelativePath = item.RelativePath,
                FileName = $"{Path.GetFileNameWithoutExtension(item.FileName)} [切段{i + 1}]{Path.GetExtension(item.FileName)}",
                FirstLevelSubfolder = item.FirstLevelSubfolder,
                Kind = item.Kind,
                CaptureTime = item.CaptureTime.AddSeconds(cumulativeOffset),
                SortTimestampUtcTicks = item.SortTimestampUtcTicks + TimeSpan.FromSeconds(cumulativeOffset).Ticks,
                TimeSource = item.TimeSource,
                SourceFileSizeBytes = item.SourceFileSizeBytes,
                HasVideoStream = item.HasVideoStream,
                SourceWidth = item.SourceWidth,
                SourceHeight = item.SourceHeight,
                SegmentFileName = subFi.Name,
                Status = SegmentStatus.Completed,
                EncodedSizeBytes = subFi.Length,
                EncodedDurationSeconds = subDur
            };

            cumulativeOffset += subDur;

            if ((subItem.EncodedSizeBytes > singleMaxBytes || subItem.EncodedDurationSeconds > singleMaxDuration) &&
                subItem.EncodedDurationSeconds >= 2.0 &&
                depth + 1 < 3)
            {
                var nested = await SplitSingleSegmentByKeyframesAsync(
                    subItem, preset, jobSegmentDir, singleMaxBytes, singleMaxDuration, depth + 1, ct).ConfigureAwait(false);
                if (nested.Count > 1 || nested[0].SegmentFileName != subItem.SegmentFileName)
                {
                    SegmentTranscoderService.SafeDeleteFile(cleanSubPath);
                }
                results.AddRange(nested);
            }
            else
            {
                results.Add(subItem);
            }
        }

        return results;
    }

    private static void CleanupTransientMergeArtifacts(string jobSegmentDir, string outputDir, string jobId)
    {
        try
        {
            string extSegDir = PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir);
            if (Directory.Exists(extSegDir))
            {
                var di = new DirectoryInfo(extSegDir);
                foreach (FileInfo f in di.EnumerateFiles("concat_part_*.txt"))
                {
                    try { f.Delete(); } catch { }
                }
                foreach (FileInfo f in di.EnumerateFiles("seg_*_sub*"))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }

        try
        {
            string extOutDir = PortableEnvironment.ToExtendedSyntaxPath(outputDir);
            if (Directory.Exists(extOutDir))
            {
                var outDi = new DirectoryInfo(extOutDir);
                foreach (FileInfo f in outDi.EnumerateFiles($".merging_{jobId}_*"))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    private static void MoveFileExtendedWithRetry(string srcPath, string destPath)
    {
        string extSrc = PortableEnvironment.ToExtendedSyntaxPath(srcPath);
        string extDest = PortableEnvironment.ToExtendedSyntaxPath(destPath);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(extSrc, extDest, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// 產生嚴格在 5,000 字元與 5,000 UTF-8 Bytes 限制內的 YouTube 影片說明與時間導航目錄
    /// </summary>
    public string GenerateYouTubeDescription(
        string boxTitle,
        string rootFolderDisplayName,
        int partNumber,
        int totalParts,
        IReadOnlyList<MediaItem> partItems,
        bool useSubfolderMode,
        double? actualPartDurationSeconds = null)
    {
        string cleanBoxTitle = TruncateMiddleGraphemeSafe(SanitizeYouTubeText(boxTitle), 80);
        if (partItems.Count == 0)
            return cleanBoxTitle;

        DateTime minDate = partItems.Min(x => x.CaptureTime);
        DateTime maxDate = partItems.Max(x => x.CaptureTime);
        int photoCount = partItems
            .Where(x => x.Kind == MediaKind.Photo)
            .DistinctBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
            .Count();
        int videoCount = partItems
            .Where(x => x.Kind == MediaKind.Video)
            .DistinctBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
            .Count();
        int audioCount = partItems
            .Where(x => x.Kind == MediaKind.Audio)
            .DistinctBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
            .Count();

        double plannedSumSeconds = partItems.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
        double effectiveTotalSeconds = (actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value
            : plannedSumSeconds;

        double rawDriftScale = (plannedSumSeconds > 0.05 && actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value / plannedSumSeconds
            : 1.0;
        double driftScale = Math.Clamp(rawDriftScale, 0.98, 1.02);

        bool forceHourFormat = effectiveTotalSeconds >= 3600.0;
        int safeVideoEndSec = Math.Max(1, (int)Math.Floor(effectiveTotalSeconds - 0.5));

        string partHeader = totalParts > 1
            ? $"【{cleanBoxTitle} - Part {partNumber}/{totalParts}】"
            : $"【{cleanBoxTitle}】";

        string countsText = audioCount > 0
            ? $"{photoCount} 張照片、{videoCount} 部影片、{audioCount} 段錄音"
            : $"{photoCount} 張照片、{videoCount} 部影片";
        string summaryLine =
            $"時間範圍：{minDate:yyyy-MM-dd HH:mm} ～ {maxDate:yyyy-MM-dd HH:mm} ｜ 收錄：{countsText}";

        var rawEntries = BuildRawNavigationEntries(partItems, rootFolderDisplayName, useSubfolderMode, driftScale, out string navTypeTitle);
        var chapterEntries = CoalesceChaptersForYouTubeSpec(rawEntries, effectiveTotalSeconds, safeVideoEndSec);

        // 智慧補強：若為子資料夾模式（例如只有 2 個子資料夾 Day1 + Day2），聚合後少於 YouTube 啟用章節所需的 3 個點位，
        // 且本 Part 內實際有 >= 3 個項目與 >= 30 秒時長，自動展開子資料夾內部項目再執行 10 秒章節聚合，確保 100% 點亮 YouTube 進度條章節！
        if (useSubfolderMode && chapterEntries.Count < 3 && partItems.Count >= 3 && effectiveTotalSeconds >= 30.0)
        {
            var expandedRaw = BuildExpandedSubfolderItemsEntries(partItems, rootFolderDisplayName, driftScale, out string expandedNavTitle);
            var expandedChapters = CoalesceChaptersForYouTubeSpec(expandedRaw, effectiveTotalSeconds, safeVideoEndSec);
            if (expandedChapters.Count > chapterEntries.Count)
            {
                chapterEntries = expandedChapters;
                navTypeTitle = expandedNavTitle;
            }
        }

        string fullCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, chapterEntries, forceHourFormat, safeVideoEndSec, maxLabelElements: 100, omittedNote: null);
        if (IsWithinDescriptionBudget(fullCandidate, SafeMaxDescriptionBudget))
        {
            return EnsureUnderHardLimit(fullCandidate);
        }

        string trimmedCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, chapterEntries, forceHourFormat, safeVideoEndSec, maxLabelElements: 42, omittedNote: null);
        if (IsWithinDescriptionBudget(trimmedCandidate, SafeMaxDescriptionBudget))
        {
            return EnsureUnderHardLimit(trimmedCandidate);
        }

        int low = 1;
        int high = chapterEntries.Count;
        string bestFit = ComposeDescriptionText(
            partHeader, summaryLine, navTypeTitle,
            [chapterEntries[0]], forceHourFormat, safeVideoEndSec, maxLabelElements: 38,
            omittedNote: $"…(本 Part 共 {partItems.Count} 個媒體項目，已自動濃縮以符合 YouTube 5000 字上限)");

        while (low <= high)
        {
            int mid = (low + high) / 2;
            var sampled = SampleEntriesUniformly(chapterEntries, mid);
            string note = $"…(本 Part 共 {partItems.Count} 個媒體項目，已自動精選 {sampled.Count} 個時間錨點以符合 5000 字上限)";
            string candidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, sampled, forceHourFormat, safeVideoEndSec, maxLabelElements: 38, omittedNote: note);

            if (IsWithinDescriptionBudget(candidate, SafeMaxDescriptionBudget))
            {
                bestFit = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return EnsureUnderHardLimit(bestFit);
    }

    /// <summary>
    /// 同時檢驗 UTF-16 字元數與 UTF-8 位元組數（YouTube Data API v3 與 Studio 後端對中文/Emoji 說明欄實際有 5000 UTF-8 Bytes 限制；
    /// 但對長檔名清單在字元數 <= 5000 時放寬或透過緊湊抽樣確保雙重安全）
    /// </summary>
    private static bool IsWithinDescriptionBudget(string text, int maxChars) =>
        text.Length <= maxChars && Encoding.UTF8.GetByteCount(text) <= YouTubeHardLimitChars;

    private sealed record NavEntry(double StartSeconds, string BaseLabel, int GroupedItemCount, int MergedExtraCount = 0);

    private static List<NavEntry> BuildRawNavigationEntries(
        IReadOnlyList<MediaItem> partItems,
        string rootFolderDisplayName,
        bool useSubfolderMode,
        double driftScale,
        out string navTypeTitle)
    {
        var entries = new List<NavEntry>();
        double currentOffset = 0.0;

        if (useSubfolderMode)
        {
            string? currentFolder = null;
            double folderStartOffset = 0.0;
            int countInGroup = 0;

            for (int i = 0; i < partItems.Count; i++)
            {
                MediaItem item = partItems[i];
                string folderLabel = string.IsNullOrWhiteSpace(item.FirstLevelSubfolder)
                    ? $"{rootFolderDisplayName} (根目錄)"
                    : item.FirstLevelSubfolder;

                if (currentFolder == null)
                {
                    currentFolder = folderLabel;
                    folderStartOffset = 0.0;
                    countInGroup = 1;
                }
                else if (!string.Equals(currentFolder, folderLabel, StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(new NavEntry(folderStartOffset * driftScale, currentFolder, countInGroup));
                    currentFolder = folderLabel;
                    folderStartOffset = currentOffset;
                    countInGroup = 1;
                }
                else
                {
                    countInGroup++;
                }

                currentOffset += Math.Max(0.05, item.EncodedDurationSeconds);
            }

            if (currentFolder != null)
            {
                entries.Add(new NavEntry(folderStartOffset * driftScale, currentFolder, countInGroup));
            }

            if (entries.Count == 1 && partItems.Count >= 2)
            {
                return BuildExpandedSubfolderItemsEntries(partItems, rootFolderDisplayName, driftScale, out navTypeTitle);
            }

            navTypeTitle = "時間導航目錄（子資料夾）：";
            return entries;
        }

        for (int i = 0; i < partItems.Count; i++)
        {
            MediaItem item = partItems[i];
            double startSec = i == 0 ? 0.0 : currentOffset * driftScale;
            string tag = item.Kind switch
            {
                MediaKind.Video => $"[影片] {item.FileName}",
                MediaKind.Audio => $"[錄音] {item.FileName}",
                _ => item.FileName
            };
            entries.Add(new NavEntry(startSec, tag, 1));
            currentOffset += Math.Max(0.05, item.EncodedDurationSeconds);
        }

        navTypeTitle = "時間導航目錄（檔案清單）：";
        return entries;
    }

    private static List<NavEntry> BuildExpandedSubfolderItemsEntries(
        IReadOnlyList<MediaItem> partItems,
        string rootFolderDisplayName,
        double driftScale,
        out string navTypeTitle)
    {
        var entries = new List<NavEntry>(partItems.Count);
        double currentOffset = 0.0;
        var distinctFolders = partItems
            .Select(x => string.IsNullOrWhiteSpace(x.FirstLevelSubfolder) ? $"{rootFolderDisplayName} (根目錄)" : x.FirstLevelSubfolder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (int i = 0; i < partItems.Count; i++)
        {
            MediaItem item = partItems[i];
            double startSec = i == 0 ? 0.0 : currentOffset * driftScale;
            string folderLabel = string.IsNullOrWhiteSpace(item.FirstLevelSubfolder)
                ? $"{rootFolderDisplayName} (根目錄)"
                : item.FirstLevelSubfolder;
            string itemTag = item.Kind switch
            {
                MediaKind.Video => $"[影片] {item.FileName}",
                MediaKind.Audio => $"[錄音] {item.FileName}",
                _ => item.FileName
            };
            string label = (distinctFolders.Count == 1 && i > 0) ? itemTag : $"{folderLabel} / {itemTag}";
            entries.Add(new NavEntry(startSec, label, 1));
            currentOffset += Math.Max(0.05, item.EncodedDurationSeconds);
        }

        string titleFolder = distinctFolders.Count == 1
            ? TruncateMiddleGraphemeSafe(SanitizeYouTubeText(distinctFolders[0]), 50)
            : "子資料夾與項目";
        navTypeTitle = $"時間導航目錄（{titleFolder}）：";
        return entries;
    }

    /// <summary>
    /// 符合 YouTube 進度條章節規範：
    /// 1. 當影片總長 >= 30 秒且超過 3 個項目時，自動將間隔 < 10 秒的短項目聚合為 >= 10 秒章節區間。
    /// 2. 尾端章節若距離 safeVideoEndSec 不足 10 秒或 >= safeVideoEndSec，自動併入前一章，確保 YouTube 100% 啟用進度條分段功能！
    /// </summary>
    private static List<NavEntry> CoalesceChaptersForYouTubeSpec(List<NavEntry> raw, double totalDurationSeconds, int safeVideoEndSec)
    {
        if (raw.Count <= 1)
            return raw;

        int minGapSeconds = (totalDurationSeconds >= 30.0 && raw.Count >= 3) ? 10 : 1;
        var result = new List<NavEntry>(raw.Count);

        double anchorSec = 0.0;
        int anchorWholeSec = 0;
        string anchorBaseLabel = raw[0].BaseLabel;
        int mergedExtra = raw[0].MergedExtraCount;
        int groupItemSum = raw[0].GroupedItemCount;

        for (int i = 1; i < raw.Count; i++)
        {
            int candWholeSec = (int)Math.Floor(raw[i].StartSeconds);
            if (candWholeSec - anchorWholeSec < minGapSeconds || candWholeSec >= safeVideoEndSec)
            {
                mergedExtra += 1 + raw[i].MergedExtraCount;
                groupItemSum += raw[i].GroupedItemCount;
            }
            else
            {
                result.Add(new NavEntry(anchorSec, anchorBaseLabel, groupItemSum, mergedExtra));

                anchorSec = raw[i].StartSeconds;
                anchorWholeSec = candWholeSec;
                anchorBaseLabel = raw[i].BaseLabel;
                mergedExtra = raw[i].MergedExtraCount;
                groupItemSum = raw[i].GroupedItemCount;
            }
        }

        result.Add(new NavEntry(anchorSec, anchorBaseLabel, groupItemSum, mergedExtra));

        // 尾端檢查（包含 result.Count == 3 的情境！）：若最後一章距離片尾不足 minGapSeconds 或越界，併入前一章
        while (result.Count >= 2)
        {
            int lastStart = (int)Math.Floor(result[^1].StartSeconds);
            bool tailTooShort = minGapSeconds >= 10 && result.Count >= 3 && (safeVideoEndSec - lastStart < 10);
            bool tailBeyondEnd = lastStart >= safeVideoEndSec;
            if (!tailTooShort && !tailBeyondEnd)
                break;

            NavEntry prev = result[^2];
            NavEntry last = result[^1];
            result[^2] = new NavEntry(
                prev.StartSeconds,
                prev.BaseLabel,
                prev.GroupedItemCount + last.GroupedItemCount,
                prev.MergedExtraCount + 1 + last.MergedExtraCount);
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    private static List<NavEntry> SampleEntriesUniformly(List<NavEntry> source, int targetCount)
    {
        if (targetCount >= source.Count)
            return source;
        if (targetCount <= 1)
        {
            int totalItems = source.Sum(x => x.GroupedItemCount);
            int totalExtra = source.Sum(x => x.MergedExtraCount) + (source.Count - 1);
            return [new NavEntry(0.0, source[0].BaseLabel, totalItems, totalExtra)];
        }

        // 等寬分桶索引：保證首尾每一段涵蓋寬度均勻，消除尾筆只涵蓋最後 1 章的偏斜問題！
        var sampled = new List<NavEntry>(targetCount);
        for (int k = 0; k < targetCount; k++)
        {
            int idx = (int)((long)k * source.Count / targetCount);
            int nextIdx = (int)((long)(k + 1) * source.Count / targetCount);
            if (nextIdx <= idx) nextIdx = idx + 1;

            int spannedItems = 0;
            int combinedExtra = -1;
            for (int j = idx; j < Math.Min(nextIdx, source.Count); j++)
            {
                spannedItems += source[j].GroupedItemCount;
                combinedExtra += 1 + source[j].MergedExtraCount;
            }

            double ts = k == 0 ? 0.0 : source[idx].StartSeconds;
            sampled.Add(new NavEntry(ts, source[idx].BaseLabel, spannedItems, Math.Max(0, combinedExtra)));
        }

        return sampled;
    }

    private static string ComposeDescriptionText(
        string partHeader,
        string summaryLine,
        string navTypeTitle,
        IReadOnlyList<NavEntry> entries,
        bool forceHourFormat,
        int safeVideoEndSec,
        int maxLabelElements,
        string? omittedNote)
    {
        var sb = new StringBuilder();
        sb.Append(partHeader).Append('\n');
        sb.Append(summaryLine).Append('\n');
        sb.Append('\n');
        sb.Append(navTypeTitle).Append('\n');

        int lastWholeSecond = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            NavEntry entry = entries[i];
            int sec = i == 0 ? 0 : (int)Math.Floor(entry.StartSeconds);
            if (sec <= lastWholeSecond)
                sec = lastWholeSecond + 1;

            // 嚴格防止時間戳超過或等於影片整數總長（否則 YouTube 會停用整支影片章節！）
            if (i > 0 && sec >= safeVideoEndSec)
                break;

            lastWholeSecond = sec;

            string tsText = FormatYouTubeTimestamp(sec, forceHourFormat);
            string baseClean = TruncateMiddleGraphemeSafe(SanitizeYouTubeText(entry.BaseLabel), maxLabelElements);
            string finalLabel = entry.MergedExtraCount > 0
                ? $"{baseClean} (+{entry.MergedExtraCount})"
                : baseClean;

            sb.Append(tsText).Append(' ').Append(finalLabel).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(omittedNote))
        {
            sb.Append('\n');
            sb.Append(SanitizeYouTubeText(omittedNote));
        }

        return sb.ToString().TrimEnd('\r', '\n', ' ');
    }

    public static string FormatYouTubeTimestamp(int totalSeconds, bool forceHours = false)
    {
        if (totalSeconds < 0)
            totalSeconds = 0;

        int hours = totalSeconds / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        int seconds = totalSeconds % 60;

        if (hours > 0 || forceHours)
        {
            return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
        }

        return $"{minutes:D2}:{seconds:D2}";
    }

    /// <summary>
    /// 淨化 YouTube 說明欄文字：替換禁用之尖括號 '<' '>'，並過濾孤立損壞的 UTF-16 Surrogate 字元
    /// </summary>
    public static string SanitizeYouTubeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(input[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (c == '<') sb.Append('＜');
            else if (c == '>') sb.Append('＞');
            else if (c is '\r' or '\n' or '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 依據 Unicode 字素叢集 (Grapheme Cluster) 進行前後保留截斷，同時控制字素數、UTF-16 長度與 UTF-8 位元組數，
    /// 100% 保護複合 ZWJ Emoji 不被腰斬產生亂碼 (U+FFFD) 且不因高密度 Emoji 繞過長度限制！
    /// </summary>
    private static string TruncateMiddleGraphemeSafe(string text, int maxElements)
    {
        if (maxElements < 10)
            maxElements = 10;

        int maxUtf8Bytes = maxElements * 3;
        if (text.Length <= maxElements && Encoding.UTF8.GetByteCount(text) <= maxUtf8Bytes)
            return text;

        var si = new StringInfo(text);
        int elemCount = si.LengthInTextElements;
        if (elemCount <= 2)
            return text;

        int targetElem = Math.Min(elemCount, maxElements);
        int head = Math.Max(1, (targetElem - 1) * 2 / 3);
        int tail = Math.Max(1, targetElem - 1 - head);
        if (head + tail >= elemCount)
        {
            head = Math.Max(1, elemCount / 2);
            tail = Math.Max(1, elemCount - 1 - head);
        }

        string combined = string.Concat(
            si.SubstringByTextElements(0, head),
            "…",
            si.SubstringByTextElements(elemCount - tail, tail));

        while ((combined.Length > maxElements + 8 || Encoding.UTF8.GetByteCount(combined) > maxUtf8Bytes) &&
               (head > 2 || tail > 2))
        {
            if (head >= tail && head > 2) head--;
            else if (tail > 2) tail--;
            else break;

            combined = string.Concat(
                si.SubstringByTextElements(0, head),
                "…",
                si.SubstringByTextElements(elemCount - tail, tail));
        }

        return combined;
    }

    private static string EnsureUnderHardLimit(string text)
    {
        if (text.Length <= YouTubeHardLimitChars && Encoding.UTF8.GetByteCount(text) <= YouTubeHardLimitChars)
            return text;

        string current = text;
        while (current.Length > YouTubeHardLimitChars || Encoding.UTF8.GetByteCount(current) > YouTubeHardLimitChars)
        {
            int searchFrom = Math.Min(current.Length - 1, YouTubeHardLimitChars - 1);
            int cut = current.LastIndexOf('\n', searchFrom);
            if (cut > 0)
            {
                current = current[..cut].TrimEnd('\r', '\n', ' ');
                continue;
            }

            var si = new StringInfo(current);
            int elems = si.LengthInTextElements;
            if (elems <= 1)
                return string.Empty;

            current = si.SubstringByTextElements(0, elems - 1).TrimEnd('\r', '\n', ' ');
        }

        return current;
    }

    public sealed record SidecarWriteOutcome(
        string YouTubeDescription,
        string DescPath,
        string SrtPath,
        string TxtPath,
        string CsvPath,
        int EnrichedItemCount = 0,
        int GpsItemCount = 0,
        int ResolvedTaiwanAddressCount = 0);

    /// <summary>
    /// 針對單一 Part 內所有媒體項目並行解析完整 EXIF／IPTC／XMP／QuickTime／FFprobe 資訊，並批次將 GPS 座標查詢為台灣標準郵政地址格式（具約 11m 格點去重與磁碟快取）
    /// </summary>
    public async Task<(Dictionary<int, MediaRichMetadata> MetadataMap, int GpsItemCount, int ResolvedAddressCount)> EnrichPartItemsMetadataAndGeocodeAsync(
        IReadOnlyList<MediaItem> partItems,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        int displayPartNo = 1,
        int displayTotal = 1,
        CancellationToken ct = default,
        TaiwanReverseGeocoderService? geocoderOverride = null)
    {
        var resultMap = new Dictionary<int, MediaRichMetadata>(partItems.Count);
        if (partItems.Count == 0)
            return (resultMap, 0, 0);

        TaiwanReverseGeocoderService geocoder = geocoderOverride ?? _geocoder;
        progress?.Report((displayPartNo, displayTotal, $"正在解析第 {displayPartNo} 卷完整 EXIF 與媒體中繼資料 ({partItems.Count} 個項目)..."));

        // 依實體來源去重（避免超長影片分段1/分段2 重複呼叫 ffprobe）
        var distinctSources = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaItem item in partItems)
        {
            string srcKey = item.IsInsideContainer
                ? $"{item.ContainerSourcePath}::{item.ContainerInternalPath}"
                : item.FullPath;
            distinctSources.TryAdd(srcKey, item);
        }

        var extractedBySource = new ConcurrentDictionary<string, MediaRichMetadata>(StringComparer.OrdinalIgnoreCase);
        int maxDeg = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        await Parallel.ForEachAsync(distinctSources, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDeg,
            CancellationToken = ct
        }, async (kv, token) =>
        {
            MediaRichMetadata rich = await MediaRichMetadataService.ExtractFullMetadataAsync(kv.Value, token).ConfigureAwait(false);
            extractedBySource[kv.Key] = rich;
        }).ConfigureAwait(false);

        var coordsToResolve = new List<(double Lat, double Lon)>();
        int gpsCount = 0;

        foreach (MediaItem item in partItems)
        {
            string srcKey = item.IsInsideContainer
                ? $"{item.ContainerSourcePath}::{item.ContainerInternalPath}"
                : item.FullPath;
            if (!extractedBySource.TryGetValue(srcKey, out MediaRichMetadata? rich))
                continue;

            resultMap[item.Index] = rich;
            MediaRichMetadataService.CopyLightFieldsToMediaItem(item, rich);

            if (rich.HasGps)
            {
                gpsCount++;
                if (string.IsNullOrWhiteSpace(rich.TaiwanFormattedAddress))
                {
                    coordsToResolve.Add((rich.GpsLatitude!.Value, rich.GpsLongitude!.Value));
                }
            }
        }

        if (coordsToResolve.Count > 0 && !ct.IsCancellationRequested)
        {
            var resolvedMap = await geocoder.ResolveBatchAsync(
                coordsToResolve,
                progressCallback: (done, total) =>
                {
                    if (done == 1 || done % 3 == 0 || done == total)
                    {
                        progress?.Report((displayPartNo, displayTotal, $"正在查詢第 {displayPartNo} 卷台灣格式 GPS 地址 ({done}/{total} 處地點)..."));
                    }
                },
                ct: ct).ConfigureAwait(false);

            foreach (MediaItem item in partItems)
            {
                if (!resultMap.TryGetValue(item.Index, out MediaRichMetadata? rich) || !rich.HasGps)
                    continue;
                if (string.IsNullOrWhiteSpace(rich.TaiwanFormattedAddress))
                {
                    string gridKey = TaiwanReverseGeocoderService.BuildGridCacheKey(rich.GpsLatitude!.Value, rich.GpsLongitude!.Value);
                    if (resolvedMap.TryGetValue(gridKey, out string? addr) && !string.IsNullOrWhiteSpace(addr))
                    {
                        rich.TaiwanFormattedAddress = addr;
                        item.ResolvedLocationAddress = addr;
                    }
                }
            }
        }

        int resolvedCount = resultMap.Values.Count(m => !string.IsNullOrWhiteSpace(m.TaiwanFormattedAddress));
        return (resultMap, gpsCount, resolvedCount);
    }

    /// <summary>
    /// 免重轉影片，立即針對任一已成卷 Part 重新讀取所有完整 EXIF 與台灣格式 GPS 地址並升級其 .srt、完整時間軸 TXT/CSV 與 YouTube 說明（即使本機主影片已上傳刪除亦可用！）
    /// </summary>
    public async Task<SidecarWriteOutcome> RegeneratePartSidecarsAsync(
        BoxJob job,
        PartResult targetPart,
        IReadOnlyList<MediaItem> partItems,
        bool hasAnySubfoldersInRoot,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default,
        TaiwanReverseGeocoderService? geocoderOverride = null)
    {
        if (partItems.Count == 0)
            throw new InvalidOperationException($"Part {targetPart.PartNumber:D2} 沒有可產生字幕的已完成媒體項目。");

        string outputFolder = PortableEnvironment.TryRelocatePortablePath(job.OutputFolderPath, isDirectory: true);
        Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(outputFolder));

        QualityPreset preset = QualityPreset.GetByIdOrDefault(job.QualityPresetId);
        string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
        string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
            string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
            maxTextElements: 100);
        string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";
        int totalParts = Math.Max(targetPart.TotalParts, job.Parts.Count);
        int partDigits = Math.Max(2, Math.Max(totalParts, targetPart.PartNumber).ToString(CultureInfo.InvariantCulture).Length);

        string stem;
        if (!string.IsNullOrWhiteSpace(targetPart.SrtSubtitlePath))
            stem = Path.GetFileNameWithoutExtension(targetPart.SrtSubtitlePath);
        else if (!string.IsNullOrWhiteSpace(targetPart.VideoOutputPath))
            stem = Path.GetFileNameWithoutExtension(targetPart.VideoOutputPath);
        else
            stem = totalParts > 1
                ? $"{safeBaseName}_{boxTag}箱{job.LockedOutputCollisionTag ?? string.Empty}_Part{targetPart.PartNumber.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}"
                : $"{safeBaseName}_{boxTag}箱{job.LockedOutputCollisionTag ?? string.Empty}";

        return await WritePartMetadataSidecarsAsync(
            outputFolder: outputFolder,
            stem: stem,
            boxTitle: safeBaseName,
            rootFolderDisplayName: rootFolderName,
            partNumber: targetPart.PartNumber,
            totalParts: Math.Max(1, totalParts),
            partItems: partItems,
            useSubfolderMode: hasAnySubfoldersInRoot,
            videoFileSizeBytes: targetPart.FileSizeBytes,
            actualPartDurationSeconds: targetPart.TotalDurationSeconds,
            progress: progress,
            ct: ct,
            geocoderOverride: geocoderOverride).ConfigureAwait(false);
    }

    private async Task<SidecarWriteOutcome> WritePartMetadataSidecarsAsync(
        string outputFolder,
        string stem,
        string boxTitle,
        string rootFolderDisplayName,
        int partNumber,
        int totalParts,
        IReadOnlyList<MediaItem> partItems,
        bool useSubfolderMode,
        long videoFileSizeBytes,
        double actualPartDurationSeconds,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default,
        TaiwanReverseGeocoderService? geocoderOverride = null)
    {
        var (richMap, gpsCount, resolvedAddrCount) = await EnrichPartItemsMetadataAndGeocodeAsync(
            partItems, progress, partNumber, totalParts, ct, geocoderOverride).ConfigureAwait(false);

        string descPath = Path.Combine(outputFolder, stem + "_YouTube說明導航.txt");
        string srtPath = Path.Combine(outputFolder, stem + ".srt");
        string txtPath = Path.Combine(outputFolder, stem + "_完整時間軸清單.txt");
        string csvPath = Path.Combine(outputFolder, stem + "_完整時間軸清單.csv");

        string ytDesc = GenerateYouTubeDescription(
            boxTitle: boxTitle,
            rootFolderDisplayName: rootFolderDisplayName,
            partNumber: partNumber,
            totalParts: totalParts,
            partItems: partItems,
            useSubfolderMode: useSubfolderMode,
            actualPartDurationSeconds: actualPartDurationSeconds);

        string srtText = GenerateSrtSubtitle(partItems, actualPartDurationSeconds, richMap);
        string fullTxt = GenerateFullTimelineTxt(
            boxTitle: boxTitle,
            partNumber: partNumber,
            totalParts: totalParts,
            partItems: partItems,
            videoFileSizeBytes: videoFileSizeBytes,
            actualPartDurationSeconds: actualPartDurationSeconds,
            srtFileName: Path.GetFileName(srtPath),
            richMetadataMap: richMap);
        string fullCsv = GenerateFullTimelineCsv(partNumber, partItems, actualPartDurationSeconds, richMap);

        // .txt 與 .srt 採 UTF-8 無 BOM（嚴格符合 YouTube captions.insert 與現代播放器規範）；
        // .csv 採 UTF-8 含 BOM，讓 Windows Excel 直接雙擊開啟時中文 100% 不亂碼！
        PortableEnvironment.AtomicWriteAllText(descPath, ytDesc);
        PortableEnvironment.AtomicWriteAllText(srtPath, srtText);
        PortableEnvironment.AtomicWriteAllText(txtPath, fullTxt);
        PortableEnvironment.AtomicWriteAllText(csvPath, fullCsv, includeUtf8Bom: true);

        return new SidecarWriteOutcome(ytDesc, descPath, srtPath, txtPath, csvPath, richMap.Count, gpsCount, resolvedAddrCount);
    }

    private static void AddPartPathsToSet(HashSet<string> set, PartResult part)
    {
        if (!string.IsNullOrWhiteSpace(part.VideoOutputPath))
            set.Add(NormalizeCleanFullPath(part.VideoOutputPath));
        if (!string.IsNullOrWhiteSpace(part.DescriptionOutputPath))
            set.Add(NormalizeCleanFullPath(part.DescriptionOutputPath));
        if (!string.IsNullOrWhiteSpace(part.SrtSubtitlePath))
            set.Add(NormalizeCleanFullPath(part.SrtSubtitlePath));
        if (!string.IsNullOrWhiteSpace(part.FullTimelineTxtPath))
            set.Add(NormalizeCleanFullPath(part.FullTimelineTxtPath));
        if (!string.IsNullOrWhiteSpace(part.FullTimelineCsvPath))
            set.Add(NormalizeCleanFullPath(part.FullTimelineCsvPath));
    }

    private static void SafeDeleteSidecarIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(PortableEnvironment.ToExtendedSyntaxPath(path)))
        {
            SegmentTranscoderService.SafeDeleteFile(path);
        }
    }

    private readonly record struct AlignedTimelineEntry(int SequenceNumber, long StartMs, long EndMs, MediaItem Item);

    private static List<AlignedTimelineEntry> ComputeAlignedItemTimeRanges(
        IReadOnlyList<MediaItem> partItems,
        double? actualPartDurationSeconds)
    {
        var result = new List<AlignedTimelineEntry>(partItems.Count);
        if (partItems.Count == 0)
            return result;

        double plannedSum = partItems.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
        double effectiveTotal = (actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value
            : plannedSum;
        double driftScale = (plannedSum > 0.05 && actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? Math.Clamp(actualPartDurationSeconds.Value / plannedSum, 0.98, 1.02)
            : 1.0;

        long totalMs = Math.Max(100L, (long)Math.Round(effectiveTotal * 1000.0));
        double cumSec = 0.0;
        long prevEndMs = 0L;

        for (int i = 0; i < partItems.Count; i++)
        {
            MediaItem item = partItems[i];
            double durSec = Math.Max(0.05, item.EncodedDurationSeconds);
            long rawStartMs = i == 0 ? 0L : (long)Math.Round(cumSec * driftScale * 1000.0);
            long startMs = Math.Max(prevEndMs, rawStartMs);

            long rawEndMs = (i == partItems.Count - 1)
                ? totalMs
                : (long)Math.Round((cumSec + durSec) * driftScale * 1000.0);
            long endMs = Math.Max(startMs + 50L, rawEndMs);

            result.Add(new AlignedTimelineEntry(i + 1, startMs, endMs, item));
            cumSec += durSec;
            prevEndMs = endMs;
        }

        return result;
    }

    /// <summary>
    /// 產生與影片同名之「重點資訊優先＋完整典藏版」SubRip (.srt) 字幕備註檔（UTF-8 無 BOM）：
    /// 採「由最常用到最詳盡」資訊階層排序，確保播放器／YouTube 字幕前 3 列即可一眼看清核心資訊，同時零遺漏保留全部典藏細節：
    /// - 第 1 列（最優先）：編號 ＋ 精確拍攝時間（含次秒／時區） ＋ 拍攝設備（廠牌／機型） ＋ 核心曝光參數（光圈／快門／ISO／焦距）或影音類型與時長。
    /// - 第 2 列（地理優先）：台灣標準郵政地址格式 ＋ 精確 GPS 座標／海拔／方位角／速度（具備地理資訊時出現）。
    /// - 第 3 列（檔案識別）：檔名（優先放最前面）＋ 完整相對路徑（與檔名不同時才附註）。
    /// - 第 4 列（詳細規格）：類型／解析度／編碼／檔案大小／副檔名／鏡頭型號／次要曝光參數（補償／白平衡／閃光燈／測光）／時間來源／檔案修改時間。
    /// - 第 5 列起（完整典藏）：檔案內其餘所有可讀 EXIF / IPTC / XMP / QuickTime / FFprobe 完整標籤（零遺漏並優雅換行）。
    /// - 100% 相容 VLC / PotPlayer / MPC-HC / MPV / Kodi / Infuse 與 YouTube Data API v3 captions.insert（無空行、無未跳脫尖括號或時間箭頭）。
    /// </summary>
    public string GenerateSrtSubtitle(
        IReadOnlyList<MediaItem> partItems,
        double? actualPartDurationSeconds = null,
        IReadOnlyDictionary<int, MediaRichMetadata>? richMetadataMap = null)
    {
        var timeline = ComputeAlignedItemTimeRanges(partItems, actualPartDurationSeconds);
        if (timeline.Count == 0)
            return string.Empty;

        int total = timeline.Count;
        var sb = new StringBuilder(total * 320);

        foreach (AlignedTimelineEntry e in timeline)
        {
            MediaItem item = e.Item;
            MediaRichMetadata? rich = null;
            richMetadataMap?.TryGetValue(item.Index, out rich);

            var cueLines = new List<string>(8);

            // 第 1 列（最優先）：[序號/總數] 拍攝時間(含時區) ｜ 設備資訊 ｜ 核心曝光參數（或影音類型與時長）
            string captureTimeText = item.CaptureTime.Millisecond > 0
                ? item.CaptureTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                : item.CaptureTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            string utcOff = !string.IsNullOrWhiteSpace(rich?.CaptureUtcOffset)
                ? rich.CaptureUtcOffset!
                : (item.CaptureUtcOffset ?? string.Empty);
            string timeHeader = string.IsNullOrEmpty(utcOff)
                ? $"[{e.SequenceNumber}/{total}] {captureTimeText}"
                : $"[{e.SequenceNumber}/{total}] {captureTimeText} ({utcOff})";

            string camLabel = ResolveCameraLabel(item, rich);
            string headlineExposure = rich != null
                ? rich.BuildHeadlineExposureSummary()
                : (item.ExposureSummary ?? string.Empty).Trim();

            var line1Parts = new List<string>(4) { timeHeader };
            if (!string.IsNullOrWhiteSpace(camLabel))
                line1Parts.Add(camLabel);

            if (!string.IsNullOrWhiteSpace(headlineExposure))
            {
                line1Parts.Add(headlineExposure);
            }
            else if (item.Kind != MediaKind.Photo)
            {
                string kindWithDur = item.EncodedDurationSeconds > 0.05
                    ? $"{FormatMediaKindZh(item.Kind)} {FormatShortDuration(item.EncodedDurationSeconds)}"
                    : FormatMediaKindZh(item.Kind);
                line1Parts.Add(kindWithDur);
            }
            cueLines.Add(SanitizeSrtLine(string.Join(" ｜ ", line1Parts)));

            // 第 2 列（地理優先）：台灣格式標準地址 ＋ 精確 GPS 座標／海拔／方位角／速度
            string? locationLine = BuildLocationLine(item, rich);
            if (!string.IsNullOrWhiteSpace(locationLine))
            {
                cueLines.Add(SanitizeSrtLine(locationLine));
            }

            // 第 3 列（檔名優先）：原始檔名放最前面，若位於子資料夾或光碟映像內才附註完整路徑
            string displayFileName = !string.IsNullOrWhiteSpace(item.FileName)
                ? item.FileName
                : Path.GetFileName(item.FullPath);
            string normRelPath = (!string.IsNullOrWhiteSpace(item.RelativePath) ? item.RelativePath : displayFileName).Replace('\\', '/');
            string fileLine = string.Equals(normRelPath, displayFileName, StringComparison.OrdinalIgnoreCase)
                ? $"檔名：{displayFileName}"
                : $"檔名：{displayFileName} ｜ 路徑：{normRelPath}";
            cueLines.Add(SanitizeSrtLine(fileLine));

            // 第 4 列（次要規格詳情）：類型／規格／檔案大小／副檔名／鏡頭／次要曝光參數／時間來源／檔案系統時間
            string kindLabel = FormatMediaKindZh(item.Kind);
            string detailedSpec = BuildDetailedMediaSpec(item, rich);
            string sizePart = item.SourceFileSizeBytes > 0 ? FormatHumanBytes(item.SourceFileSizeBytes) : string.Empty;
            string extPart = Path.GetExtension(item.IsInsideContainer ? item.ContainerInternalPath : item.FileName).ToUpperInvariant();
            string lensLabel = !string.IsNullOrWhiteSpace(rich?.BuildLensDisplayLabel())
                ? rich!.BuildLensDisplayLabel()
                : (item.LensModel ?? string.Empty).Trim();
            string secondaryExposure = rich != null ? rich.BuildSecondaryExposureSummary() : string.Empty;
            string timeSrc = !string.IsNullOrWhiteSpace(item.TimeSource) ? item.TimeSource : string.Empty;

            var specParts = new List<string>(9) { $"規格：{kindLabel}" };
            if (!string.IsNullOrEmpty(detailedSpec)) specParts.Add(detailedSpec);
            if (!string.IsNullOrEmpty(sizePart)) specParts.Add(sizePart);
            if (!string.IsNullOrEmpty(extPart)) specParts.Add(extPart);
            if (!string.IsNullOrWhiteSpace(lensLabel)) specParts.Add($"鏡頭：{lensLabel}");
            if (!string.IsNullOrWhiteSpace(secondaryExposure)) specParts.Add(secondaryExposure);
            if (!string.IsNullOrEmpty(timeSrc)) specParts.Add($"來源：{timeSrc}");
            if (rich?.FileModifiedTime is DateTime fm && Math.Abs((fm - item.CaptureTime).TotalHours) >= 24.0)
            {
                specParts.Add($"檔案時間：{fm:yyyy-MM-dd HH:mm:ss}");
            }
            cueLines.Add(SanitizeSrtLine(string.Join(" ｜ ", specParts)));

            // 第 5 列起（完整典藏尾段）：檔案內其餘所有可讀 EXIF / IPTC / XMP / QuickTime / FFprobe 完整標籤（零遺漏）
            foreach (string extraLine in BuildWrappedExtraExifLines(item, rich))
            {
                string safeExtra = SanitizeSrtLine(extraLine);
                if (!string.IsNullOrWhiteSpace(safeExtra))
                    cueLines.Add(safeExtra);
            }

            sb.Append(e.SequenceNumber.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(FormatSrtTimestamp(e.StartMs)).Append(" --> ").Append(FormatSrtTimestamp(e.EndMs)).Append('\n');
            foreach (string line in cueLines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    sb.Append(line).Append('\n');
            }
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// 產生完整零遺漏時間軸清單純文字版（不受 YouTube 5,000 字截斷，精確記錄每一張照片／影片／錄音的毫秒起訖時間、拍攝時間、器材、台灣格式地點、GPS、解析度／編碼與路徑）
    /// </summary>
    public string GenerateFullTimelineTxt(
        string boxTitle,
        int partNumber,
        int totalParts,
        IReadOnlyList<MediaItem> partItems,
        long videoFileSizeBytes,
        double? actualPartDurationSeconds = null,
        string? srtFileName = null,
        IReadOnlyDictionary<int, MediaRichMetadata>? richMetadataMap = null)
    {
        var timeline = ComputeAlignedItemTimeRanges(partItems, actualPartDurationSeconds);
        if (timeline.Count == 0)
            return string.Empty;

        DateTime minDate = partItems.Min(x => x.CaptureTime);
        DateTime maxDate = partItems.Max(x => x.CaptureTime);
        int photoCount = partItems.Count(x => x.Kind == MediaKind.Photo);
        int videoCount = partItems.Count(x => x.Kind == MediaKind.Video);
        int audioCount = partItems.Count(x => x.Kind == MediaKind.Audio);
        double totalDur = (actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value
            : partItems.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));

        var sb = new StringBuilder(timeline.Count * 240 + 512);
        sb.AppendLine("================================================================================");
        sb.AppendLine(totalParts > 1
            ? $"  【{boxTitle} - Part {partNumber}/{totalParts}】完整零遺漏時間軸檔案清單"
            : $"  【{boxTitle}】完整零遺漏時間軸檔案清單");
        sb.AppendLine("================================================================================");
        sb.AppendLine($"拍攝時間跨度：{minDate:yyyy-MM-dd HH:mm:ss} ～ {maxDate:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"總項目數量  ：共 {partItems.Count} 筆（照片 {photoCount}、影片 {videoCount}、錄音 {audioCount}）");
        sb.AppendLine($"影片總長度  ：{FormatManifestTimestamp((long)Math.Round(totalDur * 1000.0))} ｜ 檔案大小：{videoFileSizeBytes / 1_000_000_000.0:F2} GB ({videoFileSizeBytes:N0} Bytes)");
        if (!string.IsNullOrWhiteSpace(srtFileName))
        {
            sb.AppendLine($"配套字幕檔  ：{srtFileName}（與影片同名，含完整拍攝時間／EXIF／台灣格式地址／GPS，VLC / PotPlayer / YouTube CC 直接支援）");
        }
        sb.AppendLine("--------------------------------------------------------------------------------");

        int digits = Math.Max(4, timeline.Count.ToString(CultureInfo.InvariantCulture).Length);
        foreach (AlignedTimelineEntry e in timeline)
        {
            MediaItem item = e.Item;
            MediaRichMetadata? rich = null;
            richMetadataMap?.TryGetValue(item.Index, out rich);

            double segSec = Math.Max(0.05, (e.EndMs - e.StartMs) / 1000.0);
            string kindLabel = FormatMediaKindZh(item.Kind);
            string spec = BuildDetailedMediaSpec(item, rich);
            string sizeText = FormatHumanBytes(item.SourceFileSizeBytes);
            string timeSrc = string.IsNullOrWhiteSpace(item.TimeSource) ? "未知" : item.TimeSource;
            string relPath = !string.IsNullOrWhiteSpace(item.RelativePath) ? item.RelativePath : item.FileName;
            string cam = ResolveCameraLabel(item, rich);
            string addr = ResolveAddressLabel(item, rich);
            string gps = BuildGpsDisplay(item, rich);

            sb.Append('#').Append(e.SequenceNumber.ToString($"D{digits}", CultureInfo.InvariantCulture))
              .Append(" | ").Append(FormatManifestTimestamp(e.StartMs)).Append(" - ").Append(FormatManifestTimestamp(e.EndMs))
              .Append(" (").Append(segSec.ToString("F2", CultureInfo.InvariantCulture)).Append("s)")
              .Append(" | ").Append(kindLabel)
              .Append(" | 拍攝: ").Append(item.CaptureTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            string off = rich?.CaptureUtcOffset ?? item.CaptureUtcOffset ?? string.Empty;
            if (!string.IsNullOrEmpty(off))
                sb.Append(' ').Append(off);
            sb.Append(" [").Append(timeSrc).Append(']');
            if (!string.IsNullOrEmpty(spec))
                sb.Append(" | ").Append(spec);
            if (!string.IsNullOrEmpty(cam))
                sb.Append(" | 器材: ").Append(cam);
            if (!string.IsNullOrEmpty(addr))
                sb.Append(" | 地點: ").Append(addr);
            if (!string.IsNullOrEmpty(gps))
                sb.Append(" | GPS: ").Append(gps);
            sb.Append(" | ").Append(sizeText)
              .Append(" | ").AppendLine(relPath);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 產生完整零遺漏時間軸清單 CSV 試算表版（供 Excel / Google Sheets 快速搜尋與歸檔，含完整 EXIF、器材與台灣格式地點欄位）
    /// </summary>
    public string GenerateFullTimelineCsv(
        int partNumber,
        IReadOnlyList<MediaItem> partItems,
        double? actualPartDurationSeconds = null,
        IReadOnlyDictionary<int, MediaRichMetadata>? richMetadataMap = null)
    {
        var timeline = ComputeAlignedItemTimeRanges(partItems, actualPartDurationSeconds);
        var sb = new StringBuilder(timeline.Count * 260 + 256);
        sb.AppendLine("Part,序號,開始時間,結束時間,區段秒數,類型,拍攝時間,時間來源,子資料夾,檔案名稱,完整相對路徑,原始寬度,原始高度,視訊編碼,音訊編碼,取樣率Hz,原始大小Bytes,拍攝時區,拍攝器材,鏡頭型號,拍攝參數,台灣格式地址,GPS座標,完整EXIF與媒體標籤");

        foreach (AlignedTimelineEntry e in timeline)
        {
            MediaItem item = e.Item;
            MediaRichMetadata? rich = null;
            richMetadataMap?.TryGetValue(item.Index, out rich);

            double segSec = Math.Max(0.05, (e.EndMs - e.StartMs) / 1000.0);
            string tz = rich?.CaptureUtcOffset ?? item.CaptureUtcOffset ?? string.Empty;
            string cam = ResolveCameraLabel(item, rich);
            string lens = !string.IsNullOrWhiteSpace(rich?.BuildLensDisplayLabel()) ? rich!.BuildLensDisplayLabel() : (item.LensModel ?? string.Empty);
            string exp = !string.IsNullOrWhiteSpace(rich?.BuildCompactExposureSummary()) ? rich!.BuildCompactExposureSummary() : (item.ExposureSummary ?? string.Empty);
            string addr = ResolveAddressLabel(item, rich);
            string gps = BuildGpsDisplay(item, rich);
            string allExifFlat = rich != null && rich.ExtraTags.Count > 0
                ? string.Join(" | ", rich.ExtraTags.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;

            sb.Append(partNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(e.SequenceNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvEscape(FormatManifestTimestamp(e.StartMs))).Append(',')
              .Append(CsvEscape(FormatManifestTimestamp(e.EndMs))).Append(',')
              .Append(segSec.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvEscape(FormatMediaKindZh(item.Kind))).Append(',')
              .Append(CsvEscape(item.CaptureTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
              .Append(CsvEscape(item.TimeSource)).Append(',')
              .Append(CsvEscape(item.FirstLevelSubfolder)).Append(',')
              .Append(CsvEscape(item.FileName)).Append(',')
              .Append(CsvEscape(!string.IsNullOrWhiteSpace(item.RelativePath) ? item.RelativePath : item.FileName)).Append(',')
              .Append(item.SourceWidth.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(item.SourceHeight.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvEscape(item.SourceVideoCodec)).Append(',')
              .Append(CsvEscape(item.AudioCodec)).Append(',')
              .Append(item.AudioSampleRate.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(item.SourceFileSizeBytes.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvEscape(tz)).Append(',')
              .Append(CsvEscape(cam)).Append(',')
              .Append(CsvEscape(lens)).Append(',')
              .Append(CsvEscape(exp)).Append(',')
              .Append(CsvEscape(addr)).Append(',')
              .Append(CsvEscape(gps)).Append(',')
              .Append(CsvEscape(allExifFlat))
              .Append('\n');
        }

        return sb.ToString();
    }

    private static string BuildDetailedMediaSpec(MediaItem item, MediaRichMetadata? rich)
    {
        if (item.Kind == MediaKind.Audio)
        {
            var parts = new List<string>(5);
            if (!string.IsNullOrWhiteSpace(item.AudioCodec)) parts.Add(item.AudioCodec.ToUpperInvariant());
            if (item.AudioSampleRate > 0) parts.Add($"{item.AudioSampleRate / 1000.0:0.#}kHz");
            if (item.AudioChannels > 0) parts.Add($"{item.AudioChannels}ch");
            long br = rich?.BitrateBps > 0 ? rich.BitrateBps : item.SourceBitrateBps;
            if (br > 0) parts.Add($"{br / 1000.0:0}kbps");
            if (item.EncodedDurationSeconds > 0.05) parts.Add(FormatShortDuration(item.EncodedDurationSeconds));
            return string.Join(" ", parts);
        }

        if (item.Kind == MediaKind.Video)
        {
            var parts = new List<string>(8);
            if (item.SourceWidth > 0 && item.SourceHeight > 0) parts.Add($"{item.SourceWidth}×{item.SourceHeight}");
            if (item.SourceFps > 0.5) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{item.SourceFps:0.##}fps"));
            if (!string.IsNullOrWhiteSpace(item.SourceVideoCodec)) parts.Add(item.SourceVideoCodec);
            if (!string.IsNullOrWhiteSpace(item.SourcePixFmt) && item.SourcePixFmt.Contains("10", StringComparison.Ordinal))
                parts.Add("10-bit");
            if (!string.IsNullOrWhiteSpace(item.ColorTransfer))
            {
                if (item.ColorTransfer.Contains("smpte2084", StringComparison.OrdinalIgnoreCase)) parts.Add("HDR10");
                else if (item.ColorTransfer.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase)) parts.Add("HDR(HLG)");
            }
            if (item.IsInterlaced) parts.Add("交錯");
            long br = rich?.BitrateBps > 0 ? rich.BitrateBps : item.SourceBitrateBps;
            if (br >= 1_000_000) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{br / 1_000_000.0:F1}Mbps"));
            else if (br >= 1000) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{br / 1000.0:0}kbps"));
            if (item.HasAudioStream && !string.IsNullOrWhiteSpace(item.AudioCodec))
            {
                string aud = item.AudioCodec.ToUpperInvariant();
                if (item.AudioSampleRate > 0) aud += $" {item.AudioSampleRate / 1000.0:0.#}kHz";
                if (item.AudioChannels > 0) aud += $" {item.AudioChannels}ch";
                parts.Add($"音訊:{aud}");
            }
            if (item.EncodedDurationSeconds > 0.05) parts.Add(FormatShortDuration(item.EncodedDurationSeconds));
            return string.Join(" ", parts);
        }

        // 照片詳細規格（解析度 + 百萬畫素）
        if (item.SourceWidth > 0 && item.SourceHeight > 0)
        {
            double mp = (item.SourceWidth * (double)item.SourceHeight) / 1_000_000.0;
            return mp >= 0.5
                ? string.Create(CultureInfo.InvariantCulture, $"{item.SourceWidth}×{item.SourceHeight} ({mp:F1}MP)")
                : $"{item.SourceWidth}×{item.SourceHeight}";
        }

        return string.Empty;
    }

    private static string ResolveCameraLabel(MediaItem item, MediaRichMetadata? rich)
    {
        if (rich != null)
        {
            string lbl = rich.BuildCameraDisplayLabel();
            if (!string.IsNullOrWhiteSpace(lbl)) return lbl;
        }
        string make = (item.CameraMake ?? string.Empty).Trim();
        string model = (item.CameraModel ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(make)) return model;
        if (string.IsNullOrEmpty(model)) return make;
        return model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? model : $"{make} {model}";
    }

    private static string ResolveAddressLabel(MediaItem item, MediaRichMetadata? rich)
    {
        if (!string.IsNullOrWhiteSpace(rich?.TaiwanFormattedAddress))
            return rich.TaiwanFormattedAddress!;
        if (!string.IsNullOrWhiteSpace(item.ResolvedLocationAddress))
            return item.ResolvedLocationAddress!;
        if (!string.IsNullOrWhiteSpace(rich?.EmbeddedLocationText))
            return TaiwanReverseGeocoderService.ToTraditionalChinese(rich.EmbeddedLocationText!);
        return string.Empty;
    }

    private static string BuildGpsDisplay(MediaItem item, MediaRichMetadata? rich)
    {
        if (rich != null && rich.HasGps)
            return rich.BuildGpsCoordinateDisplay();

        if (item.GpsLatitude.HasValue && item.GpsLongitude.HasValue &&
            TaiwanReverseGeocoderService.IsValidGpsCoordinate(item.GpsLatitude.Value, item.GpsLongitude.Value))
        {
            double lat = item.GpsLatitude.Value;
            double lon = item.GpsLongitude.Value;
            var sb = new StringBuilder();
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"{Math.Abs(lat):F6}°{(lat >= 0 ? "N" : "S")}, {Math.Abs(lon):F6}°{(lon >= 0 ? "E" : "W")}"));
            if (item.GpsAltitudeMeters.HasValue && double.IsFinite(item.GpsAltitudeMeters.Value))
                sb.Append(string.Create(CultureInfo.InvariantCulture, $" ｜ 海拔 {(item.GpsAltitudeMeters.Value >= 0 ? "+" : "")}{item.GpsAltitudeMeters.Value:F1}m"));
            if (item.GpsImgDirectionDegrees.HasValue && double.IsFinite(item.GpsImgDirectionDegrees.Value))
                sb.Append(string.Create(CultureInfo.InvariantCulture, $" ｜ 方位 {((item.GpsImgDirectionDegrees.Value % 360.0) + 360.0) % 360.0:F0}°"));
            return sb.ToString();
        }
        return string.Empty;
    }

    private static string? BuildLocationLine(MediaItem item, MediaRichMetadata? rich)
    {
        string addr = ResolveAddressLabel(item, rich);
        string gps = BuildGpsDisplay(item, rich);
        if (string.IsNullOrWhiteSpace(addr) && string.IsNullOrWhiteSpace(gps))
            return null;

        if (!string.IsNullOrWhiteSpace(addr) && !string.IsNullOrWhiteSpace(gps))
            return $"地點：{addr} ｜ GPS：{gps}";
        if (!string.IsNullOrWhiteSpace(addr))
            return $"地點：{addr}";
        return $"GPS：{gps}";
    }

    private static List<string> BuildWrappedExtraExifLines(MediaItem item, MediaRichMetadata? rich)
    {
        var lines = new List<string>();
        if (rich == null)
            return lines;

        var tokens = new List<string>(rich.ExtraTags.Count + 2);
        if (!string.IsNullOrWhiteSpace(rich.DateTimeDigitized) &&
            !rich.DateTimeDigitized.Contains(item.CaptureTime.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            tokens.Add($"DateTimeDigitized={rich.DateTimeDigitized}");
        }
        if (rich.GpsTimestampUtc.HasValue)
        {
            tokens.Add($"GPS_UTC={rich.GpsTimestampUtc.Value:yyyy-MM-dd HH:mm:ss}Z");
        }
        foreach (var kv in rich.ExtraTags)
        {
            tokens.Add($"{kv.Key}={kv.Value}");
        }

        if (tokens.Count == 0)
            return lines;

        const int SoftWrapChars = 190;
        var curLine = new StringBuilder("EXIF：");
        bool isFirstTokenOnLine = true;

        foreach (string tok in tokens)
        {
            int addLen = tok.Length + (isFirstTokenOnLine ? 0 : 3);
            if (!isFirstTokenOnLine && curLine.Length + addLen > SoftWrapChars)
            {
                lines.Add(curLine.ToString());
                curLine.Clear();
                curLine.Append("EXIF：");
                isFirstTokenOnLine = true;
            }

            if (!isFirstTokenOnLine)
                curLine.Append(" ｜ ");
            curLine.Append(tok);
            isFirstTokenOnLine = false;
        }

        if (!isFirstTokenOnLine)
        {
            lines.Add(curLine.ToString());
        }

        return lines;
    }

    private static string FormatMediaKindZh(MediaKind kind) => kind switch
    {
        MediaKind.Video => "影片",
        MediaKind.Audio => "錄音",
        _ => "照片"
    };

    private static string FormatShortDuration(double seconds)
    {
        int totalSec = Math.Max(0, (int)Math.Round(seconds));
        int h = totalSec / 3600;
        int m = (totalSec % 3600) / 60;
        int s = totalSec % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}";
    }

    private static string FormatSrtTimestamp(long totalMilliseconds)
    {
        if (totalMilliseconds < 0) totalMilliseconds = 0;
        long h = totalMilliseconds / 3_600_000L;
        long m = (totalMilliseconds % 3_600_000L) / 60_000L;
        long s = (totalMilliseconds % 60_000L) / 1000L;
        long ms = totalMilliseconds % 1000L;
        return $"{h:D2}:{m:D2}:{s:D2},{ms:D3}";
    }

    private static string FormatManifestTimestamp(long totalMilliseconds)
    {
        if (totalMilliseconds < 0) totalMilliseconds = 0;
        long h = totalMilliseconds / 3_600_000L;
        long m = (totalMilliseconds % 3_600_000L) / 60_000L;
        long s = (totalMilliseconds % 60_000L) / 1000L;
        long ms = totalMilliseconds % 1000L;
        return $"{h:D2}:{m:D2}:{s:D2}.{ms:D3}";
    }

    private static string SanitizeSrtLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string arrowSafe = text.Replace("-->", "→", StringComparison.Ordinal);
        return SanitizeYouTubeText(arrowSafe);
    }

    private static string FormatHumanBytes(long bytes)
    {
        if (bytes >= 1_073_741_824L) return $"{bytes / 1_073_741_824.0:F2} GB";
        if (bytes >= 1_048_576L) return $"{bytes / 1_048_576.0:F2} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        string clean = value.Replace("\r", " ").Replace("\n", " ");
        if (clean.Contains(',') || clean.Contains('"'))
        {
            return "\"" + clean.Replace("\"", "\"\"") + "\"";
        }
        return clean;
    }
}
