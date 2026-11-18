namespace YT8KBox.Core.Models;

/// <summary>
/// 超過 YouTube 12 小時或 256 GB 上限時自動分 Part 的單一 Part 成果與 5000 字內時間導航目錄
/// </summary>
public sealed class PartResult
{
    public int PartNumber { get; set; }
    public int TotalParts { get; set; }
    public string VideoOutputPath { get; set; } = string.Empty;
    public string DescriptionOutputPath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public double TotalDurationSeconds { get; set; }
    public int ItemCount { get; set; }
    public int FirstItemIndex { get; set; }
    public int LastItemIndex { get; set; }
    public DateTime EarliestCaptureTime { get; set; }
    public DateTime LatestCaptureTime { get; set; }
    public string YouTubeDescription { get; set; } = string.Empty;
    public int DescriptionCharCount => YouTubeDescription?.Length ?? 0;
    public string DisplayLabel => TotalParts > 1 ? $"Part {PartNumber} / {TotalParts}" : "單卷完整箱 (Part 1)";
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
    public string JobId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = string.Empty;
    public string SourceFolderPath { get; set; } = string.Empty;
    public string OutputFolderPath { get; set; } = string.Empty;
    public string QualityPresetId { get; set; } = QualityPreset.Default.Id;

    /// <summary>
    /// 指定編碼器 ID；空字串或 "auto" 表示自動選取最佳硬體加速編碼器
    /// </summary>
    public string PreferredEncoderId { get; set; } = "auto";

    /// <summary>
    /// 實際鎖定用於本任務切片的編碼器名稱（確保斷點續傳時前後切片編碼器規格 100% 一致）
    /// </summary>
    public string LockedFfmpegEncoder { get; set; } = string.Empty;
    public bool LockedUse10Bit { get; set; } = true;

    /// <summary>
    /// 每張靜態照片在影片箱中的展示秒數（預設 4.0 秒）
    /// </summary>
    public double PhotoDurationSeconds { get; set; } = 4.0;

    /// <summary>
    /// 單一 Part 時長上限（預設 11 小時 58 分 = 43080 秒，嚴格低於 YouTube 12 小時 43200 秒限制）
    /// </summary>
    public double MaxPartDurationSeconds { get; set; } = 43080.0;

    /// <summary>
    /// 單一 Part 容量上限（預設 252 GiB = 270,582,939,648 Bytes，嚴格低於 YouTube 256 GB 限制並預留封裝緩衝）
    /// </summary>
    public long MaxPartSizeBytes { get; set; } = 252L * 1024L * 1024L * 1024L;

    public bool CleanCacheOnComplete { get; set; } = true;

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
