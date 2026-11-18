namespace YT8KBox.Core.Models;

/// <summary>
/// 製作選項預設集：開啟應用程式時預設自動選擇第一項（最高畫質音質上限），並依序列出次選項。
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
            DisplayName = "【預設最高畫質】8K 極致保真典藏箱 (4320p60 · 10-bit · 512kbps 頂規音訊)",
            Subtitle = "7680×4320 60fps 10-bit 高色深 + 48kHz 512kbps 頂規立體聲 (.mp4) — YouTube 8K60 上限與全平台最佳相容",
            Width = 7680,
            Height = 4320,
            Fps = 60,
            Use10Bit = true,
            VideoQp = 19,
            PhotoQp = 15,
            AudioCodec = "aac",
            AudioBitrate = "512k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "8k60_10bit_pcm_mov",
            Rank = 2,
            DisplayName = "【次選 1】8K 無損音訊母帶箱 (4320p60 · 10-bit · PCM 24-bit 無損音質)",
            Subtitle = "7680×4320 60fps 10-bit + 48kHz 24-bit Linear PCM 零壓縮無損音訊 (.mov) — 影音雙極限母帶級封裝",
            Width = 7680,
            Height = 4320,
            Fps = 60,
            Use10Bit = true,
            VideoQp = 18,
            PhotoQp = 15,
            AudioCodec = "pcm_s24le",
            AudioBitrate = "2304k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mov"
        },
        new QualityPreset
        {
            Id = "8k30_10bit_mp4",
            Rank = 3,
            DisplayName = "【次選 2】8K 相簿高畫質省空間箱 (4320p30 · 10-bit · 384kbps 高音質)",
            Subtitle = "7680×4320 30fps 10-bit + 48kHz 384kbps (.mp4) — 適合大量靜態照片為主之備份，容量更省、速度更快",
            Width = 7680,
            Height = 4320,
            Fps = 30,
            Use10Bit = true,
            VideoQp = 19,
            PhotoQp = 15,
            AudioCodec = "aac",
            AudioBitrate = "384k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "4k60_10bit_mp4",
            Rank = 4,
            DisplayName = "【次選 3】4K 超高畫質極速箱 (2160p60 · 10-bit · 512kbps 頂規音訊)",
            Subtitle = "3840×2160 60fps 10-bit + 48kHz 512kbps (.mp4) — 轉檔極速、相容所有世代顯示卡硬體加速",
            Width = 3840,
            Height = 2160,
            Fps = 60,
            Use10Bit = true,
            VideoQp = 19,
            PhotoQp = 15,
            AudioCodec = "aac",
            AudioBitrate = "512k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "2k60_8bit_mp4",
            Rank = 5,
            DisplayName = "【次選 4】2K QHD 高畫質雲端箱 (1440p60 · 8-bit · 384kbps 高音質)",
            Subtitle = "2560×1440 60fps + 48kHz 384kbps (.mp4) — 兼顧清晰度與快速上傳頻寬",
            Width = 2560,
            Height = 1440,
            Fps = 60,
            Use10Bit = false,
            VideoQp = 20,
            PhotoQp = 16,
            AudioCodec = "aac",
            AudioBitrate = "384k",
            AudioSampleRate = 48000,
            ContainerExtension = ".mp4"
        },
        new QualityPreset
        {
            Id = "1080p60_8bit_mp4",
            Rank = 6,
            DisplayName = "【次選 5】1080p Full HD 輕量預覽箱 (1080p60 · 8-bit · 320kbps)",
            Subtitle = "1920×1080 60fps + 48kHz 320kbps (.mp4) — 最小檔案體積，適合行動網路快速瀏覽",
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Use10Bit = false,
            VideoQp = 20,
            PhotoQp = 17,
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
