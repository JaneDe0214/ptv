using System.Buffers.Binary;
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
/// 1. 支援 140+ 種照片、專業 RAW、向量/HDR 圖檔與影片格式（含 HEIC / HEIF / HIF / AVIF / JXL / JP2 / EXR / HDR / SVG / QOI / 全廠牌 RAW / 動態 GIF·WebP·APNG·JXL·AVIF / HEVC / AV1 / VVC H.266 / ProRes / DNxHR / MOV / MKV / MTS / MXF / INSV 等）。
/// 2. 雙引擎 EXIF 時間讀取（含錯誤副檔名魔術位元組自動容錯）、跨時區旅遊相簿主時區對齊 (Two-Pass TimeZone Alignment)、Apple creationdate 與相機起點/終點雙模型因果消歧義。
/// 3. Symlink / Junction 實體祖先循環防護（同時完整相容 OneDrive / iCloud 與磁碟區掛載點）、Windows 自然檔名排序 (IMG_2 < IMG_10)。
/// 4. 全面透過長路徑 FileStream 與 file:\\?\ URL 讀取，支援 >260 字元路徑與 '-' 開頭檔名。
/// </summary>
public sealed partial class MediaScannerService
{
    public static readonly HashSet<string> SupportedPhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // 現代高效格式與蘋果/安卓照片
        ".heic", ".heif", ".hif", ".heics", ".avif", ".avifs", ".jxl", ".webp",
        // 標準點陣與印刷/設計圖檔
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jp2", ".j2k", ".j2c", ".jpf", ".jpx",
        ".png", ".apng", ".bmp", ".dib", ".tif", ".tiff", ".gif",
        ".psd", ".psb", ".xcf", ".tga", ".ico", ".cur",
        // 高動態範圍 (HDR/VFX) / 向量 / 專業與特殊影像格式
        ".exr", ".hdr", ".pfm", ".dpx", ".cin",
        ".svg", ".svgz", ".qoi", ".dds", ".pcx", ".sgi", ".xbm", ".xpm", ".wbmp",
        ".ppm", ".pgm", ".pbm", ".pnm", ".pam",
        // 全廠牌數位單眼 / 無反 / 中片幅 / 運動相機 RAW 原始檔
        ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2",
        ".dng", ".orf", ".ori", ".rw2", ".rwl", ".pef", ".ptx", ".raf", ".raw",
        ".3fr", ".fff", ".iiq", ".cap", ".eip", ".srw", ".erf",
        ".kdc", ".k25", ".dcr", ".dcs", ".drf", ".mef", ".mos", ".mrw", ".mdc",
        ".x3f", ".gpr", ".bay", ".bmq", ".cs1", ".rmf"
    };

    public static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // 主流容器與現代串流 (H.264 / HEVC / AV1 / VVC H.266 / VP9 / ProRes / DNxHR)
        ".mp4", ".mov", ".qt", ".m4v", ".m4s", ".mkv", ".webm", ".ogg", ".ogv", ".ogm",
        // 傳統電腦 / 攝影機 / 藍光 / 廣電 / 光碟格式
        ".avi", ".wmv", ".asf", ".mts", ".m2ts", ".ts", ".m2t", ".trp", ".tp", ".m2p", ".vro",
        ".3gp", ".3g2", ".flv", ".f4v",
        ".mpg", ".mpeg", ".mpe", ".mpv", ".m2v", ".mp2v", ".mpv2", ".mpeg2", ".mpeg4", ".vob",
        ".dv", ".mxf", ".gxf", ".lxf", ".wtv", ".dvr-ms",
        ".rm", ".rmvb", ".divx", ".xvid", ".tod", ".mod",
        // 運動相機 / 全景 / 行車紀錄器 / 遊戲動畫影音（刻意排除 GoPro 低解析度複本 .lrv）
        ".insv", ".360", ".dav", ".bik", ".bk2", ".smk", ".amv", ".nsv",
        // 原始視訊位元流與無損/封裝串流
        ".h264", ".264", ".h265", ".265", ".hevc", ".vvc", ".h266", ".266",
        ".ivf", ".av1", ".nut", ".y4m", ".mjpeg", ".mjpg"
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

    // 排除本程式自身產出的箱子檔（含序號防撞 _02、_HHmmss、JobId 後綴與動態位數 _Part001）
    [GeneratedRegex(@"_(8K|\d{3,4}p)箱(_[0-9a-zA-Z]{2,12}(_[0-9a-zA-Z]{1,12})?)?(_Part\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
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
        AlignAlbumTimelineUtcTicks(validAnalyzed);

        // 嚴格依照對齊後 UTC 時間軸升冪排序；同時間（如高速連拍）依自然數字順序排列路徑與檔名 (IMG_2 < IMG_10)
        var sorted = validAnalyzed
            .Select(x => x.Item)
            .OrderBy(x => x.SortTimestampUtcTicks)
            .ThenBy(x => x.CaptureTime)
            .ThenBy(x => x.RelativePath, NaturalPathComparer.Instance)
            .ToList();

        // 根據單 Part 時長上限與單 Part 十進位容量上限決定超長單檔預切門檻
        double safePeakBytesPerSec = Math.Max(4_000_000.0, (maxBitrateMbps * 1_000_000.0 / 8.0) * 1.05 + 400_000.0);
        double effectiveMaxBytes = Math.Clamp(maxPartSizeBytes, 1024L * 1024L, BoxJob.SafeHardMaxPartBytes);
        double sizeBasedMaxSeconds = Math.Max(2.0, (effectiveMaxBytes * 0.90) / safePeakBytesPerSec);
        double hardSizeMaxSeconds = Math.Max(2.0, (effectiveMaxBytes * 0.96) / safePeakBytesPerSec);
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
                    // 避免尾端切出小於 2.0 秒的極碎片段（同時確保不超過時長與容量硬上限）
                    if (remaining > sliceDur &&
                        (remaining - sliceDur) < 2.0 &&
                        remaining <= clampedPartDur &&
                        remaining <= hardSizeMaxSeconds)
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
                        IsInterlaced = item.IsInterlaced,
                        HasDisplayMatrixFlip = item.HasDisplayMatrixFlip,
                        IsDurationKnown = true,
                        VideoStreamDurationSeconds = sliceDur,
                        SourceFps = item.SourceFps,
                        SourceWidth = item.SourceWidth,
                        SourceHeight = item.SourceHeight,
                        RotationDegrees = item.RotationDegrees,
                        SourceDurationSeconds = sliceDur,
                        HasAudioStream = item.HasAudioStream,
                        AudioChannels = item.AudioChannels,
                        SourceVideoCodec = item.SourceVideoCodec,
                        SourcePixFmt = item.SourcePixFmt,
                        ColorTransfer = item.ColorTransfer,
                        ColorPrimaries = item.ColorPrimaries,
                        ColorSpace = item.ColorSpace,
                        ColorRange = item.ColorRange,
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

        TimeSpan localBaseOffset = TimeZoneInfo.Local.BaseUtcOffset;

        // 統計相簿內帶有明確時區資訊的項目，找出眾數主時區（平手時優先選擇接近本機時區且數值較大者，保證 100% 確定性）
        TimeSpan? albumDominantOffset = items
            .Where(x => x.ExplicitUtcOffset.HasValue)
            .GroupBy(x => TimeSpan.FromMinutes(Math.Round(x.ExplicitUtcOffset!.Value.TotalMinutes / 15.0) * 15.0))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => Math.Abs((g.Key - localBaseOffset).TotalMinutes))
            .ThenByDescending(g => g.Key.Ticks)
            .Select(g => (TimeSpan?)g.Key)
            .FirstOrDefault();

        foreach (ScopedAnalyzedItem entry in items)
        {
            MediaItem item = entry.Item;

            if (entry.RawUtcInstant.HasValue)
            {
                DateTime utc = DateTime.SpecifyKind(entry.RawUtcInstant.Value, DateTimeKind.Utc);
                item.SortTimestampUtcTicks = utc.Ticks;

                if (entry.ExplicitUtcOffset.HasValue)
                {
                    item.CaptureTime = DateTime.SpecifyKind(utc + entry.ExplicitUtcOffset.Value, DateTimeKind.Unspecified);
                }
                else if (albumDominantOffset.HasValue)
                {
                    item.CaptureTime = DateTime.SpecifyKind(utc + albumDominantOffset.Value, DateTimeKind.Unspecified);
                }
                else
                {
                    item.CaptureTime = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Unspecified);
                }
            }
            else
            {
                // 牆上時間（統一轉為 DateTimeKind.Unspecified 防止跨電腦 JSON 序列化時附加本機時區偏移）
                DateTime wall = DateTime.SpecifyKind(item.CaptureTime, DateTimeKind.Unspecified);
                item.CaptureTime = wall;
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
        string? excludePhysical = ResolvePhysicalPathOrDefault(excludeSubDir);

        // 預先將根目錄（及其解析後之實體目標）與所有上層祖先目錄加入已造訪集合，徹底杜絕子目錄 Junction 指回上層造成無窮迴圈！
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
                  try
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

                    string physicalKey = normSub;
                    string? linkTarget = null;
                    try
                    {
                        linkTarget = subDirInfo.LinkTarget;
                    }
                    catch
                    {
                        continue;
                    }

                    if (linkTarget != null)
                    {
                        // 支援 Windows 磁碟區掛載點 (Volume Mount Point: \\?\Volume{GUID}\)
                        if (linkTarget.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                        {
                            physicalKey = linkTarget.TrimEnd('\\');
                        }
                        else
                        {
                            try
                            {
                                FileSystemInfo? target = subDirInfo.ResolveLinkTarget(returnFinalTarget: true);
                                if (target == null || !target.Exists)
                                    continue;
                                physicalKey = PortableEnvironment.NormalizeDirectoryPath(target.FullName);
                            }
                            catch
                            {
                                continue;
                            }
                        }
                    }

                    if (excludePhysical != null && string.Equals(physicalKey, excludePhysical, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!visitedPhysicalDirs.Add(physicalKey))
                        continue;

                    pendingDirs.Push(normSub);
                  }
                  catch
                  {
                      // 單一異常/無權限子目錄不影響同層其他正常子目錄
                  }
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
                  try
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
                  catch
                  {
                      // 單一損毀或雲端脫機異常檔案不中斷同層其餘檔案列舉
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

    private static string? ResolvePhysicalPathOrDefault(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return null;

        try
        {
            var di = new DirectoryInfo(PortableEnvironment.ToExtendedSyntaxPath(dirPath));
            if (di.LinkTarget != null && !di.LinkTarget.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved != null)
                    return PortableEnvironment.NormalizeDirectoryPath(resolved.FullName);
            }
            return PortableEnvironment.NormalizeDirectoryPath(dirPath);
        }
        catch
        {
            return dirPath;
        }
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
                if (cur.LinkTarget != null && !cur.LinkTarget.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                {
                    FileSystemInfo? resolved = cur.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is DirectoryInfo resolvedDir)
                    {
                        for (DirectoryInfo? rCur = resolvedDir; rCur != null; rCur = rCur.Parent)
                        {
                            visited.Add(PortableEnvironment.NormalizeDirectoryPath(rCur.FullName));
                        }
                    }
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

        TimeSpan? explicitOffset;
        DateTime? rawUtcInstant;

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
            (explicitOffset, rawUtcInstant) = await PopulateVideoMetadataAsync(item, fileInfo, cleanFullPath, ct).ConfigureAwait(false);
        }

        return new ScopedAnalyzedItem(item, explicitOffset, rawUtcInstant);
    }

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

        try
        {
            // 對於 .png 與 .apng，直接以結構化 Chunk Seek 掃描至第一個 IDAT 前（支援含 >4KB iCCP/eXIf/XMP 之動態 APNG，且靜態 PNG O(1) 早退！）
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".apng", StringComparison.OrdinalIgnoreCase))
            {
                if (TryInspectApngDuration(filePath, out int frames, out double apngSec, out int pw, out int ph) && frames > 1)
                {
                    width = pw;
                    height = ph;
                    durationSeconds = Math.Clamp(apngSec, 0.1, 600.0);
                    return true;
                }
                return false;
            }

            bool mayBeAnimated = false;
            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                mayBeAnimated = true;
            }
            else if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                // WebP RIFF 標頭快速檢查 VP8X Animation 旗標位元 (Byte 20 bit 1 = 0x02)
                Span<byte> hdr = stackalloc byte[32];
                using var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = TryReadUpTo(fs, hdr);
                if (read >= 21 &&
                    hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F' &&
                    hdr[8] == (byte)'W' && hdr[9] == (byte)'E' && hdr[10] == (byte)'B' && hdr[11] == (byte)'P' &&
                    hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'X' &&
                    (hdr[20] & 0x02) != 0)
                {
                    mayBeAnimated = true;
                }
            }
            else if (ext.Equals(".jxl", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".avif", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".avifs", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".heics", StringComparison.OrdinalIgnoreCase))
            {
                var fiAnim = new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(filePath));
                if (fiAnim.Exists && fiAnim.Length > 0 && fiAnim.Length <= 100L * 1024 * 1024)
                {
                    mayBeAnimated = true;
                }
            }

            if (!mayBeAnimated)
                return false;

            // 透過 MagickImageCollection.Ping 零像素展開快速計算各幀延遲總和
            using (var fs = PortableEnvironment.OpenExtendedFileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var pingSettings = new MagickReadSettings();
                MagickFormat explicitFmt = PhotoDecoderService.ResolveMagickFormat(ext);
                if (explicitFmt != MagickFormat.Unknown)
                    pingSettings.Format = explicitFmt;

                using var col = new MagickImageCollection();
                col.Ping(fs, pingSettings);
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
                    durationSeconds = Math.Clamp(totalSec, 0.1, 600.0);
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
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!TryReadExact(fs, sig) || !sig.SequenceEqual(pngSignature))
            return false;

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> buf = stackalloc byte[32];
        int seenFctlCount = 0;
        int chunkIterations = 0;
        const int MaxChunks = 65536;

        while (fs.Position + 12 <= fs.Length && chunkIterations++ < MaxChunks)
        {
            if (!TryReadExact(fs, chunkHeader)) break;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            ReadOnlySpan<byte> type = chunkHeader[4..8];
            long nextChunkPos = fs.Position + (long)len + 4L; // +4 CRC
            if (nextChunkPos > fs.Length || nextChunkPos <= fs.Position)
                break;

            if (type.SequenceEqual("IHDR"u8) && len >= 8)
            {
                if (TryReadExact(fs, buf[..8]))
                {
                    uint rawW = BinaryPrimitives.ReadUInt32BigEndian(buf[..4]);
                    uint rawH = BinaryPrimitives.ReadUInt32BigEndian(buf[4..8]);
                    if (rawW > 0 && rawW <= 65535 && rawH > 0 && rawH <= 65535)
                    {
                        width = (int)rawW;
                        height = (int)rawH;
                    }
                }
            }
            else if (type.SequenceEqual("acTL"u8) && len >= 8)
            {
                if (TryReadExact(fs, buf[..8]))
                {
                    uint rawFrames = BinaryPrimitives.ReadUInt32BigEndian(buf[..4]);
                    if (rawFrames > 1 && rawFrames <= 1_000_000)
                    {
                        frameCount = (int)rawFrames;
                    }
                }
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                // 標準 APNG 規範：acTL 必須位於第一個 IDAT 之前；若遇 IDAT 仍無 acTL，立即 O(1) 結束靜態 PNG 探測！
                if (frameCount <= 1)
                    return false;
            }
            else if (type.SequenceEqual("fcTL"u8) && len >= 24)
            {
                if (TryReadExact(fs, buf[..24]))
                {
                    seenFctlCount++;
                    ushort delayNum = BinaryPrimitives.ReadUInt16BigEndian(buf[20..22]);
                    ushort delayDen = BinaryPrimitives.ReadUInt16BigEndian(buf[22..24]);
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

            fs.Position = nextChunkPos;
        }

        if (frameCount > 1 && seenFctlCount > 1 && width > 0 && height > 0)
        {
            if (totalSeconds <= 0.01)
                totalSeconds = seenFctlCount * 0.10;
            return true;
        }

        return false;
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer) =>
        TryReadUpTo(stream, buffer) == buffer.Length;

    private static int TryReadUpTo(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int r = stream.Read(buffer[total..]);
            if (r <= 0) break;
            total += r;
        }
        return total;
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

            var subIfd = directories.OfType<ExifSubIfdDirectory>()
                .FirstOrDefault(d => d.ContainsTag(ExifDirectoryBase.TagDateTimeOriginal) || d.ContainsTag(ExifDirectoryBase.TagDateTimeDigitized))
                ?? directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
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
                    string? subSec0 = subIfd?.GetString(ExifDirectoryBase.TagSubsecondTime);
                    exifTime = ApplySubseconds(DateTime.SpecifyKind(dt0, DateTimeKind.Unspecified), subSec0);
                    timeSource = "EXIF DateTime";

                    string? tz0 = subIfd?.GetString(ExifDirectoryBase.TagTimeZone);
                    if (TryParseUtcOffsetString(tz0, out TimeSpan parsedTz0))
                    {
                        explicitOffset = parsedTz0;
                    }
                }
            }

            // 若無 EXIF 0x9011 時區標籤，嘗試利用 GPS 衛星 UTC 時間反推拍攝地真實時區（嚴格驗證貼近合法時區格點 <= 3 分鐘，排除室內陳舊 GPS 快取！）
            if (exifTime != null && explicitOffset == null)
            {
                var gpsDir = directories.OfType<GpsDirectory>().FirstOrDefault();
                if (gpsDir != null && gpsDir.TryGetGpsDate(out DateTime gpsUtc) && IsReasonableDate(gpsUtc))
                {
                    double diffMinutes = (exifTime.Value - DateTime.SpecifyKind(gpsUtc, DateTimeKind.Unspecified)).TotalMinutes;
                    if (TrySnapToValidTimeZoneOffset(diffMinutes, maxToleranceMinutes: 3.0, out TimeSpan gpsInferredTz))
                    {
                        explicitOffset = gpsInferredTz;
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
        if (exifTime == null || item.SourceWidth <= 0 || item.SourceHeight <= 0)
        {
            try
            {
                using var fs = PortableEnvironment.OpenExtendedFileStream(cleanFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
                MagickFormat fmt = PhotoDecoderService.ResolveMagickFormat(fileInfo.Extension);
                if (fmt != MagickFormat.Unknown) settings.Format = fmt;

                using var info = new MagickImage();
                try
                {
                    info.Ping(fs, settings);
                }
                catch when (fmt != MagickFormat.Unknown)
                {
                    // 副檔名誤植容錯（例如 WebP/PNG 誤存為 .jpg）：改以魔術位元組自動探測
                    fs.Position = 0;
                    info.Ping(fs, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
                }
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
            }
            catch
            {
                // 忽略標頭探測例外
            }
        }

        if (exifTime != null)
        {
            item.CaptureTime = DateTime.SpecifyKind(exifTime.Value, DateTimeKind.Unspecified);
            item.TimeSource = timeSource;
            return;
        }

        if (TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnWallTime, out DateTime? fnUtcInstant))
        {
            item.CaptureTime = fnWallTime;
            item.TimeSource = "FileName";
            rawUtcInstant = fnUtcInstant;
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo, out DateTime fsUtc);
        rawUtcInstant = fsUtc;
        item.TimeSource = "FileSystem";
    }

    private static async Task<(TimeSpan? ExplicitOffset, DateTime? RawUtcInstant)> PopulateVideoMetadataAsync(
        MediaItem item,
        FileInfo fileInfo,
        string cleanFullPath,
        CancellationToken ct)
    {
        DateTimeOffset? appleCreationDate = null;
        DateTime? creationUtc = null;
        TimeSpan? creationExplicitOffset = null;
        bool isAndroidRecording = false;
        bool probeSucceeded = false;
        bool foundRealVideoStream = false;
        double formatDuration = 0;
        double videoStreamDuration = 0;

        if (File.Exists(PortableEnvironment.FfprobePath))
        {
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
                            durEl.ValueKind == JsonValueKind.String &&
                            double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur) &&
                            double.IsFinite(dur) && dur > 0 && dur <= 864_000.0)
                        {
                            formatDuration = dur;
                        }

                        if (fmt.TryGetProperty("tags", out JsonElement tagsEl))
                        {
                            // Apple iPhone / iPad 專屬精確拍攝起始時間 + 當地時區偏移 (例如 2024-04-01T18:30:12+0900)
                            if (TryGetPropertyCaseInsensitive(tagsEl, "com.apple.quicktime.creationdate", out string? appleStr) &&
                                !string.IsNullOrWhiteSpace(appleStr) &&
                                DateTimeOffset.TryParse(appleStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset appleDto) &&
                                IsReasonableDate(appleDto.DateTime) && IsReasonableDate(appleDto.UtcDateTime))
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
                                // 若相機於 creation_time 顯式寫入數字時區偏移（如 Sony/Canon/DJI 之 +08:00 / +0900，非單純 'Z'），保留該時區偏移供跨時區相簿對齊！
                                string trimmedCt = ctStr.Trim();
                                if (!trimmedCt.EndsWith('Z') && !trimmedCt.EndsWith('z') &&
                                    (trimmedCt.Contains('+') || trimmedCt.LastIndexOf('-') >= 10))
                                {
                                    creationExplicitOffset = dto.Offset;
                                }
                            }
                        }
                    }

                    if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement stream in streamsEl.EnumerateArray())
                        {
                            string codecType = stream.TryGetProperty("codec_type", out var ctProp) && ctProp.ValueKind == JsonValueKind.String
                                ? ctProp.GetString() ?? ""
                                : "";

                            // 排除 MP4/MKV 內嵌封面縮圖軌 (attached_pic == 1)，只讀取真正的動態視訊串流
                            bool isAttachedPic = stream.TryGetProperty("disposition", out var dispEl) &&
                                                 dispEl.TryGetProperty("attached_pic", out var apEl) &&
                                                 apEl.ValueKind == JsonValueKind.Number &&
                                                 apEl.GetInt32() == 1;

                            if (codecType == "video" && !isAttachedPic && !foundRealVideoStream)
                            {
                                int w = stream.TryGetProperty("width", out var wProp) && wProp.ValueKind == JsonValueKind.Number ? wProp.GetInt32() : 0;
                                int h = stream.TryGetProperty("height", out var hProp) && hProp.ValueKind == JsonValueKind.Number ? hProp.GetInt32() : 0;
                                if (w > 0 && h > 0)
                                {
                                    foundRealVideoStream = true;
                                    item.SourceVideoCodec = GetJsonStringOrDefault(stream, "codec_name");
                                    item.SourcePixFmt = GetJsonStringOrDefault(stream, "pix_fmt");
                                    item.SourceWidth = w;
                                    item.SourceHeight = h;
                                    item.ColorTransfer = GetJsonStringOrDefault(stream, "color_transfer");
                                    item.ColorPrimaries = GetJsonStringOrDefault(stream, "color_primaries");
                                    item.ColorSpace = GetJsonStringOrDefault(stream, "color_space");
                                    item.ColorRange = GetJsonStringOrDefault(stream, "color_range");

                                    if (stream.TryGetProperty("sample_aspect_ratio", out var sarProp) && sarProp.ValueKind == JsonValueKind.String)
                                    {
                                        item.HasNonSquareSar = IsNonSquareSampleAspectRatio(sarProp.GetString());
                                    }

                                    // 偵測原始影格率 (avg_frame_rate / r_frame_rate) 供轉碼管線智慧配置 fps 濾鏡順序（24p/30p 縮放與 HDR 色調映射後補幀提速 2~2.5 倍！）
                                    double parsedFps = ParseRationalFps(GetJsonStringOrDefault(stream, "avg_frame_rate"));
                                    if (parsedFps <= 0)
                                    {
                                        parsedFps = ParseRationalFps(GetJsonStringOrDefault(stream, "r_frame_rate"));
                                    }
                                    if (parsedFps > 0)
                                    {
                                        item.SourceFps = parsedFps;
                                    }

                                    // 偵測攝影機交錯掃描訊號 (1080i AVCHD .mts / DVD .vob) 供管線自動去交錯
                                    string fieldOrder = GetJsonStringOrDefault(stream, "field_order");
                                    if (fieldOrder.Equals("tt", StringComparison.OrdinalIgnoreCase) ||
                                        fieldOrder.Equals("bb", StringComparison.OrdinalIgnoreCase) ||
                                        fieldOrder.Equals("tb", StringComparison.OrdinalIgnoreCase) ||
                                        fieldOrder.Equals("bt", StringComparison.OrdinalIgnoreCase))
                                    {
                                        item.IsInterlaced = true;
                                    }

                                    if (stream.TryGetProperty("duration", out var sDur) &&
                                        sDur.ValueKind == JsonValueKind.String &&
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

                                    if (stream.TryGetProperty("side_data_list", out var sdList) && sdList.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var sd in sdList.EnumerateArray())
                                        {
                                            if (item.RotationDegrees == 0 &&
                                                sd.TryGetProperty("rotation", out var rEl) &&
                                                rEl.TryGetDouble(out double rVal))
                                            {
                                                item.RotationDegrees = (((int)Math.Round(rVal) % 360) + 360) % 360;
                                            }

                                            string dmStr = GetJsonStringOrDefault(sd, "displaymatrix");
                                            if (!string.IsNullOrWhiteSpace(dmStr) && IsDisplayMatrixFlipped(dmStr))
                                            {
                                                item.HasDisplayMatrixFlip = true;
                                            }
                                        }
                                    }
                                }
                            }
                            else if (codecType == "audio" && !item.HasAudioStream)
                            {
                                string aCodec = GetJsonStringOrDefault(stream, "codec_name");
                                int channels = stream.TryGetProperty("channels", out var chProp) && chProp.ValueKind == JsonValueKind.Number
                                    ? chProp.GetInt32()
                                    : 0;
                                if (!string.IsNullOrWhiteSpace(aCodec) &&
                                    !aCodec.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                    channels > 0)
                                {
                                    item.HasAudioStream = true;
                                    item.AudioChannels = channels;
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

        // 只有當 ffprobe 成功執行且確認無視訊軌時，才標記 HasVideoStream = false（如純音訊 .mp4）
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
            return (appleCreationDate.Value.Offset, appleCreationDate.Value.UtcDateTime);
        }

        bool hasFileNameTime = TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnWallTime, out DateTime? fnUtcInstant);

        // 2. 同時具有檔名時間與容器 creation_time (UTC)：以起點/終點雙模型與物理因果律推算拍攝時區與起點
        if (creationUtc.HasValue && hasFileNameTime)
        {
            if (fnUtcInstant.HasValue)
            {
                DateTime startUtc = fnUtcInstant.Value <= creationUtc.Value ? fnUtcInstant.Value : creationUtc.Value;
                item.CaptureTime = DateTime.SpecifyKind(startUtc.ToLocalTime(), DateTimeKind.Unspecified);
                item.TimeSource = "Video StartTime (UTC FileName+QuickTime)";
                return (null, startUtc);
            }

            DateTime wallFn = DateTime.SpecifyKind(fnWallTime, DateTimeKind.Unspecified);
            DateTime endModelStartUtc = item.IsDurationKnown
                ? creationUtc.Value.AddSeconds(-item.SourceDurationSeconds)
                : creationUtc.Value;
            DateTime beginModelStartUtc = creationUtc.Value;

            double endDiffMin = (wallFn - DateTime.SpecifyKind(endModelStartUtc, DateTimeKind.Unspecified)).TotalMinutes;
            double beginDiffMin = (wallFn - DateTime.SpecifyKind(beginModelStartUtc, DateTimeKind.Unspecified)).TotalMinutes;

            bool endMatchesTz = TrySnapToValidTimeZoneOffset(endDiffMin, maxToleranceMinutes: 2.5, out TimeSpan endTz);
            bool beginMatchesTz = TrySnapToValidTimeZoneOffset(beginDiffMin, maxToleranceMinutes: 2.5, out TimeSpan beginTz);

            if (endMatchesTz || beginMatchesTz)
            {
                TimeSpan chosenTz;
                if (endMatchesTz && beginMatchesTz && endTz != beginTz)
                {
                    // 當片長剛好是 30/60 分鐘整倍數導致終點模型与起點模型同時命中不同時區時，利用物理因果律消歧義：
                    // 若為 Android 錄影，或檔案最後寫入時間貼近 creationUtc，代表 creationUtc 必為封裝結束瞬間（終點模型）！
                    bool isEndTimestampByCausality = isAndroidRecording ||
                        Math.Abs((fileInfo.LastWriteTimeUtc - creationUtc.Value).TotalSeconds) <= 30.0;
                    if (isEndTimestampByCausality)
                    {
                        chosenTz = endTz;
                    }
                    else
                    {
                        TimeSpan localOff = SafeGetLocalUtcOffset(wallFn);
                        chosenTz = Math.Abs((endTz - localOff).TotalMinutes) <= Math.Abs((beginTz - localOff).TotalMinutes)
                            ? endTz
                            : beginTz;
                    }
                }
                else
                {
                    chosenTz = endMatchesTz ? endTz : beginTz;
                }

                DateTime resolvedUtc = DateTime.SpecifyKind(wallFn - chosenTz, DateTimeKind.Utc);
                item.CaptureTime = wallFn;
                item.TimeSource = "Video StartTime (FileName+QuickTime)";
                return (chosenTz, resolvedUtc);
            }

            // 若檔名時間與容器 creation_time 相差超過 15 小時（如舊影片事後轉檔重封裝），優先信任檔名原始拍攝日期！
            item.CaptureTime = wallFn;
            item.TimeSource = "FileName";
            return (null, null);
        }

        // 3. 僅有容器 creation_time (UTC / 含偏移)，無檔名時間（如相機 C0001.MP4 / DJI_0001.MP4）：
        if (creationUtc.HasValue)
        {
            DateTime effectiveUtc = creationUtc.Value;
            if (item.IsDurationKnown && item.SourceDurationSeconds >= 2.0 &&
                (isAndroidRecording || Math.Abs((fileInfo.LastWriteTimeUtc - creationUtc.Value).TotalSeconds) <= 15.0))
            {
                effectiveUtc = creationUtc.Value.AddSeconds(-item.SourceDurationSeconds);
            }

            if (creationExplicitOffset.HasValue)
            {
                item.CaptureTime = DateTime.SpecifyKind(effectiveUtc + creationExplicitOffset.Value, DateTimeKind.Unspecified);
                item.TimeSource = "QuickTime creation_time (TZ Preserved)";
                return (creationExplicitOffset.Value, effectiveUtc);
            }

            item.CaptureTime = DateTime.SpecifyKind(effectiveUtc.ToLocalTime(), DateTimeKind.Unspecified);
            item.TimeSource = "QuickTime creation_time (Start Adjusted)";
            return (null, effectiveUtc);
        }

        if (hasFileNameTime)
        {
            item.CaptureTime = fnWallTime;
            item.TimeSource = "FileName";
            return (null, fnUtcInstant);
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo, out DateTime fallbackFsUtc);
        item.TimeSource = "FileSystem";
        return (null, fallbackFsUtc);
    }

    /// <summary>
    /// 檢驗時間差（分鐘）是否貼近合法現代時區格點（-12:00 ～ +14:00，且分鐘為 :00、:30 或 :45）
    /// </summary>
    private static bool TrySnapToValidTimeZoneOffset(double rawMinutes, double maxToleranceMinutes, out TimeSpan snappedOffset)
    {
        snappedOffset = default;
        if (!double.IsFinite(rawMinutes))
            return false;

        double snappedQuarter = Math.Round(rawMinutes / 15.0) * 15.0;
        if (snappedQuarter < -12 * 60 || snappedQuarter > 14 * 60)
            return false;

        int rem = Math.Abs((int)Math.Round(snappedQuarter)) % 60;
        if (rem is not (0 or 30 or 45))
            return false;

        if (Math.Abs(rawMinutes - snappedQuarter) > maxToleranceMinutes)
            return false;

        snappedOffset = TimeSpan.FromMinutes(snappedQuarter);
        return true;
    }

    private static double ParseRationalFps(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text is "0/0" or "N/A")
            return 0;

        string[] parts = text.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            num > 0 && den > 0)
        {
            double fps = num / den;
            return (double.IsFinite(fps) && fps >= 0.1 && fps <= 1000.0) ? fps : 0;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
            double.IsFinite(val) && val >= 0.1 && val <= 1000.0)
        {
            return val;
        }

        return 0;
    }

    /// <summary>
    /// 檢查 FFprobe Display Matrix (3x3 整數矩陣) 2x2 線性子矩陣行列式是否為負值（代表水平/垂直鏡像翻轉）
    /// </summary>
    private static bool IsDisplayMatrixFlipped(string displayMatrixText)
    {
        try
        {
            // FFprobe displaymatrix 格式：三行，每行 "00000000: <a0> <a1> <a2>"
            var rows = displayMatrixText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (rows.Length < 2) return false;

            long[]? r0 = ParseMatrixRowValues(rows[0]);
            long[]? r1 = ParseMatrixRowValues(rows[1]);
            if (r0 == null || r1 == null || r0.Length < 2 || r1.Length < 2)
                return false;

            // det = a00 * a11 - a01 * a10 < 0 代表有鏡像反射翻轉
            double det = (double)r0[0] * r1[1] - (double)r0[1] * r1[0];
            return det < 0;
        }
        catch
        {
            return false;
        }
    }

    private static long[]? ParseMatrixRowValues(string line)
    {
        int colon = line.IndexOf(':');
        string body = colon >= 0 ? line[(colon + 1)..] : line;
        string[] tokens = body.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return null;

        var vals = new long[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!long.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out vals[i]))
                return null;
        }
        return vals;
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
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m) &&
            h <= 14 && m < 60)
        {
            offset = new TimeSpan(sign * h, sign * m, 0);
            return true;
        }
        if (parts.Length == 1 && s.Length == 4 &&
            int.TryParse(s[..2], NumberStyles.None, CultureInfo.InvariantCulture, out int h2) &&
            int.TryParse(s[2..4], NumberStyles.None, CultureInfo.InvariantCulture, out int m2) &&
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
            ["yyyy:MM:dd HH:mm:sszzz", "yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.fffzzz", "yyyy-MM-ddTHH:mm:ss.fffK"],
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
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss.fff"
        ];
        if (DateTime.TryParseExact(cleaned, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            dt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }

        if (DateTime.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            dt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }

        return false;
    }

    public static bool TryParseTimestampFromFileName(string fileName, out DateTime result) =>
        TryParseTimestampFromFileName(fileName, out result, out _);

    public static bool TryParseTimestampFromFileName(string fileName, out DateTime wallTime, out DateTime? explicitUtcInstant)
    {
        explicitUtcInstant = null;
        string stem = Path.GetFileNameWithoutExtension(fileName);

        // 1. Google Pixel 專屬 PXL_yyyyMMdd_HHmmssfff (直接保留原始 UTC 瞬間，杜絕夏令時 Local 往返誤差！)
        Match px = PixelFileNameRegex().Match(stem);
        if (px.Success && TryConstructDate(px, out DateTime utcDt))
        {
            string msRaw = px.Groups["ms"].Value;
            if (!string.IsNullOrEmpty(msRaw) && int.TryParse(msRaw.PadRight(3, '0'), out int ms))
            {
                utcDt = utcDt.AddMilliseconds(ms);
            }
            utcDt = DateTime.SpecifyKind(utcDt, DateTimeKind.Utc);
            if (IsReasonableDate(utcDt))
            {
                explicitUtcInstant = utcDt;
                wallTime = DateTime.SpecifyKind(utcDt.ToLocalTime(), DateTimeKind.Unspecified);
                return true;
            }
        }

        // 2. 標準帶分隔或緊湊 14 碼日期時間
        Match m = FileNameTimestampRegex().Match(stem);
        if (m.Success && TryConstructDate(m, out DateTime localDt) && IsReasonableDate(localDt))
        {
            wallTime = DateTime.SpecifyKind(localDt, DateTimeKind.Unspecified);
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
                    explicitUtcInstant = dto.UtcDateTime;
                    wallTime = DateTime.SpecifyKind(dto.LocalDateTime, DateTimeKind.Unspecified);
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
                var dt = new DateTime(y, mo, d, 12, 0, 0, DateTimeKind.Unspecified);
                if (IsReasonableDate(dt))
                {
                    wallTime = dt;
                    return true;
                }
            }
            catch { }
        }

        wallTime = default;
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
    /// 支援 1900 年後的老照片掃描檔，同時精準排除 QuickTime 1904-01-01、Unix 1970-01-01 與 FAT 相機沒電重設的 1980-01-01 假預設值（含跨時區 ±24h 邊界）
    /// </summary>
    private static bool IsReasonableDate(DateTime dt)
    {
        DateTime maxAllowed = dt.Kind == DateTimeKind.Utc ? DateTime.UtcNow.AddDays(3) : DateTime.Now.AddDays(3);
        if (dt.Year < 1900 || dt > maxAllowed)
            return false;

        DateTime unspec = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        if (Math.Abs((unspec - new DateTime(1904, 1, 1, 0, 0, 0)).TotalHours) <= 24.0)
            return false;
        if (Math.Abs((unspec - new DateTime(1970, 1, 1, 0, 0, 0)).TotalHours) <= 24.0)
            return false;
        if (Math.Abs((unspec - new DateTime(1980, 1, 1, 0, 0, 0)).TotalHours) <= 24.0)
            return false;

        return true;
    }

    private static DateTime GetBestFileSystemTime(FileInfo fi, out DateTime bestUtc)
    {
        DateTime writeLocal = DateTime.SpecifyKind(fi.LastWriteTime, DateTimeKind.Unspecified);
        DateTime createLocal = DateTime.SpecifyKind(fi.CreationTime, DateTimeKind.Unspecified);
        DateTime writeUtc = fi.LastWriteTimeUtc;
        DateTime createUtc = fi.CreationTimeUtc;

        bool wOk = IsReasonableDate(writeUtc) && IsReasonableDate(writeLocal);
        bool cOk = IsReasonableDate(createUtc) && IsReasonableDate(createLocal);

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

        if (cOk)
        {
            bestUtc = createUtc;
            return createLocal;
        }

        // 若檔案系統時間損毀為 1601/1970/1980，退回安全基準時間避免溢位
        bestUtc = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
    }

    private static int ParseFirstInt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;
        string digits = new string(text.TakeWhile(c => char.IsDigit(c) || c == ' ').ToArray()).Trim();
        return int.TryParse(digits, out int val) ? val : 0;
    }

    private static string GetJsonStringOrDefault(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out JsonElement el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out string? value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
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
