using System.Globalization;
using System.Text.Json;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

/// <summary>
/// 極致效能單切片標準化轉碼服務：
/// 1. 照片採用「Magick.NET 高保真 1 次解碼縮放 + 1秒硬體 Closed-GOP 種子 + 無損 Stream-Loop」技術。
/// 2. 影片採用「全 GPU Zero-Copy -> D3D11VA 硬體解碼混合管線 -> CPU 萬用軟解 -> 損壞音軌降級保畫面」四層零失敗架構。
/// 3. 全面支援偶數像素對齊 (force_divisible_by=2)、排除縮圖軌 (-map 0:V:0)、純音訊檔黑底補畫面，與原子化 .tmp 改名提交。
/// </summary>
public sealed class SegmentTranscoderService
{
    private readonly PhotoDecoderService _photoDecoder = new();

    public async Task TranscodeItemAsync(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool actualUse10Bit,
        double photoDurationSeconds,
        string jobSegmentDir,
        CancellationToken ct)
    {
        Directory.CreateDirectory(jobSegmentDir);

        string ext = preset.ContainerExtension;
        if (!item.SegmentFileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            item.SegmentFileName = Path.ChangeExtension(item.SegmentFileName, ext);
        }

        string finalSegmentPath = Path.Combine(jobSegmentDir, item.SegmentFileName);

        // 若上次開機已完成該切片且檔案完整存在，直接毫秒級跳過
        if (item.Status == SegmentStatus.Completed &&
            File.Exists(finalSegmentPath) &&
            new FileInfo(finalSegmentPath).Length > 1024 &&
            item.EncodedDurationSeconds > 0.05)
        {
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

            if (item.Kind == MediaKind.Photo)
            {
                await TranscodePhotoAsync(
                    item, preset, encoder, actualUse10Bit, photoDurationSeconds,
                    tempPrefix, tempSegmentPath, ct).ConfigureAwait(false);
            }
            else
            {
                await TranscodeVideoWithFallbackAsync(
                    item, preset, encoder, actualUse10Bit,
                    tempSegmentPath, ct).ConfigureAwait(false);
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

            double actualDur = await ProbeDurationSecondsAsync(tempSegmentPath, ct).ConfigureAwait(false);
            if (actualDur <= 0.01)
            {
                actualDur = item.Kind == MediaKind.Photo
                    ? photoDurationSeconds
                    : (item.ClipDurationSeconds ?? item.SourceDurationSeconds);
            }

            // 原子化搬移正式生效，保證斷點續傳絕對不會讀到半成品切片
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
        double photoDurationSeconds,
        string tempPrefix,
        string tempSegmentPath,
        CancellationToken ct)
    {
        double targetDur = Math.Clamp(photoDurationSeconds, 0.5, 600.0);
        string canvasBmpPath = tempPrefix + "_canvas.bmp";
        string unitVideoPath = tempPrefix + "_unit" + preset.ContainerExtension;

        // 第一層：使用內建 Magick.NET (libheif / LibRaw / WebP / JXL) 100% 高保真解碼與 Lanczos 畫布合成
        bool renderedByMagick = _photoDecoder.TryRenderPhotoToCanvasBmp(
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

        // 固定 GOP = preset.Fps (1.0 秒)，確保與影片切片擁有 100% 相同的 SPS/PPS/VPS 標頭！
        int gopFrames = Math.Max(2, preset.Fps);
        int totalTargetFrames = Math.Max(2, (int)Math.Round(targetDur * preset.Fps));
        int unitFrames = Math.Min(gopFrames, totalTargetFrames);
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

        AppendVideoEncoderArguments(unitArgs, preset, encoder, use10Bit, isPhotoKeyframe: true, gopFrames: gopFrames);
        unitArgs.AddRange(["-an", unitVideoPath]);

        var unitRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, unitArgs, ct).ConfigureAwait(false);
        if (unitRes.ExitCode != 0 || !File.Exists(unitVideoPath))
        {
            if (renderedByMagick)
            {
                SafeDeleteFile(unitVideoPath);
                var retryArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", item.FullPath,
                    "-vf", fallbackScalePadVf,
                    "-frames:v", unitFrames.ToString(CultureInfo.InvariantCulture)
                };
                AppendVideoEncoderArguments(retryArgs, preset, encoder, use10Bit, isPhotoKeyframe: true, gopFrames: gopFrames);
                retryArgs.AddRange(["-an", unitVideoPath]);
                unitRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, retryArgs, ct).ConfigureAwait(false);
            }

            if (unitRes.ExitCode != 0 || !File.Exists(unitVideoPath))
            {
                throw new InvalidOperationException($"照片硬體編碼失敗 ({item.FileName})：{SummarizeError(unitRes.StandardError)}");
            }
        }

        SafeDeleteFile(canvasBmpPath);

        int loopCount = Math.Max(0, (int)Math.Ceiling(targetDur / unitSeconds) - 1);
        string durStr = targetDur.ToString("F3", CultureInfo.InvariantCulture);

        var muxArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-stream_loop", loopCount.ToString(CultureInfo.InvariantCulture),
            "-i", unitVideoPath,
            "-f", "lavfi",
            "-t", durStr,
            "-i", $"anullsrc=r={preset.AudioSampleRate}:cl=stereo",
            "-t", durStr,
            "-map", "0:V:0",
            "-map", "1:a:0",
            "-c:v", "copy"
        };

        AppendAudioEncoderArguments(muxArgs, preset);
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
        // 特殊邊界：純音訊媒體檔（無真實視訊軌，例如僅含音軌的 .mp4/.wmv），自動產生純黑畫面搭配原音軌
        if (!item.HasVideoStream)
        {
            var audioOnlyArgs = BuildAudioOnlyBlackVideoArgs(item, preset, encoder, use10Bit, tempSegmentPath);
            var ra = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, audioOnlyArgs, ct).ConfigureAwait(false);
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

        // Tier 1: 全 GPU Zero-Copy 極速硬體管線 (適用於無旋轉、同為 16:9 且非特殊 HDR 映射之影片)
        if (encoder.SupportsZeroCopyFilter && !isRotated90 && sameAspect16x9 && !isHdrInput)
        {
            var tier1Args = BuildZeroCopyGpuVideoArgs(item, preset, encoder, use10Bit, tempSegmentPath);
            if (tier1Args != null)
            {
                var r1 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier1Args, ct).ConfigureAwait(false);
                if (r1.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                    return;

                lastError = r1.StandardError;
                SafeDeleteFile(tempSegmentPath);
            }
        }

        // Tier 2: D3D11VA 硬體加速解碼 + 高精度等比例置中補黑邊 (force_divisible_by=2 不裁切不拉伸) + 指定編碼器
        if (encoder.IsHardwareAccelerated)
        {
            var tier2Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: true, forceMuteCorruptAudio: false, tempSegmentPath);
            var r2 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier2Args, ct).ConfigureAwait(false);
            if (r2.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;

            lastError = r2.StandardError;
            SafeDeleteFile(tempSegmentPath);
        }

        // Tier 3: 萬用多執行緒 CPU 軟體解碼保底 (通殺所有冷門編碼、10-bit 4:2:2、受損影格) + 同一編碼器
        var tier3Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: false, forceMuteCorruptAudio: false, tempSegmentPath);
        var r3 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier3Args, ct).ConfigureAwait(false);
        if (r3.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
            return;

        lastError = string.IsNullOrWhiteSpace(r3.StandardError) ? lastError : r3.StandardError;
        SafeDeleteFile(tempSegmentPath);

        // Tier 4: 若原始影片是因為音軌損毀而失敗，自動以靜音音軌替代以搶救珍貴視訊畫面
        if (item.HasAudioStream)
        {
            var tier4Args = BuildUniversalVideoArgs(item, preset, encoder, use10Bit, useD3d11HwDecode: false, forceMuteCorruptAudio: true, tempSegmentPath);
            var r4 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, tier4Args, ct).ConfigureAwait(false);
            if (r4.ExitCode == 0 && File.Exists(tempSegmentPath) && new FileInfo(tempSegmentPath).Length > 1024)
                return;
        }

        throw new InvalidOperationException($"影片轉碼失敗 ({item.FileName})：{SummarizeError(lastError)}");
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

        AppendStreamMappingAndAudioVideoEncoding(args, item, preset, encoder, use10Bit, forceSilent: false, outputPath);
        return args;
    }

    private static List<string> BuildUniversalVideoArgs(
        MediaItem item,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        bool useD3d11HwDecode,
        bool forceMuteCorruptAudio,
        string outputPath)
    {
        string pixFmt = GetTargetPixelFormat(encoder, use10Bit);
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };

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

        // 關鍵：加上 force_divisible_by=2，防止奇數內接寬高在 YUV420 pad 階段報錯失敗！
        string vf =
            $"fps={preset.Fps}," +
            colorConvertPrefix +
            $"scale={preset.Width}:{preset.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bicubic," +
            $"pad={preset.Width}:{preset.Height}:(ow-iw)/2:(oh-ih)/2:black," +
            $"format={pixFmt},setsar=1";

        args.AddRange(["-vf", vf]);
        AppendStreamMappingAndAudioVideoEncoding(args, item, preset, encoder, use10Bit, forceSilent: forceMuteCorruptAudio, outputPath);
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
        string outputPath)
    {
        // 大寫 0:V:0 排除內嵌縮圖軌 (attached_pic)，精準映射主視訊串流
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

        AppendVideoEncoderArguments(args, preset, encoder, use10Bit, isPhotoKeyframe: false, gopFrames: Math.Max(2, preset.Fps));
        AppendAudioEncoderArguments(args, preset);
        args.AddRange(["-fps_mode", "cfr", "-video_track_timescale", "90000", "-shortest", outputPath]);
    }

    private static void AppendVideoEncoderArguments(
        List<string> args,
        QualityPreset preset,
        HardwareEncoderInfo encoder,
        bool use10Bit,
        bool isPhotoKeyframe,
        int gopFrames)
    {
        int qp = isPhotoKeyframe ? preset.PhotoQp : preset.VideoQp;
        string gopStr = gopFrames.ToString(CultureInfo.InvariantCulture);
        string qpStr = qp.ToString(CultureInfo.InvariantCulture);
        // AV1 NVENC/AMF 之 CQP 採用 0~255 QIndex 量表（約為 HEVC 0~51 QP 之 4 倍）
        string av1QIndexStr = Math.Clamp(qp * 4, 16, 200).ToString(CultureInfo.InvariantCulture);

        args.AddRange(["-c:v", encoder.FfmpegEncoderName]);

        switch (encoder.Vendor)
        {
            case GpuVendor.Intel:
                args.AddRange([
                    "-low_power", "1",
                    "-preset", "veryfast",
                    "-global_quality", qpStr,
                    "-g", gopStr,
                    "-bf", "0",
                    "-refs", "1",
                    "-forced_idr", "1"
                ]);
                if (encoder.CodecFamily == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-idr_interval", "0", "-profile:v", use10Bit ? "main10" : "main"]);
                }
                break;

            case GpuVendor.Nvidia:
                args.AddRange([
                    "-preset", "p4",
                    "-tune", "hq",
                    "-rc", "constqp",
                    "-qp", encoder.CodecFamily == VideoCodecFamily.Av1 ? av1QIndexStr : qpStr,
                    "-g", gopStr,
                    "-bf", "0",
                    "-refs", "1",
                    "-forced-idr", "1"
                ]);
                if (encoder.CodecFamily == VideoCodecFamily.Hevc)
                {
                    args.AddRange(["-profile:v", use10Bit ? "main10" : "main"]);
                }
                break;

            case GpuVendor.Amd:
                string amfQp = encoder.CodecFamily == VideoCodecFamily.Av1 ? av1QIndexStr : qpStr;
                args.AddRange([
                    "-usage", "high_quality",
                    "-rc", "cqp",
                    "-qp_i", amfQp,
                    "-qp_p", amfQp,
                    "-g", gopStr,
                    "-forced_idr", "1",
                    "-bitdepth", use10Bit ? "10" : "8"
                ]);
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
                        "-rate_control", "quality",
                        "-quality", "88",
                        "-g", gopStr
                    ]);
                }
                else
                {
                    args.AddRange([
                        "-b:v", preset.Is8K ? "85M" : "35M",
                        "-g", gopStr
                    ]);
                }
                break;

            default: // CPU 軟體保底
                if (encoder.FfmpegEncoderName == "libsvtav1")
                {
                    args.AddRange([
                        "-preset", "7",
                        "-crf", (qp + 4).ToString(CultureInfo.InvariantCulture),
                        "-g", gopStr,
                        "-svtav1-params", "scd=0"
                    ]);
                }
                else
                {
                    args.AddRange([
                        "-preset", "fast",
                        "-crf", qpStr,
                        "-g", gopStr,
                        "-bf", "0",
                        "-x265-params", $"keyint={gopStr}:min-keyint={gopStr}:open-gop=0:ref=1"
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

    private static void SafeDeleteFile(string path)
    {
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
