using System.Text;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 自動分 PART 封裝與 YouTube 5000 字內時間導航目錄產生服務：
/// 1. 依據實際切片位元組大小與精確時長，自動在 YouTube 256 GB / 12 小時限制內切分多個 Part。
/// 2. 自動產生嚴格小於 5000 字元的 YouTube 說明欄時間導航目錄：
///    若選擇的根目錄下包含子資料夾，則列出該 Part 涵蓋的子資料夾時間導航；
///    若無子資料夾，則列出整個範圍的子檔案時間導航；若項目極多超過 5000 字，自動執行等距智慧濃縮。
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
    /// 依據已完成切片的實際大小與秒數規劃 Part 切分清單
    /// </summary>
    public List<PlannedPart> PlanParts(
        IReadOnlyList<MediaItem> completedItems,
        double maxPartDurationSeconds,
        long maxPartSizeBytes)
    {
        // 硬性保護：絕不允許超過 YouTube 12 小時 (43200s) 與 256 GB (256 * 10^9 / GiB 安全邊界)
        double effectiveMaxDuration = Math.Clamp(maxPartDurationSeconds, 5.0, 43140.0);
        long effectiveMaxBytes = Math.Clamp(maxPartSizeBytes, 1024L * 1024L, 254L * 1024L * 1024L * 1024L);

        var parts = new List<PlannedPart>();
        var currentBucket = new List<MediaItem>();
        double currentDur = 0.0;
        long currentBytes = 0L;

        foreach (MediaItem item in completedItems)
        {
            double itemDur = Math.Max(0.05, item.EncodedDurationSeconds);
            long itemBytes = Math.Max(1024L, item.EncodedSizeBytes);

            // 預留 0.3% MP4/MOV 容器索引表 (moov atom) 額外開銷
            long projectedBytes = (long)((currentBytes + itemBytes) * 1.003);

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

        bool hasAnySubfoldersInRoot = completedItems.Any(x => !string.IsNullOrWhiteSpace(x.FirstLevelSubfolder));
        var plannedParts = PlanParts(completedItems, job.MaxPartDurationSeconds, job.MaxPartSizeBytes);
        int totalParts = plannedParts.Count;

        Directory.CreateDirectory(job.OutputFolderPath);
        string safeBaseName = SanitizeFileName(string.IsNullOrWhiteSpace(job.Title)
            ? Path.GetFileName(job.SourceFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : job.Title);
        if (string.IsNullOrWhiteSpace(safeBaseName))
            safeBaseName = "YT8KBox_Archive";

        string rootFolderName = Path.GetFileName(job.SourceFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(rootFolderName))
            rootFolderName = safeBaseName;

        var results = new List<PartResult>(totalParts);

        foreach (PlannedPart plan in plannedParts)
        {
            ct.ThrowIfCancellationRequested();

            string partSuffix = totalParts > 1 ? $"_Part{plan.PartNumber:D2}" : string.Empty;
            string videoFileName = $"{safeBaseName}_{ (preset.Is8K ? "8K" : $"{preset.Height}p") }箱{partSuffix}{preset.ContainerExtension}";
            string descFileName = $"{safeBaseName}_{ (preset.Is8K ? "8K" : $"{preset.Height}p") }箱{partSuffix}_YouTube說明導航.txt";

            string finalVideoPath = Path.Combine(job.OutputFolderPath, videoFileName);
            string tempVideoPath = Path.Combine(job.OutputFolderPath, $".merging_{Guid.NewGuid():N}{preset.ContainerExtension}");
            string finalDescPath = Path.Combine(job.OutputFolderPath, descFileName);
            string concatListPath = Path.Combine(jobSegmentDir, $"concat_part_{plan.PartNumber:D2}.txt");

            progress?.Report((plan.PartNumber, totalParts, $"正在無損封裝第 {plan.PartNumber}/{totalParts} 部箱子 ({plan.Items.Count} 個項目)..."));

            // 建立 UTF-8 without BOM 的 FFmpeg concat 清單（因位於 jobSegmentDir 同目錄，直接引用乾淨檔名避免任何特殊字元問題）
            var concatSb = new StringBuilder();
            foreach (MediaItem seg in plan.Items)
            {
                string escaped = seg.SegmentFileName.Replace("'", "'\\''");
                concatSb.Append("file '").Append(escaped).Append('\'').Append('\n');
            }
            File.WriteAllText(concatListPath, concatSb.ToString(), PortableEnvironment.Utf8NoBom);

            try
            {
                var mergeArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "concat",
                    "-safe", "0",
                    "-i", concatListPath,
                    "-c", "copy",
                    "-movflags", "+faststart",
                    tempVideoPath
                };

                var mergeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, mergeArgs, ct)
                    .ConfigureAwait(false);
                if (mergeRes.ExitCode != 0 || !File.Exists(tempVideoPath))
                {
                    throw new InvalidOperationException($"Part {plan.PartNumber} 無損封裝失敗：{mergeRes.StandardError}");
                }

                File.Move(tempVideoPath, finalVideoPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempVideoPath))
                {
                    try { File.Delete(tempVideoPath); } catch { }
                }
            }

            string ytDescription = GenerateYouTubeDescription(
                boxTitle: safeBaseName,
                rootFolderDisplayName: rootFolderName,
                partNumber: plan.PartNumber,
                totalParts: totalParts,
                partItems: plan.Items,
                useSubfolderMode: hasAnySubfoldersInRoot);

            PortableEnvironment.AtomicWriteAllText(finalDescPath, ytDescription);

            var outFi = new FileInfo(finalVideoPath);
            results.Add(new PartResult
            {
                PartNumber = plan.PartNumber,
                TotalParts = totalParts,
                VideoOutputPath = finalVideoPath,
                DescriptionOutputPath = finalDescPath,
                FileSizeBytes = outFi.Length,
                TotalDurationSeconds = plan.TotalDurationSeconds,
                ItemCount = plan.Items.Count,
                FirstItemIndex = plan.Items[0].Index,
                LastItemIndex = plan.Items[^1].Index,
                EarliestCaptureTime = plan.Items.Min(x => x.CaptureTime),
                LatestCaptureTime = plan.Items.Max(x => x.CaptureTime),
                YouTubeDescription = ytDescription
            });
        }

        return results;
    }

    /// <summary>
    /// 產生嚴格在 5,000 字限制內的 YouTube 影片說明與時間導航目錄（自動適配單一或多個 Part）
    /// </summary>
    public string GenerateYouTubeDescription(
        string boxTitle,
        string rootFolderDisplayName,
        int partNumber,
        int totalParts,
        IReadOnlyList<MediaItem> partItems,
        bool useSubfolderMode)
    {
        if (partItems.Count == 0)
            return SanitizeYouTubeText(boxTitle);

        DateTime minDate = partItems.Min(x => x.CaptureTime);
        DateTime maxDate = partItems.Max(x => x.CaptureTime);
        int photoCount = partItems.Count(x => x.Kind == MediaKind.Photo);
        int videoCount = partItems.Count(x => x.Kind == MediaKind.Video);
        double totalSeconds = partItems.Sum(x => Math.Max(0.05, x.EncodedDurationSeconds));
        bool forceHourFormat = totalSeconds >= 3600.0;

        string partHeader = totalParts > 1
            ? $"【{SanitizeYouTubeText(boxTitle)} - Part {partNumber}/{totalParts}】"
            : $"【{SanitizeYouTubeText(boxTitle)}】";

        string summaryLine =
            $"時間範圍：{minDate:yyyy-MM-dd HH:mm} ～ {maxDate:yyyy-MM-dd HH:mm} ｜ 收錄：{photoCount} 張照片、{videoCount} 部影片";

        string navTypeTitle = useSubfolderMode
            ? "時間導航目錄（子資料夾）："
            : "時間導航目錄（檔案清單）：";

        var rawEntries = BuildRawNavigationEntries(partItems, rootFolderDisplayName, useSubfolderMode);

        // 先嘗試完整輸出不裁減
        string fullCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, rawEntries, forceHourFormat, maxLabelLength: 120, omittedNote: null);
        if (fullCandidate.Length <= SafeMaxDescriptionChars)
        {
            return EnsureUnderHardLimit(fullCandidate);
        }

        // 第一階壓縮：縮短超長單行標題至 46 字元
        string trimmedCandidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, rawEntries, forceHourFormat, maxLabelLength: 46, omittedNote: null);
        if (trimmedCandidate.Length <= SafeMaxDescriptionChars)
        {
            return EnsureUnderHardLimit(trimmedCandidate);
        }

        // 第二階壓縮：項目數量龐大（例如上千個子檔案），使用二分搜尋找出可塞入 5000 字內的最大導航密度並等距抽樣（強制保留 00:00 首筆）
        int low = 1;
        int high = rawEntries.Count;
        string bestFit = ComposeDescriptionText(
            partHeader, summaryLine, navTypeTitle,
            [rawEntries[0]], forceHourFormat, maxLabelLength: 42,
            omittedNote: $"…(本 Part 共 {rawEntries.Count} 筆導航點，已自動濃縮以符合 YouTube 5000 字上限)");

        while (low <= high)
        {
            int mid = (low + high) / 2;
            var sampled = SampleEntriesUniformly(rawEntries, mid);
            string note = $"…(本 Part 共 {rawEntries.Count} 筆導航點，已自動精選 {sampled.Count} 個時間錨點以符合 5000 字上限)";
            string candidate = ComposeDescriptionText(partHeader, summaryLine, navTypeTitle, sampled, forceHourFormat, maxLabelLength: 42, omittedNote: note);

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
        bool useSubfolderMode)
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
                    folderStartOffset = 0.0; // YouTube 規定首個時間戳必須是 00:00
                    countInGroup = 1;
                }
                else if (!string.Equals(currentFolder, folderLabel, StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(new NavEntry(folderStartOffset, currentFolder, countInGroup));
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
                entries.Add(new NavEntry(folderStartOffset, currentFolder, countInGroup));
            }
        }
        else
        {
            for (int i = 0; i < partItems.Count; i++)
            {
                MediaItem item = partItems[i];
                double startSec = i == 0 ? 0.0 : currentOffset;
                string tag = item.Kind == MediaKind.Video ? $"[影片] {item.FileName}" : item.FileName;
                entries.Add(new NavEntry(startSec, tag, 1));
                currentOffset += Math.Max(0.05, item.EncodedDurationSeconds);
            }
        }

        return entries;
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

            int spannedCount = 0;
            for (int j = idx; j < nextIdx; j++)
                spannedCount += source[j].GroupedItemCount;

            double ts = k == 0 ? 0.0 : source[idx].StartSeconds;
            string label = spannedCount > source[idx].GroupedItemCount
                ? $"{source[idx].Label} (+{spannedCount - 1})"
                : source[idx].Label;

            sampled.Add(new NavEntry(ts, label, spannedCount));
        }

        return sampled;
    }

    private static string ComposeDescriptionText(
        string partHeader,
        string summaryLine,
        string navTypeTitle,
        IReadOnlyList<NavEntry> entries,
        bool forceHourFormat,
        int maxLabelLength,
        string? omittedNote)
    {
        var sb = new StringBuilder();
        sb.AppendLine(partHeader);
        sb.AppendLine(summaryLine);
        sb.AppendLine();
        sb.AppendLine(navTypeTitle);

        int lastWholeSecond = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            NavEntry entry = entries[i];
            int sec = i == 0 ? 0 : (int)Math.Floor(entry.StartSeconds);
            // 確保時間戳單調非遞減
            if (sec < lastWholeSecond)
                sec = lastWholeSecond;
            lastWholeSecond = sec;

            string tsText = FormatYouTubeTimestamp(sec, forceHourFormat);
            string cleanLabel = TruncateMiddle(SanitizeYouTubeText(entry.Label), maxLabelLength);
            sb.Append(tsText).Append(' ').AppendLine(cleanLabel);
        }

        if (!string.IsNullOrWhiteSpace(omittedNote))
        {
            sb.AppendLine();
            sb.AppendLine(SanitizeYouTubeText(omittedNote));
        }

        return sb.ToString().TrimEnd();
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
    /// 淨化 YouTube 說明欄禁止的尖括號 '<' 與 '>'（YouTube Studio 遇到半形尖括號會直接拒絕儲存說明！）
    /// </summary>
    public static string SanitizeYouTubeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '<') sb.Append('＜');
            else if (c == '>') sb.Append('＞');
            else if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    private static string TruncateMiddle(string text, int maxLen)
    {
        if (text.Length <= maxLen || maxLen < 10)
            return text;

        int head = (maxLen - 1) * 2 / 3;
        int tail = maxLen - 1 - head;
        return string.Concat(text.AsSpan(0, head), "…", text.AsSpan(text.Length - tail));
    }

    private static string EnsureUnderHardLimit(string text)
    {
        if (text.Length <= YouTubeHardLimitChars)
            return text;

        // 切齊在最後一個完整換行處，絕不切斷半個時間戳或 Surrogate Pair
        int cut = text.LastIndexOf('\n', YouTubeHardLimitChars - 1);
        if (cut > 0)
            return text[..cut].TrimEnd();

        return text[..(YouTubeHardLimitChars - 2)];
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString().Trim();
    }
}
