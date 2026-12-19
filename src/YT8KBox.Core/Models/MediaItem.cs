namespace YT8KBox.Core.Models;

public enum MediaKind
{
    Photo,
    Video,
    Audio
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

    /// <summary>
    /// 統一對齊相簿主時區後的 UTC Ticks（確保跨時區旅遊中無時區 EXIF 照片與 UTC 影片排序不發生錯位）
    /// </summary>
    public long SortTimestampUtcTicks { get; set; }

    public string TimeSource { get; set; } = string.Empty;
    public long SourceFileSizeBytes { get; set; }

    // 原始媒體屬性
    public bool HasVideoStream { get; set; } = true;
    public bool IsAnimatedImage { get; set; }
    public bool HasNonSquareSar { get; set; }
    public bool IsInterlaced { get; set; }
    public bool HasDisplayMatrixFlip { get; set; }
    public bool IsDurationKnown { get; set; } = true;
    public double? VideoStreamDurationSeconds { get; set; }
    public double SourceFps { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int RotationDegrees { get; set; }
    public double SourceDurationSeconds { get; set; }
    public bool HasAudioStream { get; set; }
    public int AudioChannels { get; set; }
    public string AudioCodec { get; set; } = string.Empty;
    public int AudioSampleRate { get; set; }
    public string SourceVideoCodec { get; set; } = string.Empty;
    public string SourcePixFmt { get; set; } = string.Empty;
    public string ColorTransfer { get; set; } = string.Empty;
    public string ColorPrimaries { get; set; } = string.Empty;
    public string ColorSpace { get; set; } = string.Empty;
    public string ColorRange { get; set; } = string.Empty;
    public long SourceBitrateBps { get; set; }

    // 精簡典藏中繼資料（JSON 採用 WhenWritingNull 避免 queue_state.json 膨脹；成卷產生 SRT 時另即時補讀完整 EXIF 與台灣地址）
    public string? CaptureUtcOffset { get; set; }
    public double? GpsLatitude { get; set; }
    public double? GpsLongitude { get; set; }
    public double? GpsAltitudeMeters { get; set; }
    public double? GpsImgDirectionDegrees { get; set; }
    public string? ResolvedLocationAddress { get; set; }
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public string? LensModel { get; set; }
    public string? ExposureSummary { get; set; }

    // 光碟映像檔 (.iso / .img / .udf / .bin) 內部媒體零複製讀取位置描述（一般實體檔時 ContainerSourcePath 為空）
    public string ContainerSourcePath { get; set; } = string.Empty;
    public string ContainerInternalPath { get; set; } = string.Empty;
    public long ContainerEntryOffset { get; set; } = -1;
    public long ContainerEntryLength { get; set; }
    public int ContainerSectorStride { get; set; } = 2048;
    public int ContainerSectorDataOffset { get; set; }
    public int ContainerSectorPayloadSize { get; set; } = 2048;

    public bool IsInsideContainer => !string.IsNullOrEmpty(ContainerSourcePath);
    public bool CanUseZeroCopySubfile =>
        IsInsideContainer &&
        ContainerEntryOffset >= 0 &&
        ContainerEntryLength > 0 &&
        ContainerSectorStride == 2048 &&
        ContainerSectorDataOffset == 0 &&
        ContainerSectorPayloadSize == 2048;

    // 超長單一影片自動切分子區間支援（預設 null 代表完整檔案）
    public double? ClipStartSeconds { get; set; }
    public double? ClipDurationSeconds { get; set; }

    // 標準化切片快取狀態（支援隨時暫停、關機重開接續與分 Part 滾動封裝後即時釋放暫存）
    public string SegmentFileName { get; set; } = string.Empty;
    public SegmentStatus Status { get; set; } = SegmentStatus.Pending;
    public long EncodedSizeBytes { get; set; }
    public double EncodedDurationSeconds { get; set; }
    public bool SegmentCleanedAfterPartMerge { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 建立獨立重做單一 Part 用的隔離副本，完全不更動主任務佇列中的原項目完成狀態與清理標記。
    /// </summary>
    public MediaItem CloneForRebuild()
    {
        var copy = (MediaItem)MemberwiseClone();
        copy.Status = SegmentStatus.Pending;
        copy.SegmentCleanedAfterPartMerge = false;
        copy.ErrorMessage = null;
        return copy;
    }
}
