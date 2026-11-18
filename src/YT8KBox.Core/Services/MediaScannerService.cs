using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 高效能多執行緒媒體掃描與時間軸排序服務：
/// 支援 50+ 種照片與影片格式（特別強化 HEIC / HEIF / AVIF / RAW / HEVC / MOV），
/// 精確擷取拍攝時間、處理 UTC 時區轉換與超長單檔預先分段。
/// </summary>
public sealed partial class MediaScannerService
{
    public static readonly HashSet<string> SupportedPhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".hif", ".avif",
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".webp", ".jxl", ".bmp", ".dib",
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

    // 匹配常見相機/手機檔名時間戳記，例如 20230618_133614, IMG_20230618_133614, 2023-06-18 13.36.14
    [GeneratedRegex(@"(?<!\d)(?<y>19\d{2}|20\d{2})[-_.]?(?<m>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])[-_.\sT]+(?<H>[01]\d|2[0-3])[-_.:]?(?<M>[0-5]\d)[-_.:]?(?<S>[0-5]\d)(?!\d)", RegexOptions.Compiled)]
    private static partial Regex FileNameTimestampRegex();

    public async Task<List<MediaItem>> ScanFolderAsync(
        string rootFolderPath,
        double maxPartDurationSeconds,
        IProgress<(int Scanned, int Total, string CurrentFile)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootFolderPath) || !System.IO.Directory.Exists(rootFolderPath))
        {
            throw new DirectoryNotFoundException($"找不到指定的來源資料夾：{rootFolderPath}");
        }

        string normalizedRoot = Path.GetFullPath(rootFolderPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var allFiles = EnumerateAllMediaFilesSafe(normalizedRoot);
        int totalFiles = allFiles.Count;
        int scannedCount = 0;

        var rawItems = new MediaItem?[totalFiles];
        int maxDegree = Math.Clamp(Environment.ProcessorCount, 4, 16);

        await Parallel.ForAsync(0, totalFiles, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegree,
            CancellationToken = ct
        }, async (i, token) =>
        {
            var fileInfo = allFiles[i];
            MediaItem item = await AnalyzeSingleFileAsync(normalizedRoot, fileInfo, token).ConfigureAwait(false);
            rawItems[i] = item;

            int done = Interlocked.Increment(ref scannedCount);
            if (done % 5 == 0 || done == totalFiles)
            {
                progress?.Report((done, totalFiles, fileInfo.Name));
            }
        }).ConfigureAwait(false);

        // 嚴格依照拍攝時間升冪排序；同時間（如高速連拍）依相對路徑與檔名自然升冪排序
        var sorted = rawItems
            .Where(x => x != null)
            .Select(x => x!)
            .OrderBy(x => x.CaptureTime)
            .ThenBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 展開超過單一 Part 時長上限的超長單一影片（例如 >11h58m 的錄影自動無損邏輯分段）
        double safeClipMax = Math.Max(60.0, maxPartDurationSeconds - 30.0);
        var finalItems = new List<MediaItem>(sorted.Count);
        int nextIndex = 0;

        foreach (MediaItem item in sorted)
        {
            if (item.Kind == MediaKind.Video && item.SourceDurationSeconds > safeClipMax)
            {
                double offset = 0.0;
                int subIdx = 1;
                while (offset < item.SourceDurationSeconds - 0.5)
                {
                    double sliceDur = Math.Min(safeClipMax, item.SourceDurationSeconds - offset);
                    finalItems.Add(new MediaItem
                    {
                        Index = nextIndex,
                        FullPath = item.FullPath,
                        RelativePath = item.RelativePath,
                        FileName = $"{Path.GetFileNameWithoutExtension(item.FileName)} (分段{subIdx}){Path.GetExtension(item.FileName)}",
                        FirstLevelSubfolder = item.FirstLevelSubfolder,
                        Kind = MediaKind.Video,
                        CaptureTime = item.CaptureTime.AddSeconds(offset),
                        TimeSource = item.TimeSource,
                        SourceFileSizeBytes = item.SourceFileSizeBytes,
                        SourceWidth = item.SourceWidth,
                        SourceHeight = item.SourceHeight,
                        RotationDegrees = item.RotationDegrees,
                        SourceDurationSeconds = sliceDur,
                        HasAudioStream = item.HasAudioStream,
                        SourceVideoCodec = item.SourceVideoCodec,
                        ColorTransfer = item.ColorTransfer,
                        ClipStartSeconds = offset,
                        ClipDurationSeconds = sliceDur,
                        SegmentFileName = $"seg_{nextIndex:D6}.mp4"
                    });
                    nextIndex++;
                    subIdx++;
                    offset += sliceDur;
                }
            }
            else
            {
                item.Index = nextIndex;
                item.SegmentFileName = $"seg_{nextIndex:D6}.mp4";
                finalItems.Add(item);
                nextIndex++;
            }
        }

        return finalItems;
    }

    private static List<FileInfo> EnumerateAllMediaFilesSafe(string rootDir)
    {
        var result = new List<FileInfo>();
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(rootDir);

        while (pendingDirs.Count > 0)
        {
            string currentDir = pendingDirs.Pop();
            try
            {
                foreach (string subDir in System.IO.Directory.EnumerateDirectories(currentDir))
                {
                    string name = Path.GetFileName(subDir);
                    if (name.StartsWith('.') ||
                        name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("work_cache", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    pendingDirs.Push(subDir);
                }
            }
            catch
            {
                // 跳過無讀取權限的系統子目錄
            }

            try
            {
                foreach (string filePath in System.IO.Directory.EnumerateFiles(currentDir))
                {
                    string ext = Path.GetExtension(filePath);
                    if (SupportedPhotoExtensions.Contains(ext) || SupportedVideoExtensions.Contains(ext))
                    {
                        var fi = new FileInfo(filePath);
                        if (fi.Length > 0)
                        {
                            result.Add(fi);
                        }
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

    private static async Task<MediaItem> AnalyzeSingleFileAsync(string normalizedRoot, FileInfo fileInfo, CancellationToken ct)
    {
        string ext = fileInfo.Extension;
        bool isVideo = SupportedVideoExtensions.Contains(ext);
        string relativePath = Path.GetRelativePath(normalizedRoot, fileInfo.FullName);
        string firstSubfolder = ExtractFirstLevelSubfolder(relativePath);

        var item = new MediaItem
        {
            FullPath = fileInfo.FullName,
            RelativePath = relativePath,
            FileName = fileInfo.Name,
            FirstLevelSubfolder = firstSubfolder,
            Kind = isVideo ? MediaKind.Video : MediaKind.Photo,
            SourceFileSizeBytes = fileInfo.Length
        };

        if (!isVideo)
        {
            PopulatePhotoMetadata(item, fileInfo);
        }
        else
        {
            await PopulateVideoMetadataAsync(item, fileInfo, ct).ConfigureAwait(false);
        }

        return item;
    }

    private static string ExtractFirstLevelSubfolder(string relativePath)
    {
        int sepIdx = relativePath.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (sepIdx <= 0)
            return string.Empty; // 直接位於根目錄下
        return relativePath[..sepIdx];
    }

    private static void PopulatePhotoMetadata(MediaItem item, FileInfo fileInfo)
    {
        DateTime? exifTime = null;
        string timeSource = string.Empty;

        try
        {
            var directories = ImageMetadataReader.ReadMetadata(fileInfo.FullName);

            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (subIfd != null)
            {
                if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out DateTime dtOrig) && IsReasonableDate(dtOrig))
                {
                    string? subSec = subIfd.GetString(ExifDirectoryBase.TagSubsecondTimeOriginal);
                    exifTime = ApplySubseconds(dtOrig, subSec);
                    timeSource = "EXIF DateTimeOriginal";
                }
                else if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out DateTime dtDig) && IsReasonableDate(dtDig))
                {
                    exifTime = dtDig;
                    timeSource = "EXIF DateTimeDigitized";
                }
            }

            if (exifTime == null)
            {
                var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
                if (ifd0 != null && ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out DateTime dt0) && IsReasonableDate(dt0))
                {
                    exifTime = dt0;
                    timeSource = "EXIF DateTime";
                }
            }

            // 嘗試擷取照片基礎尺寸（實際轉碼時由 Magick.NET AutoOrient 後取得精確寬高）
            foreach (var dir in directories)
            {
                foreach (var tag in dir.Tags)
                {
                    if (item.SourceWidth == 0 &&
                        (tag.Name.Equals("Image Width", StringComparison.OrdinalIgnoreCase) ||
                         tag.Name.Equals("Exif Image Width", StringComparison.OrdinalIgnoreCase)))
                    {
                        item.SourceWidth = ParseFirstInt(tag.Description);
                    }
                    else if (item.SourceHeight == 0 &&
                             (tag.Name.Equals("Image Height", StringComparison.OrdinalIgnoreCase) ||
                              tag.Name.Equals("Exif Image Height", StringComparison.OrdinalIgnoreCase)))
                    {
                        item.SourceHeight = ParseFirstInt(tag.Description);
                    }
                }
            }
        }
        catch
        {
            // 若部分特殊 RAW / HEIC 的標頭無法被 MetadataExtractor 單獨解析，後續仍有檔名與 Magick.NET 解碼保證
        }

        if (exifTime != null)
        {
            item.CaptureTime = exifTime.Value;
            item.TimeSource = timeSource;
            return;
        }

        if (TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnTime))
        {
            item.CaptureTime = fnTime;
            item.TimeSource = "FileName";
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo);
        item.TimeSource = "FileSystem";
    }

    private static async Task PopulateVideoMetadataAsync(MediaItem item, FileInfo fileInfo, CancellationToken ct)
    {
        DateTime? creationLocal = null;

        if (File.Exists(PortableEnvironment.FfprobePath))
        {
            var args = new List<string>
            {
                "-v", "quiet",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                fileInfo.FullName
            };

            var res = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, args, ct, timeoutMs: 15000)
                .ConfigureAwait(false);

            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
                    JsonElement root = doc.RootElement;

                    if (root.TryGetProperty("format", out JsonElement fmt))
                    {
                        if (fmt.TryGetProperty("duration", out JsonElement durEl) &&
                            double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur))
                        {
                            item.SourceDurationSeconds = Math.Max(0.1, dur);
                        }

                        if (fmt.TryGetProperty("tags", out JsonElement tagsEl) &&
                            TryGetPropertyCaseInsensitive(tagsEl, "creation_time", out string? ctStr) &&
                            !string.IsNullOrWhiteSpace(ctStr))
                        {
                            if (DateTimeOffset.TryParse(ctStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                            {
                                DateTime local = dto.LocalDateTime;
                                if (IsReasonableDate(local))
                                {
                                    creationLocal = local;
                                }
                            }
                        }
                    }

                    if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement stream in streamsEl.EnumerateArray())
                        {
                            string codecType = stream.TryGetProperty("codec_type", out var ctProp) ? ctProp.GetString() ?? "" : "";
                            if (codecType == "video" && item.SourceWidth == 0)
                            {
                                item.SourceVideoCodec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "";
                                item.SourceWidth = stream.TryGetProperty("width", out var wProp) ? wProp.GetInt32() : 0;
                                item.SourceHeight = stream.TryGetProperty("height", out var hProp) ? hProp.GetInt32() : 0;
                                item.ColorTransfer = stream.TryGetProperty("color_transfer", out var trProp) ? trProp.GetString() ?? "" : "";

                                if (item.SourceDurationSeconds <= 0 &&
                                    stream.TryGetProperty("duration", out var sDur) &&
                                    double.TryParse(sDur.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double vd))
                                {
                                    item.SourceDurationSeconds = Math.Max(0.1, vd);
                                }

                                // 檢查旋轉標籤或 side_data_list Display Matrix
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
                            else if (codecType == "audio")
                            {
                                item.HasAudioStream = true;
                            }
                        }
                    }
                }
                catch
                {
                    // JSON 解析容錯
                }
            }
        }

        if (item.SourceDurationSeconds <= 0)
        {
            item.SourceDurationSeconds = 1.0;
        }

        bool hasFileNameTime = TryParseTimestampFromFileName(fileInfo.Name, out DateTime fnTime);

        if (creationLocal != null && hasFileNameTime)
        {
            // Android / 相機常在錄影結束時才寫入 creation_time，而檔名記錄的是按下錄影開始瞬間
            double diffSec = Math.Abs((creationLocal.Value - fnTime).TotalSeconds);
            if (diffSec <= item.SourceDurationSeconds + 120.0)
            {
                item.CaptureTime = fnTime < creationLocal.Value ? fnTime : creationLocal.Value;
                item.TimeSource = "Video StartTime (FileName+QuickTime)";
                return;
            }
        }

        if (creationLocal != null)
        {
            item.CaptureTime = creationLocal.Value;
            item.TimeSource = "QuickTime creation_time (Local)";
            return;
        }

        if (hasFileNameTime)
        {
            item.CaptureTime = fnTime;
            item.TimeSource = "FileName";
            return;
        }

        item.CaptureTime = GetBestFileSystemTime(fileInfo);
        item.TimeSource = "FileSystem";
    }

    public static bool TryParseTimestampFromFileName(string fileName, out DateTime result)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        Match m = FileNameTimestampRegex().Match(stem);
        if (m.Success)
        {
            int year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
            int day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            int hour = int.Parse(m.Groups["H"].Value, CultureInfo.InvariantCulture);
            int min = int.Parse(m.Groups["M"].Value, CultureInfo.InvariantCulture);
            int sec = int.Parse(m.Groups["S"].Value, CultureInfo.InvariantCulture);

            try
            {
                var dt = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Local);
                if (IsReasonableDate(dt))
                {
                    // PXL_ 手機檔名為 UTC 時間，自動轉為本地時區
                    if (stem.StartsWith("PXL_", StringComparison.OrdinalIgnoreCase))
                    {
                        dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime();
                    }

                    result = dt;
                    return true;
                }
            }
            catch
            {
                // 例如 2月30日 等非法日期忽略
            }
        }

        result = default;
        return false;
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

    private static bool IsReasonableDate(DateTime dt) =>
        dt.Year >= 1980 && dt.Year <= DateTime.Now.Year + 2;

    private static DateTime GetBestFileSystemTime(FileInfo fi)
    {
        DateTime write = fi.LastWriteTime;
        DateTime create = fi.CreationTime;
        if (IsReasonableDate(write) && IsReasonableDate(create))
            return write <= create ? write : create;
        if (IsReasonableDate(write))
            return write;
        return create;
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
}
