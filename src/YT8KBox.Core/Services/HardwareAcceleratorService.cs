using System.Diagnostics;
using System.Management;
using System.Text.Json;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class HardwareSystemSummary
{
    public string CpuName { get; set; } = string.Empty;
    public int LogicalCoreCount { get; set; } = Environment.ProcessorCount;
    public List<string> GpuNames { get; set; } = [];
    public List<HardwareEncoderInfo> AvailableEncoders { get; set; } = [];
    public DateTime ProbedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// 全廠牌 GPU 晶片硬體加速探測與調度服務：
/// 優先支援 Intel（特別針對 Core Ultra 255H Arc GPU 與 i7-14700K UHD 770 深度最佳化）、
/// NVIDIA NVENC、AMD AMF、Qualcomm/DirectX 12 D3D12VA/MediaFoundation，若均不支援則自動回退至多核心 CPU 軟體編碼。
/// </summary>
public sealed class HardwareAcceleratorService
{
    private HardwareSystemSummary? _cachedSummary;
    private readonly SemaphoreSlim _probeLock = new(1, 1);

    private sealed record CandidateDef(
        string Id,
        string EncoderName,
        string Label,
        GpuVendor Vendor,
        VideoCodecFamily Family,
        int BasePriority,
        int Parallelism,
        bool SupportsZeroCopy);

    private static readonly CandidateDef[] AllCandidates =
    [
        // Intel Quick Sync Video (優先鎖定 14700K UHD 770 與 255H Arc GPU 最佳 8K 硬體加速)
        new("intel_hevc_qsv", "hevc_qsv", "Intel QSV HEVC 硬體加速 (VDENC 雙媒體引擎)", GpuVendor.Intel, VideoCodecFamily.Hevc, 1000, 2, true),
        new("intel_av1_qsv",  "av1_qsv",  "Intel QSV AV1 硬體加速 (Arc / Core Ultra 專屬)", GpuVendor.Intel, VideoCodecFamily.Av1,  992,  2, true),

        // NVIDIA NVENC
        new("nvidia_hevc_nvenc", "hevc_nvenc", "NVIDIA NVENC HEVC 硬體加速", GpuVendor.Nvidia, VideoCodecFamily.Hevc, 985, 2, true),
        new("nvidia_av1_nvenc",  "av1_nvenc",  "NVIDIA NVENC AV1 硬體加速",  GpuVendor.Nvidia, VideoCodecFamily.Av1,  980, 2, true),

        // AMD AMF
        new("amd_hevc_amf", "hevc_amf", "AMD AMF HEVC 硬體加速", GpuVendor.Amd, VideoCodecFamily.Hevc, 970, 2, false),
        new("amd_av1_amf",  "av1_amf",  "AMD AMF AV1 硬體加速",  GpuVendor.Amd, VideoCodecFamily.Av1,  965, 2, false),

        // Windows DirectX 12 / MediaFoundation 跨廠牌通用硬體編碼 (含 Qualcomm Adreno 等)
        new("ms_hevc_mf", "hevc_mf", "Windows MediaFoundation HEVC 硬體加速", GpuVendor.MicrosoftDirectX, VideoCodecFamily.Hevc, 880, 1, false),

        // CPU 多核心軟體編碼保底 (保證任何電腦皆可運作)
        new("cpu_libx265",   "libx265",   "CPU 多核心 HEVC (x265) 軟體編碼保底",    GpuVendor.CpuSoftware, VideoCodecFamily.Hevc, 250, 1, false),
        new("cpu_libsvtav1", "libsvtav1", "CPU 多核心 AV1 (SVT-AV1) 軟體編碼保底", GpuVendor.CpuSoftware, VideoCodecFamily.Av1,  220, 1, false)
    ];

    public async Task<HardwareSystemSummary> GetCapabilitiesAsync(bool forceReprobe = false, CancellationToken ct = default)
    {
        await _probeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceReprobe && _cachedSummary != null)
                return _cachedSummary;

            string cpuName = QueryWmiFirstString("SELECT Name FROM Win32_Processor", "Name") ?? "Windows x64 Processor";
            List<string> gpuNames = QueryWmiStrings("SELECT Name FROM Win32_VideoController", "Name");
            if (gpuNames.Count == 0)
                gpuNames.Add("Standard Display Adapter");

            string hwFingerprint = $"v2_hq240m|{cpuName}|{string.Join(",", gpuNames)}|{PortableEnvironment.FfmpegPath}";

            if (!forceReprobe && File.Exists(PortableEnvironment.HardwareCacheFilePath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(PortableEnvironment.HardwareCacheFilePath, ct).ConfigureAwait(false);
                    var persisted = JsonSerializer.Deserialize<PersistedProbeCache>(json);
                    if (persisted != null &&
                        persisted.Fingerprint == hwFingerprint &&
                        persisted.Summary.AvailableEncoders.Count > 0)
                    {
                        _cachedSummary = persisted.Summary;
                        return _cachedSummary;
                    }
                }
                catch
                {
                    // 快取損毀時自動重新實測
                }
            }

            var probeTasks = AllCandidates.Select(c => ProbeCandidateAsync(c, gpuNames, cpuName, ct)).ToArray();
            HardwareEncoderInfo?[] results = await Task.WhenAll(probeTasks).ConfigureAwait(false);

            var available = results
                .Where(r => r != null)
                .Select(r => r!)
                .OrderByDescending(r => r.PriorityScore)
                .ToList();

            // 萬一極端環境下連測試都失敗，保底塞入 libx265
            if (available.Count == 0)
            {
                available.Add(new HardwareEncoderInfo
                {
                    Id = "cpu_libx265",
                    FfmpegEncoderName = "libx265",
                    DisplayName = $"CPU 軟體編碼保底 ({cpuName})",
                    HardwareDeviceName = cpuName,
                    Vendor = GpuVendor.CpuSoftware,
                    CodecFamily = VideoCodecFamily.Hevc,
                    Supports8K = true,
                    Supports10Bit = true,
                    RecommendedParallelWorkers = 1,
                    PriorityScore = 100
                });
            }

            _cachedSummary = new HardwareSystemSummary
            {
                CpuName = cpuName,
                LogicalCoreCount = Environment.ProcessorCount,
                GpuNames = gpuNames,
                AvailableEncoders = available,
                ProbedAt = DateTime.Now
            };

            try
            {
                string cacheJson = JsonSerializer.Serialize(new PersistedProbeCache
                {
                    Fingerprint = hwFingerprint,
                    Summary = _cachedSummary
                }, new JsonSerializerOptions { WriteIndented = true });
                PortableEnvironment.AtomicWriteAllText(PortableEnvironment.HardwareCacheFilePath, cacheJson);
            }
            catch
            {
                // 快取寫入失敗不影響功能
            }

            return _cachedSummary;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    /// <summary>
    /// 依據使用者選擇的畫質 Preset（如 8K 10-bit 或 4K）以及指定偏好，選出最適合且真實可用的編碼器；
    /// 若無可用 GPU 硬體編碼器支援該解析度，自動無縫回退至 CPU 軟體編碼器。
    /// </summary>
    public HardwareEncoderInfo SelectBestEncoder(
        HardwareSystemSummary summary,
        QualityPreset preset,
        string? preferredEncoderId = null)
    {
        IEnumerable<HardwareEncoderInfo> pool = summary.AvailableEncoders;

        if (preset.Is8K)
        {
            pool = pool.Where(e => e.Supports8K);
        }

        var candidates = pool.OrderByDescending(e => e.PriorityScore).ToList();
        if (candidates.Count == 0)
        {
            // 自動回退至支援任意解析度的 CPU 軟體編碼器
            var swFallback = summary.AvailableEncoders
                .Where(e => !e.IsHardwareAccelerated)
                .OrderByDescending(e => e.PriorityScore)
                .FirstOrDefault();

            return swFallback ?? summary.AvailableEncoders.FirstOrDefault() ?? new HardwareEncoderInfo
            {
                Id = "cpu_libx265",
                FfmpegEncoderName = "libx265",
                DisplayName = "CPU 軟體編碼保底 (x265)",
                HardwareDeviceName = summary.CpuName,
                Vendor = GpuVendor.CpuSoftware,
                CodecFamily = VideoCodecFamily.Hevc,
                Supports8K = true,
                Supports10Bit = true,
                RecommendedParallelWorkers = 1,
                PriorityScore = 100
            };
        }

        if (!string.IsNullOrWhiteSpace(preferredEncoderId) &&
            !preferredEncoderId.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var matched = candidates.FirstOrDefault(e =>
                e.Id.Equals(preferredEncoderId, StringComparison.OrdinalIgnoreCase) ||
                e.FfmpegEncoderName.Equals(preferredEncoderId, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
                return matched;
        }

        return candidates[0];
    }

    private static async Task<HardwareEncoderInfo?> ProbeCandidateAsync(
        CandidateDef def,
        List<string> gpuNames,
        string cpuName,
        CancellationToken ct)
    {
        if (!File.Exists(PortableEnvironment.FfmpegPath))
            return null;

        // CPU 軟體編碼器只需極小畫面確認 FFmpeg 內建該編碼器；16 執行緒以上多核心 CPU 自動開啟 2 路並行切片加速！
        if (def.Vendor == GpuVendor.CpuSoftware)
        {
            var swCheck = await RunMiniEncodeProbeAsync(def.EncoderName, 320, 180, use10Bit: true, def.Vendor, ct)
                .ConfigureAwait(false);
            if (!swCheck.Success)
                return null;

            int cpuWorkers = Environment.ProcessorCount >= 16 ? 2 : 1;
            return new HardwareEncoderInfo
            {
                Id = def.Id,
                FfmpegEncoderName = def.EncoderName,
                DisplayName = $"{def.Label} [{cpuName}]",
                HardwareDeviceName = cpuName,
                Vendor = def.Vendor,
                CodecFamily = def.Family,
                Supports8K = true,
                Supports10Bit = true,
                SupportsZeroCopyFilter = false,
                RecommendedParallelWorkers = cpuWorkers,
                PriorityScore = def.BasePriority,
                ProbeElapsedMs = swCheck.ElapsedMs
            };
        }

        // 真實硬體測試：先測 8K 10-bit -> 再測 8K 8-bit -> 再測 4K 10-bit/8-bit
        var probe8k10 = await RunMiniEncodeProbeAsync(def.EncoderName, 7680, 4320, use10Bit: true, def.Vendor, ct)
            .ConfigureAwait(false);
        bool supports8K = probe8k10.Success;
        bool supports10Bit = probe8k10.Success;
        double elapsedMs = probe8k10.ElapsedMs;

        if (!supports8K)
        {
            var probe8k8 = await RunMiniEncodeProbeAsync(def.EncoderName, 7680, 4320, use10Bit: false, def.Vendor, ct)
                .ConfigureAwait(false);
            if (probe8k8.Success)
            {
                supports8K = true;
                supports10Bit = false;
                elapsedMs = probe8k8.ElapsedMs;
            }
        }

        if (!supports8K)
        {
            var probe4k10 = await RunMiniEncodeProbeAsync(def.EncoderName, 3840, 2160, use10Bit: true, def.Vendor, ct)
                .ConfigureAwait(false);
            if (probe4k10.Success)
            {
                supports10Bit = true;
                elapsedMs = probe4k10.ElapsedMs;
            }
            else
            {
                var probe4k8 = await RunMiniEncodeProbeAsync(def.EncoderName, 3840, 2160, use10Bit: false, def.Vendor, ct)
                    .ConfigureAwait(false);
                if (!probe4k8.Success)
                    return null;

                supports10Bit = false;
                elapsedMs = probe4k8.ElapsedMs;
            }
        }

        string matchedGpu = MatchGpuDeviceName(def.Vendor, gpuNames);

        // 針對使用者優先指定的兩大平台：Intel Core Ultra 255H 與 i7-14700K 給予智慧優先權微調
        int priority = def.BasePriority;
        if (def.Vendor == GpuVendor.Intel &&
            (cpuName.Contains("255H", StringComparison.OrdinalIgnoreCase) ||
             cpuName.Contains("14700K", StringComparison.OrdinalIgnoreCase) ||
             matchedGpu.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
             matchedGpu.Contains("UHD Graphics 770", StringComparison.OrdinalIgnoreCase)))
        {
            priority += 25;
        }

        return new HardwareEncoderInfo
        {
            Id = def.Id,
            FfmpegEncoderName = def.EncoderName,
            DisplayName = $"{def.Label} [{matchedGpu}]" + (supports8K ? " (支援 8K)" : " (最高 4K)"),
            HardwareDeviceName = matchedGpu,
            Vendor = def.Vendor,
            CodecFamily = def.Family,
            Supports8K = supports8K,
            Supports10Bit = supports10Bit,
            SupportsZeroCopyFilter = def.SupportsZeroCopy,
            RecommendedParallelWorkers = def.Parallelism,
            PriorityScore = priority,
            ProbeElapsedMs = elapsedMs
        };
    }

    private static async Task<(bool Success, double ElapsedMs)> RunMiniEncodeProbeAsync(
        string encoderName,
        int width,
        int height,
        bool use10Bit,
        GpuVendor vendor,
        CancellationToken ct)
    {
        string pixFmt = use10Bit ? "p010le" : "nv12";
        if (vendor == GpuVendor.CpuSoftware)
            pixFmt = use10Bit ? "yuv420p10le" : "yuv420p";

        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-f", "lavfi",
            "-i", $"color=c=black:s={width}x{height}:r=60:d=0.05",
            "-frames:v", "2",
            "-pix_fmt", pixFmt,
            "-c:v", encoderName
        };

        string probeTargetBr = width >= 7680 ? "240M" : "85M";
        string probeMaxBr = width >= 7680 ? "280M" : "120M";
        string probeBuf = width >= 7680 ? "560M" : "240M";

        if (vendor == GpuVendor.Intel)
        {
            // 直接以實際 8K60 240M/280M 最高流量參數探測硬體支援度，保證正式轉碼零錯誤
            args.AddRange(["-low_power", "1", "-preset", "veryfast", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"]);
        }
        else if (vendor == GpuVendor.Nvidia)
        {
            args.AddRange(["-preset", "p2", "-tune", "hq", "-rc", "vbr", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"]);
        }
        else if (vendor == GpuVendor.Amd)
        {
            args.AddRange(["-usage", "transcoding", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf]);
        }
        else if (vendor == GpuVendor.MicrosoftDirectX && encoderName == "hevc_mf")
        {
            args.AddRange(["-hw_encoding", "1", "-b:v", probeTargetBr]);
        }
        else if (vendor == GpuVendor.CpuSoftware && encoderName == "libx265")
        {
            args.AddRange(["-preset", "superfast"]);
        }
        else if (vendor == GpuVendor.CpuSoftware && encoderName == "libsvtav1")
        {
            args.AddRange(["-preset", "9"]);
        }

        args.AddRange(["-f", "null", "-"]);

        var sw = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, args, ct, timeoutMs: 8000)
            .ConfigureAwait(false);
        sw.Stop();
        return (result.ExitCode == 0, sw.Elapsed.TotalMilliseconds);
    }

    private static string MatchGpuDeviceName(GpuVendor vendor, List<string> gpuNames)
    {
        string keyword = vendor switch
        {
            GpuVendor.Intel => "Intel",
            GpuVendor.Nvidia => "NVIDIA",
            GpuVendor.Amd => "AMD",
            GpuVendor.Qualcomm => "Qualcomm",
            _ => ""
        };

        if (!string.IsNullOrEmpty(keyword))
        {
            string? match = gpuNames.FirstOrDefault(g => g.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return match;
            if (vendor == GpuVendor.Amd)
            {
                match = gpuNames.FirstOrDefault(g => g.Contains("Radeon", StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return match;
            }
        }

        return gpuNames.FirstOrDefault() ?? "GPU Hardware";
    }

    private static string? QueryWmiFirstString(string query, string propertyName) =>
        QueryWmiStrings(query, propertyName).FirstOrDefault();

    private static List<string> QueryWmiStrings(string query, string propertyName)
    {
        var list = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            foreach (ManagementBaseObject obj in searcher.Get())
            {
                string? val = obj[propertyName]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val) && !list.Contains(val, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(val);
                }
            }
        }
        catch
        {
            // WMI 服務異常時安全忽略
        }

        return list;
    }

    private sealed class PersistedProbeCache
    {
        public string Fingerprint { get; set; } = string.Empty;
        public HardwareSystemSummary Summary { get; set; } = new();
    }
}
