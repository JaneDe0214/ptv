using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using MagickRational = ImageMagick.Rational;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Iptc;
using MetadataExtractor.Formats.QuickTime;
using MetadataExtractor.Formats.Xmp;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 單一媒體檔案（照片／影片／錄音）的完整典藏中繼資料（僅於生成 SRT / 完整清單時即時解析，不膨脹 queue_state.json）
/// </summary>
public sealed class MediaRichMetadata
{
    public string? CaptureUtcOffset { get; set; }
    public DateTime? FileCreatedTime { get; set; }
    public DateTime? FileModifiedTime { get; set; }
    public string? DateTimeDigitized { get; set; }

    // GPS 座標、海拔、方位角與台灣格式地址
    public double? GpsLatitude { get; set; }
    public double? GpsLongitude { get; set; }
    public double? GpsAltitudeMeters { get; set; }
    public double? GpsImgDirectionDegrees { get; set; }
    public string? GpsImgDirectionRef { get; set; }
    public string? GpsSpeedText { get; set; }
    public DateTime? GpsTimestampUtc { get; set; }
    public string? EmbeddedLocationText { get; set; }
    public string? TaiwanFormattedAddress { get; set; }

    // 拍攝器材與主要曝光參數
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public string? LensMake { get; set; }
    public string? LensModel { get; set; }
    public string? Software { get; set; }
    public string? ExposureTime { get; set; }
    public string? FNumber { get; set; }
    public string? IsoSpeed { get; set; }
    public string? ExposureBias { get; set; }
    public string? FocalLength { get; set; }
    public string? FocalLength35mm { get; set; }
    public string? WhiteBalance { get; set; }
    public string? Flash { get; set; }
    public string? MeteringMode { get; set; }
    public string? ExposureProgram { get; set; }
    public string? SceneCaptureType { get; set; }
    public string? ColorSpaceLabel { get; set; }

    // 影片／音訊補充規格
    public long BitrateBps { get; set; }
    public string? FormatLongName { get; set; }

    // 其餘所有可讀 EXIF / IPTC / XMP / QuickTime / FFprobe 完整標籤（零遺漏、已去重與過濾二進位雜訊）
    public List<KeyValuePair<string, string>> ExtraTags { get; } = [];

    public bool HasGps => GpsLatitude.HasValue && GpsLongitude.HasValue &&
                          TaiwanReverseGeocoderService.IsValidGpsCoordinate(GpsLatitude.Value, GpsLongitude.Value);

    public string BuildCameraDisplayLabel()
    {
        string make = (CameraMake ?? string.Empty).Trim();
        string model = (CameraModel ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(make)) return model;
        if (string.IsNullOrEmpty(model)) return make;
        if (model.StartsWith(make, StringComparison.OrdinalIgnoreCase))
            return model;
        return $"{make} {model}";
    }

    public string BuildLensDisplayLabel()
    {
        string lMake = (LensMake ?? string.Empty).Trim();
        string lModel = (LensModel ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(lMake)) return lModel;
        if (string.IsNullOrEmpty(lModel)) return lMake;
        if (lModel.StartsWith(lMake, StringComparison.OrdinalIgnoreCase))
            return lModel;
        return $"{lMake} {lModel}";
    }

    /// <summary>
    /// 精簡核心曝光參數（光圈、快門、ISO、焦距）：顯示於 SRT 第 1 列重點摘要，一目了然
    /// </summary>
    public string BuildHeadlineExposureSummary()
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(FNumber)) parts.Add(FNumber);
        if (!string.IsNullOrWhiteSpace(ExposureTime)) parts.Add(ExposureTime);
        if (!string.IsNullOrWhiteSpace(IsoSpeed)) parts.Add(IsoSpeed);
        if (!string.IsNullOrWhiteSpace(FocalLength))
        {
            if (!string.IsNullOrWhiteSpace(FocalLength35mm) &&
                !string.Equals(FocalLength, FocalLength35mm, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"{FocalLength}(等效{FocalLength35mm})");
            }
            else
            {
                parts.Add(FocalLength);
            }
        }
        else if (!string.IsNullOrWhiteSpace(FocalLength35mm))
        {
            parts.Add($"等效{FocalLength35mm}");
        }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// 次要拍攝參數（曝光補償、白平衡、閃光燈、測光模式）：置於 SRT 規格詳情列，避免擠占前排重要資訊
    /// </summary>
    public string BuildSecondaryExposureSummary()
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(ExposureBias)) parts.Add(ExposureBias);
        if (!string.IsNullOrWhiteSpace(WhiteBalance)) parts.Add(WhiteBalance);
        if (!string.IsNullOrWhiteSpace(Flash)) parts.Add(Flash);
        if (!string.IsNullOrWhiteSpace(MeteringMode)) parts.Add(MeteringMode);
        return string.Join(" ｜ ", parts);
    }

    public string BuildCompactExposureSummary()
    {
        var parts = new List<string>(8);
        if (!string.IsNullOrWhiteSpace(FNumber)) parts.Add(FNumber);
        if (!string.IsNullOrWhiteSpace(ExposureTime)) parts.Add(ExposureTime);
        if (!string.IsNullOrWhiteSpace(IsoSpeed)) parts.Add(IsoSpeed);
        if (!string.IsNullOrWhiteSpace(FocalLength))
        {
            if (!string.IsNullOrWhiteSpace(FocalLength35mm) &&
                !string.Equals(FocalLength, FocalLength35mm, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"{FocalLength}(等效{FocalLength35mm})");
            }
            else
            {
                parts.Add(FocalLength);
            }
        }
        else if (!string.IsNullOrWhiteSpace(FocalLength35mm))
        {
            parts.Add($"等效{FocalLength35mm}");
        }
        if (!string.IsNullOrWhiteSpace(ExposureBias)) parts.Add(ExposureBias);
        if (!string.IsNullOrWhiteSpace(WhiteBalance)) parts.Add(WhiteBalance);
        if (!string.IsNullOrWhiteSpace(Flash)) parts.Add(Flash);
        if (!string.IsNullOrWhiteSpace(MeteringMode)) parts.Add(MeteringMode);
        return string.Join(" ｜ ", parts);
    }

    public string BuildGpsCoordinateDisplay()
    {
        if (!HasGps)
            return string.Empty;

        double lat = GpsLatitude!.Value;
        double lon = GpsLongitude!.Value;
        string latHemi = lat >= 0 ? "N" : "S";
        string lonHemi = lon >= 0 ? "E" : "W";
        var sb = new StringBuilder();
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"{Math.Abs(lat):F6}°{latHemi}, {Math.Abs(lon):F6}°{lonHemi}"));

        if (GpsAltitudeMeters.HasValue && double.IsFinite(GpsAltitudeMeters.Value))
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture, $" ｜ 海拔 {(GpsAltitudeMeters.Value >= 0 ? "+" : "")}{GpsAltitudeMeters.Value:F1}m"));
        }
        if (GpsImgDirectionDegrees.HasValue && double.IsFinite(GpsImgDirectionDegrees.Value))
        {
            double deg = ((GpsImgDirectionDegrees.Value % 360.0) + 360.0) % 360.0;
            string compass = DegreesToChineseCompass(deg);
            string refNote = string.Equals(GpsImgDirectionRef, "M", StringComparison.OrdinalIgnoreCase) ? "磁北" : "真北";
            sb.Append(string.Create(CultureInfo.InvariantCulture, $" ｜ 方位 {compass}{deg:F0}°({refNote})"));
        }
        if (!string.IsNullOrWhiteSpace(GpsSpeedText))
        {
            sb.Append($" ｜ 速度 {GpsSpeedText}");
        }

        return sb.ToString();
    }

    private static string DegreesToChineseCompass(double deg)
    {
        string[] dirs = ["北", "東北", "東", "東南", "南", "西南", "西", "西北"];
        int idx = (int)Math.Round(deg / 45.0) % 8;
        return dirs[idx];
    }
}

/// <summary>
/// 全格式完整 EXIF / GPS / IPTC / XMP / QuickTime / FFprobe 中繼資料擷取引擎：
/// 1. 照片支援 MetadataExtractor 全目錄 + Magick.NET (HEIC/AVIF/JXL/RAW) 雙引擎完整讀取，零遺漏保留所有可讀 EXIF 標籤。
/// 2. 影片與錄音透過 FFprobe + QuickTime 讀取 ISO 6709 GPS 座標（支援 iPhone/Android/DJI/GoPro）與所有媒體／裝置／編碼標籤。
/// 3. 支援一般長路徑檔案與光碟映像檔 (.iso/.img/.udf) 零複製串流讀取；來源離線時自動回退至 MediaItem 已快取欄位絕不中斷。
/// </summary>
public static partial class MediaRichMetadataService
{
    // ISO 6709 座標解析（支援 +25.0339+121.5644+012.345/、+2502.037+12133.868/、+250202.2+1213352.0/）
    [GeneratedRegex(@"^(?<lat>[+-]\d{2,6}(?:\.\d+)?)(?<lon>[+-]\d{3,7}(?:\.\d+)?)(?<alt>[+-]\d+(?:\.\d+)?)?/?$", RegexOptions.Compiled)]
    private static partial Regex Iso6709Regex();

    [GeneratedRegex(@"^\[\d+\s+bytes\]$|^Binary\s+data|^Unknown\s+tag\s+\(0x", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BinaryPlaceholderTagRegex();

    // 已提升至結構化主欄位的 EXIF 標籤名稱（避免在 EXIF 尾段重複列出）
    private static readonly HashSet<string> PromotedExifTagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Make", "Model", "Lens Make", "Lens Model", "Software",
        "Exposure Time", "F-Number", "ISO Speed Ratings", "Exposure Bias Value",
        "Focal Length", "Focal Length 35", "White Balance Mode", "White Balance",
        "Flash", "Metering Mode", "Exposure Program", "Scene Capture Type", "Color Space",
        "Date/Time Original", "Date/Time Digitized", "Sub-Sec Time Original", "Sub-Sec Time Digitized",
        "Time Zone Original", "Time Zone Digitized", "Time Zone",
        "GPS Latitude", "GPS Latitude Ref", "GPS Longitude", "GPS Longitude Ref",
        "GPS Altitude", "GPS Altitude Ref", "GPS Img Direction", "GPS Img Direction Ref",
        "GPS Speed", "GPS Speed Ref", "GPS Date Stamp", "GPS Time-Stamp",
        "Image Width", "Image Height", "Exif Image Width", "Exif Image Height",
        "Padding", "PrintIM", "MakerNote", "Thumbnail Offset", "Thumbnail Length",
        "Interoperability Offset", "Exif Version", "Components Configuration"
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Exif Thumbnail", "File", "File Type", "Huffman", "ICC Profile", "Photoshop",
        "Adobe JPEG", "JFIF", "PrintIM", "MP4", "QuickTime"
    };

    private static readonly HashSet<string> SkippedVideoTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "compatible_brands", "minor_version", "handler_name", "vendor_id", "language",
        "creation_time", "com.apple.quicktime.creationdate",
        "com.apple.quicktime.location.ISO6709", "location", "location-eng", "xyz", "©xyz",
        "com.apple.quicktime.make", "com.apple.quicktime.model", "com.apple.quicktime.software",
        "com.android.manufacturer", "com.android.model", "make", "model"
    };

    /// <summary>
    /// 供背景 GPS 預查詢管線在轉碼期間快速讀取單張照片之 EXIF GPS 座標（僅掃描標頭，不展開像素，耗時 <1ms）
    /// </summary>
    public static bool TryQuickReadPhotoGps(string fullPath, out double latitude, out double longitude)
    {
        latitude = 0;
        longitude = 0;
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        try
        {
            string path = PortableEnvironment.TryRelocatePortablePath(fullPath, isDirectory: false);
            if (!File.Exists(PortableEnvironment.ToExtendedSyntaxPath(path)))
                return false;

            using var fs = PortableEnvironment.OpenExtendedFileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var directories = ImageMetadataReader.ReadMetadata(fs);
            var gpsDir = directories.OfType<GpsDirectory>().FirstOrDefault();
            if (gpsDir != null &&
                gpsDir.TryGetGeoLocation(out GeoLocation geo) &&
                TaiwanReverseGeocoderService.IsValidGpsCoordinate(geo.Latitude, geo.Longitude))
            {
                latitude = geo.Latitude;
                longitude = geo.Longitude;
                return true;
            }
        }
        catch
        {
            // 忽略損壞或不支援之標頭
        }

        return false;
    }

    /// <summary>
    /// 供 MediaScannerService 在掃描階段直接從已讀出的 MetadataExtractor 目錄快速提取 GPS 與相機精簡資訊（零額外磁碟 I/O！）
    /// </summary>
    public static void PopulateLightFieldsFromExifDirectories(
        MediaItem item,
        IReadOnlyList<MetadataExtractor.Directory> directories,
        TimeSpan? explicitOffset)
    {
        var rich = new MediaRichMetadata();
        ExtractFromMetadataDirectories(directories, rich, collectAllExtraTags: false);
        if (explicitOffset.HasValue)
        {
            rich.CaptureUtcOffset = FormatUtcOffset(explicitOffset.Value);
        }
        CopyLightFieldsToMediaItem(item, rich);
    }

    // 掃描階段 FFprobe 完整標籤記憶體快取（避免成卷生成 SRT 時對數千支影片／錄音重複啟動 ffprobe.exe！）
    private const int MaxFfprobeCacheEntries = 15_000;
    private static readonly ConcurrentDictionary<string, MediaRichMetadata> FfprobeFullMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private static long _ffprobeCacheHitCount;

    public static long FfprobeCacheHitCount => Interlocked.Read(ref _ffprobeCacheHitCount);

    public static void ClearFfprobeMetadataCache()
    {
        FfprobeFullMetadataCache.Clear();
        Interlocked.Exchange(ref _ffprobeCacheHitCount, 0);
    }

    private static string BuildFfprobeCacheKey(MediaItem item, DateTime? fileModifiedTime)
    {
        long mtimeTicks = fileModifiedTime?.Ticks ?? 0L;
        if (item.IsInsideContainer)
        {
            return $"ISO|{item.ContainerSourcePath}|{item.ContainerEntryOffset}|{item.ContainerEntryLength}";
        }
        return $"{item.FullPath}|{item.SourceFileSizeBytes}|{mtimeTicks}";
    }

    private static void CopyRichFieldsInto(MediaRichMetadata source, MediaRichMetadata target)
    {
        target.CaptureUtcOffset ??= source.CaptureUtcOffset;
        if (!target.HasGps && source.HasGps)
        {
            target.GpsLatitude = source.GpsLatitude;
            target.GpsLongitude = source.GpsLongitude;
        }
        target.GpsAltitudeMeters ??= source.GpsAltitudeMeters;
        target.GpsImgDirectionDegrees ??= source.GpsImgDirectionDegrees;
        target.GpsImgDirectionRef ??= source.GpsImgDirectionRef;
        target.GpsSpeedText ??= source.GpsSpeedText;
        target.GpsTimestampUtc ??= source.GpsTimestampUtc;
        target.EmbeddedLocationText ??= source.EmbeddedLocationText;
        target.CameraMake ??= source.CameraMake;
        target.CameraModel ??= source.CameraModel;
        target.LensMake ??= source.LensMake;
        target.LensModel ??= source.LensModel;
        target.Software ??= source.Software;
        target.FormatLongName ??= source.FormatLongName;
        if (target.BitrateBps <= 0 && source.BitrateBps > 0)
            target.BitrateBps = source.BitrateBps;

        if (source.ExtraTags.Count > 0)
        {
            var seen = new HashSet<string>(target.ExtraTags.Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var kv in source.ExtraTags)
            {
                if (seen.Add(kv.Key))
                    target.ExtraTags.Add(kv);
            }
        }
    }

    /// <summary>
    /// 供 MediaScannerService 在掃描階段直接從已執行的 FFprobe JSON 提取影片／錄音 GPS (ISO 6709)、器材、碼率與完整標籤並存入記憶體快取（成卷生成 SRT 時零重複啟動 ffprobe.exe！）
    /// </summary>
    public static void PopulateLightFieldsFromFfprobeRoot(
        MediaItem item,
        JsonElement ffprobeRoot,
        TimeSpan? explicitOffset,
        DateTime? fileModifiedTime = null)
    {
        var rich = new MediaRichMetadata();
        ExtractFromFfprobeJson(ffprobeRoot, rich, collectAllExtraTags: true);
        if (explicitOffset.HasValue)
        {
            rich.CaptureUtcOffset = FormatUtcOffset(explicitOffset.Value);
        }
        CopyLightFieldsToMediaItem(item, rich);

        if (FfprobeFullMetadataCache.Count < MaxFfprobeCacheEntries)
        {
            string key = BuildFfprobeCacheKey(item, fileModifiedTime);
            FfprobeFullMetadataCache[key] = rich;
        }
    }

    /// <summary>
    /// 成卷輸出 SRT 與完整清單前，即時由原始檔案解析 100% 完整 EXIF / GPS / IPTC / XMP / QuickTime / FFprobe 資訊
    /// </summary>
    public static async Task<MediaRichMetadata> ExtractFullMetadataAsync(MediaItem item, CancellationToken ct)
    {
        var rich = SeedFromCachedMediaItem(item);

        // 記錄實體檔案系統建立／修改時間作為補充參考
        if (!item.IsInsideContainer && !string.IsNullOrWhiteSpace(item.FullPath))
        {
            try
            {
                string extPath = PortableEnvironment.ToExtendedSyntaxPath(item.FullPath);
                if (File.Exists(extPath))
                {
                    var fi = new FileInfo(extPath);
                    if (fi.CreationTime.Year >= 1980 && fi.CreationTime.Year <= DateTime.Now.Year + 2)
                        rich.FileCreatedTime = fi.CreationTime;
                    if (fi.LastWriteTime.Year >= 1980 && fi.LastWriteTime.Year <= DateTime.Now.Year + 2)
                        rich.FileModifiedTime = fi.LastWriteTime;
                }
            }
            catch { }
        }

        if (item.Kind == MediaKind.Photo || item.IsAnimatedImage)
        {
            ExtractFullPhotoMetadata(item, rich);
        }
        else
        {
            await ExtractFullVideoOrAudioMetadataAsync(item, rich, ct).ConfigureAwait(false);
        }

        // 將即時補齊的 GPS／器材／時區同步回寫至 MediaItem 精簡欄位（讓既有舊佇列如 MOM 亦能持久化受惠）
        CopyLightFieldsToMediaItem(item, rich);
        return rich;
    }

    private static MediaRichMetadata SeedFromCachedMediaItem(MediaItem item)
    {
        return new MediaRichMetadata
        {
            CaptureUtcOffset = item.CaptureUtcOffset,
            GpsLatitude = item.GpsLatitude,
            GpsLongitude = item.GpsLongitude,
            GpsAltitudeMeters = item.GpsAltitudeMeters,
            GpsImgDirectionDegrees = item.GpsImgDirectionDegrees,
            TaiwanFormattedAddress = item.ResolvedLocationAddress,
            CameraMake = item.CameraMake,
            CameraModel = item.CameraModel,
            LensModel = item.LensModel,
            BitrateBps = item.SourceBitrateBps
        };
    }

    public static void CopyLightFieldsToMediaItem(MediaItem item, MediaRichMetadata rich)
    {
        if (!string.IsNullOrWhiteSpace(rich.CaptureUtcOffset))
            item.CaptureUtcOffset = rich.CaptureUtcOffset;
        if (rich.HasGps)
        {
            item.GpsLatitude = rich.GpsLatitude;
            item.GpsLongitude = rich.GpsLongitude;
        }
        if (rich.GpsAltitudeMeters.HasValue)
            item.GpsAltitudeMeters = rich.GpsAltitudeMeters;
        if (rich.GpsImgDirectionDegrees.HasValue)
            item.GpsImgDirectionDegrees = rich.GpsImgDirectionDegrees;
        if (!string.IsNullOrWhiteSpace(rich.TaiwanFormattedAddress))
            item.ResolvedLocationAddress = rich.TaiwanFormattedAddress;
        if (!string.IsNullOrWhiteSpace(rich.CameraMake))
            item.CameraMake = rich.CameraMake;
        if (!string.IsNullOrWhiteSpace(rich.CameraModel))
            item.CameraModel = rich.CameraModel;
        if (!string.IsNullOrWhiteSpace(rich.LensModel))
            item.LensModel = rich.LensModel;
        string expSummary = rich.BuildCompactExposureSummary();
        if (!string.IsNullOrWhiteSpace(expSummary))
            item.ExposureSummary = expSummary;
        if (rich.BitrateBps > 0)
            item.SourceBitrateBps = rich.BitrateBps;
    }

    private static Stream? TryOpenMediaItemReadStream(MediaItem item)
    {
        try
        {
            if (item.IsInsideContainer)
            {
                string containerPath = PortableEnvironment.TryRelocatePortablePath(item.ContainerSourcePath, isDirectory: false);
                if (!File.Exists(PortableEnvironment.ToExtendedSyntaxPath(containerPath)))
                    return null;

                return OpticalDiscImageReader.OpenEntryReadStream(
                    containerPath,
                    item.ContainerEntryOffset,
                    item.ContainerEntryLength,
                    item.ContainerSectorStride,
                    item.ContainerSectorDataOffset,
                    item.ContainerSectorPayloadSize);
            }

            if (string.IsNullOrWhiteSpace(item.FullPath))
                return null;

            string path = PortableEnvironment.TryRelocatePortablePath(item.FullPath, isDirectory: false);
            if (!File.Exists(PortableEnvironment.ToExtendedSyntaxPath(path)))
                return null;

            return PortableEnvironment.OpenExtendedFileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch
        {
            return null;
        }
    }

    private static void ExtractFullPhotoMetadata(MediaItem item, MediaRichMetadata rich)
    {
        bool parsedAnyMetadata = false;
        try
        {
            using Stream? fs = TryOpenMediaItemReadStream(item);
            if (fs != null)
            {
                var directories = ImageMetadataReader.ReadMetadata(fs);
                if (directories.Count > 0)
                {
                    ExtractFromMetadataDirectories(directories, rich, collectAllExtraTags: true);
                    parsedAnyMetadata = true;
                }
            }
        }
        catch
        {
            // 交由 Magick.NET 補強
        }

        // 若為 HEIC / AVIF / JXL / RAW / WebP，或第一道未讀出 EXIF／GPS，以 Magick.NET Ping (libheif/LibRaw) 補撈所有 EXIF 與 GPS！
        string ext = Path.GetExtension(item.IsInsideContainer ? item.ContainerInternalPath : item.FullPath);
        bool needMagickSupplement = !parsedAnyMetadata ||
                                    (!rich.HasGps && string.IsNullOrEmpty(rich.CameraModel) && rich.ExtraTags.Count == 0) ||
                                    ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".heif", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".avif", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".jxl", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".dng", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".cr3", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".arw", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".nef", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".raf", StringComparison.OrdinalIgnoreCase);

        if (needMagickSupplement)
        {
            try
            {
                using Stream? fs = TryOpenMediaItemReadStream(item);
                if (fs != null)
                {
                    var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
                    MagickFormat fmt = PhotoDecoderService.ResolveMagickFormat(ext);
                    if (fmt != MagickFormat.Unknown) settings.Format = fmt;

                    using var img = new MagickImage();
                    try
                    {
                        img.Ping(fs, settings);
                    }
                    catch when (fmt != MagickFormat.Unknown && fs.CanSeek)
                    {
                        fs.Position = 0;
                        img.Ping(fs, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
                    }

                    ExtractFromMagickExifProfile(img.GetExifProfile(), rich);
                }
            }
            catch
            {
                // 忽略不支援或損壞檔案之補強例外
            }
        }
    }

    private static void ExtractFromMetadataDirectories(
        IReadOnlyList<MetadataExtractor.Directory> directories,
        MediaRichMetadata rich,
        bool collectAllExtraTags)
    {
        var seenExtraKeys = new HashSet<string>(
            rich.ExtraTags.Select(kv => kv.Key),
            StringComparer.OrdinalIgnoreCase);

        // 1. ExifIFD0：廠牌、機型、軟體
        var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
        if (ifd0 != null)
        {
            rich.CameraMake ??= CleanTagText(ifd0.GetDescription(ExifDirectoryBase.TagMake));
            rich.CameraModel ??= CleanTagText(ifd0.GetDescription(ExifDirectoryBase.TagModel));
            rich.Software ??= CleanTagText(ifd0.GetDescription(ExifDirectoryBase.TagSoftware));
        }

        // 2. ExifSubIFD：鏡頭、快門、光圈、ISO、焦距、曝光補償、白平衡、閃光燈、測光、場景、時區
        var subIfd = directories.OfType<ExifSubIfdDirectory>()
            .FirstOrDefault(d => d.ContainsTag(ExifDirectoryBase.TagExposureTime) ||
                                 d.ContainsTag(ExifDirectoryBase.TagFNumber) ||
                                 d.ContainsTag(ExifDirectoryBase.TagDateTimeOriginal))
            ?? directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();

        if (subIfd != null)
        {
            rich.LensMake ??= CleanTagText(subIfd.GetDescription(ExifDirectoryBase.TagLensMake));
            rich.LensModel ??= CleanTagText(subIfd.GetDescription(ExifDirectoryBase.TagLensModel));
            rich.ExposureTime ??= NormalizeExposureTime(subIfd.GetDescription(ExifDirectoryBase.TagExposureTime));
            rich.FNumber ??= NormalizeFNumber(subIfd.GetDescription(ExifDirectoryBase.TagFNumber));
            rich.IsoSpeed ??= NormalizeIso(subIfd.GetDescription(ExifDirectoryBase.TagIsoEquivalent));
            rich.ExposureBias ??= NormalizeExposureBias(subIfd.GetDescription(ExifDirectoryBase.TagExposureBias));
            rich.FocalLength ??= NormalizeFocalLength(subIfd.GetDescription(ExifDirectoryBase.TagFocalLength));
            rich.FocalLength35mm ??= NormalizeFocalLength(subIfd.GetDescription(ExifDirectoryBase.Tag35MMFilmEquivFocalLength));
            rich.WhiteBalance ??= LocalizeWhiteBalance(subIfd.GetDescription(ExifDirectoryBase.TagWhiteBalanceMode)
                                                     ?? subIfd.GetDescription(ExifDirectoryBase.TagWhiteBalance));
            rich.Flash ??= LocalizeFlash(subIfd.GetDescription(ExifDirectoryBase.TagFlash));
            rich.MeteringMode ??= LocalizeMeteringMode(subIfd.GetDescription(ExifDirectoryBase.TagMeteringMode));
            rich.ExposureProgram ??= CleanTagText(subIfd.GetDescription(ExifDirectoryBase.TagExposureProgram));
            rich.SceneCaptureType ??= CleanTagText(subIfd.GetDescription(ExifDirectoryBase.TagSceneCaptureType));
            rich.ColorSpaceLabel ??= CleanTagText(subIfd.GetDescription(ExifDirectoryBase.TagColorSpace));
            rich.DateTimeDigitized ??= CleanTagText(subIfd.GetString(ExifDirectoryBase.TagDateTimeDigitized));

            if (string.IsNullOrWhiteSpace(rich.CaptureUtcOffset))
            {
                string? tz = subIfd.GetString(ExifDirectoryBase.TagTimeZoneOriginal)
                          ?? subIfd.GetString(ExifDirectoryBase.TagTimeZoneDigitized)
                          ?? subIfd.GetString(ExifDirectoryBase.TagTimeZone);
                if (!string.IsNullOrWhiteSpace(tz))
                    rich.CaptureUtcOffset = tz.Trim();
            }
        }

        // 3. GPS 目錄：精確經緯度、海拔（含海平面下負值）、方位角、速度、衛星 UTC 時間
        var gpsDir = directories.OfType<GpsDirectory>().FirstOrDefault();
        if (gpsDir != null)
        {
            if (gpsDir.TryGetGeoLocation(out GeoLocation geo) &&
                TaiwanReverseGeocoderService.IsValidGpsCoordinate(geo.Latitude, geo.Longitude))
            {
                rich.GpsLatitude = geo.Latitude;
                rich.GpsLongitude = geo.Longitude;
            }

            if (gpsDir.TryGetDouble(GpsDirectory.TagAltitude, out double alt) && double.IsFinite(alt))
            {
                bool belowSea = gpsDir.TryGetInt32(GpsDirectory.TagAltitudeRef, out int altRef) && altRef == 1;
                rich.GpsAltitudeMeters = belowSea ? -Math.Abs(alt) : alt;
            }

            if (gpsDir.TryGetDouble(GpsDirectory.TagImgDirection, out double imgDir) && double.IsFinite(imgDir))
            {
                rich.GpsImgDirectionDegrees = imgDir;
                rich.GpsImgDirectionRef = CleanTagText(gpsDir.GetString(GpsDirectory.TagImgDirectionRef));
            }

            if (gpsDir.TryGetDouble(GpsDirectory.TagSpeed, out double spd) && double.IsFinite(spd) && spd > 0.05)
            {
                string spdRef = (gpsDir.GetString(GpsDirectory.TagSpeedRef) ?? "K").Trim().ToUpperInvariant();
                string unit = spdRef switch
                {
                    "M" => "mph",
                    "N" => "kt",
                    _ => "km/h"
                };
                rich.GpsSpeedText = string.Create(CultureInfo.InvariantCulture, $"{spd:F1} {unit}");
            }

            if (gpsDir.TryGetGpsDate(out DateTime gpsUtc) && gpsUtc.Year >= 1980 && gpsUtc.Year <= DateTime.Now.Year + 2)
            {
                rich.GpsTimestampUtc = gpsUtc;
            }
        }

        // 4. IPTC 內嵌地點欄位（如國家／省州／城市／子地點）
        var iptc = directories.OfType<IptcDirectory>().FirstOrDefault();
        if (iptc != null)
        {
            var locParts = new[]
            {
                CleanTagText(iptc.GetDescription(IptcDirectory.TagCountryOrPrimaryLocationName)),
                CleanTagText(iptc.GetDescription(IptcDirectory.TagProvinceOrState)),
                CleanTagText(iptc.GetDescription(IptcDirectory.TagCity)),
                CleanTagText(iptc.GetDescription(IptcDirectory.TagSubLocation))
            }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (locParts.Count > 0 && string.IsNullOrWhiteSpace(rich.EmbeddedLocationText))
            {
                rich.EmbeddedLocationText = string.Join(" ", locParts);
            }
        }

        // 5. QuickTime 目錄補強（MOV / MP4 / HEIC QuickTime 標頭）
        var qtMeta = directories.OfType<QuickTimeMetadataHeaderDirectory>().FirstOrDefault();
        if (qtMeta != null)
        {
            foreach (var tag in qtMeta.Tags)
            {
                string? val = CleanTagText(tag.Description);
                if (string.IsNullOrWhiteSpace(val)) continue;
                if (tag.Name.Contains("GPS", StringComparison.OrdinalIgnoreCase) ||
                    tag.Name.Contains("Location", StringComparison.OrdinalIgnoreCase))
                {
                    if (!rich.HasGps && TryParseIso6709Location(val, out double qLat, out double qLon, out double? qAlt))
                    {
                        rich.GpsLatitude = qLat;
                        rich.GpsLongitude = qLon;
                        rich.GpsAltitudeMeters ??= qAlt;
                    }
                }
                else if (tag.Name.Equals("Make", StringComparison.OrdinalIgnoreCase))
                    rich.CameraMake ??= val;
                else if (tag.Name.Equals("Model", StringComparison.OrdinalIgnoreCase))
                    rich.CameraModel ??= val;
                else if (tag.Name.Equals("Software", StringComparison.OrdinalIgnoreCase))
                    rich.Software ??= val;
            }
        }

        if (!collectAllExtraTags)
            return;

        // 6. 零遺漏蒐集其餘所有可讀 EXIF / IPTC / XMP / 相機 MakerNote 標籤
        void TryAddExtra(string key, string? rawVal)
        {
            string? cleanVal = CleanTagText(rawVal);
            if (string.IsNullOrWhiteSpace(cleanVal))
                return;
            if (BinaryPlaceholderTagRegex().IsMatch(cleanVal))
                return;
            if (cleanVal.Length > 180)
                cleanVal = cleanVal[..177].TrimEnd() + "…";
            if (seenExtraKeys.Add(key))
            {
                rich.ExtraTags.Add(new KeyValuePair<string, string>(key, cleanVal));
            }
        }

        if (!string.IsNullOrWhiteSpace(rich.Software))
            TryAddExtra("Software", rich.Software);
        if (!string.IsNullOrWhiteSpace(rich.ExposureProgram))
            TryAddExtra("ExposureProgram", rich.ExposureProgram);
        if (!string.IsNullOrWhiteSpace(rich.SceneCaptureType))
            TryAddExtra("SceneCaptureType", rich.SceneCaptureType);
        if (!string.IsNullOrWhiteSpace(rich.ColorSpaceLabel))
            TryAddExtra("ColorSpace", rich.ColorSpaceLabel);

        foreach (MetadataExtractor.Directory dir in directories)
        {
            if (dir is ExifThumbnailDirectory)
                continue;
            if (SkippedDirectories.Contains(dir.Name))
                continue;

            bool isMakerNote = dir.Name.Contains("Makernote", StringComparison.OrdinalIgnoreCase);

            if (dir is XmpDirectory xmpDir)
            {
                try
                {
                    foreach (var kv in xmpDir.GetXmpProperties())
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                            continue;
                        // 過濾冗長的 Lightroom 曲線陣列與歷史追蹤 UUID，保留有意義的描述／鏡頭／評分／地點／標題
                        if (kv.Key.Contains("History", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Contains("ToneCurve", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Contains("Look", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Contains("DocumentID", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Contains("InstanceID", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        TryAddExtra(kv.Key, kv.Value);
                    }
                }
                catch { }
                continue;
            }

            foreach (Tag tag in dir.Tags)
            {
                if (string.IsNullOrWhiteSpace(tag.Name))
                    continue;
                if (tag.Name.StartsWith("Unknown tag", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (PromotedExifTagNames.Contains(tag.Name))
                    continue;
                if (isMakerNote && tag.Name.Contains("Data", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? desc = tag.Description;
                if (string.IsNullOrWhiteSpace(desc))
                    continue;
                // 排除純十六進位雜訊與未解讀大型陣列
                if (desc.StartsWith("[", StringComparison.Ordinal) && desc.EndsWith("values]", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (desc.Length > 100 && desc.Count(c => c == ' ') > 30)
                    continue;

                string keyName = isMakerNote ? $"{dir.Name.Replace(" Makernote", "", StringComparison.OrdinalIgnoreCase)}.{tag.Name}" : tag.Name;
                TryAddExtra(keyName, desc);
            }
        }
    }

    private static void ExtractFromMagickExifProfile(IExifProfile? profile, MediaRichMetadata rich)
    {
        if (profile == null)
            return;

        var seenKeys = new HashSet<string>(rich.ExtraTags.Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);

        // 先試著由 Magick EXIF 補齊 GPS 座標（特別是部分 MetadataExtractor 未能解讀的新式 HEIC/AVIF/JXL/RAW！）
        if (!rich.HasGps)
        {
            var latVals = profile.GetValue(ExifTag.GPSLatitude)?.Value;
            string? latRef = profile.GetValue(ExifTag.GPSLatitudeRef)?.Value;
            var lonVals = profile.GetValue(ExifTag.GPSLongitude)?.Value;
            string? lonRef = profile.GetValue(ExifTag.GPSLongitudeRef)?.Value;

            if (TryDecodeMagickDms(latVals, latRef, isLatitude: true, out double lat) &&
                TryDecodeMagickDms(lonVals, lonRef, isLatitude: false, out double lon) &&
                TaiwanReverseGeocoderService.IsValidGpsCoordinate(lat, lon))
            {
                rich.GpsLatitude = lat;
                rich.GpsLongitude = lon;
            }
        }

        if (!rich.GpsAltitudeMeters.HasValue)
        {
            var altVal = profile.GetValue(ExifTag.GPSAltitude)?.Value;
            if (altVal is MagickRational altRat && altRat.Denominator != 0)
            {
                double altM = (double)altRat.Numerator / altRat.Denominator;
                byte? altRef = profile.GetValue(ExifTag.GPSAltitudeRef)?.Value;
                rich.GpsAltitudeMeters = altRef == 1 ? -Math.Abs(altM) : altM;
            }
        }

        if (!rich.GpsImgDirectionDegrees.HasValue)
        {
            var dirVal = profile.GetValue(ExifTag.GPSImgDirection)?.Value;
            if (dirVal is MagickRational dirRat && dirRat.Denominator != 0)
            {
                rich.GpsImgDirectionDegrees = (double)dirRat.Numerator / dirRat.Denominator;
                rich.GpsImgDirectionRef = CleanTagText(profile.GetValue(ExifTag.GPSImgDirectionRef)?.Value);
            }
        }

        rich.CameraMake ??= CleanTagText(profile.GetValue(ExifTag.Make)?.Value);
        rich.CameraModel ??= CleanTagText(profile.GetValue(ExifTag.Model)?.Value);
        rich.LensMake ??= CleanTagText(profile.GetValue(ExifTag.LensMake)?.Value);
        rich.LensModel ??= CleanTagText(profile.GetValue(ExifTag.LensModel)?.Value);
        rich.Software ??= CleanTagText(profile.GetValue(ExifTag.Software)?.Value);
        if (string.IsNullOrWhiteSpace(rich.CaptureUtcOffset))
        {
            rich.CaptureUtcOffset = CleanTagText(profile.GetValue(ExifTag.OffsetTimeOriginal)?.Value
                                              ?? profile.GetValue(ExifTag.OffsetTime)?.Value);
        }

        if (string.IsNullOrWhiteSpace(rich.FNumber) && profile.GetValue(ExifTag.FNumber)?.Value is MagickRational fn && fn.Denominator != 0)
        {
            double fVal = (double)fn.Numerator / fn.Denominator;
            if (fVal > 0) rich.FNumber = string.Create(CultureInfo.InvariantCulture, $"f/{fVal:0.#}");
        }

        if (string.IsNullOrWhiteSpace(rich.ExposureTime) && profile.GetValue(ExifTag.ExposureTime)?.Value is MagickRational et && et.Denominator != 0)
        {
            double sec = (double)et.Numerator / et.Denominator;
            if (sec > 0)
            {
                rich.ExposureTime = sec < 1.0
                    ? string.Create(CultureInfo.InvariantCulture, $"1/{Math.Max(1, (int)Math.Round(1.0 / sec))}s")
                    : string.Create(CultureInfo.InvariantCulture, $"{sec:0.##}s");
            }
        }

        if (string.IsNullOrWhiteSpace(rich.IsoSpeed))
        {
            ushort[]? isos = profile.GetValue(ExifTag.ISOSpeedRatings)?.Value;
            if (isos != null && isos.Length > 0 && isos[0] > 0)
            {
                rich.IsoSpeed = $"ISO {isos[0]}";
            }
        }

        if (string.IsNullOrWhiteSpace(rich.FocalLength) && profile.GetValue(ExifTag.FocalLength)?.Value is MagickRational fl && fl.Denominator != 0)
        {
            double mm = (double)fl.Numerator / fl.Denominator;
            if (mm > 0) rich.FocalLength = string.Create(CultureInfo.InvariantCulture, $"{mm:0.#}mm");
        }

        if (string.IsNullOrWhiteSpace(rich.FocalLength35mm))
        {
            ushort? fl35 = profile.GetValue(ExifTag.FocalLengthIn35mmFilm)?.Value;
            if (fl35.HasValue && fl35.Value > 0)
                rich.FocalLength35mm = $"{fl35.Value}mm";
        }

        // 補撈其餘可讀 Magick EXIF 標籤
        foreach (IExifValue val in profile.Values)
        {
            string tagName = val.Tag.ToString();
            if (string.IsNullOrWhiteSpace(tagName) ||
                tagName.Contains("MakerNote", StringComparison.OrdinalIgnoreCase) ||
                tagName.Contains("Thumbnail", StringComparison.OrdinalIgnoreCase) ||
                tagName.StartsWith("GPS", StringComparison.OrdinalIgnoreCase) ||
                tagName is "Make" or "Model" or "LensMake" or "LensModel" or "FNumber" or "ExposureTime" or "ISOSpeedRatings" or "FocalLength" or "FocalLengthIn35mmFilm" or "DateTimeOriginal" or "OffsetTimeOriginal")
            {
                continue;
            }

            object? raw = val.GetValue();
            if (raw == null || raw is byte[])
                continue;

            string? str = FormatMagickExifValue(raw);
            if (!string.IsNullOrWhiteSpace(str) && seenKeys.Add(tagName))
            {
                rich.ExtraTags.Add(new KeyValuePair<string, string>(tagName, str));
            }
        }
    }

    private static string? FormatMagickExifValue(object raw)
    {
        switch (raw)
        {
            case string s:
                return CleanTagText(s);
            case MagickRational r when r.Denominator != 0:
                return string.Create(CultureInfo.InvariantCulture, $"{(double)r.Numerator / r.Denominator:0.###}");
            case SignedRational sr when sr.Denominator != 0:
                return string.Create(CultureInfo.InvariantCulture, $"{(double)sr.Numerator / sr.Denominator:0.###}");
            case ushort u:
                return u.ToString(CultureInfo.InvariantCulture);
            case uint ui:
                return ui.ToString(CultureInfo.InvariantCulture);
            case int i:
                return i.ToString(CultureInfo.InvariantCulture);
            case short sh:
                return sh.ToString(CultureInfo.InvariantCulture);
            case double d when double.IsFinite(d):
                return string.Create(CultureInfo.InvariantCulture, $"{d:0.###}");
            case Array arr when arr.Length <= 4:
                var items = new List<string>(arr.Length);
                foreach (object? el in arr)
                {
                    if (el == null) continue;
                    string? f = FormatMagickExifValue(el);
                    if (!string.IsNullOrWhiteSpace(f)) items.Add(f);
                }
                return items.Count > 0 ? string.Join("/", items) : null;
            default:
                return null;
        }
    }

    private static bool TryDecodeMagickDms(MagickRational[]? dms, string? hemiRef, bool isLatitude, out double degrees)
    {
        degrees = 0;
        if (dms == null || dms.Length < 3)
            return false;
        if (dms[0].Denominator == 0 || dms[1].Denominator == 0 || dms[2].Denominator == 0)
            return false;

        double d = (double)dms[0].Numerator / dms[0].Denominator;
        double m = (double)dms[1].Numerator / dms[1].Denominator;
        double s = (double)dms[2].Numerator / dms[2].Denominator;
        double val = d + (m / 60.0) + (s / 3600.0);
        if (!double.IsFinite(val))
            return false;

        string r = (hemiRef ?? string.Empty).Trim().ToUpperInvariant();
        if ((isLatitude && r == "S") || (!isLatitude && r == "W"))
            val = -Math.Abs(val);

        degrees = val;
        return true;
    }

    private static async Task ExtractFullVideoOrAudioMetadataAsync(MediaItem item, MediaRichMetadata rich, CancellationToken ct)
    {
        // 第一道極速路徑：命中掃描階段快取之完整 FFprobe 標籤（0ms、0 子程序啟動！）
        string cacheKey = BuildFfprobeCacheKey(item, rich.FileModifiedTime);
        if (FfprobeFullMetadataCache.TryGetValue(cacheKey, out MediaRichMetadata? cachedRich))
        {
            Interlocked.Increment(ref _ffprobeCacheHitCount);
            CopyRichFieldsInto(cachedRich, rich);
        }
        else
        {
            bool canDirectFfprobe = !item.IsInsideContainer || item.CanUseZeroCopySubfile;
            if (canDirectFfprobe && File.Exists(PortableEnvironment.FfprobePath))
            {
                string targetPath = item.IsInsideContainer
                    ? PortableEnvironment.TryRelocatePortablePath(item.ContainerSourcePath, isDirectory: false)
                    : PortableEnvironment.TryRelocatePortablePath(item.FullPath, isDirectory: false);

                if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(PortableEnvironment.ToExtendedSyntaxPath(targetPath)))
                {
                    var args = new List<string> { "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams" };
                    if (item.CanUseZeroCopySubfile)
                    {
                        long endOffset = item.ContainerEntryOffset + item.ContainerEntryLength;
                        args.AddRange([
                            "-start", item.ContainerEntryOffset.ToString(CultureInfo.InvariantCulture),
                            "-end", endOffset.ToString(CultureInfo.InvariantCulture),
                            "-i", $"subfile:{PortableEnvironment.ToFfmpegFileUrl(targetPath)}"
                        ]);
                    }
                    else
                    {
                        args.AddRange(["-i", PortableEnvironment.ToFfmpegFileUrl(targetPath)]);
                    }

                    try
                    {
                        var res = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, args, ct, timeoutMs: 12000).ConfigureAwait(false);
                        if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
                        {
                            using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
                            var parsed = new MediaRichMetadata();
                            ExtractFromFfprobeJson(doc.RootElement, parsed, collectAllExtraTags: true);
                            CopyRichFieldsInto(parsed, rich);
                            if (FfprobeFullMetadataCache.Count < MaxFfprobeCacheEntries)
                            {
                                FfprobeFullMetadataCache[cacheKey] = parsed;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch { }
                }
            }
        }

        // 若 MP4 / MOV / M4A 仍缺 GPS 或裝置資訊，再以純 C# MetadataExtractor QuickTime 補讀一次
        if (!rich.HasGps && !item.IsInsideContainer)
        {
            string ext = Path.GetExtension(item.FullPath);
            if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using Stream? fs = TryOpenMediaItemReadStream(item);
                    if (fs != null)
                    {
                        var dirs = ImageMetadataReader.ReadMetadata(fs);
                        ExtractFromMetadataDirectories(dirs, rich, collectAllExtraTags: false);
                    }
                }
                catch { }
            }
        }
    }

    private static void ExtractFromFfprobeJson(JsonElement root, MediaRichMetadata rich, bool collectAllExtraTags)
    {
        var seenExtraKeys = new HashSet<string>(rich.ExtraTags.Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);

        void InspectTagsObject(JsonElement tagsEl)
        {
            if (tagsEl.ValueKind != JsonValueKind.Object)
                return;

            foreach (JsonProperty prop in tagsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                    continue;
                string key = prop.Name.Trim();
                string? val = CleanTagText(prop.Value.GetString());
                if (string.IsNullOrWhiteSpace(val))
                    continue;

                // 1. 解析 ISO 6709 GPS 座標（iPhone / Android / DJI / GoPro / Samsung / Pixel）
                if (key.Equals("com.apple.quicktime.location.ISO6709", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("location", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("location-eng", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("xyz", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("©xyz", StringComparison.OrdinalIgnoreCase))
                {
                    if (!rich.HasGps && TryParseIso6709Location(val, out double lat, out double lon, out double? alt))
                    {
                        rich.GpsLatitude = lat;
                        rich.GpsLongitude = lon;
                        rich.GpsAltitudeMeters ??= alt;
                    }
                    continue;
                }

                // 2. 拍攝廠牌、機型與系統軟體
                if (key.Equals("com.apple.quicktime.make", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("com.android.manufacturer", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("make", StringComparison.OrdinalIgnoreCase))
                {
                    rich.CameraMake ??= val;
                    continue;
                }
                if (key.Equals("com.apple.quicktime.model", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("com.android.model", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("model", StringComparison.OrdinalIgnoreCase))
                {
                    rich.CameraModel ??= val;
                    continue;
                }
                if (key.Equals("com.apple.quicktime.software", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("com.android.version", StringComparison.OrdinalIgnoreCase))
                {
                    rich.Software ??= key.Equals("com.android.version", StringComparison.OrdinalIgnoreCase) ? $"Android {val}" : val;
                    continue;
                }
                if (key.Equals("com.apple.quicktime.creationdate", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(rich.CaptureUtcOffset) &&
                    DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset appleDto))
                {
                    rich.CaptureUtcOffset = FormatUtcOffset(appleDto.Offset);
                    continue;
                }

                if (!collectAllExtraTags)
                    continue;

                if (SkippedVideoTags.Contains(key))
                    continue;
                if (val.Length > 180)
                    val = val[..177].TrimEnd() + "…";

                string prettyKey = key
                    .Replace("com.apple.quicktime.", "Apple.", StringComparison.OrdinalIgnoreCase)
                    .Replace("com.android.", "Android.", StringComparison.OrdinalIgnoreCase);

                if (seenExtraKeys.Add(prettyKey))
                {
                    rich.ExtraTags.Add(new KeyValuePair<string, string>(prettyKey, val));
                }
            }
        }

        if (root.TryGetProperty("format", out JsonElement fmt) && fmt.ValueKind == JsonValueKind.Object)
        {
            if (fmt.TryGetProperty("bit_rate", out JsonElement brEl) &&
                brEl.ValueKind == JsonValueKind.String &&
                long.TryParse(brEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long br) &&
                br > 0)
            {
                rich.BitrateBps = br;
            }
            if (fmt.TryGetProperty("format_long_name", out JsonElement flEl) && flEl.ValueKind == JsonValueKind.String)
            {
                rich.FormatLongName = CleanTagText(flEl.GetString());
            }
            if (fmt.TryGetProperty("tags", out JsonElement fTags))
            {
                InspectTagsObject(fTags);
            }
        }

        if (root.TryGetProperty("streams", out JsonElement streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in streamsEl.EnumerateArray())
            {
                if (s.TryGetProperty("tags", out JsonElement sTags))
                {
                    InspectTagsObject(sTags);
                }
            }
        }

        if (collectAllExtraTags && !string.IsNullOrWhiteSpace(rich.Software) && seenExtraKeys.Add("Software"))
        {
            rich.ExtraTags.Insert(0, new KeyValuePair<string, string>("Software", rich.Software));
        }
    }

    /// <summary>
    /// 解析 ISO 6709 座標字串（支援十進位 ±DD.DDDD±DDD.DDDD±ALT/、度分 ±DDMM.MMMM±DDDMM.MMMM/ 與度分秒 ±DDMMSS.SS±DDDMMSS.SS/）
    /// </summary>
    public static bool TryParseIso6709Location(string? iso6709, out double latitude, out double longitude, out double? altitudeMeters)
    {
        latitude = 0;
        longitude = 0;
        altitudeMeters = null;

        if (string.IsNullOrWhiteSpace(iso6709))
            return false;

        Match m = Iso6709Regex().Match(iso6709.Trim());
        if (!m.Success)
            return false;

        if (!TryParseIso6709Component(m.Groups["lat"].Value, isLatitude: true, out double lat) ||
            !TryParseIso6709Component(m.Groups["lon"].Value, isLatitude: false, out double lon))
        {
            return false;
        }

        if (!TaiwanReverseGeocoderService.IsValidGpsCoordinate(lat, lon))
            return false;

        latitude = lat;
        longitude = lon;

        string altStr = m.Groups["alt"].Value;
        if (!string.IsNullOrWhiteSpace(altStr) &&
            double.TryParse(altStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double alt) &&
            double.IsFinite(alt) && alt is >= -500.0 and <= 15000.0)
        {
            altitudeMeters = alt;
        }

        return true;
    }

    private static bool TryParseIso6709Component(string raw, bool isLatitude, out double degrees)
    {
        degrees = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 3)
            return false;

        double sign = raw[0] == '-' ? -1.0 : 1.0;
        string body = raw[1..];
        int dotIdx = body.IndexOf('.');
        string intPart = dotIdx >= 0 ? body[..dotIdx] : body;
        int degDigits = isLatitude ? 2 : 3;

        if (intPart.Length == degDigits)
        {
            if (double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            {
                degrees = sign * val;
                return true;
            }
            return false;
        }
        if (intPart.Length == degDigits + 2)
        {
            // DDMM.MMMM
            if (double.TryParse(body[..degDigits], NumberStyles.Integer, CultureInfo.InvariantCulture, out double d) &&
                double.TryParse(body[degDigits..], NumberStyles.Float, CultureInfo.InvariantCulture, out double m))
            {
                degrees = sign * (d + m / 60.0);
                return true;
            }
            return false;
        }
        if (intPart.Length == degDigits + 4)
        {
            // DDMMSS.SS
            if (double.TryParse(body[..degDigits], NumberStyles.Integer, CultureInfo.InvariantCulture, out double d) &&
                double.TryParse(body.Substring(degDigits, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out double m) &&
                double.TryParse(body[(degDigits + 2)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
            {
                degrees = sign * (d + m / 60.0 + s / 3600.0);
                return true;
            }
            return false;
        }

        return false;
    }

    public static string FormatUtcOffset(TimeSpan offset)
    {
        char sign = offset < TimeSpan.Zero ? '-' : '+';
        TimeSpan abs = offset.Duration();
        return $"{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }

    private static string? CleanTagText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c == '\0') continue;
            if (c is '\r' or '\n' or '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }
        string trimmed = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string? NormalizeExposureTime(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        return clean.Replace(" sec", "s", StringComparison.OrdinalIgnoreCase).Replace(" ", "");
    }

    private static string? NormalizeFNumber(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        return clean.Replace(" ", "");
    }

    private static string? NormalizeIso(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        return clean.StartsWith("ISO", StringComparison.OrdinalIgnoreCase) ? clean : $"ISO {clean}";
    }

    private static string? NormalizeExposureBias(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        if (clean is "0 EV" or "0.0 EV" or "+0 EV" or "+0.0 EV")
            return null;
        return clean;
    }

    private static string? NormalizeFocalLength(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        return clean.Replace(" mm", "mm", StringComparison.OrdinalIgnoreCase);
    }

    private static string? LocalizeWhiteBalance(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        if (clean.Contains("Auto", StringComparison.OrdinalIgnoreCase)) return "自動白平衡";
        if (clean.Contains("Manual", StringComparison.OrdinalIgnoreCase)) return "手動白平衡";
        return clean;
    }

    private static string? LocalizeFlash(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        if (clean.Contains("did not fire", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("No Flash", StringComparison.OrdinalIgnoreCase))
            return "未閃光";
        if (clean.Contains("fired", StringComparison.OrdinalIgnoreCase))
            return "閃光燈開啟";
        return clean;
    }

    private static string? LocalizeMeteringMode(string? desc)
    {
        string? clean = CleanTagText(desc);
        if (clean == null) return null;
        if (clean.Contains("Multi-segment", StringComparison.OrdinalIgnoreCase) || clean.Contains("Pattern", StringComparison.OrdinalIgnoreCase))
            return "多區測光";
        if (clean.Contains("Center", StringComparison.OrdinalIgnoreCase))
            return "中央重點測光";
        if (clean.Contains("Spot", StringComparison.OrdinalIgnoreCase))
            return "點測光";
        if (clean.Contains("Average", StringComparison.OrdinalIgnoreCase))
            return "平均測光";
        return clean;
    }
}
