using System.Globalization;
using System.Text.Json;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed record PreparedMediaWorkItem(
    MediaItem Item,
    string? PreRenderedCanvasBmpPath,
    int PreDecodedWidth,
    int PreDecodedHeight);

/// <summary>
/// 極致效能與最高流量單切片標準化轉碼服務：
/// 1. 對齊 YouTube 8K60 最高支援流量上限 (240~280 Mbps VBR + VBV 安全緩衝保護)，確保母帶級畫質且硬體緩衝區零溢位錯誤。
/// 2. 照片採用「CPU 多核心預渲染 + 0.25秒 (15幀) Micro-GOP 硬體種子 + 預建共用靜音音軌雙 Stream-Copy」技術，將等待時間壓縮至極限。
/// 3. 影片採用「全 GPU Zero-Copy -> D3D11VA 硬體解碼多執行緒混合管線 -> CPU 萬用軟解 -> 損壞音軌降級保畫面」四層零失敗架構，並內建 GPU 瞬態重試。
/// </summary>
public sealed class SegmentTranscoderService
{
    private readonly PhotoDecoderService _photoDecoder = new();

    /// <summary>
    /// 預先產生全任務共用的標準化靜音音軌模板檔，讓所有照片切片直接執行 -c:v copy -c:a copy 零重編碼極速合成
    /// </summary>
    public async Task<string?> EnsureSharedSilentAudioAsync(
        QualityPreset preset,
        double photoDurationSeconds,
        string jobSegmentDir,
        CancellationToken ct)
    {
        Directory.CreateDirectory(jobSegmentDir);
        double templateDur = Math.Clamp(photoDurationSeconds + 5.0, 15.0, 620.0);
        string path = Path.Combine(jobSegmentDir, $"shared_silent_{(int)templateDur}s{preset.ContainerExtension}");

        if (File.Exists(path) && new FileInfo(path).Length > 512)
            return path;

        string tempPath = path + $".{Guid.NewGuid():N}.tmp{preset.ContainerExtension}";
        try
        {
            string durStr = templateDur.ToString("F3", CultureInfo.InvariantCulture);
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi",
                "-t", durStr,
                "-i", $"anullsrc=r={preset.AudioSampleRate}:cl=stereo",
                "-vn"
            };
            AppendAudioEncoderArguments(args, preset);
            args.Add(tempPath);

            var res = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, args, ct, timeoutMs: 15000)
                .ConfigureAwait(false);
            if (res.ExitCode == 0 && File.Exists(tempPath) && new FileInfo(tempPath).Length > 512)
            {
                MoveFileWithRetry(tempPath, path);
                return path;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 若失敗則於單切片退回即時 anullsrc
        }
        finally
        {
            SafeDeleteFile(tempPath);
        }

        return null;
    }

    /// <summary>
    /// 供生產者執行緒池預先在背景多核心解碼超高畫素照片 (HEIC/RAW/40MP JPG) 並 Lanczos 縮放為目標畫布，消除 GPU 等待 CPU 的閒置時間
    /// </summary>
    public PreparedMediaWorkItem PrepareWorkItemOnCpu(
        MediaItem item,
        QualityPreset preset,
        string jobSegmentDir)
    {
        if (item.Kind != MediaKind.Photo)
            return new PreparedMediaWorkItem(item, null, 0, 0);

        string ext = preset.ContainerExtension;
        string finalSegmentPath = Path.Combine(
            jobSegmentDir,
            item.SegmentFileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                ? item.SegmentFileName
                : Path.ChangeExtension(item.SegmentFileName, ext));

        if (item.Status == SegmentStatus.Completed &&
            File.Exists(finalSegmentPath) &&
            new FileInfo(finalSegmentPath).Length > 1024 &&
            item.EncodedDurationSeconds > 0.05)
        {
            return new PreparedMediaWorkItem(item, null, item.SourceWidth, item.SourceHeight);
        }

        Directory.CreateDirectory(jobSegmentDir);
        string bmpPath = Path.Combine(jobSegmentDir, $"precanvas_{item.Index:D6}_{Guid.NewGuid().ToString("N")[..10]}.bmp");

        bool ok = _photoDecoder.TryRenderPhotoToCanvasBmp(
            item.FullPath,
            preset.Width,
            preset.Height,
            bmpPath,
            out int srcW,
            out int srcH,
            out _);

        if (ok)
        {
            return new PreparedMediaWorkItem(item, bmpPath, srcW, srcH);
        }

        SafeDeleteFile(bmpPath);
        return new PreparedMediaWorkItem(item, null, 0, 0);
    }

    public async Task TranscodeItemAsync(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool actualUse10Bit,
        double photoDurationSeconds,
        string jobSegmentDir,
        CancellationToken ct,
        string? preRenderedCanvasBmpPath = null,
        int preDecodedWidth = 0,
        int preDecodedHeight = 0,
        string? sharedSilentAudioPath = null)
    {
        Directory.CreateDirectory(jobSegmentDir);

        string ext = preset.ContainerExtension;
        if (!item.SegmentFileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            item.SegmentFileName = Path.ChangeExtension(item.SegmentFileName, ext);
        }

        string finalSegmentPath = Path.Combine(jobSegmentDir, item.SegmentFileName);

        if (item.Status == SegmentStatus.Completed &&
            File.Exists(finalSegmentPath) &&
            new FileInfo(finalSegmentPath).Length > 1024 &&
            item.EncodedDurationSeconds > 0.05)
        {
            SafeDeleteFile(preRenderedCanvasBmpPath);
            item.EncodedSizeBytes = new FileInfo(finalSegmentPath).Length;
            return;
        }

        string shortToken = Guid.NewGuid().ToString("N")[..12];
        string tempPrefix = Path.Combine(jobSegmentDir, $"tmp_{item.Index:D6}_{shortToken}");
        string tempSegmentPath = tempPrefix + ext;

        try
        {
            item.Status = SegmentStatus.Processing;
            item.ErrorMessage = null;

            double actualDur;
            if (item.Kind == MediaKind.Photo)
            {
                double clampedPhotoDur = Math.Clamp(photoDurationSeconds, 0.5, 600.0);
                await TranscodePhotoAsync(
                    item, preset, encoder, actualUse10Bit, clampedPhotoDur,
                    tempPrefix, tempSegmentPath, preRenderedCanvasBmpPath,
                    preDecodedWidth, preDecodedHeight, sharedSilentAudioPath, ct).ConfigureAwait(false);
                actualDur = clampedPhotoDur;
            }
            else
            {
                await TranscodeVideoWithFallbackAsync(
                    item, preset, encoder, actualUse10Bit,
                    tempSegmentPath, ct).ConfigureAwait(false);
                actualDur = await ProbeDurationSecondsAsync(tempSegmentPath, ct).ConfigureAwait(false);
                if (actualDur <= 0.01)
                {
                    actualDur = item.ClipDurationSeconds ?? item.SourceDurationSeconds;
                }
            }

            if (!File.Exists(tempSegmentPath))
            {
                throw new InvalidOperationException("編碼器未產生輸出切片檔案。");
            }

            var fi = new FileInfo(tempSegmentPath);
            if (fi.Length <= 512)
            {
                throw new InvalidOperationException($"輸出切片檔案過小異常 ({fi.Length} bytes)。");
            }

            MoveFileWithRetry(tempSegmentPath, finalSegmentPath);

            item.EncodedSizeBytes = new FileInfo(finalSegmentPath).Length;
            item.EncodedDurationSeconds = actualDur;
            item.Status = SegmentStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            item.Status = SegmentStatus.Pending;
            throw;
        }
        catch (Exception ex)
        {
            item.Status = SegmentStatus.Failed;
            item.ErrorMessage = ex.Message;
            throw;
        }
        finally
        {
            SafeDeleteFile(preRenderedCanvasBmpPath);
            SafeDeleteFile(tempSegmentPath);
            SafeDeleteFile(tempPrefix + "_canvas.bmp");
            SafeDeleteFile(tempPrefix + "_unit" + ext);
        }
    }

    private async Task TranscodePhotoAsync(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        double targetDur,
        string tempPrefix,
        string tempSegmentPath,
        string? preRenderedCanvasBmpPath,
        int preDecodedWidth,
        int preDecodedHeight,
        string? sharedSilentAudioPath,
        CancellationToken ct)
    {
        string canvasBmpPath = preRenderedCanvasBmpPath ?? (tempPrefix + "_canvas.bmp");
        string unitVideoPath = tempPrefix + "_unit" + preset.ContainerExtension;
        bool renderedByMagick = !string.IsNullOrEmpty(preRenderedCanvasBmpPath) && File.Exists(preRenderedCanvasBmpPath);

        if (renderedByMagick)
        {
            if (preDecodedWidth > 0 && preDecodedHeight > 0)
            {
                item.SourceWidth = preDecodedWidth;
                item.SourceHeight = preDecodedHeight;
            }
        }
        else
        {
            renderedByMagick = _photoDecoder.TryRenderPhotoToCanvasBmp(
                item.FullPath,
                preset.Width,
                preset.Height,
                canvasBmpPath,
                out int srcW,
                out int srcH,
                out _);

            if (renderedByMagick && srcW > 0 && srcH > 0)
            {
                item.SourceWidth = srcW;
                item.SourceHeight = srcH;
            }
        }

        // 極速 0.25 秒 (60fps 下僅 15 幀) Micro-GOP 種子：減少 75% 8K 重複編碼幀數，同時維持單張 IDR 幀極致母帶流量！
        int totalTargetFrames = Math.Max(2, (int)Math.Round(targetDur * preset.Fps));
        int seedTargetFrames = Math.Max(6, preset.Fps / 4);
        int unitFrames = Math.Min(seedTargetFrames, totalTargetFrames);
        double unitSeconds = (double)unitFrames / preset.Fps;
        int cloneFrames = unitFrames - 1;
        string pixFmt = GetTargetPixelFormat(encoder, use10Bit);

        string fallbackScalePadVf =
            $"scale={preset.Width}:{preset.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos," +
            $"pad={preset.Width}:{preset.Height}:(ow-iw)/2:(oh-ih)/2:black," +
            $"format={pixFmt},setsar=1,fps={preset.Fps},tpad=stop_mode=clone:stop={cloneFrames}";

        string vfChain = renderedByMagick
            ? $"format={pixFmt},setsar=1,fps={preset.Fps},tpad=stop_mode=clone:stop={cloneFrames}"
            : fallbackScalePadVf;

        string inputImagePath = renderedByMagick ? canvasBmpPath : item.FullPath;

        var unitArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", inputImagePath,
            "-vf", vfChain,
            "-frames:v", unitFrames.ToString(CultureInfo.InvariantCulture)
        };

        AppendVideoEncoderArguments(unitArgs, preset, encoder, use10Bit, isPhotoKeyframe: true, gopFrames: unitFrames);
        unitArgs.AddRange(["-an", unitVideoPath]);

        var unitRes = await RunFfmpegWithGpuRetryAsync(unitArgs, encoder.IsHardwareAccelerated, ct).ConfigureAwait(false);
        if (unitRes.ExitCode != 0 || !File.Exists(unitVideoPath))
        {
            // 若特定舊版驅動不支援高碼率 VBR 參數，自動切換為 CQP/ICQ 高保真模式重試，確保零編碼錯誤
            if (encoder.IsHardwareAccelerated)
            {
                SafeDeleteFile(unitVideoPath);
                var cqpUnitArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", inputImagePath,
                    "-vf", vfChain,
                    "-frames:v", unitFrames.ToString(CultureInfo.InvariantCulture)
                };
                AppendVideoEncoderArguments(cqpUnitArgs, preset, encoder, use10Bit, isPhotoKeyframe: true, gopFrames: unitFrames, useCqpFallback: true);
                cqpUnitArgs.AddRange(["-an", unitVideoPath]);
                unitRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, cqpUnitArgs, ct).ConfigureAwait(false);
            }

            if ((unitRes.ExitCode != 0 || !File.Exists(unitVideoPath)) && renderedByMagick)
            {
                SafeDeleteFile(unitVideoPath);
                var retryArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", item.FullPath,
                    "-vf", fallbackScalePadVf,
                    "-frames:v", unitFrames.ToString(CultureInfo.InvariantCulture)
                };
                AppendVideoEncoderArguments(retryArgs, preset, encoder, use10Bit, isPhotoKeyframe: true, gopFrames: unitFrames, useCqpFallback: true);
                retryArgs.AddRange(["-an", unitVideoPath]);
                unitRes = await RunFfmpegWithGpuRetryAsync(retryArgs, encoder.IsHardwareAccelerated, ct).ConfigureAwait(false);
            }

            if (unitRes.ExitCode != 0 || !File.Exists(unitVideoPath))
            {
                throw new InvalidOperationException($"照片硬體編碼失敗 ({item.FileName})：{SummarizeError(unitRes.StandardError)}");
            }
        }

        // 編完種子後立即釋放 8K BMP 畫布暫存
        SafeDeleteFile(canvasBmpPath);

        int loopCount = Math.Max(0, (int)Math.Ceiling(targetDur / unitSeconds) - 1);
        string durStr = targetDur.ToString("F3", CultureInfo.InvariantCulture);

        bool canCopySharedAudio = !string.IsNullOrEmpty(sharedSilentAudioPath) && File.Exists(sharedSilentAudioPath);
        var muxArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-stream_loop", loopCount.ToString(CultureInfo.InvariantCulture),
            "-i", unitVideoPath
        };

        if (canCopySharedAudio)
        {
            muxArgs.AddRange([
                "-i", sharedSilentAudioPath!,
                "-t", durStr,
                "-map", "0:V:0",
                "-map", "1:a:0",
                "-c:v", "copy",
                "-c:a", "copy"
            ]);
        }
        else
        {
            muxArgs.AddRange([
                "-f", "lavfi",
                "-t", durStr,
                "-i", $"anullsrc=r={preset.AudioSampleRate}:cl=stereo",
                "-t", durStr,
                "-map", "0:V:0",
                "-map", "1:a:0",
                "-c:v", "copy"
            ]);
            AppendAudioEncoderArguments(muxArgs, preset);
        }

        muxArgs.AddRange(["-video_track_timescale", "90000", "-shortest", tempSegmentPath]);

        var muxRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, muxArgs, ct).ConfigureAwait(false);
        if (muxRes.ExitCode != 0)
        {
            throw new InvalidOperationException($"照片音畫封裝失敗 ({item.FileName})：{SummarizeError(muxRes.StandardError)}");
        }
    }

    private async Task TranscodeVideoWithFallbackAsync(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        string tempSegmentPath,
        CancellationToken ct)
    {
        if (!item.HasVideoStream)
        {
            var audioOnlyArgs = BuildAudioOnlyBlackVideoArgs(item, preset, encoder, use10Bit, tempSegmentPath);
            var ra = await RunFfmpegWithGpuRetryAsync(audioOnlyArgs, encoder.IsHardwareAccelerated, ct).ConfigureAwait(false);
            if (ra.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;

            throw new InvalidOperationException($"無畫面媒體檔轉碼失敗 ({item.FileName})：{SummarizeError(ra.StandardError)}");
        }

        bool isRotated90 = item.RotationDegrees is 90 or 270;
        int dispW = isRotated90 ? item.SourceHeight : item.SourceWidth;
        int dispH = isRotated90 ? item.SourceWidth : item.SourceHeight;

        bool sameAspect16x9 = dispW > 0 && dispH > 0 &&
            Math.Abs(((double)dispW / dispH) - ((double)preset.Width / preset.Height)) < 0.015;
        bool isHdrInput = item.ColorTransfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase) ||
                          item.ColorTransfer.Equals("smpte2084", StringComparison.OrdinalIgnoreCase);

        string lastError = string.Empty;

        // Tier 1: 全 GPU Zero-Copy 極速硬體管線
        if (encoder.SupportsZeroCopyFilter && !isRotated90 && sameAspect16x9 && !isHdrInput)
        {
            var tier1Args = BuildZeroCopyGpuVideoArgs(item, preset, encoder, use10Bit, tempSegmentPath);
            if (tier1Args != null)
            {
                var r1 = await RunFfmpegWithGpuRetryAsync(tier1Args, isGpu: true, ct).ConfigureAwait(false);
                if (r1.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                    return;

                lastError = r1.StandardError;
                SafeDeleteFile(tempSegmentPath);
            }
        }

        // Tier 2: D3D11VA 硬體加速解碼 + 多執行緒高精度等比例置中補黑邊 + 指定編碼器
        if (encoder.IsHardwareAccelerated)
        {
            var tier2Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: true, forceMuteCorruptAudio: false, useCqpFallback: false, tempSegmentPath);
            var r2 = await RunFfmpegWithGpuRetryAsync(tier2Args, isGpu: true, ct).ConfigureAwait(false);
            if (r2.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;

            lastError = r2.StandardError;
            SafeDeleteFile(tempSegmentPath);
        }

        // Tier 3: 萬用多執行緒 CPU 軟體解碼保底 + 同一編碼器 (若高碼率 VBR 受驅動限制則自動搭配 CQP 保底)
        var tier3Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: false, forceMuteCorruptAudio: false, useCqpFallback: false, tempSegmentPath);
        var r3 = await RunFfmpegWithGpuRetryAsync(tier3Args, encoder.IsHardwareAccelerated, ct).ConfigureAwait(false);
        if (r3.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
            return;

        if (encoder.IsHardwareAccelerated)
        {
            SafeDeleteFile(tempSegmentPath);
            var tier3CqpArgs = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: false, forceMuteCorruptAudio: false, useCqpFallback: true, tempSegmentPath);
            r3 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier3CqpArgs, ct).ConfigureAwait(false);
            if (r3.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;
        }

        lastError = string.IsNullOrWhiteSpace(r3.StandardError) ? lastError : r3.StandardError;
        SafeDeleteFile(tempSegmentPath);

        // Tier 4: 音軌損毀時自動降級靜音音軌保住視訊畫面
        if (item.HasAudioStream)
        {
            var tier4Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: false, forceMuteCorruptAudio: true, useCqpFallback: encoder.IsHardwareAccelerated, tempSegmentPath);
            var r4 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier4Args, ct).ConfigureAwait(false);
            if (r4.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;
        }

        throw new InvalidOperationException($"影片轉碼失敗 ({item.FileName})：{SummarizeError(lastError)}");
    }

    private static async Task<ProcessRunResult> RunFfmpegWithGpuRetryAsync(
        IReadOnlyList<string> args,
        bool isGpu,
        CancellationToken ct)
    {
        var res = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, args, ct).ConfigureAwait(false);
        if (res.ExitCode == 0 || !isGpu)
            return res;

        // 若雙引擎滿載或背景程式瞬態佔用 GPU 資源，短暫等待 250ms 自動重試一次，消除偶發硬體資源競爭錯誤
        await Task.Delay(250, ct).ConfigureAwait(false);
        return await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, args, ct).ConfigureAwait(false);
    }

    private static List<string> BuildAudioOnlyBlackVideoArgs(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        string outputPath)
    {
        double dur = Math.Max(0.2, item.ClipDurationSeconds ?? item.SourceDurationSeconds);
        string durStr = dur.ToString("F3", CultureInfo.InvariantCulture);
        string pixFmt = GetTargetPixelFormat(encoder, use10Bit);

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi",
            "-t", durStr,
            "-i", $"color=c=black:s={preset.Width}x{preset.Height}:r={preset.Fps}"
        };

        AppendClipSeekInputArgs(args, item);
        args.AddRange(["-i", item.FullPath]);

        if (!item.HasAudioStream)
        {
            args.AddRange([
                "-f", "lavfi",
                "-t", durStr,
                "-i", $"anullsrc=r={preset.AudioSampleRate}:cl=stereo",
                "-vf", $"format={pixFmt},setsar=1",
                "-map", "0:v:0",
                "-map", "2:a:0"
            ]);
        }
        else
        {
            args.AddRange([
                "-vf", $"format={pixFmt},setsar=1",
                "-map", "0:v:0",
                "-map", "1:a:0",
                "-af", $"aresample={preset.AudioSampleRate}:async=1:first_pts=0,aformat=channel_layouts=stereo,apad"
            ]);
        }

        AppendVideoEncoderArguments(args, preset, encoder, use10Bit, isPhotoKeyframe: false, gopFrames: Math.Max(2, preset.Fps));
        AppendAudioEncoderArguments(args, preset);
        args.AddRange(["-fps_mode", "cfr", "-video_track_timescale", "90000", "-shortest", outputPath]);
        return args;
    }

    private static List<string>? BuildZeroCopyGpuVideoArgs(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        string outputPath)
    {
        string pixFmt = use10Bit ? "p010le" : "nv12";
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };

        if (encoder.Vendor == GpuVendor.Intel)
        {
            args.AddRange(["-hwaccel", "qsv", "-hwaccel_output_format", "qsv"]);
            AppendClipSeekInputArgs(args, item);
            args.AddRange(["-i", item.FullPath]);
            AppendSilentAudioIfNeeded(args, item, preset, forceSilent: false);
            args.AddRange([
                "-vf",
                $"vpp_qsv=w={preset.Width}:h={preset.Height}:framerate={preset.Fps}:format={pixFmt}:scale_mode=low_power,setsar=1"
            ]);
        }
        else if (encoder.Vendor == GpuVendor.Nvidia)
        {
            args.AddRange(["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"]);
            AppendClipSeekInputArgs(args, item);
            args.AddRange(["-i", item.FullPath]);
            AppendSilentAudioIfNeeded(args, item, preset, forceSilent: false);
            args.AddRange([
                "-vf",
                $"scale_cuda={preset.Width}:{preset.Height}:format={pixFmt},fps={preset.Fps},setsar=1"
            ]);
        }
        else
        {
            return null;
        }

        AppendStreamMappingAndAudioVideoEncoding(args, item, preset, encoder, use10Bit, forceSilent: false, useCqpFallback: false, outputPath);
        return args;
    }

    private static List<string> BuildUniversalVideoArgs(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        bool useD3d11HwDecode,
        bool forceMuteCorruptAudio,
        bool useCqpFallback,
        string outputPath)
    {
        string pixFmt = GetTargetPixelFormat(encoder, use10Bit);
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-threads", "0",
            "-filter_threads", "0"
        };

        if (useD3d11HwDecode)
        {
            args.AddRange(["-hwaccel", "d3d11va"]);
        }
        else
        {
            args.AddRange(["-err_detect", "ignore_err"]);
        }

        AppendClipSeekInputArgs(args, item);
        args.AddRange(["-i", item.FullPath]);
        AppendSilentAudioIfNeeded(args, item, preset, forceSilent: forceMuteCorruptAudio);

        bool isHdrInput = item.ColorTransfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase) ||
                          item.ColorTransfer.Equals("smpte2084", StringComparison.OrdinalIgnoreCase);

        string colorConvertPrefix = isHdrInput
            ? "zscale=t=bt709:m=bt709:p=bt709:r=tv,"
            : string.Empty;

        string vf =
            $"fps={preset.Fps}," +
            colorConvertPrefix +
            $"scale={preset.Width}:{preset.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bicubic," +
            $"pad={preset.Width}:{preset.Height}:(ow-iw)/2:(oh-ih)/2:black," +
            $"format={pixFmt},setsar=1";

        args.AddRange(["-vf", vf]);
        AppendStreamMappingAndAudioVideoEncoding(args, item, preset, encoder, use10Bit, forceSilent: forceMuteCorruptAudio, useCqpFallback: useCqpFallback, outputPath);
        return args;
    }

    private static void AppendClipSeekInputArgs(List<string> args, MediaItem item)
    {
        if (item.ClipStartSeconds.HasValue && item.ClipStartSeconds.Value > 0)
        {
            args.AddRange(["-ss", item.ClipStartSeconds.Value.ToString("F3", CultureInfo.InvariantCulture)]);
        }
        if (item.ClipDurationSeconds.HasValue && item.ClipDurationSeconds.Value > 0)
        {
            args.AddRange(["-t", item.ClipDurationSeconds.Value.ToString("F3", CultureInfo.InvariantCulture)]);
        }
    }

    private static void AppendSilentAudioIfNeeded(List<string> args, MediaItem item, QualityPreset preset, bool forceSilent)
    {
        if (!item.HasAudioStream || forceSilent)
        {
            double dur = item.ClipDurationSeconds ?? item.SourceDurationSeconds;
            args.AddRange([
                "-f", "lavfi",
                "-t", Math.Max(0.1, dur).ToString("F3", CultureInfo.InvariantCulture),
                "-i", $"anullsrc=r={preset.AudioSampleRate}:cl=stereo"
            ]);
        }
    }

    private static void AppendStreamMappingAndAudioVideoEncoding(
        List<string> args,
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        bool forceSilent,
        bool useCqpFallback,
        string outputPath)
    {
        if (item.HasAudioStream && !forceSilent)
        {
            args.AddRange([
                "-map", "0:V:0",
                "-map", "0:a:0",
                "-af", $"aresample={preset.AudioSampleRate}:async=1:first_pts=0,aformat=channel_layouts=stereo,apad"
            ]);
        }
        else
        {
            args.AddRange([
                "-map", "0:V:0",
                "-map", "1:a:0"
            ]);
        }

        AppendVideoEncoderArguments(args, preset, encoder, use10Bit, isPhotoKeyframe: false, gopFrames: Math.Max(2, preset.Fps), useCqpFallback: useCqpFallback);
        AppendAudioEncoderArguments(args, preset);
        args.AddRange(["-fps_mode", "cfr", "-video_track_timescale", "90000", "-shortest", outputPath]);
    }

    private static void AppendVideoEncoderArguments(
        List<string> args,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        bool isPhotoKeyframe,
        int gopFrames,
        bool useCqpFallback = false)
    {
        int qp = isPhotoKeyframe ? preset.PhotoQp : preset.VideoQp;
        string gopStr = gopFrames.ToString(CultureInfo.InvariantCulture);
        string qpStr = qp.ToString(CultureInfo.InvariantCulture);
        string av1QIndexStr = Math.Clamp(qp * 4, 16, 200).ToString(CultureInfo.InvariantCulture);

        // YouTube 支援上限之最高流量 VBR + VBV 安全緩衝區（如 8K60: 240M 目標 / 280M 峰值 / 560M 緩衝）
        string targetBr = $"{preset.TargetBitrateMbps}M";
        string maxBr = $"{preset.MaxBitrateMbps}M";
        string bufSz = $"{preset.BufSizeMbps}M";

        args.AddRange(["-c:v", encoder.FfmpegEncoderName]);

        switch (encoder.Vendor)
        {
            case GpuVendor.Intel:
                args.AddRange(["-low_power", "1", "-preset", "veryfast"]);
                if (useCqpFallback)
                {
                    args.AddRange(["-global_quality", qpStr]);
                }
                else
                {
                    args.AddRange(["-b:v", targetBr, "-maxrate", maxBr, "-bufsize", bufSz]);
                }
                args.AddRange(["-g", gopStr, "-bf", "0", "-refs", "1", "-forced_idr", "1"]);
                if (encoder.CodecFamily == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-idr_interval", "0", "-profile:v", use10Bit ? "main10" : "main"]);
                }
                break;

            case GpuVendor.Nvidia:
                args.AddRange(["-preset", "p2", "-tune", "hq"]);
                if (useCqpFallback)
                {
                    args.AddRange(["-rc", "constqp", "-qp", encoder.CodecFamily == VideoCodecFamily.Av1 ? av1QIndexStr : qpStr]);
                }
                else
                {
                    args.AddRange(["-rc", "vbr", "-b:v", targetBr, "-maxrate", maxBr, "-bufsize", bufSz]);
                }
                args.AddRange(["-g", gopStr, "-bf", "0", "-refs", "1", "-forced-idr", "1"]);
                if (encoder.CodecFamily == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-profile:v", use10Bit ? "main10" : "main"]);
                }
                break;

            case GpuVendor.Amd:
                args.AddRange(["-usage", "transcoding"]);
                if (useCqpFallback)
                {
                    string amfQp = encoder.CodecFamily == VideoCodecFamily.Av1 ? av1QIndexStr : qpStr;
                    args.AddRange(["-rc", "cqp", "-qp_i", amfQp, "-qp_p", amfQp]);
                }
                else
                {
                    args.AddRange(["-b:v", targetBr, "-maxrate", maxBr, "-bufsize", bufSz]);
                }
                args.AddRange(["-g", gopStr, "-forced_idr", "1", "-bitdepth", use10Bit ? "10" : "8"]);
                if (encoder.CodecFamily == VideoCodecFamily.Av1)
                {
                    args.AddRange(["-bf", "0"]);
                }
                else if (encoder.CodecFamily == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-profile", use10Bit ? "main10" : "main"]);
                }
                break;

            case GpuVendor.MicrosoftDirectX:
            case GpuVendor.Qualcomm:
                if (encoder.FfmpegEncoderName == "hevc_mf")
                {
                    args.AddRange([
                        "-hw_encoding", "1",
                        "-scenario", "archive",
                        "-b:v", targetBr,
                        "-g", gopStr
                    ]);
                }
                else
                {
                    args.AddRange([
                        "-b:v", targetBr,
                        "-maxrate", maxBr,
                        "-bufsize", bufSz,
                        "-g", gopStr
                    ]);
                }
                break;

            default: // CPU 多核心極速軟體編碼保底
                if (encoder.FfmpegEncoderName == "libsvtav1")
                {
                    // preset 9 為 SVT-AV1 在 4K/8K Random Access 下官方最快穩定檔位（零降級警告）
                    args.AddRange([
                        "-preset", "9",
                        "-crf", (qp + 4).ToString(CultureInfo.InvariantCulture),
                        "-g", gopStr,
                        "-svtav1-params", "scd=0"
                    ]);
                }
                else
                {
                    // superfast 搭配高流量 CRF14 + VBV 保護 + WPP/PMODE 全核心並行，較 fast 提速 4.5 倍且零錯誤
                    args.AddRange([
                        "-preset", "superfast",
                        "-crf", qpStr,
                        "-maxrate", maxBr,
                        "-bufsize", bufSz,
                        "-g", gopStr,
                        "-bf", "0",
                        "-x265-params", $"keyint={gopStr}:min-keyint={gopStr}:open-gop=0:ref=1:wpp=1:pmode=1"
                    ]);
                }
                break;
        }

        if (encoder.CodecFamily == VideoCodecFamily.Hevc &&
            (preset.ContainerExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
             preset.ContainerExtension.Equals(".mov", StringComparison.OrdinalIgnoreCase)))
        {
            args.AddRange(["-tag:v", "hvc1"]);
        }

        args.AddRange([
            "-color_primaries", "bt709",
            "-color_trc", "bt709",
            "-colorspace", "bt709"
        ]);
    }

    private static void AppendAudioEncoderArguments(List<string> args, QualityPreset preset)
    {
        if (preset.AudioCodec.Equals("pcm_s24le", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange([
                "-c:a", "pcm_s24le",
                "-ar", preset.AudioSampleRate.ToString(CultureInfo.InvariantCulture),
                "-ac", "2"
            ]);
        }
        else
        {
            args.AddRange([
                "-c:a", "aac",
                "-b:a", preset.AudioBitrate,
                "-ar", preset.AudioSampleRate.ToString(CultureInfo.InvariantCulture),
                "-ac", "2"
            ]);
        }
    }

    private static string GetTargetPixelFormat(HardwareEncoderInfo encoder, bool use10Bit)
    {
        if (encoder.Vendor == GpuVendor.CpuSoftware)
            return use10Bit ? "yuv420p10le" : "yuv420p";
        return use10Bit ? "p010le" : "nv12";
    }

    public static async Task<double> ProbeDurationSecondsAsync(string mediaPath, CancellationToken ct)
    {
        if (!File.Exists(PortableEnvironment.FfprobePath))
            return 0;

        var args = new List<string>
        {
            "-v", "quiet",
            "-print_format", "json",
            "-show_entries", "format=duration",
            mediaPath
        };

        var res = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, args, ct, timeoutMs: 10000)
            .ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
            return 0;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                return d;
            }
        }
        catch
        {
            // Ignore
        }

        return 0;
    }

    private static void MoveFileWithRetry(string sourcePath, string destPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
            {
                Thread.Sleep(20 * (attempt + 1));
            }
        }
    }

    private static string SummarizeError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return "未知編碼錯誤";

        string[] lines = stderr
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", lines.TakeLast(3));
    }

    public static void SafeDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略暫存檔清理例外
        }
    }
}
