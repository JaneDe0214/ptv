namespace YT8KBox.Core.Models;

/// <summary>
/// 製作選項預設集：開啟應用程式時預設自動選擇第一項（YouTube 支援上限之 8K 60P 最高流量母帶規格），並依序列出次選項。
/// 所有流量上限皆精準對齊 YouTube 官方最高上傳規範與 HEVC/AV1 硬體編碼器 Level 安全緩衝區，兼顧最高畫質與零編碼錯誤。
/// </summary>
public sealed class QualityPreset
{
    public string Id { get; init; } = string.Empty;
    public int Rank { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public int Fps { get; init; }
    public bool Use10Bit { get; init; }

    /// <summary>
    /// 目標視訊流量 (Mbps) — 對齊 YouTube 各解析度最高建議上傳碼率
    /// </summary>
    public int TargetBitrateMbps { get; init; }

    /// <summary>
    /// 最大峰值流量上限 (Mbps) — 保護硬體編碼器 CPB 緩衝區不溢位報錯
    /// </summary>
    public int MaxBitrateMbps { get; init; }

    /// <summary>
    /// VBV 緩衝區大小 (Mbps)
    /// </summary>
    public int BufSizeMbps { get; init; }

    /// <summary>
    /// 軟體 CRF 或備援 CQP 品質參數（數值越小流量越高、畫質越接近無損）
    /// </summary>
    public int VideoQp { get; init; }
    public int PhotoQp { get; init; }

    public string AudioCodec { get; init; } = "aac";
    public string AudioBitrate { get; init; } = "512k";
    public int AudioSampleRate { get; init; } = 48000;
    public string ContainerExtension { get; init; } = ".mp4";

    public bool Is8K => Width >= 7680 || Height >= 4320;

    public static IReadOnlyList<QualityPreset> AllPresets { get; } =
    [
        new QualityPreset
        {
            Id = "8k60_10bit_mp4",
            Rank = 1,
            DisplayName = "【預設最高畫質】8K 60P 極致高流量典藏箱 (240~280Mbps · 10-bit · 512kbps 頂規音訊)",
            Subtitle = "7680×4320 60fps 10-bit (目標 240Mbps / 峰值 280Mbps 母帶級最高流量) + 48kHz 512kbps 立體聲 (.mp4) — 對齊 YouTube 8K60 最高規格上限",
            Width = 7680,
            Height = 4320,
            Fps = 60,
            Use10Bit = true,
            TargetBitrateMbps = 240,
            MaxBitrateMbps = 280,
            BufSizeMbps = 560,
            VideoQp = 14,
            PhotoQp = 12,
            AudioCodec = "aac",
            AudioBitrate = "512k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "8k60_10bit_pcm_mov",
            Rank = 2,
            DisplayName = "【次選 1】8K 60P 無損音訊母帶箱 (240~280Mbps · 10-bit · PCM 24-bit 零壓縮無損音訊)",
            Subtitle = "7680×4320 60fps 10-bit (240~280Mbps 最高流量) + 48kHz 24-bit Linear PCM 無損音訊 (.mov) — 視訊與音訊雙極限封裝",
            Width = 7680,
            Height = 4320,
            Fps = 60,
            Use10Bit = true,
            TargetBitrateMbps = 240,
            MaxBitrateMbps = 280,
            BufSizeMbps = 560,
            VideoQp = 14,
            PhotoQp = 12,
            AudioCodec = "pcm_s24le",
            AudioBitrate = "2304k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mov"
        },
        new QualityPreset
        {
            Id = "8k30_10bit_mp4",
            Rank = 3,
            DisplayName = "【次選 2】8K 30P 相簿高流量省空間箱 (160~200Mbps · 10-bit · 512kbps 頂規音訊)",
            Subtitle = "7680×4320 30fps 10-bit (160~200Mbps 高流量) + 48kHz 512kbps (.mp4) — 適合靜態照片為主之備份，極速且高保真",
            Width = 7680,
            Height = 4320,
            Fps = 30,
            Use10Bit = true,
            TargetBitrateMbps = 160,
            MaxBitrateMbps = 200,
            BufSizeMbps = 400,
            VideoQp = 14,
            PhotoQp = 12,
            AudioCodec = "aac",
            AudioBitrate = "512k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "4k60_10bit_mp4",
            Rank = 4,
            DisplayName = "【次選 3】4K 60P 超高流量極速箱 (85~120Mbps · 10-bit · 512kbps 頂規音訊)",
            Subtitle = "3840×2160 60fps 10-bit (85~120Mbps 頂規流量) + 48kHz 512kbps (.mp4) — 轉檔超高速、相容所有世代顯示卡硬體加速",
            Width = 3840,
            Height = 2160,
            Fps = 60,
            Use10Bit = true,
            TargetBitrateMbps = 85,
            MaxBitrateMbps = 120,
            BufSizeMbps = 240,
            VideoQp = 15,
            PhotoQp = 13,
            AudioCodec = "aac",
            AudioBitrate = "512k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "2k60_8bit_mp4",
            Rank = 5,
            DisplayName = "【次選 4】2K 60P QHD 高流量雲端箱 (40~60Mbps · 8-bit · 384kbps 高音質)",
            Subtitle = "2560×1440 60fps (40~60Mbps 高流量) + 48kHz 384kbps (.mp4) — 兼顧高清晰度與快速上傳頻寬",
            Width = 2560,
            Height = 1440,
            Fps = 60,
            Use10Bit = false,
            TargetBitrateMbps = 40,
            MaxBitrateMbps = 60,
            BufSizeMbps = 120,
            VideoQp = 16,
            PhotoQp = 14,
            AudioCodec = "aac",
            AudioBitrate = "384k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "1080p60_8bit_mp4",
            Rank = 6,
            DisplayName = "【次選 5】1080p 60P Full HD 高清預覽箱 (20~30Mbps · 8-bit · 320kbps)",
            Subtitle = "1920×1080 60fps (20~30Mbps 高清流量) + 48kHz 320kbps (.mp4) — 輕量檔案體積，適合行動網路快速串流",
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Use10Bit = false,
            TargetBitrateMbps = 20,
            MaxBitrateMbps = 30,
            BufSizeMbps = 60,
            VideoQp = 17,
            PhotoQp = 15,
            AudioCodec = "aac",
            AudioBitrate = "320k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        }
    ];

    public static QualityPreset Default => AllPresets[0];

    public static QualityPreset GetByIdOrDefault(string? id) =>
        AllPresets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Default;
}
