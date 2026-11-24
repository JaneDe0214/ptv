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
    /// 無損快速合併各個 Part 切片，並輸出對應的 5000 字內 YouTube 說明導航文字檔
    /// </summary>
    public async Task<List<PartResult>> AssembleAllPartsAsync(
        BoxJob job,
        QualityPreset preset,
        string jobSegmentDir,
        IProgress<(int CurrentPart, int TotalParts, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        var completedItems = job.Items
            .Where(x => x.Status == SegmentStatus.Completed)
            .OrderBy(x => x.Index)
            .ToList();

        if (completedItems.Count == 0)
        {
            throw new InvalidOperationException("沒有已完成的媒體切片可供封裝。");
        }

        long effectiveMaxBytes = Math.Clamp(job.MaxPartSizeBytes, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);
        var initialOutVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
        if (initialOutVol.IsValid && initialOutVol.IsFat32)
        {
            // FAT32 檔案系統單檔硬上限為 4 GiB - 1 Byte，強制夾限至 3.8 GiB 安全切分，杜絕封裝中途因 File too large 失敗！
            effectiveMaxBytes = Math.Min(effectiveMaxBytes, 3900L * 1024L * 1024L);
        }
        double effectiveMaxDuration = Math.Clamp(job.MaxPartDurationSeconds, 2.0, BoxJob.SafeHardMaxPartSeconds);

        CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);

        try
        {
            // 若單一已轉碼切片實際體積超過單 Part 容量或實際時長超過單 Part 時長（如無標頭 15h .ts），自動以 -f segment 無損關鍵幀切分！
            var sizeSafeItems = await SplitOversizedSingleSegmentsIfNeededAsync(
                completedItems, preset, jobSegmentDir, effectiveMaxBytes, effectiveMaxDuration, ct).ConfigureAwait(false);

            bool hasAnySubfoldersInRoot = sizeSafeItems.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
            var initialPlanned = PlanParts(sizeSafeItems, effectiveMaxDuration, effectiveMaxBytes);
            var dynamicBuckets = initialPlanned.Select(p => p.Items).ToList();

            Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(job.OutputFolderPath));
            string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
            string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
                string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
                maxTextElements: 100);

            var sourcePathsSet = new HashSet<string>(
                job.Items.Select(i => NormalizeCleanFullPath(i.FullPath)),
                StringComparer.OrdinalIgnoreCase);

            // 收集本任務先前「自身」產出過的舊 Part 路徑白名單（絕不誤刪其他任務產出之檔案！）
            var ownPreviousPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PartResult oldPart in job.Parts)
            {
                if (!string.IsNullOrWhiteSpace(oldPart.VideoOutputPath))
                    ownPreviousPaths.Add(NormalizeCleanFullPath(oldPart.VideoOutputPath));
                if (!string.IsNullOrWhiteSpace(oldPart.DescriptionOutputPath))
                    ownPreviousPaths.Add(NormalizeCleanFullPath(oldPart.DescriptionOutputPath));
            }

            string boxTag = preset.Is8K ? "8K" : $"{preset.Height}p";
            var writtenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stagedOutputs = new List<(List<MediaItem> Items, string TempMergedVideoPath, long FileSize, double ActualDuration)>();

            // 第一階段：合併所有 Part 並透過 Post-Merge Gatekeeper 驗證實際輸出絕不超過 YouTube 256GB / 12小時硬上限！
            int bucketIdx = 0;
            while (bucketIdx < dynamicBuckets.Count)
            {
                ct.ThrowIfCancellationRequested();

                List<MediaItem> bucket = dynamicBuckets[bucketIdx];
                int displayPartNo = bucketIdx + 1;
                int displayTotal = dynamicBuckets.Count;

                // 執行期磁碟空間檢查：確保輸出磁碟夠寫入本 Part
                long bucketEstBytes = bucket.Sum(x => Math.Max(512L, x.EncodedSizeBytes));
                var outVol = PortableEnvironment.GetVolumeSpaceInfo(job.OutputFolderPath);
                if (outVol.IsValid && outVol.AvailableFreeBytes < (long)(bucketEstBytes * 1.01) + CriticalLowDiskBytes)
                {
                    double freeGb = outVol.AvailableFreeBytes / 1_000_000_000.0;
                    double needGb = ((long)(bucketEstBytes * 1.01) + CriticalLowDiskBytes) / 1_000_000_000.0;
                    throw new LowDiskAutoPauseException(
                        $"輸出磁碟 ({outVol.VolumeRoot}) 在封裝第 {displayPartNo} 卷時空間不足（剩餘 {freeGb:F2} GB，需至少 {needGb:F2} GB），已自動暫停並完整保存所有切片！");
                }

                progress?.Report((displayPartNo, displayTotal, $"正在無損封裝第 {displayPartNo}/{displayTotal} 部箱子 ({bucket.Count} 個項目)..."));

                string tempVideoPath = Path.Combine(job.OutputFolderPath, $".merging_{job.JobId}_s{bucketIdx:D4}_{Guid.NewGuid().ToString("N")[..6]}{preset.ContainerExtension}");
                string concatListPath = Path.Combine(jobSegmentDir, $"concat_part_{bucketIdx:D4}.txt");

                var concatSb = new StringBuilder();
                foreach (MediaItem seg in bucket)
                {
                    string segFullPath = Path.Combine(jobSegmentDir, seg.SegmentFileName);
                    string segUrl = PortableEnvironment.ToFfmpegFileUrl(segFullPath);
                    string escaped = segUrl.Replace("'", "'\\''");
                    concatSb.Append("file '").Append(escaped).Append('\'').Append('\n');
                }
                PortableEnvironment.AtomicWriteAllText(concatListPath, concatSb.ToString());

                var mergeArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "concat",
                    "-safe", "0",
                    "-protocol_whitelist", "file,crypto,data",
                    "-i", PortableEnvironment.ToFfmpegFileUrl(concatListPath),
                    "-c", "copy"
                };

                if (preset.ContainerExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                    preset.ContainerExtension.Equals(".mov", StringComparison.OrdinalIgnoreCase))
                {
                    mergeArgs.AddRange(["-movflags", "+faststart"]);
                }

                mergeArgs.Add(PortableEnvironment.ToFfmpegFileUrl(tempVideoPath));

                var mergeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, mergeArgs, ct)
                    .ConfigureAwait(false);
                string extTempVideo = PortableEnvironment.ToExtendedSyntaxPath(tempVideoPath);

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
                        var firstHalf = bucket.Take(mid).ToList();
                        var secondHalf = bucket.Skip(mid).ToList();
                        dynamicBuckets[bucketIdx] = firstHalf;
                        dynamicBuckets.Insert(bucketIdx + 1, secondHalf);
                        continue;
                    }
                    else
                    {
                        // 單一項目超限：更新真實大小與時長後強制執行關鍵幀對半切分！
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
                            ct).ConfigureAwait(false);

                        if (forcedSubs.Count >= 2)
                        {
                            int mid = forcedSubs.Count / 2;
                            dynamicBuckets[bucketIdx] = forcedSubs.Take(mid).ToList();
                            dynamicBuckets.Insert(bucketIdx + 1, forcedSubs.Skip(mid).ToList());
                            continue;
                        }
                        throw new InvalidOperationException($"單一媒體項目 ({single.FileName}) 超過 YouTube 256GB / 12小時上限且無足夠關鍵幀可供無損切分。");
                    }
                }

                // 若本 bucket 內含有臨時切出的 seg_*_sub* 子切片，一旦合併通過 Gatekeeper 即可立即刪除子切片釋放峰值空間（原始 seg_XXXXXX 仍保留）
                foreach (MediaItem seg in bucket)
                {
                    if (seg.SegmentFileName.Contains("_sub", StringComparison.OrdinalIgnoreCase))
                    {
                        SegmentTranscoderService.SafeDeleteFile(Path.Combine(jobSegmentDir, seg.SegmentFileName));
                    }
                }

                stagedOutputs.Add((bucket, tempVideoPath, actualBytes, actualDur));
                bucketIdx++;
            }

            // 第二階段：確定最終總 Part 數後，計算防撞後綴（絕不覆蓋來源檔或其他任務已產出之同名箱子檔！）
            int finalTotalParts = stagedOutputs.Count;
            int partDigits = Math.Max(2, finalTotalParts.ToString(CultureInfo.InvariantCulture).Length);
            var results = new List<PartResult>(finalTotalParts);

            string collisionTag = ResolveNonCollidingSuffix(
                job.OutputFolderPath,
                safeBaseName,
                boxTag,
                preset.ContainerExtension,
                finalTotalParts,
                partDigits,
                sourcePathsSet,
                ownPreviousPaths);

            try
            {
                for (int i = 0; i < finalTotalParts; i++)
                {
                    var staged = stagedOutputs[i];
                    int partNo = i + 1;
                    string partSuffix = finalTotalParts > 1
                        ? $"_Part{partNo.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}"
                        : string.Empty;

                    string stem = $"{safeBaseName}_{boxTag}箱{collisionTag}{partSuffix}";
                    string finalVideoPath = Path.Combine(job.OutputFolderPath, stem + preset.ContainerExtension);
                    string finalDescPath = Path.Combine(job.OutputFolderPath, stem + "_YouTube說明導航.txt");

                    MoveFileExtendedWithRetry(staged.TempMergedVideoPath, finalVideoPath);

                    string ytDescription = GenerateYouTubeDescription(
                        boxTitle: safeBaseName,
                        rootFolderDisplayName: rootFolderName,
                        partNumber: partNo,
                        totalParts: finalTotalParts,
                        partItems: staged.Items,
                        useSubfolderMode: hasAnySubfoldersInRoot,
                        actualPartDurationSeconds: staged.ActualDuration);

                    PortableEnvironment.AtomicWriteAllText(finalDescPath, ytDescription);

                    writtenPaths.Add(NormalizeCleanFullPath(finalVideoPath));
                    writtenPaths.Add(NormalizeCleanFullPath(finalDescPath));

                    results.Add(new PartResult
                    {
                        PartNumber = partNo,
                        TotalParts = finalTotalParts,
                        VideoOutputPath = finalVideoPath,
                        DescriptionOutputPath = finalDescPath,
                        FileSizeBytes = staged.FileSize,
                        TotalDurationSeconds = staged.ActualDuration,
                        ItemCount = staged.Items.Count,
                        FirstItemIndex = staged.Items[0].Index,
                        LastItemIndex = staged.Items[^1].Index,
                        EarliestCaptureTime = staged.Items.Min(x => x.CaptureTime),
                        LatestCaptureTime = staged.Items.Max(x => x.CaptureTime),
                        YouTubeDescription = ytDescription
                    });
                }
            }
            finally
            {
                foreach (var staged in stagedOutputs)
                {
                    SegmentTranscoderService.SafeDeleteFile(staged.TempMergedVideoPath);
                }
            }

            // 僅刪除本任務自身先前產出過（位於 ownPreviousPaths 白名單內）且不在本次新產出清單內的舊檔案，100% 不誤傷其他任務成品！
            foreach (string oldOwnPath in ownPreviousPaths)
            {
                if (!writtenPaths.Contains(oldOwnPath) && !sourcePathsSet.Contains(oldOwnPath))
                {
                    SegmentTranscoderService.SafeDeleteFile(oldOwnPath);
                }
            }

            return results;
        }
        finally
        {
            CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);
        }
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
        HashSet<string> ownPreviousPaths)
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
            for (int i = 0; i < totalParts; i++)
            {
                int pNum = i + 1;
                string partSuffix = totalParts > 1 ? $"_Part{pNum.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}" : string.Empty;
                string stem = $"{safeBaseName}_{boxTag}箱{candidateTag}{partSuffix}";
                string vidPath = Path.Combine(outputFolder, stem + containerExt);
                string descPath = Path.Combine(outputFolder, stem + "_YouTube說明導航.txt");

                string cleanVid = NormalizeCleanFullPath(vidPath);
                string cleanDesc = NormalizeCleanFullPath(descPath);

                if (sourcePathsSet.Contains(cleanVid) || sourcePathsSet.Contains(cleanDesc))
                {
                    anyConflict = true;
                    break;
                }

                bool vidExists = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(vidPath));
                bool descExists = File.Exists(PortableEnvironment.ToExtendedSyntaxPath(descPath));

                if ((vidExists && !ownPreviousPaths.Contains(cleanVid)) ||
                    (descExists && !ownPreviousPaths.Contains(cleanDesc)))
                {
                    anyConflict = true;
                    break;
                }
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
        CancellationToken ct)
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
                item, preset, jobSegmentDir, singleMaxBytes, singleMaxDuration, depth: 0, ct).ConfigureAwait(false);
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
        CancellationToken ct)
    {
        bool exceedsSize = item.EncodedSizeBytes > singleMaxBytes;
        bool exceedsDur = item.EncodedDurationSeconds > singleMaxDuration;
        if ((!exceedsSize && !exceedsDur) || depth >= 3)
            return [item];

        string srcSegPath = Path.Combine(jobSegmentDir, item.SegmentFileName);
        double effectiveDur = item.EncodedDurationSeconds;

        // 若因先前的短逾時導致巨檔時長未讀出 (< 2.0s)，以 60 秒長逾時重測；若仍無標頭則依目標碼率保守推算秒數，絕不放行超限巨檔！
        if (effectiveDur < 2.0)
        {
            effectiveDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(srcSegPath, ct, timeoutMs: 60000).ConfigureAwait(false);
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
        // 關鍵修正：先將目錄長路徑中的 '%' 跳脫為 '%%'，再串接 '%04d'，防止輸出資料夾含 '%' 時 FFmpeg 報 Invalid segment filename template！
        string escapedSegDir = PortableEnvironment.ToExtendedSyntaxPath(jobSegmentDir).Replace("%", "%%");
        string patternPath = Path.Combine(escapedSegDir, $"{tagPrefix}%04d{preset.ContainerExtension}");

        var splitArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", PortableEnvironment.ToFfmpegFileUrl(srcSegPath),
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

        string summaryLine =
            $"時間範圍：{minDate:yyyy-MM-dd HH:mm} ～ {maxDate:yyyy-MM-dd HH:mm} ｜ 收錄：{photoCount} 張照片、{videoCount} 部影片";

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
            string tag = item.Kind == MediaKind.Video ? $"[影片] {item.FileName}" : item.FileName;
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
            string itemTag = item.Kind == MediaKind.Video ? $"[影片] {item.FileName}" : item.FileName;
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
}
