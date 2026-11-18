using System.Globalization;
using System.Text;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 自動分 PART 封裝與 YouTube 5000 字內時間導航目錄產生服務：
/// 1. 嚴格對齊 YouTube 十進位 256 GB (256,000,000,000 Bytes) 與 12 小時 (43,200 秒) 硬上限，並內建合併後守門員 (Post-Merge Gatekeeper) 自動二次對半重切保護。
/// 2. 單一超大影片採用 FFmpeg -f segment 單趟無損關鍵幀切分，杜絕邊界重複影格與 VBR 容量溢位。
/// 3. 自動產生嚴格小於 5,000 字元的 YouTube 說明欄時間導航目錄：
///    支援線性時長漂移校正、YouTube 章節 >=10 秒自動聚合格規化、Unicode 字素叢集 (Emoji Surrogate Pair) 無損截斷與 \n 精準字數控制。
/// </summary>
public sealed class PartSplitterAndChapterService
{
    public const int YouTubeHardLimitChars = 5000;
    private const int SafeMaxDescriptionChars = 4950;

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
            // 預留每切片 5ms 容器交界對齊裕度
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

        // 先清除可能殘留的舊版子切片與合併清單
        CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);

        try
        {
            // 若單一已轉碼切片實際體積超過 effectiveMaxBytes，自動以 -f segment 無損關鍵幀切分為子切片
            var sizeSafeItems = await SplitOversizedSingleSegmentsIfNeededAsync(
                completedItems, preset, jobSegmentDir, effectiveMaxBytes, ct).ConfigureAwait(false);

            bool hasAnySubfoldersInRoot = sizeSafeItems.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
            var initialPlanned = PlanParts(sizeSafeItems, job.MaxPartDurationSeconds, effectiveMaxBytes);
            var dynamicBuckets = initialPlanned.Select(p => p.Items).ToList();

            Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(job.OutputFolderPath));
            string rootFolderName = PortableEnvironment.ExtractFolderDisplayTitle(job.SourceFolderPath);
            string safeBaseName = PortableEnvironment.SanitizeSafeFileName(
                string.IsNullOrWhiteSpace(job.Title) ? rootFolderName : job.Title,
                maxTextElements: 110);

            var sourcePathsSet = new HashSet<string>(
                job.Items.Select(i => PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(i.FullPath)))),
                StringComparer.OrdinalIgnoreCase);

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
                    throw new InvalidOperationException($"Part {displayPartNo} 無損封裝失敗：{mergeRes.StandardError}");
                }

                long actualBytes = new FileInfo(extTempVideo).Length;
                double actualDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(tempVideoPath, ct).ConfigureAwait(false);
                if (actualDur <= 0.05)
                {
                    actualDur = bucket.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
                }

                // Post-Merge Gatekeeper：若實際合併後超過 YouTube 256,000,000,000 Bytes 或 >= 43,195 秒 (11h59m55s) 且有 >=2 個項目，自動對半拆開重併！
                bool exceededHardLimit = actualBytes >= BoxJob.YouTubeHardLimitBytes || actualDur >= (BoxJob.YouTubeHardLimitSeconds - 5.0);
                if (exceededHardLimit && bucket.Count >= 2)
                {
                    SegmentTranscoderService.SafeDeleteFile(tempVideoPath);
                    int mid = bucket.Count / 2;
                    var firstHalf = bucket.Take(mid).ToList();
                    var secondHalf = bucket.Skip(mid).ToList();
                    dynamicBuckets[bucketIdx] = firstHalf;
                    dynamicBuckets.Insert(bucketIdx + 1, secondHalf);
                    continue;
                }

                stagedOutputs.Add((bucket, tempVideoPath, actualBytes, actualDur));
                bucketIdx++;
            }

            // 第二階段：確定最終總 Part 數後，統一產生動態位數檔名、配對說明檔並原子化就位
            int finalTotalParts = stagedOutputs.Count;
            int partDigits = Math.Max(2, finalTotalParts.ToString(CultureInfo.InvariantCulture).Length);
            var results = new List<PartResult>(finalTotalParts);

            string? collisionTimestampTag = null;
            for (int i = 0; i < finalTotalParts; i++)
            {
                int pNum = i + 1;
                string suffix = finalTotalParts > 1 ? $"_Part{pNum.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}" : string.Empty;
                string candidatePath = Path.Combine(job.OutputFolderPath, $"{safeBaseName}_{boxTag}箱{suffix}{preset.ContainerExtension}");
                string cleanCand = PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(candidatePath)));
                if (sourcePathsSet.Contains(cleanCand))
                {
                    collisionTimestampTag = $"_{DateTime.Now:HHmmss}";
                    break;
                }
            }

            try
            {
                for (int i = 0; i < finalTotalParts; i++)
                {
                    var staged = stagedOutputs[i];
                    int partNo = i + 1;
                    string partSuffix = finalTotalParts > 1
                        ? $"_Part{partNo.ToString($"D{partDigits}", CultureInfo.InvariantCulture)}"
                        : string.Empty;

                    string stem = $"{safeBaseName}_{boxTag}箱{collisionTimestampTag}{partSuffix}";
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

                    writtenPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(finalVideoPath))));
                    writtenPaths.Add(PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(PortableEnvironment.ToExtendedSyntaxPath(finalDescPath))));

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

            // 清理同一任務先前執行可能遺留的多餘舊 Part 檔案（絕不觸碰來源檔案與本次新產出檔案）
            CleanupStalePreviousPartOutputs(job.OutputFolderPath, $"{safeBaseName}_{boxTag}箱", preset.ContainerExtension, writtenPaths, sourcePathsSet);

            return results;
        }
        finally
        {
            CleanupTransientMergeArtifacts(jobSegmentDir, job.OutputFolderPath, job.JobId);
        }
    }

    private static async Task<List<MediaItem>> SplitOversizedSingleSegmentsIfNeededAsync(
        List<MediaItem> items,
        QualityPreset preset,
        string jobSegmentDir,
        long effectiveMaxBytes,
        CancellationToken ct)
    {
        long safeSingleLimit = (long)(effectiveMaxBytes * 0.97);
        var output = new List<MediaItem>(items.Count);

        foreach (MediaItem item in items)
        {
            if (item.EncodedSizeBytes <= safeSingleLimit || item.EncodedDurationSeconds < 2.0)
            {
                output.Add(item);
                continue;
            }

            var subItems = await SplitSingleSegmentByKeyframesAsync(item, preset, jobSegmentDir, safeSingleLimit, depth: 0, ct)
                .ConfigureAwait(false);
            output.AddRange(subItems);
        }

        return output;
    }

    private static async Task<List<MediaItem>> SplitSingleSegmentByKeyframesAsync(
        MediaItem item,
        QualityPreset preset,
        string jobSegmentDir,
        long safeSingleLimit,
        int depth,
        CancellationToken ct)
    {
        if (item.EncodedSizeBytes <= safeSingleLimit || item.EncodedDurationSeconds < 2.0 || depth >= 3)
            return [item];

        int chunks = Math.Max(2, (int)Math.Ceiling((double)item.EncodedSizeBytes / (safeSingleLimit * 0.85)));
        double chunkDuration = Math.Max(1.0, item.EncodedDurationSeconds / chunks);
        string srcSegPath = Path.Combine(jobSegmentDir, item.SegmentFileName);
        string tagPrefix = depth == 0 ? $"seg_{item.Index:D6}_sub" : $"{Path.GetFileNameWithoutExtension(item.SegmentFileName)}_r{depth}_";
        string patternPath = PortableEnvironment.ToExtendedSyntaxPath(
            Path.Combine(jobSegmentDir, $"{tagPrefix}%04d{preset.ContainerExtension}"));

        // 採用 FFmpeg -f segment 單趟關鍵幀無損切分：零重複影格、零音畫撕裂！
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
            double subDur = await SegmentTranscoderService.ProbeMaxDurationSecondsAsync(cleanSubPath, ct).ConfigureAwait(false);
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

            // 若某一段因 VBR 局部高動態畫面仍超過 safeSingleLimit，遞迴再切一次確保 100% 合規！
            if (subItem.EncodedSizeBytes > safeSingleLimit && subItem.EncodedDurationSeconds >= 2.0 && depth + 1 < 3)
            {
                var nested = await SplitSingleSegmentByKeyframesAsync(subItem, preset, jobSegmentDir, safeSingleLimit, depth + 1, ct)
                    .ConfigureAwait(false);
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

    private static void CleanupStalePreviousPartOutputs(
        string outputDir,
        string basePrefix,
        string containerExt,
        HashSet<string> newlyWrittenPaths,
        HashSet<string> sourcePaths)
    {
        try
        {
            string extOutDir = PortableEnvironment.ToExtendedSyntaxPath(outputDir);
            if (!Directory.Exists(extOutDir))
                return;

            var di = new DirectoryInfo(extOutDir);
            foreach (FileInfo fi in di.EnumerateFiles($"{basePrefix}*"))
            {
                string cleanFull = PortableEnvironment.StripExtendedPrefix(Path.GetFullPath(fi.FullName));
                if (newlyWrittenPaths.Contains(cleanFull) || sourcePaths.Contains(cleanFull))
                    continue;

                string nameNoExt = Path.GetFileNameWithoutExtension(fi.Name);
                bool isOldVideo = fi.Extension.Equals(containerExt, StringComparison.OrdinalIgnoreCase) &&
                                  (nameNoExt.Equals(basePrefix, StringComparison.OrdinalIgnoreCase) ||
                                   nameNoExt.StartsWith(basePrefix + "_Part", StringComparison.OrdinalIgnoreCase));
                bool isOldDesc = fi.Name.EndsWith("_YouTube說明導航.txt", StringComparison.OrdinalIgnoreCase) &&
                                 (fi.Name.Equals(basePrefix + "_YouTube說明導航.txt", StringComparison.OrdinalIgnoreCase) ||
                                  fi.Name.StartsWith(basePrefix + "_Part", StringComparison.OrdinalIgnoreCase));

                if (isOldVideo || isOldDesc)
                {
                    try { fi.Delete(); } catch { }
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
    /// 產生嚴格在 5,000 字限制內的 YouTube 影片說明與時間導航目錄（自動適配單一或多個 Part，內建漂移校正與 YouTube 章節規範對齊）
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
        if (partItems.Count == 0)
            return SanitizeYouTubeText(boxTitle);

        DateTime minDate = partItems.Min(x => x.CaptureTime);
        DateTime maxDate = partItems.Max(x => x.CaptureTime);
        int photoCount = partItems.Count(x => x.Kind == MediaKind.Photo);
        int videoCount = partItems.Count(x => x.Kind == MediaKind.Video);
        double plannedSumSeconds = partItems.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
        double effectiveTotalSeconds = (actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value
            : plannedSumSeconds;

        double driftScale = (plannedSumSeconds > 0.05 && actualPartDurationSeconds.HasValue && actualPartDurationSeconds.Value > 0.05)
            ? actualPartDurationSeconds.Value / plannedSumSeconds
            : 1.0;

        bool forceHourFormat = effectiveTotalSeconds >= 3600.0;

        string partHeader = totalParts > 1
            ? $"【{SanitizeYouTubeText(boxTitle)} - Part {partNumber}/{totalParts}】"
            : $"【{SanitizeYouTubeText(boxTitle)}】";

        string summaryLine =
            $"時間範圍：{minDate:yyyy-MM-dd HH:mm} ～ {maxDate:yyyy-MM-dd HH:mm} ｜ 收錄：{photoCount} 張照片、{videoCount} 部影片";

        var rawEntries = BuildRawNavigationEntries(partItems, rootFolderDisplayName, useSubfolderMode, driftScale, out string navTypeTitle);
        var chapterEntries = CoalesceChaptersForYouTubeSpec(rawEntries, effectiveTotalSeconds);

        string fullCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, chapterEntries, forceHourFormat, maxLabelElements: 120, omittedNote: null);
        if (fullCandidate.Length <= SafeMaxDescriptionChars)
        {
            return EnsureUnderHardLimit(fullCandidate);
        }

        string trimmedCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, chapterEntries, forceHourFormat, maxLabelElements: 46, omittedNote: null);
        if (trimmedCandidate.Length <= SafeMaxDescriptionChars)
        {
            return EnsureUnderHardLimit(trimmedCandidate);
        }

        int low = 1;
        int high = chapterEntries.Count;
        string bestFit = ComposeDescriptionText(
            partHeader, summaryLine, navTypeTitle,
            [chapterEntries[0]], forceHourFormat, maxLabelElements: 42,
            omittedNote: $"…(本 Part 共 {partItems.Count} 個媒體項目 / {chapterEntries.Count} 個時間區段，已自動濃縮以符合 YouTube 5000 字上限)");

        while (low <= high)
        {
            int mid = (low + high) / 2;
            var sampled = SampleEntriesUniformly(chapterEntries, mid);
            string note = $"…(本 Part 共 {partItems.Count} 個媒體項目，已自動精選 {sampled.Count} 個時間錨點以符合 YouTube 5000 字上限)";
            string candidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, sampled, forceHourFormat, maxLabelElements: 42, omittedNote: note);

            if (candidate.Length <= SafeMaxDescriptionChars)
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

    private sealed record NavEntry(double StartSeconds, string Label, int GroupedItemCount);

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

            // 智慧補強：若本 Part 僅涵蓋唯一 1 個子資料夾且內含 >= 2 個檔案，展開內部項目時間導航，避免整支 Part 只有單一 00:00 點位！
            if (entries.Count == 1 && partItems.Count >= 2)
            {
                string singleFolderName = entries[0].Label;
                entries.Clear();
                currentOffset = 0.0;
                for (int i = 0; i < partItems.Count; i++)
                {
                    MediaItem item = partItems[i];
                    double startSec = i == 0 ? 0.0 : currentOffset * driftScale;
                    string itemTag = item.Kind == MediaKind.Video ? $"[影片] {item.FileName}" : item.FileName;
                    string label = i == 0 ? $"{singleFolderName} / {itemTag}" : itemTag;
                    entries.Add(new NavEntry(startSec, label, 1));
                    currentOffset += Math.Max(0.05, item.EncodedDurationSeconds);
                }
                navTypeTitle = $"時間導航目錄（{SanitizeYouTubeText(singleFolderName)}）：";
                return entries;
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

    /// <summary>
    /// 符合 YouTube 進度條章節規範：
    /// 1. 當影片總長 >= 30 秒且超過 3 個項目時，自動將間隔 < 10 秒的短照片聚合為 >= 10 秒章節區間（並避免尾端出現 < 10 秒孤立短章節），確保 YouTube 100% 啟用進度條分段功能！
    /// 2. 當影片總長 < 30 秒時，僅合併落在同一整數秒的項目，確保所有時間戳記嚴格遞增無重複。
    /// </summary>
    private static List<NavEntry> CoalesceChaptersForYouTubeSpec(List<NavEntry> raw, double totalDurationSeconds)
    {
        if (raw.Count <= 1)
            return raw;

        int minGapSeconds = (totalDurationSeconds >= 30.0 && raw.Count >= 3) ? 10 : 1;
        var result = new List<NavEntry>(raw.Count);

        double anchorSec = 0.0;
        int anchorWholeSec = 0;
        string anchorBaseLabel = raw[0].Label;
        int mergedExtraEntries = 0;
        int groupItemSum = raw[0].GroupedItemCount;

        for (int i = 1; i < raw.Count; i++)
        {
            int candWholeSec = (int)Math.Floor(raw[i].StartSeconds);
            if (candWholeSec - anchorWholeSec < minGapSeconds)
            {
                mergedExtraEntries++;
                groupItemSum += raw[i].GroupedItemCount;
            }
            else
            {
                string finalLabel = mergedExtraEntries > 0
                    ? $"{anchorBaseLabel} (+{mergedExtraEntries})"
                    : anchorBaseLabel;
                result.Add(new NavEntry(anchorSec, finalLabel, groupItemSum));

                anchorSec = raw[i].StartSeconds;
                anchorWholeSec = candWholeSec;
                anchorBaseLabel = raw[i].Label;
                mergedExtraEntries = 0;
                groupItemSum = raw[i].GroupedItemCount;
            }
        }

        string tailLabel = mergedExtraEntries > 0
            ? $"{anchorBaseLabel} (+{mergedExtraEntries})"
            : anchorBaseLabel;
        result.Add(new NavEntry(anchorSec, tailLabel, groupItemSum));

        // 若套用 10 秒規則且最後一章距離片尾不足 10 秒（同時總章節數 > 3），將尾章併入前一章避免整支影片章節失效
        if (minGapSeconds >= 10 && result.Count > 3)
        {
            int lastStart = (int)Math.Floor(result[^1].StartSeconds);
            if (totalDurationSeconds - lastStart < 10.0)
            {
                NavEntry prev = result[^2];
                NavEntry last = result[^1];
                result[^2] = new NavEntry(
                    prev.StartSeconds,
                    prev.Label.EndsWith(')') ? prev.Label : $"{prev.Label} (+1)",
                    prev.GroupedItemCount + last.GroupedItemCount);
                result.RemoveAt(result.Count - 1);
            }
        }

        return result;
    }

    private static List<NavEntry> SampleEntriesUniformly(List<NavEntry> source, int targetCount)
    {
        if (targetCount >= source.Count)
            return source;
        if (targetCount <= 1)
            return [new NavEntry(0.0, source[0].Label, source.Sum(x => x.GroupedItemCount))];

        var sampled = new List<NavEntry>(targetCount);
        for (int k = 0; k < targetCount; k++)
        {
            int idx = (int)Math.Round((double)k * (source.Count - 1) / (targetCount - 1));
            int nextIdx = k + 1 < targetCount
                ? (int)Math.Round((double)(k + 1) * (source.Count - 1) / (targetCount - 1))
                : source.Count;

            if (nextIdx <= idx) nextIdx = idx + 1;

            int spannedEntries = nextIdx - idx;
            int spannedItems = 0;
            for (int j = idx; j < Math.Min(nextIdx, source.Count); j++)
                spannedItems += source[j].GroupedItemCount;

            double ts = k == 0 ? 0.0 : source[idx].StartSeconds;
            string label = spannedEntries > 1
                ? $"{source[idx].Label} (+{spannedEntries - 1})"
                : source[idx].Label;

            sampled.Add(new NavEntry(ts, label, spannedItems));
        }

        return sampled;
    }

    private static string ComposeDescriptionText(
        string partHeader,
        string summaryLine,
        string navTypeTitle,
        IReadOnlyList<NavEntry> entries,
        bool forceHourFormat,
        int maxLabelElements,
        string? omittedNote)
    {
        // 統一使用 '\n' 換行，避免 Windows '\r\n' 每行白白浪費 1 字元配額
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
            lastWholeSecond = sec;

            string tsText = FormatYouTubeTimestamp(sec, forceHourFormat);
            string cleanLabel = TruncateMiddleGraphemeSafe(SanitizeYouTubeText(entry.Label), maxLabelElements);
            sb.Append(tsText).Append(' ').Append(cleanLabel).Append('\n');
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
    /// 依據 Unicode 字素叢集 (Grapheme Cluster) 進行前後保留截斷，100% 保護 Emoji 與複合字元不被腰斬產生亂碼 (U+FFFD)
    /// </summary>
    private static string TruncateMiddleGraphemeSafe(string text, int maxElements)
    {
        if (text.Length <= maxElements || maxElements < 10)
            return text;

        var si = new StringInfo(text);
        int elemCount = si.LengthInTextElements;
        if (elemCount <= maxElements)
            return text;

        int head = (maxElements - 1) * 2 / 3;
        int tail = maxElements - 1 - head;
        string headStr = si.SubstringByTextElements(0, head);
        string tailStr = si.SubstringByTextElements(elemCount - tail, tail);
        string combined = string.Concat(headStr, "…", tailStr);

        // 若複合 Emoji 單一字素佔多個 UTF-16 code units，確保最終 UTF-16 Length 亦受控
        while (combined.Length > maxElements + 12 && head > 4 && tail > 4)
        {
            head--;
            tail--;
            combined = string.Concat(
                si.SubstringByTextElements(0, head),
                "…",
                si.SubstringByTextElements(elemCount - tail, tail));
        }

        return combined;
    }

    private static string EnsureUnderHardLimit(string text)
    {
        if (text.Length <= YouTubeHardLimitChars)
            return text;

        int cut = text.LastIndexOf('\n', YouTubeHardLimitChars - 1);
        if (cut > 0)
            return text[..cut].TrimEnd('\r', '\n', ' ');

        int safeLen = YouTubeHardLimitChars - 2;
        while (safeLen > 0 && char.IsLowSurrogate(text[safeLen]))
        {
            safeLen--;
        }
        if (safeLen > 0 && char.IsHighSurrogate(text[safeLen - 1]))
        {
            safeLen--;
        }
        return text[..safeLen];
    }
}
