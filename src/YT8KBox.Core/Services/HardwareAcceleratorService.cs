using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text.Json;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class HardwareSystemSummary
{
    public string CpuName { get; set; } = string.Empty;
    public int LogicalCoreCount { get; set; } = Environment.ProcessorCount;
    public long TotalMemoryBytes { get; set; }
    public int? PrimaryHardwareAdapterIndex { get; set; }
    public List<string> GpuNames { get; set; } = [];
    public List<HardwareEncoderInfo> AvailableEncoders { get; set; } = [];
    public DateTime ProbedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// 全廠牌 GPU 晶片硬體加速探測與調度服務：
/// 1. 優先透過原生 DXGI 1.1 與系統登錄檔於 1~3ms 內探測 CPU、多張 GPU 真實 Adapter Index、64-bit VRAM 與驅動版本（免除 WMI 卡頓與失效風險）。
/// 2. 支援多 GPU 精準綁定（Intel 255H Arc / 14700K UHD 770 與 NVIDIA/AMD 獨顯共存、自動略過虛擬顯示介面卡）。
/// 3. Intel QSV 優先探測 VDENC (-low_power 1)，舊代 Intel (6~10 代) 自動回退 VME (-low_power 0)；
///    NVIDIA 支援 HEVC High Tier 與 AV1 8K High Tier (-tier 1)；AMD 支援 AMF 高速與舊卡回退；
///    Windows 11 內建跨廠牌 10-bit DirectX 12 (hevc_d3d12va) 與 MediaFoundation (hevc_mf) 通用備援；無 GPU 時自動 CPU 多核心保底。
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

        // DirectX 12 跨廠牌 10-bit 通用硬體編碼（Windows 11 Intel / NVIDIA / AMD / Qualcomm Adreno）
        new("ms_hevc_d3d12va", "hevc_d3d12va", "DirectX 12 HEVC 10-bit 通用硬體加速", GpuVendor.MicrosoftDirectX, VideoCodecFamily.Hevc, 920, 2, false),

        // Windows MediaFoundation 跨廠牌通用硬體編碼 (含舊版驅動與 ARM64，僅 8-bit)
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

            long totalMemBytes = DxgiGpuInspector.GetTotalPhysicalMemoryBytes();
            string cpuName = DxgiGpuInspector.ReadCpuNameFast();
            List<DxgiGpuAdapterInfo> allDxgiAdapters = DxgiGpuInspector.EnumerateHardwareAdapters();
            List<DxgiGpuAdapterInfo> hwAdapters = allDxgiAdapters.Where(a => !a.IsSoftware).ToList();
            List<string> driverVersions = DxgiGpuInspector.ReadDisplayDriverVersionsFast();

            List<string> gpuNames;
            if (hwAdapters.Count > 0)
            {
                gpuNames = hwAdapters.Select(a => a.Description).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            else
            {
                // 僅在 DXGI 未能列舉時回退單次 WMI 備援
                gpuNames = QueryWmiStrings("SELECT Name FROM Win32_VideoController", "Name")
                    .Where(n => !n.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (driverVersions.Count == 0)
                {
                    driverVersions = QueryWmiStrings("SELECT DriverVersion FROM Win32_VideoController", "DriverVersion");
                }
            }

            if (gpuNames.Count == 0)
                gpuNames.Add("Standard Display Adapter");

            int? primaryHwAdapterIndex = hwAdapters.Count > 0 ? hwAdapters[0].AdapterIndex : null;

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

            string adapterTopology = string.Join(",", hwAdapters.Select(a => $"{a.AdapterIndex}:{a.VendorId:X4}:{a.DeviceId:X4}:{a.DedicatedVideoMemoryBytes}"));
            // 指紋納入硬體拓撲、驅動版本、記憶體量與 FFmpeg 檔案時間戳/大小：任何變動皆自動重測
            string hwFingerprint =
                $"v6_maxfidelity|{cpuName}|{totalMemBytes}|{adapterTopology}|{string.Join(",", gpuNames)}|{string.Join(",", driverVersions)}|{PortableEnvironment.FfmpegPath}:{ffmpegLen}:{ffmpegTicks}";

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

            bool hasDxgiVendorInfo = hwAdapters.Count > 0;
            bool hasIntelGpu = !hasDxgiVendorInfo || hwAdapters.Any(a => a.Vendor == GpuVendor.Intel);
            bool hasNvidiaGpu = !hasDxgiVendorInfo || hwAdapters.Any(a => a.Vendor == GpuVendor.Nvidia);
            bool hasAmdGpu = !hasDxgiVendorInfo || hwAdapters.Any(a => a.Vendor == GpuVendor.Amd);

            // 依序探測實際存在廠牌的硬體編碼器，避免無效跨廠牌探測與多路 8K 同時搶佔共享視訊記憶體池！
            var available = new List<HardwareEncoderInfo>(AllCandidates.Length);
            foreach (CandidateDef candidate in AllCandidates)
            {
                ct.ThrowIfCancellationRequested();

                if (candidate.Vendor == GpuVendor.Intel && !hasIntelGpu) continue;
                if (candidate.Vendor == GpuVendor.Nvidia && !hasNvidiaGpu) continue;
                if (candidate.Vendor == GpuVendor.Amd && !hasAmdGpu) continue;

                DxgiGpuAdapterInfo? matchedAdapter = FindBestAdapterForVendor(candidate.Vendor, hwAdapters);
                HardwareEncoderInfo? info = await ProbeCandidateAsync(
                    candidate, matchedAdapter, gpuNames, cpuName, totalMemBytes, ct).ConfigureAwait(false);
                if (info != null)
                {
                    available.Add(info);
                }
            }

            available = available.OrderByDescending(r => r.PriorityScore).ToList();

            // 萬一極端環境下連測試都失敗，保底塞入 libx265
            if (available.Count == 0)
            {
                available.Add(CreateEmergencyCpuFallback(cpuName, VideoCodecFamily.Hevc, totalMemBytes));
            }

            _cachedSummary = new HardwareSystemSummary
            {
                CpuName = cpuName,
                LogicalCoreCount = Environment.ProcessorCount,
                TotalMemoryBytes = totalMemBytes,
                PrimaryHardwareAdapterIndex = primaryHwAdapterIndex,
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
            var swFallback = familyFilteredList
                .Where(e => !e.IsHardwareAccelerated)
                .OrderByDescending(e => e.PriorityScore)
                .FirstOrDefault();

            if (swFallback != null)
                return swFallback;

            VideoCodecFamily fallbackFamily = (!isMovContainer && requiredCodecFamily == VideoCodecFamily.Av1)
                ? VideoCodecFamily.Av1
                : VideoCodecFamily.Hevc;
            return CreateEmergencyCpuFallback(summary.CpuName, fallbackFamily, summary.TotalMemoryBytes > 0 ? summary.TotalMemoryBytes : DxgiGpuInspector.GetTotalPhysicalMemoryBytes());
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

    private static HardwareEncoderInfo CreateEmergencyCpuFallback(string cpuName, VideoCodecFamily family, long totalMemBytes)
    {
        bool isAv1 = family == VideoCodecFamily.Av1;
        bool enoughRamFor2 = totalMemBytes >= 14L * 1024L * 1024L * 1024L;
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
            RecommendedParallelWorkers = (Environment.ProcessorCount >= 16 && enoughRamFor2) ? 2 : 1,
            PriorityScore = 100
        };
    }

    private static DxgiGpuAdapterInfo? FindBestAdapterForVendor(GpuVendor vendor, List<DxgiGpuAdapterInfo> hwAdapters)
    {
        if (hwAdapters.Count == 0)
            return null;

        if (vendor == GpuVendor.MicrosoftDirectX)
        {
            return hwAdapters.OrderByDescending(a => a.DedicatedVideoMemoryBytes).FirstOrDefault();
        }

        return hwAdapters
            .Where(a => a.Vendor == vendor)
            .OrderByDescending(a => a.DedicatedVideoMemoryBytes)
            .FirstOrDefault();
    }

    private static async Task<HardwareEncoderInfo?> ProbeCandidateAsync(
        CandidateDef def,
        DxgiGpuAdapterInfo? adapter,
        List<string> gpuNames,
        string cpuName,
        long totalMemBytes,
        CancellationToken ct)
    {
        if (!File.Exists(PortableEnvironment.FfmpegPath))
            return null;

        // CPU 軟體編碼器只需極小畫面確認 FFmpeg 內建該編碼器；16 執行緒且 >= 14GB RAM 以上自動開啟 2 路並行切片加速！
        if (def.Vendor == GpuVendor.CpuSoftware)
        {
            var swCheck = await RunMiniEncodeProbeAsync(def, 320, 180, use10Bit: true, adapterIndex: null, useLowPower: true, useHighTier: true, useEnhancedQuality: true, ct).ConfigureAwait(false);
            if (!swCheck.Success)
                return null;

            bool enoughRamFor2 = totalMemBytes >= 14L * 1024L * 1024L * 1024L;
            int cpuWorkers = (Environment.ProcessorCount >= 16 && enoughRamFor2) ? 2 : 1;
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
                SupportsEnhancedQuality = true,
                RecommendedParallelWorkers = cpuWorkers,
                PriorityScore = def.BasePriority,
                ProbeElapsedMs = swCheck.ElapsedMs
            };
        }

        // hevc_mf 在 Windows MediaFoundation 下僅支援 8-bit nv12，避免無謂 10-bit 探測
        bool canTry10Bit = def.EncoderName != "hevc_mf";
        int? adapterIndex = adapter?.AdapterIndex;
        bool useLowPower = true;
        bool supportsHighTier = true;
        bool supportsEnhancedQuality = true;

        bool supports8K = false;
        bool supports8K10Bit = false;
        bool supports4K = false;
        bool supports4K10Bit = false;
        double elapsedMs = 0;

        async Task RunResolutionSweepAsync(bool tryLowPower, bool tryHighTier, bool tryEnhancedQuality)
        {
            if (canTry10Bit)
            {
                var probe8k10 = await RunMiniEncodeProbeAsync(def, 7680, 4320, use10Bit: true, adapterIndex, tryLowPower, tryHighTier, tryEnhancedQuality, ct).ConfigureAwait(false);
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
                var probe8k8 = await RunMiniEncodeProbeAsync(def, 7680, 4320, use10Bit: false, adapterIndex, tryLowPower, tryHighTier, tryEnhancedQuality, ct).ConfigureAwait(false);
                if (probe8k8.Success)
                {
                    supports8K = true;
                    supports4K = true;
                    elapsedMs = probe8k8.ElapsedMs;
                }
            }

            if (!supports4K10Bit && canTry10Bit)
            {
                var probe4k10 = await RunMiniEncodeProbeAsync(def, 3840, 2160, use10Bit: true, adapterIndex, tryLowPower, tryHighTier, tryEnhancedQuality, ct).ConfigureAwait(false);
                if (probe4k10.Success)
                {
                    supports4K = true;
                    supports4K10Bit = true;
                    if (elapsedMs <= 0) elapsedMs = probe4k10.ElapsedMs;
                }
            }

            if (!supports8K && !supports4K)
            {
                var probe4k8 = await RunMiniEncodeProbeAsync(def, 3840, 2160, use10Bit: false, adapterIndex, tryLowPower, tryHighTier, tryEnhancedQuality, ct).ConfigureAwait(false);
                if (probe4k8.Success)
                {
                    supports4K = true;
                    elapsedMs = probe4k8.ElapsedMs;
                }
            }
        }

        // 第一輪：最高效能與最高保真預設（Intel medium+archive+mbbrc+extbrc、NVIDIA p4+spatial-aq、AMD balanced+vbaq）
        await RunResolutionSweepAsync(tryLowPower: true, tryHighTier: true, tryEnhancedQuality: true).ConfigureAwait(false);

        // 若較舊驅動不支援進階自適應量化/extbrc，自動退回標準高速相容參數重測，確保跨電腦 100% 不掉硬體加速！
        if (!supports8K && !supports4K && def.Vendor is GpuVendor.Intel or GpuVendor.Nvidia or GpuVendor.Amd)
        {
            await RunResolutionSweepAsync(tryLowPower: true, tryHighTier: true, tryEnhancedQuality: false).ConfigureAwait(false);
            if (supports8K || supports4K)
            {
                supportsEnhancedQuality = false;
            }
        }

        // 舊世代 Intel（如 6~10 代 Core UHD 620/630）可能未啟用 VDENC HuC，自動回退 VME (-low_power 0) 仍享硬體加速！
        if (!supports8K && !supports4K && def.Vendor == GpuVendor.Intel)
        {
            await RunResolutionSweepAsync(tryLowPower: false, tryHighTier: true, tryEnhancedQuality: false).ConfigureAwait(false);
            if (supports8K || supports4K)
            {
                useLowPower = false;
                supportsEnhancedQuality = false;
            }
        }

        // 舊世代 AMD（Polaris/Vega 等 VCN 1.0）若不支援 HEVC High Tier，自動回退 Main Tier 探測 4K！
        if (!supports8K && !supports4K && def.Vendor == GpuVendor.Amd && def.Family == VideoCodecFamily.Hevc)
        {
            await RunResolutionSweepAsync(tryLowPower: true, tryHighTier: false, tryEnhancedQuality: false).ConfigureAwait(false);
            if (supports8K || supports4K)
            {
                supportsHighTier = false;
                supportsEnhancedQuality = false;
            }
        }

        if (!supports8K && !supports4K)
            return null;

        string matchedGpu = adapter?.Description ?? MatchGpuDeviceName(def.Vendor, gpuNames);
        long dedicatedVram = adapter?.DedicatedVideoMemoryBytes ?? 0;

        // 依據實際物理記憶體與獨顯 VRAM 動態核定最佳安全並行數（杜絕 8GB 筆電或 4GB 顯卡 8K 雙路 OOM！）
        int recommendedWorkers = def.Parallelism;
        if (totalMemBytes < 10L * 1024L * 1024L * 1024L)
        {
            recommendedWorkers = 1;
        }
        else if (def.Vendor is GpuVendor.Nvidia or GpuVendor.Amd &&
                 dedicatedVram > 0 &&
                 dedicatedVram < 6L * 1024L * 1024L * 1024L)
        {
            recommendedWorkers = 1;
        }
        else if (def.Vendor == GpuVendor.Intel && !useLowPower)
        {
            recommendedWorkers = 1;
        }

        // 針對 Intel Core Ultra 255H、i7-14700K、Arc 與現代雙引擎硬體給予智慧優先權微調
        int priority = def.BasePriority;
        if (def.Vendor == GpuVendor.Intel)
        {
            if (useLowPower &&
                (cpuName.Contains("255H", StringComparison.OrdinalIgnoreCase) ||
                 cpuName.Contains("14700K", StringComparison.OrdinalIgnoreCase) ||
                 matchedGpu.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
                 matchedGpu.Contains("UHD Graphics 770", StringComparison.OrdinalIgnoreCase)))
            {
                priority += 25;
            }
            else if (!useLowPower)
            {
                // VME 舊代模式稍微低於獨立新世代顯卡，但仍遠高於 CPU 軟編
                priority -= 40;
            }
        }
        else if (def.Vendor == GpuVendor.Nvidia && dedicatedVram >= 8L * 1024L * 1024L * 1024L && supports8K10Bit)
        {
            // 高階 8GB+ VRAM NVIDIA 獨顯（RTX 30/40/50）若與普通內顯並存，略微提高優先權（仍低於 14700K/255H 專屬雙引擎加成）
            priority += 10;
        }

        string modeTag = (def.Vendor == GpuVendor.Intel && !useLowPower) ? " [VME相容]" : string.Empty;
        string capSuffix = supports8K
            ? (supports8K10Bit ? " (支援 8K 10-bit)" : " (支援 8K 8-bit)")
            : (supports4K10Bit ? " (最高 4K 10-bit)" : " (最高 4K 8-bit)");

        return new HardwareEncoderInfo
        {
            Id = def.Id,
            FfmpegEncoderName = def.EncoderName,
            DisplayName = $"{def.Label}{modeTag} [{matchedGpu}]{capSuffix}",
            HardwareDeviceName = matchedGpu,
            Vendor = def.Vendor,
            CodecFamily = def.Family,
            Supports8K = supports8K,
            Supports10Bit = supports8K10Bit || supports4K10Bit,
            Supports8K10Bit = supports8K10Bit,
            Supports4K10Bit = supports4K10Bit,
            SupportsZeroCopyFilter = def.SupportsZeroCopy && useLowPower,
            PreferredAdapterIndex = adapterIndex,
            UseLowPower = useLowPower,
            SupportsHighTier = supportsHighTier,
            SupportsEnhancedQuality = supportsEnhancedQuality,
            DedicatedVramBytes = dedicatedVram,
            RecommendedParallelWorkers = recommendedWorkers,
            PriorityScore = priority,
            ProbeElapsedMs = elapsedMs
        };
    }

    private static async Task<(bool Success, double ElapsedMs)> RunMiniEncodeProbeAsync(
        CandidateDef def,
        int width,
        int height,
        bool use10Bit,
        int? adapterIndex,
        bool useLowPower,
        bool useHighTier,
        bool useEnhancedQuality,
        CancellationToken ct)
    {
        string pixFmt = use10Bit ? "p010le" : "nv12";
        if (def.Vendor == GpuVendor.CpuSoftware)
            pixFmt = use10Bit ? "yuv420p10le" : "yuv420p";

        bool isD3d12 = def.EncoderName == "hevc_d3d12va";
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error"
        };

        if (!isD3d12)
        {
            // 關鍵：加上 -noauto_conversion_filters，防止不支援 10-bit 的編碼器靜默降轉 nv12 產生假陽性！
            args.Add("-noauto_conversion_filters");
        }

        // 多 GPU 精準綁定：當目標 Intel 顯示卡不在 Adapter 0（例如桌機獨顯為主螢幕）或啟用 D3D12VA 時顯式初始化對應裝置！
        if (def.Vendor == GpuVendor.Intel && adapterIndex.HasValue && adapterIndex.Value > 0)
        {
            string idxStr = adapterIndex.Value.ToString(CultureInfo.InvariantCulture);
            args.AddRange(["-init_hw_device", $"d3d11va=d3d:{idxStr}", "-init_hw_device", "qsv=hw@d3d", "-filter_hw_device", "hw"]);
        }
        else if (isD3d12)
        {
            string d12Dev = adapterIndex.HasValue
                ? $"d3d12va=d3d12:{adapterIndex.Value.ToString(CultureInfo.InvariantCulture)}"
                : "d3d12va=d3d12";
            args.AddRange(["-init_hw_device", d12Dev, "-filter_hw_device", "d3d12"]);
        }

        if (isD3d12)
        {
            args.AddRange([
                "-f", "lavfi",
                "-i", $"color=c=black:s={width}x{height}:r=60:d=0.05",
                "-vf", $"format={pixFmt},setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,hwupload",
                "-frames:v", "2",
                "-c:v", def.EncoderName
            ]);
        }
        else
        {
            args.AddRange([
                "-f", "lavfi",
                "-i", $"color=c=black:s={width}x{height}:r=60:d=0.05,format={pixFmt}",
                "-frames:v", "2",
                "-c:v", def.EncoderName
            ]);
        }

        string probeTargetBr = width >= 7680 ? "240M" : "85M";
        string probeMaxBr = width >= 7680 ? "280M" : "120M";
        string probeBuf = width >= 7680 ? "560M" : "240M";

        if (def.Vendor == GpuVendor.Intel)
        {
            args.AddRange([
                "-low_power", useLowPower ? "1" : "0",
                "-preset", useEnhancedQuality ? "medium" : "veryfast",
                "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"
            ]);
            if (useEnhancedQuality)
            {
                args.AddRange(["-extbrc", "1"]);
                if (def.Family == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-mbbrc", "1", "-scenario", "archive"]);
                }
            }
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
            args.AddRange([
                "-preset", useEnhancedQuality ? "p4" : "p2",
                "-tune", "hq", "-rc", "vbr",
                "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-refs", "1"
            ]);
            if (useEnhancedQuality)
            {
                args.AddRange(["-spatial-aq", "1", "-aq-strength", "8"]);
            }
            if (def.Family == VideoCodecFamily.Hevc)
            {
                args.AddRange(["-tier", "high", "-profile:v", use10Bit ? "main10" : "main"]);
                if (width >= 7680)
                {
                    args.AddRange(["-level:v", "6.2"]);
                }
            }
            else if (def.Family == VideoCodecFamily.Av1 && width >= 7680)
            {
                // 關鍵修正：AV1 Main Tier (0) 最高僅支援 160Mbps；8K 240~280Mbps 必須指定 High Tier (1)！
                args.AddRange(["-tier", "1"]);
            }
        }
        else if (def.Vendor == GpuVendor.Amd)
        {
            args.AddRange([
                "-usage", "transcoding",
                "-quality", useEnhancedQuality ? "balanced" : "speed",
                "-rc", "vbr_peak",
                "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf,
                "-bitdepth", use10Bit ? "10" : "8"
            ]);
            if (useEnhancedQuality && def.Family == VideoCodecFamily.Hevc)
            {
                args.AddRange(["-vbaq", "1"]);
            }
            if (def.Family == VideoCodecFamily.Hevc)
            {
                args.AddRange(["-profile_tier", useHighTier ? "high" : "main", "-profile:v", use10Bit ? "main10" : "main"]);
                if (width >= 7680)
                {
                    args.AddRange(["-level:v", "6.2"]);
                }
            }
        }
        else if (isD3d12)
        {
            args.AddRange(["-rc_mode", "VBR", "-b:v", probeTargetBr, "-maxrate", probeMaxBr, "-bufsize", probeBuf, "-bf", "0", "-profile:v", use10Bit ? "main10" : "main", "-tier", "high"]);
            if (width >= 7680)
            {
                args.AddRange(["-level:v", "6.2"]);
            }
        }
        else if (def.Vendor == GpuVendor.MicrosoftDirectX && def.EncoderName == "hevc_mf")
        {
            args.AddRange(["-hw_encoding", "1", "-scenario", "archive", "-b:v", probeTargetBr]);
        }
        else if (def.Vendor == GpuVendor.CpuSoftware && def.EncoderName == "libx265")
        {
            args.AddRange(["-preset", "superfast", "-x265-params", "log-level=error"]);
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
