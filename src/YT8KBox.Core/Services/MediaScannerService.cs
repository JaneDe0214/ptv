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
/// 1. 支援 180+ 種照片、專業 RAW、向量/HDR 圖檔、光碟影片 (.VOB / VCD .DAT)、光碟映像 (.ISO / .IMG / .UDF 零複製直讀)、各式通話錄音/語音檔與主流影片格式。
/// 2. 智慧光碟防誤抓：魔術位元組檢驗 .HDR (排除 InstallShield DATA1.HDR) 與 .DAT (僅納 VCD/MPEG 串流)、自動濾除 DVD 選單 VOB 與 Konica 光碟介面按鈕。
/// 3. 雙引擎 EXIF 時間讀取、跨時區旅遊相簿主時區對齊 (Two-Pass TimeZone Alignment)、Apple creationdate、台灣民國年與光碟資料夾/ISO 檔名日期推算。
/// 4. Symlink / Junction 實體祖先循環防護、Windows 自然檔名排序 (IMG_2 < IMG_10)、長路徑 FileStream 與 file:\\?\ / subfile 讀取。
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
        // 高動態範圍 (HDR/VFX) / 向量 / 專業與特殊影像格式（.hdr 須通過 Radiance 魔術位元組檢驗）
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
        // 傳統電腦 / 攝影機 / 藍光 / 廣電 / DVD / VCD 光碟格式（.dat 須通過 VCD/MPEG 魔術位元組檢驗）
        ".avi", ".wmv", ".asf", ".mts", ".m2ts", ".ts", ".m2t", ".trp", ".tp", ".m2p", ".vro",
        ".3gp", ".3g2", ".flv", ".f4v",
        ".mpg", ".mpeg", ".mpe", ".mpv", ".m2v", ".mp2v", ".mpv2", ".mpeg2", ".mpeg4", ".vob", ".dat",
        ".dv", ".mxf", ".gxf", ".lxf", ".wtv", ".dvr-ms",
        ".rm", ".rmvb", ".divx", ".xvid", ".tod", ".mod",
        // 運動相機 / 全景 / 行車紀錄器 / 遊戲動畫影音（刻意排除 GoPro 低解析度複本 .lrv）
        ".insv", ".360", ".dav", ".bik", ".bk2", ".smk", ".amv", ".nsv",
        // 原始視訊位元流與無損/封裝串流
        ".h264", ".264", ".h265", ".265", ".hevc", ".vvc", ".h266", ".266",
        ".ivf", ".av1", ".nut", ".y4m", ".mjpeg", ".mjpg"
    };

    public static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // 手機通話錄音 / iPhone 語音備忘錄 / Android 語音 / 數位錄音筆
        ".m4a", ".m4b", ".m4r", ".amr", ".awb", ".3ga", ".aac", ".adts",
        ".caf", ".oga", ".opus", ".spx", ".qcp", ".dss", ".act", ".gsm", ".ra",
        // 標準音訊與無損音樂典藏格式
        ".mp3", ".mp2", ".wav", ".w64", ".flac", ".wma",
        ".aif", ".aiff", ".aifc", ".mka", ".weba",
        ".ac3", ".eac3", ".dts", ".ape", ".wv", ".tta", ".tak", ".mpc", ".au", ".snd"
    };

    private static readonly HashSet<string> KonicaPhotoCdChromeDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTN", "BKG", "SETUP", "PAGEABC", "HELP", "TITLE"
    };

    [GeneratedRegex(@"^VTS_\d{2}_[1-9]\.vob$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DvdTitleVobRegex();

    [GeneratedRegex(@"^(?:VIDEO_TS|VTS_\d{2}_0)\.vob$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DvdMenuVobRegex();

    // 西元日期（支援僅含年月或年月日，如 1992-11、2005-06-14、2003.11.30）
    [GeneratedRegex(@"(?<!\d)(?<y>19\d{2}|20\d{2})[-_./](?<m>0?[1-9]|1[0-2])(?:[-_./](?<d>0?[1-9]|[12]\d|3[01]))?(?!\d)", RegexOptions.Compiled)]
    private static partial Regex DateOnlyYmdRegex();

    // 台灣民國年日期（如 81.11、82.02.18、94.09.20、112.05.01；嚴格限定點號分隔以避免誤判）
    [GeneratedRegex(@"(?<!\d)(?<roc>[6-9]\d|1[0-2]\d)\.(?<m>0?[1-9]|1[0-2])(?:\.(?<d>0?[1-9]|[12]\d|3[01]))?(?!\d)", RegexOptions.Compiled)]
    private static partial Regex RocYearDateRegex();

    private sealed record DiscoveredMediaSource(
        FileInfo PhysicalFile,
        OpticalDiscEntry? DiscEntry,
        string? DiscImageFullPath,
        string RelativePath,
        string DisplayFileName,
        string FirstLevelSubfolder,
        bool IsFromOpticalDisc,
        int DiscOrderSequence);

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

        var allSources = EnumerateAllMediaSourcesSafe(normalizedRoot, normalizedExcludeOut);
        int totalFiles = allSources.Count;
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
            var source = allSources[i];
            ScopedAnalyzedItem analyzed = await AnalyzeSingleSourceAsync(normalizedRoot, source, token).ConfigureAwait(false);
            rawResults[i] = analyzed;

            int done = Interlocked.Increment(ref scannedCount);
            if (done % 5 == 0 || done == totalFiles)
            {
                progress?.Report((done, totalFiles, source.DisplayFileName));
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
            if ((item.Kind == MediaKind.Video || item.Kind == MediaKind.Audio) && !item.IsAnimatedImage && item.IsDurationKnown && item.SourceDurationSeconds > safeClipMax)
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
                        Kind = item.Kind,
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
                        AudioCodec = item.AudioCodec,
                        AudioSampleRate = item.AudioSampleRate,
                        SourceVideoCodec = item.SourceVideoCodec,
                        SourcePixFmt = item.SourcePixFmt,
                        ColorTransfer = item.ColorTransfer,
                        ColorPrimaries = item.ColorPrimaries,
                        ColorSpace = item.ColorSpace,
                        ColorRange = item.ColorRange,
                        SourceBitrateBps = item.SourceBitrateBps,
                        CaptureUtcOffset = item.CaptureUtcOffset,
                        GpsLatitude = item.GpsLatitude,
                        GpsLongitude = item.GpsLongitude,
                        GpsAltitudeMeters = item.GpsAltitudeMeters,
                        GpsImgDirectionDegrees = item.GpsImgDirectionDegrees,
                        ResolvedLocationAddress = item.ResolvedLocationAddress,
                        CameraMake = item.CameraMake,
                        CameraModel = item.CameraModel,
                        LensModel = item.LensModel,
                        ExposureSummary = item.ExposureSummary,
                        ContainerSourcePath = item.ContainerSourcePath,
                        ContainerInternalPath = item.ContainerInternalPath,
                        ContainerEntryOffset = item.ContainerEntryOffset,
                        ContainerEntryLength = item.ContainerEntryLength,
                        ContainerSectorStride = item.ContainerSectorStride,
                        ContainerSectorDataOffset = item.ContainerSectorDataOffset,
                        ContainerSectorPayloadSize = item.ContainerSectorPayloadSize,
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

    private static List<DiscoveredMediaSource> EnumerateAllMediaSourcesSafe(string rootDir, string? excludeSubDir)
    {
        var result = new List<DiscoveredMediaSource>();
        var pendingDirs = new Stack<string>();
        var visitedPhysicalDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string appBaseNorm = SafeNormalizeOrEmpty(PortableEnvironment.AppBaseDirectory);
        string appDataNorm = SafeNormalizeOrEmpty(PortableEnvironment.DataDirectory);
        string appCacheNorm = SafeNormalizeOrEmpty(PortableEnvironment.WorkCacheDirectory);
        string? excludePhysical = ResolvePhysicalPathOrDefault(excludeSubDir);

        // 預先將根目錄（及其解析後之實體目標）與所有上層祖先目錄加入已造訪集合，徹底杜絕子目錄 Junction 指回上層造成無窮迴圈！
        SeedVisitedWithAncestors(rootDir, visitedPhysicalDirs);
        pendingDirs.Push(rootDir);
        int globalDiscSeq = 0;

        while (pendingDirs.Count > 0)
        {
            string currentDir = pendingDirs.Pop();
            string extCurrentDir = PortableEnvironment.ToExtendedSyntaxPath(currentDir);

            List<DirectoryInfo> subDirs = [];
            List<FileInfo> filesInDir = [];
            try
            {
                var curDirInfo = new DirectoryInfo(extCurrentDir);
                subDirs = curDirInfo.EnumerateDirectories().ToList();
            }
            catch
            {
                // 跳過無讀取權限的系統子目錄
            }

            try
            {
                var curDirInfo = new DirectoryInfo(extCurrentDir);
                filesInDir = curDirInfo.EnumerateFiles().ToList();
            }
            catch
            {
                // 跳過異常項目
            }

            // 精準偵測 Konica / AutoRun 相片光碟根目錄（同時具備 AUTORUN.INF/KONICA.EXE 與 DCIM 子資料夾）：
            // 自動過濾光碟附帶的 Windows 98 軟體介面按鈕/安裝程式目錄 (BTN/BKG/SETUP/PAGEABC/HELP/TITLE)，絕不誤傷一般使用者相簿！
            bool isAutoRunPhotoCdRoot =
                subDirs.Any(d => d.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) &&
                filesInDir.Any(f => f.Name.Equals("AUTORUN.INF", StringComparison.OrdinalIgnoreCase) ||
                                    f.Name.Equals("KONICA.EXE", StringComparison.OrdinalIgnoreCase));

            // 按自然名稱排序子目錄並反向推入堆疊（確保深度優先依 1 -> 2 -> 10 順序走訪，同日期多片光碟子資料夾絕不交錯！）
            var sortedSubDirs = subDirs.OrderBy(d => d.Name, NaturalPathComparer.Instance).ToList();
            for (int s = sortedSubDirs.Count - 1; s >= 0; s--)
            {
                DirectoryInfo subDirInfo = sortedSubDirs[s];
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

                    if (isAutoRunPhotoCdRoot && KonicaPhotoCdChromeDirs.Contains(name))
                        continue;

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

            // 檢查本目錄是否含有 DVD 主影片 VTS_XX_1..9.VOB（若有則自動略過 DVD 選單檔 VIDEO_TS.VOB / VTS_XX_0.VOB）
            bool hasDvdTitleVobs = filesInDir.Any(f => DvdTitleVobRegex().IsMatch(f.Name));
            var sortedFiles = filesInDir.OrderBy(f => f.Name, NaturalPathComparer.Instance).ToList();

            foreach (FileInfo fi in sortedFiles)
            {
                try
                {
                    if (fi.Length <= 0)
                        continue;

                    string ext = fi.Extension;
                    string stem = Path.GetFileNameWithoutExtension(fi.Name);
                    if (stem.StartsWith(".merging_", StringComparison.OrdinalIgnoreCase) ||
                        stem.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase) ||
                        OwnGeneratedBoxFileRegex().IsMatch(stem))
                    {
                        // 自動排除本軟體自身產生的箱子檔案與暫存檔，杜絕自我吞噬遞迴打包
                        continue;
                    }

                    string cleanFullPath = PortableEnvironment.StripExtendedPrefix(fi.FullName);
                    string relPath = Path.GetRelativePath(rootDir, cleanFullPath);
                    string firstSub = ExtractFirstLevelSubfolder(relPath);

                    // 光碟映像檔 (.iso / .img / .udf)：純 C# 零複製展開內部影音與照片（支援 DVD VOB、VCD DAT、相片光碟與錄音檔）
                    if (OpticalDiscImageReader.SupportedDiscImageExtensions.Contains(ext))
                    {
                        ExpandOpticalDiscImageSources(fi, cleanFullPath, relPath, firstSub, result, ref globalDiscSeq);
                        continue;
                    }

                    bool isPhotoExt = SupportedPhotoExtensions.Contains(ext);
                    bool isVideoExt = SupportedVideoExtensions.Contains(ext);
                    bool isAudioExt = SupportedAudioExtensions.Contains(ext);
                    if (!isPhotoExt && !isVideoExt && !isAudioExt)
                        continue;

                    // DVD 選單 VOB 過濾（僅於同目錄已存在 VTS_XX_1..9.VOB 主片時跳過 VIDEO_TS.VOB / VTS_XX_0.VOB）
                    if (hasDvdTitleVobs && DvdMenuVobRegex().IsMatch(fi.Name))
                        continue;

                    // 魔術位元組安全閘門：過濾 InstallShield DATA1.HDR 與非視訊 OS.DAT / LANG.DAT / VIDEO_RM.DAT
                    if (ext.Equals(".hdr", StringComparison.OrdinalIgnoreCase) && !IsValidRadianceHdrFile(cleanFullPath))
                        continue;
                    if (ext.Equals(".dat", StringComparison.OrdinalIgnoreCase) && !IsValidVcdOrMpegDatFile(cleanFullPath))
                        continue;

                    bool isDiscMedia = ext.Equals(".vob", StringComparison.OrdinalIgnoreCase) ||
                                       ext.Equals(".dat", StringComparison.OrdinalIgnoreCase) ||
                                       DvdTitleVobRegex().IsMatch(fi.Name);

                    result.Add(new DiscoveredMediaSource(
                        PhysicalFile: fi,
                        DiscEntry: null,
                        DiscImageFullPath: null,
                        RelativePath: relPath,
                        DisplayFileName: fi.Name,
                        FirstLevelSubfolder: firstSub,
                        IsFromOpticalDisc: isDiscMedia,
                        DiscOrderSequence: ++globalDiscSeq));
                }
                catch
                {
                    // 單一損毀或雲端脫機異常檔案不中斷同層其餘檔案列舉
                }
            }
        }

        return result;
    }

    private static void ExpandOpticalDiscImageSources(
        FileInfo isoFileInfo,
        string isoFullPath,
        string isoRelativePath,
        string isoFirstLevelSubfolder,
        List<DiscoveredMediaSource> result,
        ref int globalDiscSeq)
    {
        var entries = OpticalDiscImageReader.EnumerateEntries(isoFullPath);
        if (entries.Count == 0)
            return;

        // 檢驗 ISO 根目錄是否為 Konica / AutoRun 相片光碟
        bool hasDcimDir = entries.Any(e => e.InternalPath.StartsWith("DCIM/", StringComparison.OrdinalIgnoreCase));
        bool hasAutoRunOrKonica = entries.Any(e =>
            e.InternalPath.Equals("AUTORUN.INF", StringComparison.OrdinalIgnoreCase) ||
            e.InternalPath.Equals("KONICA.EXE", StringComparison.OrdinalIgnoreCase));
        bool isAutoRunPhotoCd = hasDcimDir && hasAutoRunOrKonica;

        // 按映像內目錄分組偵測哪些目錄含有 VTS_XX_1..9.VOB（用以過濾該目錄內之 VIDEO_TS.VOB / VTS_XX_0.VOB 選單）
        var dirsWithTitleVobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (OpticalDiscEntry e in entries)
        {
            if (DvdTitleVobRegex().IsMatch(e.FileName))
            {
                dirsWithTitleVobs.Add(GetInternalDirectoryPath(e.InternalPath));
            }
        }

        string isoTitle = Path.GetFileNameWithoutExtension(isoFileInfo.Name);
        string effectiveFirstSub = string.IsNullOrWhiteSpace(isoFirstLevelSubfolder) ? isoTitle : isoFirstLevelSubfolder;

        var orderedEntries = entries.OrderBy(e => e.InternalPath, NaturalPathComparer.Instance).ToList();
        Span<byte> hdrBuf = stackalloc byte[32];
        Span<byte> datBuf = stackalloc byte[576];

        foreach (OpticalDiscEntry entry in orderedEntries)
        {
            if (entry.SizeBytes <= 0)
                continue;

            if (isAutoRunPhotoCd)
            {
                int slashIdx = entry.InternalPath.IndexOf('/');
                if (slashIdx > 0 && KonicaPhotoCdChromeDirs.Contains(entry.InternalPath[..slashIdx]))
                    continue;
            }

            string ext = Path.GetExtension(entry.FileName);
            bool isPhotoExt = SupportedPhotoExtensions.Contains(ext);
            bool isVideoExt = SupportedVideoExtensions.Contains(ext);
            bool isAudioExt = SupportedAudioExtensions.Contains(ext);
            if (!isPhotoExt && !isVideoExt && !isAudioExt)
                continue;

            string entryDir = GetInternalDirectoryPath(entry.InternalPath);
            if (dirsWithTitleVobs.Contains(entryDir) && DvdMenuVobRegex().IsMatch(entry.FileName))
                continue;

            // 魔術位元組檢驗 .hdr / .dat
            if (ext.Equals(".hdr", StringComparison.OrdinalIgnoreCase))
            {
                int n = OpticalDiscImageReader.ReadEntryHeaderBytes(
                    isoFullPath, entry.ByteOffset, entry.SizeBytes,
                    entry.SectorStride, entry.SectorDataOffset, entry.SectorPayloadSize, hdrBuf);
                if (!IsValidRadianceHdrHeader(hdrBuf[..n]))
                    continue;
            }
            else if (ext.Equals(".dat", StringComparison.OrdinalIgnoreCase))
            {
                int n = OpticalDiscImageReader.ReadEntryHeaderBytes(
                    isoFullPath, entry.ByteOffset, entry.SizeBytes,
                    entry.SectorStride, entry.SectorDataOffset, entry.SectorPayloadSize, datBuf);
                if (!IsValidVcdOrMpegDatHeader(datBuf[..n]))
                    continue;
            }

            result.Add(new DiscoveredMediaSource(
                PhysicalFile: isoFileInfo,
                DiscEntry: entry,
                DiscImageFullPath: isoFullPath,
                RelativePath: $"{isoRelativePath}::{entry.InternalPath}",
                DisplayFileName: $"{isoTitle} - {entry.FileName}",
                FirstLevelSubfolder: effectiveFirstSub,
                IsFromOpticalDisc: true,
                DiscOrderSequence: ++globalDiscSeq));
        }
    }

    private static string GetInternalDirectoryPath(string internalPath)
    {
        int idx = internalPath.LastIndexOf('/');
        return idx > 0 ? internalPath[..idx] : string.Empty;
    }

    private static bool IsValidRadianceHdrFile(string fullPath)
    {
        try
        {
            Span<byte> buf = stackalloc byte[32];
            using var fs = PortableEnvironment.OpenExtendedFileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int n = TryReadUpTo(fs, buf);
            return IsValidRadianceHdrHeader(buf[..n]);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidRadianceHdrHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < 6)
            return false;
        return hdr.StartsWith("#?RADIANCE"u8) ||
               hdr.StartsWith("#?RGBE"u8) ||
               hdr.StartsWith("FORMAT=32-bit_"u8);
    }

    private static bool IsValidVcdOrMpegDatFile(string fullPath)
    {
        try
        {
            Span<byte> buf = stackalloc byte[576];
            using var fs = PortableEnvironment.OpenExtendedFileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int n = TryReadUpTo(fs, buf);
            return IsValidVcdOrMpegDatHeader(buf[..n]);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidVcdOrMpegDatHeader(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 12)
            return false;

        // VCD / SVCD RIFF-CDXA 檔頭 ("RIFF....CDXA")
        if (buf[0] == (byte)'R' && buf[1] == (byte)'I' && buf[2] == (byte)'F' && buf[3] == (byte)'F' &&
            buf[8] == (byte)'C' && buf[9] == (byte)'D' && buf[10] == (byte)'X' && buf[11] == (byte)'A')
        {
            return true;
        }

        // MPEG-1 / MPEG-2 Program Stream Pack Header (00 00 01 BA) 或 System/Video Sequence (00 00 01 B3)
        if (buf[0] == 0x00 && buf[1] == 0x00 && buf[2] == 0x01 && (buf[3] == 0xBA || buf[3] == 0xB3))
            return true;

        // MPEG-TS 188-byte Sync Byte (0x47 at 0, 188, 376)
        if (buf.Length >= 377 && buf[0] == 0x47 && buf[188] == 0x47 && buf[376] == 0x47)
            return true;

        return false;
    }

    private static Stream OpenSourceReadStream(DiscoveredMediaSource source)
    {
        if (source.DiscEntry != null && !string.IsNullOrEmpty(source.DiscImageFullPath))
        {
            return OpticalDiscImageReader.OpenEntryReadStream(
                source.DiscImageFullPath,
                source.DiscEntry.ByteOffset,
                source.DiscEntry.SizeBytes,
                source.DiscEntry.SectorStride,
                source.DiscEntry.SectorDataOffset,
                source.DiscEntry.SectorPayloadSize);
        }

        string cleanPath = PortableEnvironment.StripExtendedPrefix(source.PhysicalFile.FullName);
        return PortableEnvironment.OpenExtendedFileStream(cleanPath, FileMode.Open, FileAccess.Read, FileShare.Read);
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

    private static async Task<ScopedAnalyzedItem> AnalyzeSingleSourceAsync(
        string normalizedRoot,
        DiscoveredMediaSource source,
        CancellationToken ct)
    {
        bool isFromIso = source.DiscEntry != null && !string.IsNullOrEmpty(source.DiscImageFullPath);
        string physicalPath = PortableEnvironment.StripExtendedPrefix(source.PhysicalFile.FullName);
        string fullPath = isFromIso
            ? $"{source.DiscImageFullPath}::{source.DiscEntry!.InternalPath}"
            : physicalPath;
        string actualFileName = isFromIso ? source.DiscEntry!.FileName : source.PhysicalFile.Name;
        string ext = Path.GetExtension(actualFileName);

        MediaKind kind = SupportedVideoExtensions.Contains(ext)
            ? MediaKind.Video
            : (SupportedAudioExtensions.Contains(ext) ? MediaKind.Audio : MediaKind.Photo);

        var item = new MediaItem
        {
            FullPath = fullPath,
            RelativePath = source.RelativePath,
            FileName = source.DisplayFileName,
            FirstLevelSubfolder = source.FirstLevelSubfolder,
            Kind = kind,
            SourceFileSizeBytes = isFromIso ? source.DiscEntry!.SizeBytes : source.PhysicalFile.Length,
            HasVideoStream = kind != MediaKind.Audio,
            HasAudioStream = kind == MediaKind.Audio
        };

        if (isFromIso)
        {
            item.ContainerSourcePath = source.DiscImageFullPath!;
            item.ContainerInternalPath = source.DiscEntry!.InternalPath;
            item.ContainerEntryOffset = source.DiscEntry.ByteOffset;
            item.ContainerEntryLength = source.DiscEntry.SizeBytes;
            item.ContainerSectorStride = source.DiscEntry.SectorStride;
            item.ContainerSectorDataOffset = source.DiscEntry.SectorDataOffset;
            item.ContainerSectorPayloadSize = source.DiscEntry.SectorPayloadSize;
        }

        TimeSpan? explicitOffset;
        DateTime? rawUtcInstant;

        if (kind == MediaKind.Photo)
        {
            // 實體檔偵測動態 GIF / WebP / APNG / JXL / AVIF（ISO 內靜態照片走高速零複製 EXIF/Ping）
            if (!isFromIso && TryDetectAnimatedImage(physicalPath, ext, out double animDurationSec, out int animW, out int animH))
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

            PopulatePhotoMetadata(item, source, normalizedRoot, actualFileName, ext, out explicitOffset, out rawUtcInstant);
        }
        else
        {
            (explicitOffset, rawUtcInstant) = await PopulateVideoOrAudioMetadataAsync(item, source, normalizedRoot, actualFileName, ext, ct).ConfigureAwait(false);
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
        DiscoveredMediaSource source,
        string normalizedRoot,
        string actualFileName,
        string ext,
        out TimeSpan? explicitOffset,
        out DateTime? rawUtcInstant)
    {
        explicitOffset = null;
        rawUtcInstant = null;
        DateTime? exifTime = null;
        string timeSource = string.Empty;

        // 第一道引擎：純 C# MetadataExtractor 透過長路徑 FileStream 或 ISO 零複製串流極速讀取 EXIF 與時區/GPS
        try
        {
            IReadOnlyList<MetadataExtractor.Directory> directories;
            using (Stream fs = OpenSourceReadStream(source))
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

            // 順手擷取輕量 GPS／器材／時區／曝光摘要存入 MediaItem（零額外磁碟 I/O，不膨脹 queue_state.json）
            MediaRichMetadataService.PopulateLightFieldsFromExifDirectories(item, directories, explicitOffset);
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
                using Stream fs = OpenSourceReadStream(source);
                var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
                MagickFormat fmt = PhotoDecoderService.ResolveMagickFormat(ext);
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

        if (TryParseTimestampFromFileName(actualFileName, out DateTime fnWallTime, out DateTime? fnUtcInstant))
        {
            item.CaptureTime = fnWallTime;
            item.TimeSource = "FileName";
            rawUtcInstant = fnUtcInstant;
            return;
        }

        if (TryParseDiscDateFromContext(source, normalizedRoot, out DateTime discWallTime))
        {
            item.CaptureTime = discWallTime;
            item.TimeSource = "Disc/Folder Name";
            return;
        }

        if (source.DiscEntry?.RecordedUtcTime is DateTime isoUtc && IsReasonableDate(isoUtc))
        {
            item.CaptureTime = DateTime.SpecifyKind(isoUtc.ToLocalTime(), DateTimeKind.Unspecified);
            rawUtcInstant = isoUtc;
            item.TimeSource = "ISO Disc Timestamp";
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(source.PhysicalFile, out DateTime fsUtc);
        rawUtcInstant = fsUtc;
        item.TimeSource = "FileSystem";
    }

    private static async Task<(TimeSpan? ExplicitOffset, DateTime? RawUtcInstant)> PopulateVideoOrAudioMetadataAsync(
        MediaItem item,
        DiscoveredMediaSource source,
        string normalizedRoot,
        string actualFileName,
        string ext,
        CancellationToken ct)
    {
        FileInfo fileInfo = source.PhysicalFile;
        bool isAudioOnlyKind = item.Kind == MediaKind.Audio;
        bool isMpegPsOrDiscVideo = ext.Equals(".vob", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".dat", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".m2ts", StringComparison.OrdinalIgnoreCase) ||
                                   ext.Equals(".mts", StringComparison.OrdinalIgnoreCase);

        DateTimeOffset? appleCreationDate = null;
        DateTime? creationUtc = null;
        TimeSpan? creationExplicitOffset = null;
        DateTime? tagDateWall = null;
        bool isAndroidRecording = false;
        bool probeSucceeded = false;
        bool foundRealVideoStream = false;
        double formatDuration = 0;
        double videoStreamDuration = 0;
        double audioStreamDuration = 0;

        bool canDirectFfprobe = !item.IsInsideContainer || item.CanUseZeroCopySubfile;

        if (canDirectFfprobe && File.Exists(PortableEnvironment.FfprobePath))
        {
            var args = new List<string> { "-v", "quiet" };
            if (isMpegPsOrDiscVideo)
            {
                // DVD .VOB / VCD .DAT / MPEG-PS 音訊軌常延遲出現，加大探測深度杜絕漏抓 AC-3 / LPCM / MP2 音軌！
                args.AddRange(["-analyzeduration", "100M", "-probesize", "100M"]);
            }

            args.AddRange(["-print_format", "json", "-show_format", "-show_streams"]);

            if (item.CanUseZeroCopySubfile)
            {
                long endOffset = item.ContainerEntryOffset + item.ContainerEntryLength;
                args.AddRange([
                    "-start", item.ContainerEntryOffset.ToString(CultureInfo.InvariantCulture),
                    "-end", endOffset.ToString(CultureInfo.InvariantCulture),
                    "-i", $"subfile:{PortableEnvironment.ToFfmpegFileUrl(item.ContainerSourcePath)}"
                ]);
            }
            else
            {
                args.AddRange(["-i", PortableEnvironment.ToFfmpegFileUrl(item.FullPath)]);
            }

            var res = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, args, ct, timeoutMs: 25000)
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

                            // 音訊檔 ID3 / Vorbis / M4A 之 date / TDRC / year 標籤支援
                            if (creationUtc == null && appleCreationDate == null &&
                                TryGetPropertyCaseInsensitive(tagsEl, "date", out string? dateTag) &&
                                !string.IsNullOrWhiteSpace(dateTag) &&
                                TryParseFlexibleDateString(dateTag, out DateTime parsedTagDate))
                            {
                                tagDateWall = parsedTagDate;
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

                            // 排除 MP4/MKV/MP3/M4A 內嵌封面縮圖軌 (attached_pic == 1)，只讀取真正的動態視訊串流
                            bool isAttachedPic = stream.TryGetProperty("disposition", out var dispEl) &&
                                                 dispEl.TryGetProperty("attached_pic", out var apEl) &&
                                                 apEl.ValueKind == JsonValueKind.Number &&
                                                 apEl.GetInt32() == 1;

                            if (!isAudioOnlyKind && codecType == "video" && !isAttachedPic && !foundRealVideoStream)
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
                            else if (codecType == "audio" && (!item.HasAudioStream || isAudioOnlyKind && string.IsNullOrEmpty(item.AudioCodec)))
                            {
                                string aCodec = GetJsonStringOrDefault(stream, "codec_name");
                                int channels = stream.TryGetProperty("channels", out var chProp) && chProp.ValueKind == JsonValueKind.Number
                                    ? chProp.GetInt32()
                                    : 0;
                                int sampleRate = 0;
                                if (stream.TryGetProperty("sample_rate", out var srProp) &&
                                    srProp.ValueKind == JsonValueKind.String &&
                                    int.TryParse(srProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int srVal))
                                {
                                    sampleRate = srVal;
                                }

                                if (stream.TryGetProperty("duration", out var aDurEl) &&
                                    aDurEl.ValueKind == JsonValueKind.String &&
                                    double.TryParse(aDurEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ad) &&
                                    double.IsFinite(ad) && ad > audioStreamDuration)
                                {
                                    audioStreamDuration = ad;
                                }

                                if (!string.IsNullOrWhiteSpace(aCodec) &&
                                    !aCodec.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                    channels > 0)
                                {
                                    item.HasAudioStream = true;
                                    item.AudioChannels = channels;
                                    item.AudioCodec = aCodec;
                                    item.AudioSampleRate = sampleRate;
                                }
                            }
                        }
                    }

                    // 順手自同一份 FFprobe JSON 擷取 ISO 6709 GPS、裝置型號、碼率並快取完整標籤（零額外行程啟動）
                    DateTime? cachedMtime = !item.IsInsideContainer && fileInfo.LastWriteTime.Year >= 1980 && fileInfo.LastWriteTime.Year <= DateTime.Now.Year + 2
                        ? fileInfo.LastWriteTime
                        : null;
                    MediaRichMetadataService.PopulateLightFieldsFromFfprobeRoot(
                        item, root, appleCreationDate?.Offset ?? creationExplicitOffset, cachedMtime);
                }
                catch
                {
                    probeSucceeded = false;
                }
            }
        }

        if (isAudioOnlyKind)
        {
            item.HasVideoStream = false;
            item.HasAudioStream = true;
        }
        else if (!canDirectFfprobe)
        {
            // 原始 2352-byte VCD Mode 2 映像內之視訊檔：標記為有視訊與音訊，實際轉碼時即時串流抽出並精確量測時長
            item.HasVideoStream = true;
            item.HasAudioStream = true;
            item.SourceVideoCodec = "mpeg1video";
        }
        else
        {
            // 只有當 ffprobe 成功執行且確認無視訊軌時，才標記 HasVideoStream = false（如純音訊 .mp4 或純音訊 .ogg）
            item.HasVideoStream = probeSucceeded ? foundRealVideoStream : true;
            if (probeSucceeded && !foundRealVideoStream && item.HasAudioStream &&
                (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".3gp", StringComparison.OrdinalIgnoreCase)))
            {
                // .ogg / .3gp 常被手機用於錄音檔；確認無視訊軌時自動歸類為錄音典藏卡片，享受 600 倍 Micro-GOP 提速！
                item.Kind = MediaKind.Audio;
            }
        }

        double bestDur = Math.Max(formatDuration, Math.Max(videoStreamDuration, audioStreamDuration));

        // 關鍵防護：家用 DVD 錄影機 .VOB 常於章節邊界將 PTS 歸零（誤報 0.09s）或發生 33-bit PTS 溢位回繞（2^33/90000 ≈ 26.5 小時，使 1GB VOB 誤切 16 份重複片段）！
        // 若檔案體積推算平均碼率超出合理物理範圍（>40 Mbps 或 >50MB 報 <1s，抑或光碟 MPEG-PS 報 >2 小時卻低於 250 kbps），捨棄誤判時長改由轉碼完成後精準量測！
        if (bestDur > 0 && item.Kind == MediaKind.Video && item.SourceFileSizeBytes > 10L * 1024L * 1024L)
        {
            double impliedBps = (item.SourceFileSizeBytes * 8.0) / bestDur;
            if ((isMpegPsOrDiscVideo && impliedBps > 40_000_000.0) ||
                (isMpegPsOrDiscVideo && bestDur > 7200.0 && impliedBps < 250_000.0) ||
                (bestDur < 1.0 && item.SourceFileSizeBytes > 50L * 1024L * 1024L))
            {
                bestDur = 0;
                item.VideoStreamDurationSeconds = null;
            }
        }

        if (bestDur > 0)
        {
            item.IsDurationKnown = true;
            item.SourceDurationSeconds = Math.Max(0.1, bestDur);
        }
        else
        {
            item.IsDurationKnown = false;
            item.SourceDurationSeconds = isMpegPsOrDiscVideo && item.SourceFileSizeBytes > 1_000_000L
                ? Math.Clamp(item.SourceFileSizeBytes / 650_000.0, 1.0, 14400.0)
                : 1.0;
        }

        // 1. 優先採用 Apple QuickTime creationdate（精確錄影開始時間 + 拍攝地真實時區）
        if (appleCreationDate.HasValue)
        {
            item.CaptureTime = DateTime.SpecifyKind(appleCreationDate.Value.DateTime, DateTimeKind.Unspecified);
            item.TimeSource = "Apple QuickTime creationdate";
            return (appleCreationDate.Value.Offset, appleCreationDate.Value.UtcDateTime);
        }

        bool hasFileNameTime = TryParseTimestampFromFileName(actualFileName, out DateTime fnWallTime, out DateTime? fnUtcInstant);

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

            item.CaptureTime = wallFn;
            item.TimeSource = "FileName";
            return (null, null);
        }

        // 3. 僅有容器 creation_time (UTC / 含偏移)，無檔名時間（如相機 C0001.MP4 / DJI_0001.MP4 / iPhone 語音備忘錄）：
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

        if (tagDateWall.HasValue)
        {
            item.CaptureTime = tagDateWall.Value;
            item.TimeSource = "Media Tag Date";
            return (null, null);
        }

        // 4. 光碟 .VOB / .DAT / .ISO、錄音檔或無時間標籤影片：由 ISO 檔名或上層相簿資料夾解析西元日期或台灣民國年（例如 81.11 -> 1992-11、2005-06-14）
        if (TryParseDiscDateFromContext(source, normalizedRoot, out DateTime discWallTime))
        {
            item.CaptureTime = discWallTime;
            item.TimeSource = "Disc/Folder Name";
            return (null, null);
        }

        if (source.DiscEntry?.RecordedUtcTime is DateTime discRecUtc && IsReasonableDate(discRecUtc))
        {
            item.CaptureTime = DateTime.SpecifyKind(discRecUtc.ToLocalTime(), DateTimeKind.Unspecified);
            item.TimeSource = "ISO Disc Timestamp";
            return (null, discRecUtc);
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo, out DateTime fallbackFsUtc);
        item.TimeSource = "FileSystem";
        return (null, fallbackFsUtc);
    }

    private static bool TryParseDiscDateFromContext(DiscoveredMediaSource source, string normalizedRoot, out DateTime wallTime)
    {
        wallTime = default;
        var candidates = new List<string>(5);

        if (source.DiscEntry != null && !string.IsNullOrEmpty(source.DiscImageFullPath))
        {
            candidates.Add(Path.GetFileNameWithoutExtension(source.DiscImageFullPath));
        }
        else
        {
            candidates.Add(Path.GetFileNameWithoutExtension(source.PhysicalFile.Name));
        }

        // 沿著相對路徑由內往外尋找日期（優先取子資料夾「81.11~82.02.18_家庭生活影片_1」而非最外層備份日期「2019.02.08」！）
        string relNoIso = source.RelativePath.Split("::", 2)[0];
        string[] segs = relNoIso.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = segs.Length - 2; i >= 0; i--)
        {
            candidates.Add(segs[i]);
        }

        // 若使用者直接選取單張光碟資料夾作為根目錄（例如「81.11~82.02.18_家庭生活影片_1」），亦納入根目錄名稱推算光碟年份
        if (source.IsFromOpticalDisc && !string.IsNullOrWhiteSpace(normalizedRoot))
        {
            candidates.Add(PortableEnvironment.ExtractFolderDisplayTitle(normalizedRoot));
        }

        foreach (string text in candidates)
        {
            if (TryParseDateOnlyOrRocFromText(text, out DateTime baseDate))
            {
                // 依全域自然走訪序號加上遞增毫秒數，嚴格確保「光碟 1 VTS_01_1..4 -> 光碟 2 VTS_01_1..4」絕不交錯，且即使十萬筆相片亦不跨日！
                wallTime = DateTime.SpecifyKind(baseDate.AddMilliseconds(Math.Max(0, source.DiscOrderSequence)), DateTimeKind.Unspecified);
                return true;
            }
        }

        return false;
    }

    public static bool TryParseDateOnlyOrRocFromText(string? text, out DateTime dateWall)
    {
        dateWall = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        Match ym = DateOnlyYmdRegex().Match(text);
        if (ym.Success)
        {
            int y = int.Parse(ym.Groups["y"].Value, CultureInfo.InvariantCulture);
            int m = int.Parse(ym.Groups["m"].Value, CultureInfo.InvariantCulture);
            int d = ym.Groups["d"].Success ? int.Parse(ym.Groups["d"].Value, CultureInfo.InvariantCulture) : 1;
            try
            {
                var dt = new DateTime(y, m, d, 12, 0, 0, DateTimeKind.Unspecified);
                if (IsReasonableDate(dt))
                {
                    dateWall = dt;
                    return true;
                }
            }
            catch { }
        }

        Match roc = RocYearDateRegex().Match(text);
        if (roc.Success)
        {
            int rocYear = int.Parse(roc.Groups["roc"].Value, CultureInfo.InvariantCulture);
            int y = rocYear + 1911;
            int m = int.Parse(roc.Groups["m"].Value, CultureInfo.InvariantCulture);
            int d = roc.Groups["d"].Success ? int.Parse(roc.Groups["d"].Value, CultureInfo.InvariantCulture) : 1;
            try
            {
                var dt = new DateTime(y, m, d, 12, 0, 0, DateTimeKind.Unspecified);
                if (IsReasonableDate(dt))
                {
                    dateWall = dt;
                    return true;
                }
            }
            catch { }
        }

        return false;
    }

    private static bool TryParseFlexibleDateString(string raw, out DateTime wallTime)
    {
        wallTime = default;
        string s = raw.Trim();
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt) && IsReasonableDate(dt))
        {
            wallTime = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }
        return TryParseDateOnlyOrRocFromText(s, out wallTime);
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
