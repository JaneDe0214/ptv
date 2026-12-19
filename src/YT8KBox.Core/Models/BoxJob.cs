namespace YT8KBox.Core.Models;

public enum YouTubeUploadStatus
{
    NotUploaded,
    Queued,
    Uploading,
    Paused,
    Completed,
    Failed
}

/// <summary>
/// 超過 YouTube 12 小時或 256 GB 上限時自動分 Part 的單一 Part 成果、5000 字內時間導航目錄、SRT 字幕備註與完整時間軸清單
/// </summary>
public sealed class PartResult
{
    public int PartNumber { get; set; }
    public int TotalParts { get; set; }
    public string VideoOutputPath { get; set; } = string.Empty;
    public string DescriptionOutputPath { get; set; } = string.Empty;
    public string SrtSubtitlePath { get; set; } = string.Empty;
    public string FullTimelineTxtPath { get; set; } = string.Empty;
    public string FullTimelineCsvPath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public double TotalDurationSeconds { get; set; }
    public int ItemCount { get; set; }
    public int FirstItemIndex { get; set; }
    public int LastItemIndex { get; set; }

    /// <summary>
    /// 本卷區間 [FirstItemIndex..LastItemIndex] 內因來源損毀而被略過（未併入本卷）的失敗項目索引；
    /// 無略過時為 null（不佔用 JSON 空間），確保後續重試與最終清單核對 100% 精確不漏也不重覆！
    /// </summary>
    public List<int>? SkippedItemIndices { get; set; }

    public bool ContainsItemIndex(int index) =>
        index >= FirstItemIndex &&
        index <= LastItemIndex &&
        (SkippedItemIndices == null || !SkippedItemIndices.Contains(index));

    public DateTime EarliestCaptureTime { get; set; }
    public DateTime LatestCaptureTime { get; set; }
    public string YouTubeDescription { get; set; } = string.Empty;
    public int DescriptionCharCount => YouTubeDescription?.Length ?? 0;

    // 彈性空間調度狀態：一旦某卷 Part 無損封裝驗證完成，即永久標記為已交付；
    // 使用者將該卷上傳雲端並刪除本機影片檔釋放硬碟空間後，點擊「繼續」將直接接續下一卷，絕不重轉已刪除的 Part！
    public bool IsFinalizedAndDelivered { get; set; }
    public bool LocalVideoDeletedByUser { get; set; }
    public DateTime? LocalVideoDeletedAt { get; set; }

    // YouTube Data API v3 極速斷點續傳狀態（持久化於 queue_state.json，支援跨開機斷點續傳）
    public YouTubeUploadStatus YouTubeUploadStatus { get; set; } = YouTubeUploadStatus.NotUploaded;
    public string YouTubeUploadSessionUri { get; set; } = string.Empty;
    public long YouTubeUploadedBytes { get; set; }
    public string YouTubeVideoId { get; set; } = string.Empty;
    public string YouTubeVideoUrl { get; set; } = string.Empty;
    public string YouTubePrivacyStatus { get; set; } = "private";
    public bool YouTubeCaptionUploaded { get; set; }
    public string? YouTubeUploadError { get; set; }
    public DateTime? YouTubeUploadedAt { get; set; }

    public string DisplayLabel
    {
        get
        {
            string baseLabel = TotalParts > 1 ? $"Part {PartNumber} / {TotalParts}" : "單卷完整箱 (Part 1)";
            return LocalVideoDeletedByUser ? $"{baseLabel} [已釋放本機檔]" : baseLabel;
        }
    }

    public string UploadStatusDisplay => YouTubeUploadStatus switch
    {
        YouTubeUploadStatus.Queued => "排隊等待上傳",
        YouTubeUploadStatus.Uploading when FileSizeBytes > 0 => $"上傳中 ({Math.Clamp(YouTubeUploadedBytes * 100.0 / FileSizeBytes, 0, 100):F1}%)",
        YouTubeUploadStatus.Uploading => "上傳中...",
        YouTubeUploadStatus.Paused when FileSizeBytes > 0 => $"已暫停 ({Math.Clamp(YouTubeUploadedBytes * 100.0 / FileSizeBytes, 0, 100):F1}% 可續傳)",
        YouTubeUploadStatus.Paused => "已暫停 (可續傳)",
        YouTubeUploadStatus.Completed => YouTubeCaptionUploaded ? "已上傳 (含 CC 字幕)" : "已上傳",
        YouTubeUploadStatus.Failed => "上傳失敗 (可續傳重試)",
        _ => "尚未上傳"
    };
}

public enum JobStatus
{
    Pending,
    Scanning,
    Processing,
    Paused,
    Merging,
    Completed,
    Failed
}

/// <summary>
/// 多工作佇列中的單一箱子製作任務（可完整持久化至 JSON 支援跨開機斷點續傳）
/// </summary>
public sealed class BoxJob
{
    /// <summary>
    /// YouTube 官方十進位 256 GB 硬性檔案大小上限 (256,000,000,000 Bytes ≈ 238.418 GiB)
    /// </summary>
    public const long YouTubeHardLimitBytes = 256_000_000_000L;

    /// <summary>
    /// 系統強制保護的單 Part 安全容量上限 (254 GB 十進位 = 254,000,000,000 Bytes)
    /// </summary>
    public const long SafeHardMaxPartBytes = 254_000_000_000L;

    /// <summary>
    /// 預設單 Part 目標容量上限 (250 GB 十進位 = 250,000,000,000 Bytes ≈ 232.83 GiB)
    /// </summary>
    public const long DefaultMaxPartBytes = 250_000_000_000L;

    /// <summary>
    /// YouTube 官方 12 小時硬性時長上限 (43,200 秒)
    /// </summary>
    public const double YouTubeHardLimitSeconds = 43200.0;

    /// <summary>
    /// 系統強制保護的單 Part 安全時長上限 (11 小時 55 分 = 42,900 秒)
    /// </summary>
    public const double SafeHardMaxPartSeconds = 42900.0;

    /// <summary>
    /// 預設單 Part 目標時長上限 (11.9 小時 = 11 小時 54 分 = 42,840 秒)
    /// </summary>
    public const double DefaultMaxPartSeconds = 42840.0;

    public string JobId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = string.Empty;
    public string SourceFolderPath { get; set; } = string.Empty;
    public string OutputFolderPath { get; set; } = string.Empty;
    public string WorkCacheDirectoryPath { get; set; } = string.Empty;
    public uint? SourceVolumeSerialNumber { get; set; }
    public uint? OutputVolumeSerialNumber { get; set; }
    public string QualityPresetId { get; set; } = QualityPreset.Default.Id;

    /// <summary>
    /// 指定編碼器 ID；空字串或 "auto" 表示自動選取最佳硬體加速編碼器
    /// </summary>
    public string PreferredEncoderId { get; set; } = "auto";

    /// <summary>
    /// 實際鎖定用於本任務切片的編碼器名稱與編碼家族（確保跨機或斷點續傳時前後切片串流規格 100% 相容）
    /// </summary>
    public string LockedFfmpegEncoder { get; set; } = string.Empty;
    public VideoCodecFamily? LockedCodecFamily { get; set; }
    public bool LockedUse10Bit { get; set; } = true;

    /// <summary>
    /// 分 Part 滾動合併時鎖定的防撞檔名後綴，確保跨 Part 與斷點續傳後所有 Part 檔名前綴完全一致
    /// </summary>
    public string? LockedOutputCollisionTag { get; set; }

    /// <summary>
    /// 每張靜態照片在影片箱中的展示秒數（預設 4.0 秒）
    /// </summary>
    public double PhotoDurationSeconds { get; set; } = 4.0;

    /// <summary>
    /// 單一 Part 時長上限（預設 11.9 小時 = 42,840 秒，嚴格低於 YouTube 12 小時 43,200 秒限制）
    /// </summary>
    public double MaxPartDurationSeconds { get; set; } = DefaultMaxPartSeconds;

    /// <summary>
    /// 單一 Part 容量上限（預設十進位 250 GB = 250,000,000,000 Bytes，嚴格低於 YouTube 十進位 256 GB 上限）
    /// </summary>
    public long MaxPartSizeBytes { get; set; } = DefaultMaxPartBytes;

    public bool CleanCacheOnComplete { get; set; } = true;

    /// <summary>
    /// 彈性空間調度模式：每完成封裝 1 個 Part 並刪除其暫存切片後即刻自動暫停，
    /// 方便使用者先將該 Part 上傳雲端並刪除本機檔案釋放硬碟空間，再點擊「繼續」製作下一卷！
    /// </summary>
    public bool PauseAfterEachPart { get; set; }

    /// <summary>
    /// 極致大記憶體零中繼寫入模式（預設開啟，僅於 32GB+ 大記憶體主機啟用 RamSegmentStore 時生效）：
    /// 照片、影片與錄音全程轉碼常駐 RAM，當記憶體暫存池達安全水位（例如 128GB 主機約 71 GiB）即直接由 RAM 單趟無損封裝落地為最終 Part，
    /// 達成 1.0× 寫入零 SSD 中繼檔損耗；關閉時仍使用大記憶體緩衝，滿載則順序落盤以湊滿單卷 250 GB 上限。
    /// </summary>
    public bool DirectMergeWhenRamFull { get; set; } = true;

    /// <summary>
    /// 指定單獨重做某一卷已交付／已刪除 Part 的編號（例如 Part 42 上傳 YouTube 處理失敗時，只重做該卷而不影響其餘所有分卷）；
    /// 一般主流程為 null。
    /// </summary>
    public int? RebuildingPartNumber { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Pending;
    public string StatusDetail { get; set; } = "等待排程中";
    public int TotalItems { get; set; }
    public int CompletedItems { get; set; }
    public int FailedItems { get; set; }
    public double ProgressPercent => TotalItems > 0 ? Math.Clamp(CompletedItems * 100.0 / TotalItems, 0, 100) : 0;

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? LastError { get; set; }

    public List<MediaItem> Items { get; set; } = [];
    public List<PartResult> Parts { get; set; } = [];
}
