using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 高效能多執行緒媒體掃描與時間軸排序服務：
/// 1. 支援 50+ 種照片與影片格式（含 HEIC / HEIF / HIF / AVIF / RAW / JXL / 動態 GIF/WebP/APNG / HEVC / MOV / MKV / MTS）。
/// 2. 雙引擎 EXIF 時間讀取、跨時區旅遊相簿主時區對齊 (Two-Pass TimeZone Alignment)、Apple creationdate 與相機錄影結束時間回推起點。
/// 3. Symlink / Junction 循環連結防護（同時完整相容 OneDrive / iCloud 雲端資料夾）、Windows 自然檔名排序 (IMG_2 < IMG_10)。
/// 4. 全面透過長路徑 FileStream 與 file:\\?\ URL 讀取，支援 >260 字元路徑與 '-' 開頭檔名。
/// </summary>
public sealed partial class MediaScannerService
{
    public static readonly HashSet<string> SupportedPhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".hif", ".avif",
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".apng", ".webp", ".jxl", ".bmp", ".dib",
        ".tif", ".tiff", ".gif", ".psd", ".tga", ".ico",
        ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".srf", ".sr2",
        ".dng", ".orf", ".rw2", ".pef", ".raf", ".raw",
        ".3fr", ".erf", ".kdc", ".mef", ".mos", ".mrw", ".x3f"
    };

    public static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".webm",
        ".avi", ".wmv", ".asf", ".mts", ".m2ts", ".ts", ".m2t",
        ".3gp", ".3g2", ".flv", ".f4v",
        ".mpg", ".mpeg", ".mpe", ".mpv", ".vob",
        ".ogv", ".dv", ".mxf", ".rm", ".rmvb", ".divx", ".tod", ".mod"
    };

    // 1. Google Pixel 專屬毫秒 UTC 檔名：PXL_20230618_053614123
    [GeneratedRegex(@"PXL_(?<y>19\d{2}|20\d{2})(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12]\d|3[01])_(?<H>[01]\d|2[0-3])(?<M>[0-5]\d)(?<S>[0-5]\d)(?<ms>\d{1,3})?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PixelFileNameRegex();

    // 2. 標準帶分隔或緊湊 14 碼日期時間：20230618_133614 / IMG_2023-06-18_13-36-14 / IMG20230618133614
    [GeneratedRegex(@"(?<!\d)(?<y>19\d{2}|20\d{2})[-_.]?(?<m>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])[-_.\sT]?(?<H>[01]\d|2[0-3])[-_.:]?(?<M>[0-5]\d)[-_.:]?(?<S>[0-5]\d)(?!\d)", RegexOptions.Compiled)]
    private static partial Regex FileNameTimestampRegex();

    // 3. 通訊軟體 13 碼毫秒 Unix Epoch：mmexport1687066574123 / wx_camera_1687066574123
    [GeneratedRegex(@"(?:mmexport|wx_camera_|retouch_|export_|received_)(?<ms>1\d{12})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UnixEpochMsFileNameRegex();

    // 4. WhatsApp 等僅含日期檔名：IMG-20230618-WA0001
    [GeneratedRegex(@"(?<!\d)(?<y>19\d{2}|20\d{2})[-_.]?(?<m>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])[-_]+WA\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DateOnlyWhatsAppRegex();

    // 排除本程式自身產出的箱子檔（含時間戳防撞後綴 _HHmmss 與動態位數 _Part001）
    [GeneratedRegex(@"_(8K|\d{3,4}p)箱(_\d{6})?(_Part\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OwnGeneratedBoxFileRegex();

    private sealed record ScopedAnalyzedItem(
        MediaItem Item,
        TimeSpan? ExplicitUtcOffset,
        DateTime? RawUtcInstant);

    public async Task<List<MediaItem>> ScanFolderAsync(
        string rootFolderPath,
        double maxPartDurationSeconds,
        long maxPartSizeBytes = BoxJob.DefaultMaxPartBytes,
        string? excludeOutputFolderPath = null,
        string containerExtension = ".mp4",
        int maxBitrateMbps = 280,
        IProgress<(int Scanned, int Total, string CurrentFile)>? progress = null,
        CancellationToken ct = default)
    {
        string relocatedRoot = PortableEnvironment.TryRelocatePortablePath(rootFolderPath, isDirectory: true);
        if (string.IsNullOrWhiteSpace(relocatedRoot) ||
            !System.IO.Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(relocatedRoot)))
        {
            throw new DirectoryNotFoundException($"找不到指定的來源資料夾：{rootFolderPath}");
        }

        string normalizedRoot = PortableEnvironment.NormalizeDirectoryPath(relocatedRoot);
        string? normalizedExcludeOut = null;
        if (!string.IsNullOrWhiteSpace(excludeOutputFolderPath))
        {
            try
            {
                string cand = PortableEnvironment.NormalizeDirectoryPath(excludeOutputFolderPath);
                // 只有當輸出資料夾是來源資料夾的子目錄（而非來源資料夾本身）時排除整個輸出子目錄；
                // 若使用者把輸出設為與來源完全同一個目錄，則靠 OwnGeneratedBoxFileRegex 排除已產出的箱子檔！
                if (!string.Equals(cand, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    normalizedExcludeOut = cand;
                }
            }
            catch { }
        }

        var allFiles = EnumerateAllMediaFilesSafe(normalizedRoot, normalizedExcludeOut);
        int totalFiles = allFiles.Count;
        int scannedCount = 0;

        var rawResults = new ScopedAnalyzedItem?[totalFiles];
        bool isUncNetwork = normalizedRoot.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase);
        int maxDegree = isUncNetwork ? 4 : Math.Clamp(Environment.ProcessorCount, 4, 16);

        await Parallel.ForAsync(0, totalFiles, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegree,
            CancellationToken = ct
        }, async (i, token) =>
        {
            var fileInfo = allFiles[i];
            ScopedAnalyzedItem analyzed = await AnalyzeSingleFileAsync(normalizedRoot, fileInfo, token).ConfigureAwait(false);
            rawResults[i] = analyzed;

            int done = Interlocked.Increment(ref scannedCount);
            if (done % 5 == 0 || done == totalFiles)
            {
                progress?.Report((done, totalFiles, fileInfo.Name));
            }
        }).ConfigureAwait(false);

        var validAnalyzed = rawResults.Where(x => x != null).Select(x => x!).ToList();

        // 第二階段：相簿主時區智慧對齊 (Two-Pass Album TimeZone Alignment)
        // 解決跨時區旅遊（例如在日本 UTC+9 拍攝無時區 EXIF 單眼照片 + UTC QuickTime 手機影片，回台灣 UTC+8 電腦整理）造成的 1 小時錯位！
        AlignAlbumTimelineUtcTicks(validAnalyzed);

        // 嚴格依照對齊後 UTC 時間軸升冪排序；同時間（如高速連拍）依自然數字順序排列路徑與檔名 (IMG_2 < IMG_10)
        var sorted = validAnalyzed
            .Select(x => x.Item)
            .OrderBy(x => x.SortTimestampUtcTicks)
            .ThenBy(x => x.CaptureTime)
            .ThenBy(x => x.RelativePath, NaturalPathComparer.Instance)
            .ToList();

        // 根據單 Part 時長上限與單 Part 十進位容量上限（依目標 Preset 峰值碼率 + 音訊與封裝裕度精算每秒位元組）決定超長單檔預切門檻
        double safePeakBytesPerSec = Math.Max(4_000_000.0, (maxBitrateMbps * 1_000_000.0 / 8.0) * 1.05 + 400_000.0);
        double effectiveMaxBytes = Math.Clamp(maxPartSizeBytes, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);
        double sizeBasedMaxSeconds = Math.Max(4.0, (effectiveMaxBytes * 0.90) / safePeakBytesPerSec);
        double clampedPartDur = Math.Clamp(maxPartDurationSeconds, 2.0, BoxJob.SafeHardMaxPartSeconds);
        double durBasedMaxSeconds = clampedPartDur > 60.0
            ? clampedPartDur - 30.0
            : Math.Max(2.0, clampedPartDur * 0.90);
        double safeClipMax = Math.Min(durBasedMaxSeconds, sizeBasedMaxSeconds);

        string segExt = string.IsNullOrWhiteSpace(containerExtension) ? ".mp4" : containerExtension;
        var finalItems = new List<MediaItem>(sorted.Count);
        int nextIndex = 0;

        foreach (MediaItem item in sorted)
        {
            if (item.Kind == MediaKind.Video && !item.IsAnimatedImage && item.IsDurationKnown && item.SourceDurationSeconds > safeClipMax)
            {
                double offset = 0.0;
                int subIdx = 1;
                while (offset < item.SourceDurationSeconds - 0.25)
                {
                    double remaining = item.SourceDurationSeconds - offset;
                    double sliceDur = Math.Min(safeClipMax, remaining);
                    // 避免尾端切出小於 2.0 秒的極碎片段（前提是不超過硬上限）
                    if (remaining > sliceDur && (remaining - sliceDur) < 2.0 && remaining <= clampedPartDur)
                    {
                        sliceDur = remaining;
                    }

                    long offsetTicks = TimeSpan.FromSeconds(offset).Ticks;
                    finalItems.Add(new MediaItem
                    {
                        Index = nextIndex,
                        FullPath = item.FullPath,
                        RelativePath = item.RelativePath,
                        FileName = $"{Path.GetFileNameWithoutExtension(item.FileName)} (分段{subIdx}){Path.GetExtension(item.FileName)}",
                        FirstLevelSubfolder = item.FirstLevelSubfolder,
                        Kind = MediaKind.Video,
                        CaptureTime = item.CaptureTime.AddSeconds(offset),
                        SortTimestampUtcTicks = item.SortTimestampUtcTicks + offsetTicks,
                        TimeSource = item.TimeSource,
                        SourceFileSizeBytes = item.SourceFileSizeBytes,
                        HasVideoStream = item.HasVideoStream,
                        HasNonSquareSar = item.HasNonSquareSar,
                        IsDurationKnown = true,
                        VideoStreamDurationSeconds = sliceDur,
                        SourceWidth = item.SourceWidth,
                        SourceHeight = item.SourceHeight,
                        RotationDegrees = item.RotationDegrees,
                        SourceDurationSeconds = sliceDur,
                        HasAudioStream = item.HasAudioStream,
                        SourceVideoCodec = item.SourceVideoCodec,
                        ColorTransfer = item.ColorTransfer,
                        ColorPrimaries = item.ColorPrimaries,
                        ColorSpace = item.ColorSpace,
                        ClipStartSeconds = offset,
                        ClipDurationSeconds = sliceDur,
                        SegmentFileName = $"seg_{nextIndex:D6}{segExt}"
                    });
                    nextIndex++;
                    subIdx++;
                    offset += sliceDur;
                }
            }
            else
            {
                item.Index = nextIndex;
                item.SegmentFileName = $"seg_{nextIndex:D6}{segExt}";
                finalItems.Add(item);
                nextIndex++;
            }
        }

        return finalItems;
    }

    private static void AlignAlbumTimelineUtcTicks(List<ScopedAnalyzedItem> items)
    {
        if (items.Count == 0)
            return;

        // 統計相簿內帶有明確時區資訊的項目（如 EXIF OffsetTimeOriginal、GPS 推導時區、Apple creationdate），找出眾數主時區
        TimeSpan? albumDominantOffset = items
            .Where(x => x.ExplicitUtcOffset.HasValue)
            .GroupBy(x => TimeSpan.FromMinutes(Math.Round(x.ExplicitUtcOffset!.Value.TotalMinutes / 15.0) * 15.0))
            .OrderByDescending(g => g.Count())
            .Select(g => (TimeSpan?)g.Key)
            .FirstOrDefault();

        foreach (ScopedAnalyzedItem entry in items)
        {
            MediaItem item = entry.Item;

            if (entry.RawUtcInstant.HasValue)
            {
                DateTime utc = DateTime.SpecifyKind(entry.RawUtcInstant.Value, DateTimeKind.Utc);
                item.SortTimestampUtcTicks = utc.Ticks;

                // 若為純 UTC 標記（如 QuickTime creation_time 或 Pixel PXL_ 檔名），轉換為相簿主時區的當地牆上時間以便與照片顯示一致
                if (!entry.ExplicitUtcOffset.HasValue && albumDominantOffset.HasValue)
                {
                    item.CaptureTime = DateTime.SpecifyKind(utc + albumDominantOffset.Value, DateTimeKind.Unspecified);
                }
                else if (entry.ExplicitUtcOffset.HasValue)
                {
                    item.CaptureTime = DateTime.SpecifyKind(utc + entry.ExplicitUtcOffset.Value, DateTimeKind.Unspecified);
                }
            }
            else
            {
                // 牆上時間（如傳統無時區 EXIF DateTimeOriginal 或檔名時間）：套用該檔案自身時區，若無則套用相簿主時區，最後回退系統本機時區
                DateTime wall = DateTime.SpecifyKind(item.CaptureTime, DateTimeKind.Unspecified);
                TimeSpan effectiveOffset = entry.ExplicitUtcOffset
                    ?? albumDominantOffset
                    ?? SafeGetLocalUtcOffset(wall);
                item.SortTimestampUtcTicks = (wall - effectiveOffset).Ticks;
            }
        }
    }

    private static TimeSpan SafeGetLocalUtcOffset(DateTime unspecifiedLocal)
    {
        try
        {
            return TimeZoneInfo.Local.GetUtcOffset(unspecifiedLocal);
        }
        catch
        {
            return TimeZoneInfo.Local.BaseUtcOffset;
        }
    }

    private static List<FileInfo> EnumerateAllMediaFilesSafe(string rootDir, string? excludeSubDir)
    {
        var result = new List<FileInfo>();
        var pendingDirs = new Stack<string>();
        var visitedPhysicalDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string appBaseNorm = SafeNormalizeOrEmpty(PortableEnvironment.AppBaseDirectory);
        string appDataNorm = SafeNormalizeOrEmpty(PortableEnvironment.DataDirectory);
        string appCacheNorm = SafeNormalizeOrEmpty(PortableEnvironment.WorkCacheDirectory);

        // 預先將根目錄與所有上層祖先目錄加入已造訪集合，徹底杜絕子目錄 Junction 指回上層造成無窮迴圈！
        SeedVisitedWithAncestors(rootDir, visitedPhysicalDirs);
        pendingDirs.Push(rootDir);

        while (pendingDirs.Count > 0)
        {
            string currentDir = pendingDirs.Pop();
            string extCurrentDir = PortableEnvironment.ToExtendedSyntaxPath(currentDir);

            try
            {
                var curDirInfo = new DirectoryInfo(extCurrentDir);
                foreach (DirectoryInfo subDirInfo in curDirInfo.EnumerateDirectories())
                {
                    string cleanSubPath = PortableEnvironment.StripExtendedPrefix(subDirInfo.FullName);
                    string normSub = PortableEnvironment.NormalizeDirectoryPath(cleanSubPath);

                    if (excludeSubDir != null && string.Equals(normSub, excludeSubDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if ((!string.IsNullOrEmpty(appBaseNorm) && string.Equals(normSub, appBaseNorm, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(appDataNorm) && string.Equals(normSub, appDataNorm, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(appCacheNorm) && string.Equals(normSub, appCacheNorm, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    string name = subDirInfo.Name;
                    if (name.StartsWith('.') ||
                        name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("work_cache", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("YT8KBox_Output", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // 關鍵：僅對真正的目錄符號連結/Junction (LinkTarget != null) 解析實體路徑去重，完整支援 OneDrive / iCloud 雲端同步資料夾！
                    string physicalKey = normSub;
                    try
                    {
                        if (subDirInfo.LinkTarget != null)
                        {
                            FileSystemInfo? target = subDirInfo.ResolveLinkTarget(returnFinalTarget: true);
                            if (target != null)
                            {
                                physicalKey = PortableEnvironment.NormalizeDirectoryPath(target.FullName);
                            }
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    if (!visitedPhysicalDirs.Add(physicalKey))
                        continue;

                    pendingDirs.Push(normSub);
                }
            }
            catch
            {
                // 跳過無讀取權限的系統子目錄
            }

            try
            {
                var curDirInfo = new DirectoryInfo(extCurrentDir);
                foreach (FileInfo fi in curDirInfo.EnumerateFiles())
                {
                    string ext = fi.Extension;
                    if (!SupportedPhotoExtensions.Contains(ext) && !SupportedVideoExtensions.Contains(ext))
                        continue;

                    string stem = Path.GetFileNameWithoutExtension(fi.Name);
                    if (stem.StartsWith(".merging_", StringComparison.OrdinalIgnoreCase) ||
                        stem.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase) ||
                        OwnGeneratedBoxFileRegex().IsMatch(stem))
                    {
                        // 自動排除本軟體自身產生的箱子檔案與暫存檔，杜絕自我吞噬遞迴打包
                        continue;
                    }

                    if (fi.Length > 0)
                    {
                        result.Add(fi);
                    }
                }
            }
            catch
            {
                // 跳過異常項目
            }
        }

        return result;
    }

    private static void SeedVisitedWithAncestors(string rootDir, HashSet<string> visited)
    {
        try
        {
            var di = new DirectoryInfo(PortableEnvironment.ToExtendedSyntaxPath(rootDir));
            for (DirectoryInfo? cur = di; cur != null; cur = cur.Parent)
            {
                string clean = PortableEnvironment.NormalizeDirectoryPath(cur.FullName);
                visited.Add(clean);
                if (cur.LinkTarget != null)
                {
                    FileSystemInfo? resolved = cur.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved != null)
                        visited.Add(PortableEnvironment.NormalizeDirectoryPath(resolved.FullName));
                }
            }
        }
        catch
        {
            visited.Add(rootDir);
        }
    }

    private static string SafeNormalizeOrEmpty(string path)
    {
        try { return PortableEnvironment.NormalizeDirectoryPath(path); }
        catch { return string.Empty; }
    }

    private static async Task<ScopedAnalyzedItem> AnalyzeSingleFileAsync(string normalizedRoot, FileInfo fileInfo, CancellationToken ct)
    {
        string cleanFullPath = PortableEnvironment.StripExtendedPrefix(fileInfo.FullName);
        string ext = fileInfo.Extension;
        bool isVideo = SupportedVideoExtensions.Contains(ext);
        string relativePath = Path.GetRelativePath(normalizedRoot, cleanFullPath);
        string firstSubfolder = ExtractFirstLevelSubfolder(relativePath);

        var item = new MediaItem
        {
            FullPath = cleanFullPath,
            RelativePath = relativePath,
            FileName = fileInfo.Name,
            FirstLevelSubfolder = firstSubfolder,
            Kind = isVideo ? MediaKind.Video : MediaKind.Photo,
            SourceFileSizeBytes = fileInfo.Length
        };

        TimeSpan? explicitOffset = null;
        DateTime? rawUtcInstant = null;

        if (!isVideo)
        {
            // 偵測動態 GIF / 動態 WebP / APNG：若為多幀動畫則自動轉由動態視訊管線處理，保留完整動態效果而不變靜態單幀！
            if (TryDetectAnimatedImage(cleanFullPath, ext, out double animDurationSec, out int animW, out int animH))
            {
                item.Kind = MediaKind.Video;
                item.IsAnimatedImage = true;
                item.HasVideoStream = true;
                item.HasAudioStream = false;
                item.IsDurationKnown = true;
                item.SourceDurationSeconds = animDurationSec;
                item.VideoStreamDurationSeconds = animDurationSec;
                item.SourceWidth = animW;
                item.SourceHeight = animH;
            }

            PopulatePhotoMetadata(item, fileInfo, cleanFullPath, out explicitOffset, out rawUtcInstant);
        }
        else
        {
            await PopulateVideoMetadataAsync(item, fileInfo, cleanFullPath, ct).ConfigureAwait(false);
            explicitOffset = _lastVideoExplicitOffset.Value;
            rawUtcInstant = _lastVideoUtcInstant.Value;
            _lastVideoExplicitOffset.Value = null;
            _lastVideoUtcInstant.Value = null;
        }

        return new ScopedAnalyzedItem(item, explicitOffset, rawUtcInstant);
    }

    private static readonly AsyncLocal<TimeSpan?> _lastVideoExplicitOffset = new();
    private static readonly AsyncLocal<DateTime?> _lastVideoUtcInstant = new();

    private static string ExtractFirstLevelSubfolder(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return string.Empty;

        int sepIdx = relativePath.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (sepIdx <= 0)
            return string.Empty;

        string sub = relativePath[..sepIdx];
        if (sub is "." or "..")
            return string.Empty;

        return sub;
    }

    /// <summary>
    /// 極速標頭探測是否為多幀動態 GIF / 動態 WebP / APNG，並計算真實動畫播放總秒數
    /// </summary>
    private static bool TryDetectAnimatedImage(string filePath, string ext, out double durationSeconds, out int width, out int height)
    {
        durationSeconds = 0;
        width = 0;
        height = 0;

        bool mayBeAnimated = false;
        try
        {
            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".apng", StringComparison.OrdinalIgnoreCase))
            {
                mayBeAnimated = true;
            }
            else if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                // WebP RIFF 標頭快速檢查 VP8X Animation 旗標位元 (Byte 20 bit 1 = 0x02)
                Span<byte> hdr = stackalloc byte[32];
                using var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = fs.Read(hdr);
                if (read >= 21 &&
                    hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F' &&
                    hdr[8] == (byte)'W' && hdr[9] == (byte)'E' && hdr[10] == (byte)'B' && hdr[11] == (byte)'P' &&
                    hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'X' &&
                    (hdr[20] & 0x02) != 0)
                {
                    mayBeAnimated = true;
                }
            }
            else if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                // PNG 快速檢查 IDAT 前是否含有 acTL 動畫控制區塊
                Span<byte> hdr = stackalloc byte[4096];
                using var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = fs.Read(hdr);
                if (read >= 32 && hdr[0] == 0x89 && hdr[1] == (byte)'P' && hdr[2] == (byte)'N' && hdr[3] == (byte)'G')
                {
                    ReadOnlySpan<byte> slice = hdr[..read];
                    int actlIdx = slice.IndexOf("acTL"u8);
                    int idatIdx = slice.IndexOf("IDAT"u8);
                    if (actlIdx > 0 && (idatIdx < 0 || actlIdx < idatIdx))
                    {
                        mayBeAnimated = true;
                    }
                }
            }

            if (!mayBeAnimated)
                return false;

            // 對於 GIF / WebP 透過 MagickImageCollection.Ping 快速計算各幀延遲總和
            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                using var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var col = new MagickImageCollection();
                col.Ping(fs);
                if (col.Count > 1)
                {
                    width = (int)col[0].Width;
                    height = (int)col[0].Height;
                    double totalSec = 0.0;
                    foreach (var frame in col)
                    {
                        double ticksPerSec = frame.AnimationTicksPerSecond > 0 ? frame.AnimationTicksPerSecond : 100.0;
                        double delaySec = frame.AnimationDelay / ticksPerSec;
                        // 瀏覽器與播放器標準：<= 10ms 延遲視為 100ms (10fps)
                        if (delaySec <= 0.01) delaySec = 0.10;
                        totalSec += delaySec;
                    }
                    durationSeconds = Math.Clamp(totalSec, 0.5, 600.0);
                    return true;
                }
                return false;
            }

            // 對於 APNG 解析 acTL num_frames 與 fcTL 延遲
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".apng", StringComparison.OrdinalIgnoreCase))
            {
                if (TryInspectApngDuration(filePath, out int frames, out double apngSec, out int pw, out int ph) && frames > 1)
                {
                    width = pw;
                    height = ph;
                    durationSeconds = Math.Clamp(apngSec, 0.5, 600.0);
                    return true;
                }
            }
        }
        catch
        {
            // 非動畫或損壞標頭安全退回靜態圖處理
        }

        return false;
    }

    private static bool TryInspectApngDuration(string filePath, out int frameCount, out double totalSeconds, out int width, out int height)
    {
        frameCount = 0;
        totalSeconds = 0;
        width = 0;
        height = 0;

        using var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 40 || fs.Length > 200L * 1024 * 1024)
            return false;

        Span<byte> sig = stackalloc byte[8];
        if (fs.Read(sig) != 8 || sig[0] != 0x89 || sig[1] != (byte)'P')
            return false;

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> buf = stackalloc byte[32];

        while (fs.Position + 12 <= fs.Length)
        {
            if (fs.Read(chunkHeader) != 8) break;
            uint len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            ReadOnlySpan<byte> type = chunkHeader[4..8];
            long nextChunkPos = fs.Position + len + 4; // +4 CRC

            if (type.SequenceEqual("IHDR"u8) && len >= 8)
            {
                if (fs.Read(buf[..8]) == 8)
                {
                    width = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf[..4]);
                    height = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf[4..8]);
                }
            }
            else if (type.SequenceEqual("acTL"u8) && len >= 8)
            {
                if (fs.Read(buf[..8]) == 8)
                {
                    frameCount = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf[..4]);
                }
            }
            else if (type.SequenceEqual("fcTL"u8) && len >= 24)
            {
                if (fs.Read(buf[..24]) == 24)
                {
                    ushort delayNum = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf[20..22]);
                    ushort delayDen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf[22..24]);
                    if (delayDen == 0) delayDen = 100;
                    double d = (double)delayNum / delayDen;
                    if (d <= 0.01) d = 0.10;
                    totalSeconds += d;
                }
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }

            if (nextChunkPos > fs.Length || nextChunkPos <= fs.Position - 8)
                break;
            fs.Position = nextChunkPos;
        }

        if (frameCount > 1 && totalSeconds <= 0.01)
            totalSeconds = frameCount * 0.10;

        return frameCount > 1;
    }

    private static void PopulatePhotoMetadata(
        MediaItem item,
        FileInfo fileInfo,
        string cleanFullPath,
        out TimeSpan? explicitOffset,
        out DateTime? rawUtcInstant)
    {
        explicitOffset = null;
        rawUtcInstant = null;
        DateTime? exifTime = null;
        string timeSource = string.Empty;

        // 第一道引擎：純 C# MetadataExtractor 透過長路徑 FileStream 極速讀取 EXIF 與時區/GPS
        try
        {
            IReadOnlyList<MetadataExtractor.Directory> directories;
            using (var fs = PortableEnvironment.OpenExtendedFileStream(cleanFullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                directories = ImageMetadataReader.ReadMetadata(fs);
            }

            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (subIfd != null)
            {
                if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out DateTime dtOrig) && IsReasonableDate(dtOrig))
                {
                    string? subSec = subIfd.GetString(ExifDirectoryBase.TagSubsecondTimeOriginal);
                    exifTime = ApplySubseconds(DateTime.SpecifyKind(dtOrig, DateTimeKind.Unspecified), subSec);
                    timeSource = "EXIF DateTimeOriginal";

                    string? tzStr = subIfd.GetString(ExifDirectoryBase.TagTimeZoneOriginal)
                                 ?? subIfd.GetString(ExifDirectoryBase.TagTimeZone);
                    if (TryParseUtcOffsetString(tzStr, out TimeSpan parsedTz))
                    {
                        explicitOffset = parsedTz;
                    }
                }
                else if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out DateTime dtDig) && IsReasonableDate(dtDig))
                {
                    string? subSec = subIfd.GetString(ExifDirectoryBase.TagSubsecondTimeDigitized);
                    exifTime = ApplySubseconds(DateTime.SpecifyKind(dtDig, DateTimeKind.Unspecified), subSec);
                    timeSource = "EXIF DateTimeDigitized";

                    string? tzStr = subIfd.GetString(ExifDirectoryBase.TagTimeZoneDigitized)
                                 ?? subIfd.GetString(ExifDirectoryBase.TagTimeZone);
                    if (TryParseUtcOffsetString(tzStr, out TimeSpan parsedTz))
                    {
                        explicitOffset = parsedTz;
                    }
                }
            }

            if (exifTime == null)
            {
                var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
                if (ifd0 != null && ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out DateTime dt0) && IsReasonableDate(dt0))
                {
                    exifTime = DateTime.SpecifyKind(dt0, DateTimeKind.Unspecified);
                    timeSource = "EXIF DateTime";
                }
            }

            // 若無 EXIF 0x9011 時區標籤，嘗試利用 GPS 衛星 UTC 時間反推拍攝地真實時區！
            if (exifTime != null && explicitOffset == null)
            {
                var gpsDir = directories.OfType<GpsDirectory>().FirstOrDefault();
                if (gpsDir != null && gpsDir.TryGetGpsDate(out DateTime gpsUtc))
                {
                    double diffMinutes = (exifTime.Value - DateTime.SpecifyKind(gpsUtc, DateTimeKind.Unspecified)).TotalMinutes;
                    if (Math.Abs(diffMinutes) <= 15 * 60)
                    {
                        double roundedQuarterHours = Math.Round(diffMinutes / 15.0) * 15.0;
                        explicitOffset = TimeSpan.FromMinutes(roundedQuarterHours);
                    }
                }
            }

            // 排除縮圖目錄 (ExifThumbnailDirectory)，並取最大寬高避免 RAW 內嵌 160x120 縮圖蓋過主感光元件解析度！
            foreach (var dir in directories)
            {
                if (dir is ExifThumbnailDirectory)
                    continue;

                foreach (var tag in dir.Tags)
                {
                    if (tag.Name.Equals("Image Width", StringComparison.OrdinalIgnoreCase) ||
                        tag.Name.Equals("Exif Image Width", StringComparison.OrdinalIgnoreCase))
                    {
                        int w = ParseFirstInt(tag.Description);
                        if (w > item.SourceWidth) item.SourceWidth = w;
                    }
                    else if (tag.Name.Equals("Image Height", StringComparison.OrdinalIgnoreCase) ||
                             tag.Name.Equals("Exif Image Height", StringComparison.OrdinalIgnoreCase))
                    {
                        int h = ParseFirstInt(tag.Description);
                        if (h > item.SourceHeight) item.SourceHeight = h;
                    }
                }
            }
        }
        catch
        {
            // 交由第二道 Magick.NET libheif/LibRaw 標頭探測補強
        }

        // 第二道引擎：若為新款 HEIC / AVIF / JXL / RAW 等格式且第一道未讀出時間或尺寸，使用 Magick.NET Ping (搭配 using 杜絕原生記憶體洩漏！)
        if (exifTime == null || item.SourceWidth == 0 || item.SourceHeight == 0)
        {
            try
            {
                using var fs = PortableEnvironment.OpenExtendedFileStream(cleanFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
                MagickFormat fmt = PhotoDecoderService.ResolveMagickFormat(fileInfo.Extension);
                if (fmt != MagickFormat.Unknown) settings.Format = fmt;

                using var info = new MagickImage();
                info.Ping(fs, settings);
                if ((int)info.Width > item.SourceWidth) item.SourceWidth = (int)info.Width;
                if ((int)info.Height > item.SourceHeight) item.SourceHeight = (int)info.Height;

                if (exifTime == null)
                {
                    var exifProfile = info.GetExifProfile();
                    if (exifProfile != null)
                    {
                        string? rawDt = exifProfile.GetValue(ExifTag.DateTimeOriginal)?.Value
                                     ?? exifProfile.GetValue(ExifTag.DateTimeDigitized)?.Value
                                     ?? exifProfile.GetValue(ExifTag.DateTime)?.Value;

                        if (!string.IsNullOrWhiteSpace(rawDt) && TryParseExifDateString(rawDt, out DateTime parsedExif, out TimeSpan? parsedOffset) && IsReasonableDate(parsedExif))
                        {
                            string? subSec = exifProfile.GetValue(ExifTag.SubsecTimeOriginal)?.Value;
                            exifTime = ApplySubseconds(parsedExif, subSec);
                            explicitOffset ??= parsedOffset;
                            timeSource = "Magick EXIF";
                        }

                        if (explicitOffset == null)
                        {
                            string? tzTag = exifProfile.GetValue(ExifTag.OffsetTimeOriginal)?.Value
                                         ?? exifProfile.GetValue(ExifTag.OffsetTime)?.Value;
                            if (TryParseUtcOffsetString(tzTag, out TimeSpan off))
                                explicitOffset = off;
                        }
                    }
                }
            }
            catch
            {
                // 忽略標頭探測例外
            }
        }

        if (exifTime != null)
        {
            item.CaptureTime = exifTime.Value;
            item.TimeSource = timeSource;
            return;
        }

        if (TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnTime, out bool fnIsUtc))
        {
            item.CaptureTime = fnTime;
            item.TimeSource = "FileName";
            if (fnIsUtc)
            {
                rawUtcInstant = fnTime.ToUniversalTime();
            }
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo, out DateTime fsUtc);
        rawUtcInstant = fsUtc;
        item.TimeSource = "FileSystem";
    }

    private static async Task PopulateVideoMetadataAsync(
        MediaItem item,
        FileInfo fileInfo,
        string cleanFullPath,
        CancellationToken ct)
    {
        DateTimeOffset? appleCreationDate = null;
        DateTime? creationUtc = null;
        bool isAndroidRecording = false;
        bool probeSucceeded = false;
        bool foundRealVideoStream = false;
        double formatDuration = 0;
        double videoStreamDuration = 0;

        if (File.Exists(PortableEnvironment.FfprobePath))
        {
            // 關鍵：使用 -i file:\\?\... 傳遞路徑，解決 >260 字元長路徑失敗以及 '-' 開頭檔名參數注入問題！
            var args = new List<string>
            {
                "-v", "quiet",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                "-i", PortableEnvironment.ToFfmpegFileUrl(cleanFullPath)
            };

            var res = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, args, ct, timeoutMs: 20000)
                .ConfigureAwait(false);

            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
                    JsonElement root = doc.RootElement;
                    probeSucceeded = true;

                    if (root.TryGetProperty("format", out JsonElement fmt))
                    {
                        if (fmt.TryGetProperty("duration", out JsonElement durEl) &&
                            double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur) &&
                            double.IsFinite(dur) && dur > 0)
                        {
                            formatDuration = dur;
                        }

                        if (fmt.TryGetProperty("tags", out JsonElement tagsEl))
                        {
                            // Apple iPhone / iPad 專屬精確拍攝起始時間 + 當地時區偏移 (例如 2024-04-01T18:30:12+0900)
                            if (TryGetPropertyCaseInsensitive(tagsEl, "com.apple.quicktime.creationdate", out string? appleStr) &&
                                !string.IsNullOrWhiteSpace(appleStr) &&
                                DateTimeOffset.TryParse(appleStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset appleDto) &&
                                IsReasonableDate(appleDto.DateTime))
                            {
                                appleCreationDate = appleDto;
                            }

                            if (TryGetPropertyCaseInsensitive(tagsEl, "com.android.version", out string? androidVer) &&
                                !string.IsNullOrWhiteSpace(androidVer))
                            {
                                isAndroidRecording = true;
                            }

                            if (TryGetPropertyCaseInsensitive(tagsEl, "creation_time", out string? ctStr) &&
                                !string.IsNullOrWhiteSpace(ctStr) &&
                                DateTimeOffset.TryParse(ctStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto) &&
                                IsReasonableDate(dto.UtcDateTime))
                            {
                                creationUtc = dto.UtcDateTime;
                            }
                        }
                    }

                    if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement stream in streamsEl.EnumerateArray())
                        {
                            string codecType = stream.TryGetProperty("codec_type", out var ctProp) ? ctProp.GetString() ?? "" : "";

                            // 排除 MP4/MKV 內嵌封面縮圖軌 (attached_pic == 1)，只讀取真正的動態視訊串流
                            bool isAttachedPic = stream.TryGetProperty("disposition", out var dispEl) &&
                                                 dispEl.TryGetProperty("attached_pic", out var apEl) &&
                                                 apEl.ValueKind == JsonValueKind.Number &&
                                                 apEl.GetInt32() == 1;

                            if (codecType == "video" && !isAttachedPic && !foundRealVideoStream)
                            {
                                int w = stream.TryGetProperty("width", out var wProp) ? wProp.GetInt32() : 0;
                                int h = stream.TryGetProperty("height", out var hProp) ? hProp.GetInt32() : 0;
                                if (w > 0 && h > 0)
                                {
                                    foundRealVideoStream = true;
                                    item.SourceVideoCodec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "";
                                    item.SourceWidth = w;
                                    item.SourceHeight = h;
                                    item.ColorTransfer = stream.TryGetProperty("color_transfer", out var trProp) ? trProp.GetString() ?? "" : "";
                                    item.ColorPrimaries = stream.TryGetProperty("color_primaries", out var prProp) ? prProp.GetString() ?? "" : "";
                                    item.ColorSpace = stream.TryGetProperty("color_space", out var csProp) ? csProp.GetString() ?? "" : "";

                                    if (stream.TryGetProperty("sample_aspect_ratio", out var sarProp))
                                    {
                                        string? sarStr = sarProp.GetString();
                                        item.HasNonSquareSar = IsNonSquareSampleAspectRatio(sarStr);
                                    }

                                    if (stream.TryGetProperty("duration", out var sDur) &&
                                        double.TryParse(sDur.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double vd) &&
                                        double.IsFinite(vd) && vd > 0)
                                    {
                                        videoStreamDuration = vd;
                                        item.VideoStreamDurationSeconds = vd;
                                    }

                                    if (stream.TryGetProperty("tags", out var sTags) &&
                                        TryGetPropertyCaseInsensitive(sTags, "rotate", out string? rotStr) &&
                                        int.TryParse(rotStr, out int rot))
                                    {
                                        item.RotationDegrees = ((rot % 360) + 360) % 360;
                                    }
                                    else if (stream.TryGetProperty("side_data_list", out var sdList) && sdList.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var sd in sdList.EnumerateArray())
                                        {
                                            if (sd.TryGetProperty("rotation", out var rEl) && rEl.TryGetDouble(out double rVal))
                                            {
                                                item.RotationDegrees = (((int)Math.Round(rVal) % 360) + 360) % 360;
                                            }
                                        }
                                    }
                                }
                            }
                            else if (codecType == "audio" && !item.HasAudioStream)
                            {
                                string aCodec = stream.TryGetProperty("codec_name", out var acProp) ? acProp.GetString() ?? "" : "";
                                int channels = stream.TryGetProperty("channels", out var chProp) && chProp.ValueKind == JsonValueKind.Number
                                    ? chProp.GetInt32()
                                    : 0;
                                if (!string.IsNullOrWhiteSpace(aCodec) &&
                                    !aCodec.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                    channels > 0)
                                {
                                    item.HasAudioStream = true;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    probeSucceeded = false;
                }
            }
        }

        // 關鍵修正：只有當 ffprobe 成功執行且確認無視訊軌時，才標記 HasVideoStream = false（如純音訊 .mp4）；
        // 若 ffprobe 因 NAS 網路延遲逾時，維持 HasVideoStream = true 交由 FFmpeg 正式解碼，絕不把真實影片誤變 1 秒黑畫面！
        item.HasVideoStream = probeSucceeded ? foundRealVideoStream : true;

        double bestDur = videoStreamDuration > 0 ? Math.Max(formatDuration, videoStreamDuration) : formatDuration;
        if (bestDur > 0)
        {
            item.IsDurationKnown = true;
            item.SourceDurationSeconds = Math.Max(0.1, bestDur);
        }
        else
        {
            item.IsDurationKnown = false;
            item.SourceDurationSeconds = 1.0;
        }

        // 1. 優先採用 Apple QuickTime creationdate（精確錄影開始時間 + 拍攝地真實時區）
        if (appleCreationDate.HasValue)
        {
            item.CaptureTime = DateTime.SpecifyKind(appleCreationDate.Value.DateTime, DateTimeKind.Unspecified);
            item.TimeSource = "Apple QuickTime creationdate";
            _lastVideoExplicitOffset.Value = appleCreationDate.Value.Offset;
            _lastVideoUtcInstant.Value = appleCreationDate.Value.UtcDateTime;
            return;
        }

        bool hasFileNameTime = TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnTime, out bool fnIsUtc);

        // 2. 同時具有檔名時間與容器 creation_time (UTC)：比對推算起始時間與拍攝時區（Android/Samsung/GoPro MP4 標頭多寫入錄影結束時間！）
        if (creationUtc.HasValue && hasFileNameTime)
        {
            if (fnIsUtc)
            {
                DateTime fnUtc = fnTime.ToUniversalTime();
                DateTime startUtc = fnUtc <= creationUtc.Value ? fnUtc : creationUtc.Value;
                item.CaptureTime = startUtc.ToLocalTime();
                item.TimeSource = "Video StartTime (UTC FileName+QuickTime)";
                _lastVideoUtcInstant.Value = startUtc;
                return;
            }

            // 檢查本機時區下是否吻合
            DateTime creationInLocal = creationUtc.Value.ToLocalTime();
            double localDiffSec = Math.Abs((creationInLocal - fnTime).TotalSeconds);
            if (localDiffSec <= item.SourceDurationSeconds + 120.0)
            {
                DateTime startLocal = fnTime < creationInLocal ? fnTime : creationInLocal;
                TimeSpan localOff = SafeGetLocalUtcOffset(startLocal);
                item.CaptureTime = DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified);
                item.TimeSource = "Video StartTime (FileName+QuickTime)";
                _lastVideoExplicitOffset.Value = localOff;
                _lastVideoUtcInstant.Value = DateTime.SpecifyKind(startLocal - localOff, DateTimeKind.Utc);
                return;
            }

            // 檢查跨時區旅遊情境：若 fnTime (當地錄影起點) 與 (creationUtc - duration) 相差整數 15 分鐘時區（-12h..+14h）
            DateTime estStartUtc = item.IsDurationKnown
                ? creationUtc.Value.AddSeconds(-item.SourceDurationSeconds)
                : creationUtc.Value;
            double rawTzMinutes = (DateTime.SpecifyKind(fnTime, DateTimeKind.Unspecified) - DateTime.SpecifyKind(estStartUtc, DateTimeKind.Unspecified)).TotalMinutes;
            double snappedTzMinutes = Math.Round(rawTzMinutes / 15.0) * 15.0;
            if (Math.Abs(snappedTzMinutes) <= 14 * 60 && Math.Abs(rawTzMinutes - snappedTzMinutes) <= 2.5)
            {
                TimeSpan inferredTz = TimeSpan.FromMinutes(snappedTzMinutes);
                item.CaptureTime = DateTime.SpecifyKind(fnTime, DateTimeKind.Unspecified);
                item.TimeSource = "Video StartTime (Inferred Travel TimeZone)";
                _lastVideoExplicitOffset.Value = inferredTz;
                _lastVideoUtcInstant.Value = DateTime.SpecifyKind(DateTime.SpecifyKind(fnTime, DateTimeKind.Unspecified) - inferredTz, DateTimeKind.Utc);
                return;
            }
        }

        // 3. 僅有容器 creation_time (UTC)，無檔名時間（如相機 C0001.MP4 / DJI_0001.MP4）：
        // 若為 Android 或檔案最後寫入時間與 creation_time 相差 <= 15 秒，代表標頭記錄的是「封裝結束瞬間」，自動扣除片長還原真實「按下錄影鍵瞬間」！
        if (creationUtc.HasValue)
        {
            DateTime effectiveUtc = creationUtc.Value;
            if (item.IsDurationKnown && item.SourceDurationSeconds >= 2.0 &&
                (isAndroidRecording || Math.Abs((fileInfo.LastWriteTimeUtc - creationUtc.Value).TotalSeconds) <= 15.0))
            {
                effectiveUtc = creationUtc.Value.AddSeconds(-item.SourceDurationSeconds);
            }

            item.CaptureTime = effectiveUtc.ToLocalTime();
            item.TimeSource = "QuickTime creation_time (Start Adjusted)";
            _lastVideoUtcInstant.Value = effectiveUtc;
            return;
        }

        if (hasFileNameTime)
        {
            item.CaptureTime = fnTime;
            item.TimeSource = "FileName";
            if (fnIsUtc)
            {
                _lastVideoUtcInstant.Value = fnTime.ToUniversalTime();
            }
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo, out DateTime fallbackFsUtc);
        _lastVideoUtcInstant.Value = fallbackFsUtc;
        item.TimeSource = "FileSystem";
    }

    private static bool IsNonSquareSampleAspectRatio(string? sar)
    {
        if (string.IsNullOrWhiteSpace(sar) || sar is "1:1" or "0:1" or "1/1" or "N/A")
            return false;

        string[] parts = sar.Split([':', '/']);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int den) &&
            num > 0 && den > 0)
        {
            return Math.Abs((double)num / den - 1.0) > 0.01;
        }

        return false;
    }

    private static bool TryParseUtcOffsetString(string? text, out TimeSpan offset)
    {
        offset = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = text.Trim();
        if (s.Equals("Z", StringComparison.OrdinalIgnoreCase))
        {
            offset = TimeSpan.Zero;
            return true;
        }

        int sign = 1;
        if (s[0] == '+') s = s[1..];
        else if (s[0] == '-') { sign = -1; s = s[1..]; }
        else return false;

        string[] parts = s.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
            h <= 14 && m < 60)
        {
            offset = new TimeSpan(sign * h, sign * m, 0);
            return true;
        }
        if (parts.Length == 1 && s.Length == 4 &&
            int.TryParse(s[..2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h2) &&
            int.TryParse(s[2..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m2) &&
            h2 <= 14 && m2 < 60)
        {
            offset = new TimeSpan(sign * h2, sign * m2, 0);
            return true;
        }

        return false;
    }

    private static bool TryParseExifDateString(string raw, out DateTime dt, out TimeSpan? explicitOffset)
    {
        explicitOffset = null;
        string cleaned = raw.Trim('\0', ' ');

        if (DateTimeOffset.TryParseExact(
            cleaned,
            ["yyyy:MM:dd HH:mm:sszzz", "yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mm:ssK"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateTimeOffset dto))
        {
            dt = DateTime.SpecifyKind(dto.DateTime, DateTimeKind.Unspecified);
            explicitOffset = dto.Offset;
            return true;
        }

        string[] formats =
        [
            "yyyy:MM:dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss"
        ];
        if (DateTime.TryParseExact(cleaned, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            dt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }

        if (DateTime.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dt))
        {
            return true;
        }

        return false;
    }

    public static bool TryParseTimestampFromFileName(string fileName, out DateTime result) =>
        TryParseTimestampFromFileName(fileName, out result, out _);

    public static bool TryParseTimestampFromFileName(string fileName, out DateTime result, out bool isExplicitUtc)
    {
        isExplicitUtc = false;
        string stem = Path.GetFileNameWithoutExtension(fileName);

        // 1. Google Pixel 專屬 PXL_yyyyMMdd_HHmmssfff (UTC + 毫秒)
        Match px = PixelFileNameRegex().Match(stem);
        if (px.Success)
        {
            if (TryConstructDate(px, out DateTime utcDt))
            {
                string msRaw = px.Groups["ms"].Value;
                if (!string.IsNullOrEmpty(msRaw) && int.TryParse(msRaw.PadRight(3, '0'), out int ms))
                {
                    utcDt = utcDt.AddMilliseconds(ms);
                }
                utcDt = DateTime.SpecifyKind(utcDt, DateTimeKind.Utc);
                if (IsReasonableDate(utcDt))
                {
                    isExplicitUtc = true;
                    result = utcDt.ToLocalTime();
                    return true;
                }
            }
        }

        // 2. 標準帶分隔或緊湊 14 碼日期時間
        Match m = FileNameTimestampRegex().Match(stem);
        if (m.Success && TryConstructDate(m, out DateTime localDt) && IsReasonableDate(localDt))
        {
            result = DateTime.SpecifyKind(localDt, DateTimeKind.Local);
            return true;
        }

        // 3. WeChat / 匯出 13 碼毫秒 Unix Epoch
        Match ux = UnixEpochMsFileNameRegex().Match(stem);
        if (ux.Success && long.TryParse(ux.Groups["ms"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long epochMs))
        {
            try
            {
                DateTimeOffset dto = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                if (dto.Year >= 1995 && dto.UtcDateTime <= DateTime.UtcNow.AddDays(3))
                {
                    isExplicitUtc = true;
                    result = dto.LocalDateTime;
                    return true;
                }
            }
            catch { }
        }

        // 4. WhatsApp 等僅含日期檔名 (預設中午 12:00:00 並靠檔名自然序號 WA0001.. 排定先後)
        Match wa = DateOnlyWhatsAppRegex().Match(stem);
        if (wa.Success)
        {
            int y = int.Parse(wa.Groups["y"].Value, CultureInfo.InvariantCulture);
            int mo = int.Parse(wa.Groups["m"].Value, CultureInfo.InvariantCulture);
            int d = int.Parse(wa.Groups["d"].Value, CultureInfo.InvariantCulture);
            try
            {
                var dt = new DateTime(y, mo, d, 12, 0, 0, DateTimeKind.Local);
                if (IsReasonableDate(dt))
                {
                    result = dt;
                    return true;
                }
            }
            catch { }
        }

        result = default;
        return false;
    }

    private static bool TryConstructDate(Match m, out DateTime dt)
    {
        dt = default;
        try
        {
            int year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
            int day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            int hour = int.Parse(m.Groups["H"].Value, CultureInfo.InvariantCulture);
            int min = int.Parse(m.Groups["M"].Value, CultureInfo.InvariantCulture);
            int sec = int.Parse(m.Groups["S"].Value, CultureInfo.InvariantCulture);
            dt = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Unspecified);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime ApplySubseconds(DateTime dt, string? subSec)
    {
        if (string.IsNullOrWhiteSpace(subSec))
            return dt;

        string digits = new string(subSec.Trim().Where(char.IsDigit).Take(3).ToArray());
        if (digits.Length == 0)
            return dt;

        digits = digits.PadRight(3, '0');
        if (int.TryParse(digits, out int ms))
        {
            return dt.AddMilliseconds(ms);
        }
        return dt;
    }

    /// <summary>
    /// 支援 1900 年後的老照片掃描檔，同時精準排除 QuickTime 1904-01-01、Unix 1970-01-01 與相機沒電重設的 1980-01-01 00:00:00 假預設值
    /// </summary>
    private static bool IsReasonableDate(DateTime dt)
    {
        if (dt.Year < 1900 || dt > DateTime.Now.AddDays(3))
            return false;

        if (dt.Year == 1904 && dt.Month == 1 && dt.Day <= 2)
            return false;
        if (dt.Year == 1970 && dt.Month == 1 && dt.Day <= 2)
            return false;
        if (dt.Year == 1980 && dt.Month == 1 && dt.Day == 1 && dt.Hour == 0 && dt.Minute == 0 && dt.Second == 0)
            return false;

        return true;
    }

    private static DateTime GetBestFileSystemTime(FileInfo fi, out DateTime bestUtc)
    {
        DateTime writeLocal = fi.LastWriteTime;
        DateTime createLocal = fi.CreationTime;
        DateTime writeUtc = fi.LastWriteTimeUtc;
        DateTime createUtc = fi.CreationTimeUtc;

        bool wOk = IsReasonableDate(writeLocal);
        bool cOk = IsReasonableDate(createLocal);

        if (wOk && cOk)
        {
            if (writeUtc <= createUtc)
            {
                bestUtc = writeUtc;
                return writeLocal;
            }
            bestUtc = createUtc;
            return createLocal;
        }

        if (wOk)
        {
            bestUtc = writeUtc;
            return writeLocal;
        }

        bestUtc = createUtc;
        return createLocal;
    }

    private static int ParseFirstInt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;
        string digits = new string(text.TakeWhile(c => char.IsDigit(c) || c == ' ').ToArray()).Trim();
        return int.TryParse(digits, out int val) ? val : 0;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out string? value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value.GetString();
                    return true;
                }
            }
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Windows 檔案總管風格自然數字排序器（確保 IMG_2.jpg 排在 IMG_10.jpg 之前）
    /// </summary>
    public sealed class NaturalPathComparer : IComparer<string>
    {
        public static readonly NaturalPathComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            int ix = 0, iy = 0;
            int lx = x.Length, ly = y.Length;

            while (ix < lx && iy < ly)
            {
                char cx = x[ix];
                char cy = y[iy];

                if (char.IsAsciiDigit(cx) && char.IsAsciiDigit(cy))
                {
                    int zx = ix;
                    while (zx < lx && x[zx] == '0') zx++;
                    int ex = zx;
                    while (ex < lx && char.IsAsciiDigit(x[ex])) ex++;

                    int zy = iy;
                    while (zy < ly && y[zy] == '0') zy++;
                    int ey = zy;
                    while (ey < ly && char.IsAsciiDigit(y[ey])) ey++;

                    int significantLenX = ex - zx;
                    int significantLenY = ey - zy;
                    if (significantLenX != significantLenY)
                        return significantLenX.CompareTo(significantLenY);

                    for (int k = 0; k < significantLenX; k++)
                    {
                        int d = x[zx + k].CompareTo(y[zy + k]);
                        if (d != 0) return d;
                    }

                    // 數值相同但前導零不同時（如 02 vs 2），較多前導零排前以保持穩定
                    int totalDigitsX = ex - ix;
                    int totalDigitsY = ey - iy;
                    if (totalDigitsX != totalDigitsY)
                        return totalDigitsY.CompareTo(totalDigitsX);

                    ix = ex;
                    iy = ey;
                    continue;
                }

                char ux = char.ToUpperInvariant(cx);
                char uy = char.ToUpperInvariant(cy);
                if (ux != uy)
                    return ux.CompareTo(uy);

                ix++;
                iy++;
            }

            return (lx - ix).CompareTo(ly - iy);
        }
    }
}
