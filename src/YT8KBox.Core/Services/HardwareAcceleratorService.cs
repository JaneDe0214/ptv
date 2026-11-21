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
/// NVIDIA NVENC (High Tier)、AMD AMF (High Tier)、Windows MediaFoundation，若均不支援則自動回退至多核心 CPU 軟體編碼。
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

        // Windows MediaFoundation 跨廠牌通用硬體編碼 (含 Qualcomm Adreno 等，僅 8-bit)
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
            List<string> driverVersions = QueryWmiStrings("SELECT DriverVersion FROM Win32_VideoController", "DriverVersion");
            if (gpuNames.Count == 0)
                gpuNames.Add("Standard Display Adapter");

            long ffmpegTicks = 0;
            long ffmpegLen = 0;
            try
            {
                if (File.Exists(PortableEnvironment.FfmpegPath))
                {
                    var ffInfo = new FileInfo(PortableEnvironment.FfmpegPath);
                    ffmpegTicks = ffInfo.LastWriteTimeUtc.Ticks;
                    ffmpegLen = ffInfo.Length;
                }
            }
            catch { }

            // 指紋納入驅動版本與 FFmpeg 檔案時間戳/大小：升級驅動或更換 FFmpeg 時自動重測硬體能力
            string hwFingerprint =
                $"v4_hightier|{cpuName}|{string.Join(",", gpuNames)}|{string.Join(",", driverVersions)}|{PortableEnvironment.FfmpegPath}:{ffmpegLen}:{ffmpegTicks}";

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

            // 依序探測硬體編碼器，避免 7 路 8K D3D11/QSV 同時搶佔共享視訊記憶體池造成假性失敗！
            var available = new List<HardwareEncoderInfo>(AllCandidates.Length);
            foreach (CandidateDef candidate in AllCandidates)
            {
                ct.ThrowIfCancellationRequested();
                HardwareEncoderInfo? info = await ProbeCandidateAsync(candidate, gpuNames, cpuName, ct).ConfigureAwait(false);
                if (info != null)
                {
                    available.Add(info);
                }
            }

            available = available.OrderByDescending(r => r.PriorityScore).ToList();

            // 萬一極端環境下連測試都失敗，保底塞入 libx265
            if (available.Count == 0)
            {
                available.Add(CreateEmergencyCpuFallback(cpuName, VideoCodecFamily.Hevc));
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
    /// 依據使用者選擇的畫質 Preset（含 .mov 容器限制）、跨電腦續傳編碼家族與位元深度鎖定（requiredCodecFamily / requiredUse10Bit）以及指定偏好，
    /// 選出最適合且真實可用的編碼器；若無可用 GPU 硬體編碼器支援，自動無縫回退至對應編碼家族的 CPU 軟體編碼器。
    /// </summary>
    public HardwareEncoderInfo SelectBestEncoder(
        HardwareSystemSummary summary,
        QualityPreset preset,
        string? preferredEncoderId = null,
        VideoCodecFamily? requiredCodecFamily = null,
        bool? requiredUse10Bit = null)
    {
        bool isMovContainer = preset.ContainerExtension.Equals(".mov", StringComparison.OrdinalIgnoreCase);

        IEnumerable<HardwareEncoderInfo> pool = summary.AvailableEncoders;

        // 關鍵修正：QuickTime .mov 容器不支援封裝 AV1 視訊軌 ([mov] av1 only supported in MP4 and AVIF)，強制排除 AV1！
        if (isMovContainer)
        {
            pool = pool.Where(e => e.CodecFamily != VideoCodecFamily.Av1);
        }

        // 跨電腦斷點續傳保護：若任務已有完成的切片，必須鎖定相同 CodecFamily (HEVC vs AV1) 與相同 10-bit 支援能力，不可混接不同串流格式！
        if (requiredCodecFamily.HasValue && !(isMovContainer && requiredCodecFamily.Value == VideoCodecFamily.Av1))
        {
            pool = pool.Where(e => e.CodecFamily == requiredCodecFamily.Value);
        }

        if (requiredUse10Bit == true)
        {
            pool = pool.Where(e => e.Supports10BitForPreset(preset));
        }

        var familyFilteredList = pool.OrderByDescending(e => e.PriorityScore).ToList();

        IEnumerable<HardwareEncoderInfo> resPool = preset.Is8K
            ? familyFilteredList.Where(e => e.Supports8K)
            : familyFilteredList;

        var candidates = resPool.ToList();
        if (candidates.Count == 0)
        {
            // 自動回退至同編碼家族、支援任意解析度的 CPU 軟體編碼器
            var swFallback = familyFilteredList
                .Where(e => !e.IsHardwareAccelerated)
                .OrderByDescending(e => e.PriorityScore)
                .FirstOrDefault();

            if (swFallback != null)
                return swFallback;

            VideoCodecFamily fallbackFamily = (!isMovContainer && requiredCodecFamily == VideoCodecFamily.Av1)
                ? VideoCodecFamily.Av1
                : VideoCodecFamily.Hevc;
            return CreateEmergencyCpuFallback(summary.CpuName, fallbackFamily);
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

    private static HardwareEncoderInfo CreateEmergencyCpuFallback(string cpuName, VideoCodecFamily family)
    {
        bool isAv1 = family == VideoCodecFamily.Av1;
        return new HardwareEncoderInfo
        {
            Id = isAv1 ? "cpu_libsvtav1" : "cpu_libx265",
            FfmpegEncoderName = isAv1 ? "libsvtav1" : "libx265",
            DisplayName = isAv1 ? $"CPU 軟體編碼保底 (SVT-AV1) [{cpuName}]" : $"CPU 軟體編碼保底 (x265) [{cpuName}]",
            HardwareDeviceName = cpuName,
            Vendor = GpuVendor.CpuSoftware,
            CodecFamily = isAv1 ? VideoCodecFamily.Av1 : VideoCodecFamily.Hevc,
            Supports8K = true,
            Supports10Bit = true,
            Supports8K10Bit = true,
            Supports4K10Bit = true,
            RecommendedParallelWorkers = Environment.ProcessorCount >= 16 ? 2 : 1,
            PriorityScore = 100
        };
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
            var swCheck = await RunMiniEncodeProbeAsync(def, 320, 180, use10Bit: true, ct).ConfigureAwait(false);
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
                Supports8K10Bit = true,
                Supports4K10Bit = true,
                SupportsZeroCopyFilter = false,
                RecommendedParallelWorkers = cpuWorkers,
                PriorityScore = def.BasePriority,
                ProbeElapsedMs = swCheck.ElapsedMs
            };
        }

        // hevc_mf 在 Windows MediaFoundation 下僅支援 8-bit nv12，避免無謂 10-bit 探測
        bool canTry10Bit = def.EncoderName != "hevc_mf";

        bool supports8K = false;
        bool supports8K10Bit = false;
        bool supports4K = false;
        bool supports4K10Bit = false;
        double elapsedMs = 0;

        if (canTry10Bit)
        {
            var probe8k10 = await RunMiniEncodeProbeAsync(def, 7680, 4320, use10Bit: true, ct).ConfigureAwait(false);
            if (probe8k10.Success)
            {
                supports8K = true;
                supports8K10Bit = true;
                supports4K = true;
                supports4K10Bit = true;
                elapsedMs = probe8k10.ElapsedMs;
            }
        }

        if (!supports8K)
        {
            var probe8k8 = await RunMiniEncodeProbeAsync(def, 7680, 4320, use10Bit: false, ct).ConfigureAwait(false);
            if (probe8k8.Success)
            {
                supports8K = true;
                supports4K = true;
                elapsedMs = probe8k8.ElapsedMs;
            }
        }

        // 若 8K 10-bit 未通過（例如僅支援 8K 8-bit 或最高 4K），單獨驗證 4K 10-bit / 8-bit 能力！
        if (!supports4K10Bit && canTry10Bit)
        {
            var probe4k10 = await RunMiniEncodeProbeAsync(def, 3840, 2160, use10Bit: true, ct).ConfigureAwait(false);
            if (probe4k10.Success)
            {
                supports4K = true;
                supports4K10Bit = true;
                if (elapsedMs <= 0) elapsedMs = probe4k10.ElapsedMs;
            }
        }

        if (!supports8K && !supports4K)
        {
            var probe4k8 = await RunMiniEncodeProbeAsync(def, 3840, 2160, use10Bit: false, ct).ConfigureAwait(false);
            if (!probe4k8.Success)
                return null;

            supports4K = true;
            elapsedMs = probe4k8.ElapsedMs;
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

        string capSuffix = supports8K
            ? (supports8K10Bit ? " (支援 8K 10-bit)" : " (支援 8K 8-bit)")
            : (supports4K10Bit ? " (最高 4K 10-bit)" : " (最高 4K 8-bit)");

        return new HardwareEncoderInfo
        {
            Id = def.Id,
            FfmpegEncoderName = def.EncoderName,
            DisplayName = $"{def.Label} [{matchedGpu}]{capSuffix}",
            HardwareDeviceName = matchedGpu,
            Vendor = def.Vendor,
            CodecFamily = def.Family,
            Supports8K = supports8K,
            Supports10Bit = supports8K10Bit || supports4K10Bit,
            Supports8K10Bit = supports8K10Bit,
            Supports4K10Bit = supports4K10Bit,
            SupportsZeroCopyFilter = def.SupportsZeroCopy,
            RecommendedParallelWorkers = def.Parallelism,
            PriorityScore = priority,
            ProbeElapsedMs = elapsedMs
        };
    }

    private static async Task<(bool Success, double ElapsedMs)> RunMiniEncodeProbeAsync(
        CandidateDef def,
        int width,
        int height,
        bool use10Bit,
        CancellationToken ct)
    {
        string pixFmt = use10Bit ? "p010le" : "nv12";
        if (def.Vendor == GpuVendor.CpuSoftware)
            pixFmt = use10Bit ? "yuv420p10le" : "yuv420p";

        // 關鍵：加上 -vf format={pixFmt} 與 -noauto_conversion_filters，防止不支援 10-bit 的編碼器靜默降轉 nv12 產生假陽性！
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-noauto_conversion_filters",
            "-f", "lavfi",
            "-i", $"color=c=black:s={width}x{height}:r=60:d=0.05,format={pixFmt}",
            "-frames:v", "2",
            "-c:v", def.EncoderName
        };

        string probeTargetBr = width >= 7680 ? "240M" : "85M";
        string probeMaxBr = width >= 7680 ? "280M" : "120M";
        string probeBuf = width >= 7680 ? "560M" : "240M";

        if (def.Vendor == GpuVendor.Intel)
        {
            args.AddRange(["-low_power", "1", "-preset", "veryfast", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"]);
            if (def.Family == VideoCodecFamily.Hevc)
            {
                args.AddRange(["-profile:v", use10Bit ? "main10" : "main"]);
                if (width >= 7680)
                {
                    args.AddRange(["-level:v", "62"]);
                }
            }
        }
        else if (def.Vendor == GpuVendor.Nvidia)
        {
            args.AddRange(["-preset", "p2", "-tune", "hq", "-rc", "vbr", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"]);
            if (def.Family == VideoCodecFamily.Hevc)
            {
                // 明確指定 -tier high：突破 HEVC Main Tier 240M/120M/40M 限制！
                args.AddRange(["-tier", "high", "-profile:v", use10Bit ? "main10" : "main"]);
            }
        }
        else if (def.Vendor == GpuVendor.Amd)
        {
            args.AddRange(["-usage", "transcoding", "-rc", "vbr_peak", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bitdepth", use10Bit ? "10" : "8"]);
            if (def.Family == VideoCodecFamily.Hevc)
            {
                // 明確指定 -profile_tier high 與帶限定符的 -profile:v！
                args.AddRange(["-profile_tier", "high", "-profile:v", use10Bit ? "main10" : "main"]);
            }
        }
        else if (def.Vendor == GpuVendor.MicrosoftDirectX && def.EncoderName == "hevc_mf")
        {
            args.AddRange(["-hw_encoding", "1", "-scenario", "archive", "-b:v", probeTargetBr]);
        }
        else if (def.Vendor == GpuVendor.CpuSoftware && def.EncoderName == "libx265")
        {
            args.AddRange(["-preset", "superfast"]);
        }
        else if (def.Vendor == GpuVendor.CpuSoftware && def.EncoderName == "libsvtav1")
        {
            args.AddRange(["-preset", "9"]);
        }

        args.AddRange(["-f", "null", "-"]);

        var sw = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, args, ct, timeoutMs: 10000)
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
