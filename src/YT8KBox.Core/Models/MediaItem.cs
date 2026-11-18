namespace YT8KBox.Core.Models;

public enum MediaKind
{
    Photo,
    Video
}

public enum SegmentStatus
{
    Pending,
    Processing,
    Completed,
    Failed
}

/// <summary>
/// 資料夾內單一照片或影片項目的完整中繼資料與切片狀態
/// </summary>
public sealed class MediaItem
{
    public int Index { get; set; }
    public string FullPath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// 使用者所選根目錄下的第一層子資料夾名稱（若檔案直接位於根目錄則為空字串）
    /// </summary>
    public string FirstLevelSubfolder { get; set; } = string.Empty;

    public MediaKind Kind { get; set; }
    public DateTime CaptureTime { get; set; }
    public string TimeSource { get; set; } = string.Empty;
    public long SourceFileSizeBytes { get; set; }

    // 原始媒體屬性
    public bool HasVideoStream { get; set; } = true;
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int RotationDegrees { get; set; }
    public double SourceDurationSeconds { get; set; }
    public bool HasAudioStream { get; set; }
    public string SourceVideoCodec { get; set; } = string.Empty;
    public string ColorTransfer { get; set; } = string.Empty;

    // 超長單一影片自動切分子區間支援（預設 null 代表完整檔案）
    public double? ClipStartSeconds { get; set; }
    public double? ClipDurationSeconds { get; set; }

    // 標準化切片快取狀態（支援隨時暫停、關機重開接續）
    public string SegmentFileName { get; set; } = string.Empty;
    public SegmentStatus Status { get; set; } = SegmentStatus.Pending;
    public long EncodedSizeBytes { get; set; }
    public double EncodedDurationSeconds { get; set; }
    public string? ErrorMessage { get; set; }
}
