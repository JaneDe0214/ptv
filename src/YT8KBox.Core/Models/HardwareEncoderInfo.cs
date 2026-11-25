namespace YT8KBox.Core.Models;

public enum GpuVendor
{
    Intel,
    Nvidia,
    Amd,
    Qualcomm,
    MicrosoftDirectX,
    CpuSoftware
}

public enum VideoCodecFamily
{
    Hevc,
    Av1,
    H264
}

/// <summary>
/// 經實機動態探測確認可用的硬體/軟體編碼器能力描述
/// </summary>
public sealed class HardwareEncoderInfo
{
    public string Id { get; init; } = string.Empty;
    public string FfmpegEncoderName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string HardwareDeviceName { get; init; } = string.Empty;
    public GpuVendor Vendor { get; init; }
    public VideoCodecFamily CodecFamily { get; init; }
    public bool IsHardwareAccelerated => Vendor != GpuVendor.CpuSoftware;
    public bool Supports8K { get; init; }
    public bool Supports10Bit { get; init; }
    public bool Supports8K10Bit { get; init; }
    public bool Supports4K10Bit { get; init; }
    public bool SupportsZeroCopyFilter { get; init; }
    public int? PreferredAdapterIndex { get; init; }
    public bool UseLowPower { get; init; } = true;
    public bool SupportsHighTier { get; init; } = true;
    public bool SupportsEnhancedQuality { get; init; } = true;
    public long DedicatedVramBytes { get; init; }
    public int RecommendedParallelWorkers { get; init; } = 1;
    public int PriorityScore { get; init; }
    public double ProbeElapsedMs { get; init; }

    public bool Supports10BitForPreset(QualityPreset preset)
    {
        if (preset.Is8K)
        {
            return Supports8K10Bit || (Supports8K && Supports10Bit && !Supports4K10Bit);
        }

        return Supports4K10Bit || Supports10Bit;
    }
}
