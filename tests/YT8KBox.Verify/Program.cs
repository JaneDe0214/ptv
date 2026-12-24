using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageMagick;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

Console.OutputEncoding = PortableEnvironment.Utf8NoBom;
Console.WriteLine("=======================================================================");
Console.WriteLine("  YT8KBox 全方位 14 階段魔鬼邊界、SRT／清單與 YouTube API 實機驗證套件");
Console.WriteLine("=======================================================================");

string sampleSaFolder = @"C:\Users\yidel\Pictures\SA";
bool onlyStage12 = args.Contains("--stage12", StringComparer.OrdinalIgnoreCase);
bool onlyStage13 = args.Contains("--stage13", StringComparer.OrdinalIgnoreCase);
bool onlyStage14 = args.Contains("--stage14", StringComparer.OrdinalIgnoreCase);
bool onlyStage15 = args.Contains("--stage15", StringComparer.OrdinalIgnoreCase);
bool onlyStage16 = args.Contains("--stage16", StringComparer.OrdinalIgnoreCase);
bool onlyStage17 = args.Contains("--stage17", StringComparer.OrdinalIgnoreCase);
bool onlyStage18 = args.Contains("--stage18", StringComparer.OrdinalIgnoreCase);
bool onlyStage19 = args.Contains("--stage19", StringComparer.OrdinalIgnoreCase);
bool onlyStage20 = args.Contains("--stage20", StringComparer.OrdinalIgnoreCase);
bool onlyStage21 = args.Contains("--stage21", StringComparer.OrdinalIgnoreCase);
string verifyWorkRoot = Path.Combine(Path.GetTempPath(), $"YT8KBox_DeepAudit_{DateTime.Now:yyyyMMdd_HHmmss}");
Directory.CreateDirectory(verifyWorkRoot);

try
{
    // =========================================================================
    // [階段 1/9] 基礎環境、UNC / 磁碟根目錄 / 保留檔名防護、十進位 256GB 上限與 GPU 探測
    // =========================================================================
    Console.WriteLine("\n[階段 1/9] 驗證路徑正規化、保留裝置名稱防護、十進位 256GB 規格與 8K 硬體探測...");
    Assert(PortableEnvironment.NormalizeDirectoryPath(@"C:\") == @"C:\", "磁碟根目錄 C:\\ 必須保留尾端斜線");
    Assert(PortableEnvironment.ExtractFolderDisplayTitle(@"D:\") == "Disk_D", "磁碟根目錄標題應自動轉為 Disk_D");
    Assert(PortableEnvironment.ExtractFolderDisplayTitle(@"\\NAS\FamilyPhotos") == "NAS_FamilyPhotos", "UNC 網路分享根目錄標題應為 NAS_FamilyPhotos");
    Assert(PortableEnvironment.ExtractFolderDisplayTitle(@"C:\Users\yidel\Pictures\SA") == "SA", "一般資料夾標題應為 SA");
    Assert(PortableEnvironment.SanitizeSafeFileName("AUX.2026").StartsWith("_AUX", StringComparison.OrdinalIgnoreCase), "Windows 保留裝置名稱 AUX 必須加底線保護");
    Assert(!PortableEnvironment.SanitizeSafeFileName("-dash_name.").StartsWith('-'), "開頭連字號與結尾句點必須清除");

    Assert(BoxJob.YouTubeHardLimitBytes == 256_000_000_000L && new BoxJob().MaxPartSizeBytes <= 254_000_000_000L,
        "單 Part 容量上限必須嚴格小於 YouTube 十進位 256,000,000,000 Bytes！");
    Assert(MediaScannerService.NaturalPathComparer.Instance.Compare("IMG_2.jpg", "IMG_10.jpg") < 0,
        "自然檔名排序必須確保 IMG_2.jpg 排在 IMG_10.jpg 之前");

    Assert(QualityPreset.Default.Id == "8k60_10bit_mp4", "開啟預設必須自動選中最高畫質 8K60 10-bit");
    var hwService = new HardwareAcceleratorService();
    var hwSummary = await hwService.GetCapabilitiesAsync(forceReprobe: true);
    var bestEnc = hwService.SelectBestEncoder(hwSummary, QualityPreset.Default, "auto");
    var movEnc = hwService.SelectBestEncoder(hwSummary, QualityPreset.GetByIdOrDefault("8k60_10bit_pcm_mov"), "intel_av1_qsv");
    Console.WriteLine($"  -> 首選 8K 編碼器: {bestEnc.DisplayName}");
    Assert(bestEnc.Supports8K, "首選編碼器必須支援 8K");
    Assert(movEnc.CodecFamily != VideoCodecFamily.Av1, ".mov 容器必須強制排除 AV1 編碼器以防止檔頭崩潰");

    if (!onlyStage12 && !onlyStage13 && !onlyStage14 && !onlyStage15 && !onlyStage16 && !onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    bool hasRealSaFolder = Directory.Exists(sampleSaFolder) &&
                           Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).Length > 0 &&
                           Directory.GetFiles(sampleSaFolder, "*.mp4", SearchOption.AllDirectories).Length > 0;

    string sampleJpg;
    string sampleHevcMp4;
    if (hasRealSaFolder)
    {
        sampleJpg = Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).First();
        sampleHevcMp4 = Directory.GetFiles(sampleSaFolder, "*.mp4", SearchOption.AllDirectories)
            .OrderBy(f => new FileInfo(f).Length).First();
    }
    else
    {
        Console.WriteLine("  -> 未偵測到外部 SA 範例資料夾，自動以 Magick.NET + FFmpeg 生成真實多張高畫素照片與 4K60 HEVC 影片作為自包含實測素材...");
        string synthSaDir = Path.Combine(verifyWorkRoot, "SelfContained_SA");
        Directory.CreateDirectory(synthSaDir);
        sampleSaFolder = synthSaDir;

        // 生成 12 張不同色彩與時間戳的高畫素 JPG 照片 + 2 部 4K60 HEVC 影片（驗證熱啟動批次編碼與時間軸交錯排序）
        DateTime baseTime = new(2023, 6, 18, 12, 40, 0);
        for (int idx = 0; idx < 12; idx++)
        {
            DateTime dt = idx < 6 ? baseTime.AddMinutes(idx) : baseTime.AddMinutes(57 + (idx - 6));
            string pPath = Path.Combine(synthSaDir, $"{dt:yyyyMMdd_HHmmss}.jpg");
            using var img = new MagickImage($"xc:hsl({(idx * 30) % 360},70%,45%)", 3840, 2160);
            img.Format = MagickFormat.Jpg;
            img.Quality = 92;
            img.Write(pPath);
        }

        string v1Path = Path.Combine(synthSaDir, "20230618_133614.mp4");
        string v2Path = Path.Combine(synthSaDir, "20230618_133658.mp4");
        foreach (string vp in new[] { v1Path, v2Path })
        {
            var rSynVid = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-t", "1.0", "-i", "testsrc2=s=3840x2160:r=60",
                "-f", "lavfi", "-t", "1.0", "-i", "sine=frequency=440:sample_rate=48000",
                "-c:v", "libx265", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", vp
            ]);
            Assert(rSynVid.ExitCode == 0, $"產生 4K60 HEVC 測試影片失敗: {rSynVid.StandardError}");
        }

        sampleJpg = Directory.GetFiles(synthSaDir, "*.jpg").OrderBy(f => f).First();
        sampleHevcMp4 = v1Path;
    }

    // =========================================================================
    // [階段 2/9] 魔鬼邊界媒體測試：奇數比例、[1] 與 %02d 檔名、AVIF、封面縮圖軌、HDR 缺屬性、180° 旋轉、1440x1080 SAR 4:3、動態 GIF、純音訊 MP4
    // =========================================================================
    Console.WriteLine("\n[階段 2/9] 實測 9 種魔鬼邊界素材 ([1]/%02d/-dash 檔名、HDR缺屬性、180°旋轉、SAR 4:3、動態GIF、AVIF、純音訊)...");
    string edgeInputDir = Path.Combine(verifyWorkRoot, "EdgeCasesInput");
    string edgeOutputDir = Path.Combine(verifyWorkRoot, "EdgeCasesOutput");
    Directory.CreateDirectory(edgeInputDir);

    // 2a. 含 [1] 與奇數比例照片 (測試 FileStream 不觸發 ImageMagick [1] 幀索引崩潰且 IgnoreAspectRatio=true 不還原奇數邊)
    string oddBracketPhoto = Path.Combine(edgeInputDir, "20230618_090001_odd_[1].png");
    using (var oddImg = new MagickImage(sampleJpg))
    {
        oddImg.Resize(new MagickGeometry(1001, 563) { IgnoreAspectRatio = true });
        oddImg.Write(oddBracketPhoto);
    }

    // 2b. 含 %02d 檔名照片 (測試防 image2 序列圖劫持)
    string percentPhoto = Path.Combine(edgeInputDir, "20230618_090002_seq%02d.jpg");
    File.Copy(sampleJpg, percentPhoto, true);

    // 2c. 直式 AVIF
    string avifPath = Path.Combine(edgeInputDir, "20230618_090003_portrait.avif");
    var rAvif = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", sampleJpg, "-vf", "scale=720:1280", "-frames:v", "1",
        "-c:v", "libsvtav1", "-preset", "10", avifPath
    ]);
    Assert(rAvif.ExitCode == 0, "產生測試 AVIF 失敗");

    // 2d. 動態多幀 GIF (測試自動識別為動態視訊而非單幀靜態圖)
    string animGifPath = Path.Combine(edgeInputDir, "20230618_090004_anim.gif");
    var rGif = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "testsrc=s=320x240:r=10", animGifPath
    ]);
    Assert(rGif.ExitCode == 0, "產生測試動態 GIF 失敗");

    // 2e. 帶 attached_pic 封面縮圖軌 MP4 + 開頭 '-' 連字號檔名
    string attachedPicVideoPath = Path.Combine(edgeInputDir, "-20230618_090005_with_cover.mp4");
    var rCover = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-t", "1.0", "-i", sampleHevcMp4,
        "-i", oddBracketPhoto,
        "-map", "0:v:0", "-map", "0:a:0", "-map", "1:v:0",
        "-c:v:0", "copy", "-c:a", "copy", "-c:v:1", "png",
        "-disposition:v:1", "attached_pic",
        PortableEnvironment.ToFfmpegFileUrl(attachedPicVideoPath)
    ]);
    Assert(rCover.ExitCode == 0, "產生帶封面縮圖軌 MP4 失敗");

    // 2f. 缺少 color_primaries 與 color_space 的 HDR PQ 影片 (測試根除 zscale code 3074 崩潰！)
    string hdrMissingPath = Path.Combine(edgeInputDir, "20230618_090006_hdr_missing_tags.mp4");
    var rHdr = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "yuvtestsrc=s=640x360:r=30,format=yuv420p10le",
        "-c:v", "libx265", "-x265-params", "transfer=smpte2084", hdrMissingPath
    ]);
    Assert(rHdr.ExitCode == 0, "產生測試 HDR 缺標籤影片失敗");

    // 2g. 旋轉 180° 的 16:9 影片 (測試不誤入 Tier 1 抹除旋轉標籤造成倒立)
    string rot180Path = Path.Combine(edgeInputDir, "20230618_090007_rot180.mp4");
    var r180 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "testsrc=s=1280x720:r=30",
        "-c:v", "libx264", "-pix_fmt", "yuv420p",
        "-metadata:s:v:0", "rotate=180", rot180Path
    ]);
    Assert(r180.ExitCode == 0, $"產生測試 180° 影片失敗: {r180.StandardError}");

    // 2h. 非方形像素 AVCHD 1440x1080 SAR 4:3 影片
    string sarPath = Path.Combine(edgeInputDir, "20230618_090008_sar_4_3.mp4");
    var rSar = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "testsrc=s=1440x1080:r=30,setsar=4/3",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", sarPath
    ]);
    Assert(rSar.ExitCode == 0, "產生測試 SAR 4:3 影片失敗");

    // 2i. 純音訊無畫面 MP4
    string audioOnlyMp4Path = Path.Combine(edgeInputDir, "20230618_090009_audio_only.mp4");
    var rAudOnly = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "sine=frequency=440:sample_rate=48000",
        "-c:a", "aac", audioOnlyMp4Path
    ]);
    Assert(rAudOnly.ExitCode == 0, "產生純音訊 MP4 失敗");

    var edgeQueue = new JobQueueManager(hwService);
    var edgeJob = edgeQueue.EnqueueNewJob(
        sourceFolder: edgeInputDir,
        outputFolder: edgeOutputDir,
        qualityPresetId: QualityPreset.Default.Id,
        preferredEncoderId: "auto",
        photoDurationSeconds: 0.5);
    edgeQueue.StartOrResumeQueue();
    await edgeQueue.WaitForIdleAsync();

    Assert(edgeJob.Status == JobStatus.Completed && edgeJob.CompletedItems == 9 && edgeJob.FailedItems == 0,
        $"9 個魔鬼邊界素材必須全數成功，實際 Status={edgeJob.Status}, Completed={edgeJob.CompletedItems}, Failed={edgeJob.FailedItems}, Err={edgeJob.LastError}");
    await VerifyVideoStreamDualDecodeAsync(edgeJob.Parts[0].VideoOutputPath, 7680, 4320);
    Console.WriteLine("  -> 全部 9 種魔鬼邊界素材 8K60 封裝與軟硬體雙解碼 100% 零錯誤通過！");

    // =========================================================================
    // [階段 3/11] 驗證 >260 字元超長中文深層路徑讀取與封裝
    // =========================================================================
    Console.WriteLine("\n[階段 3/11] 實測超過 260 字元的 Windows 超長深層中文路徑封裝...");
    string longSub = string.Join(@"\", Enumerable.Repeat("超長深層旅遊典藏備份子資料夾測試路徑名稱段落", 8));
    string longSrcDir = Path.Combine(verifyWorkRoot, "LongIn", longSub);
    string longOutDir = Path.Combine(verifyWorkRoot, "LongOut", longSub);
    Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(longSrcDir));
    string longPhotoFile = Path.Combine(longSrcDir, "20230618_100000_長路徑測試照片.jpg");
    Assert(longPhotoFile.Length > 265, $"測試路徑必須超過 260 字元 (實際 {longPhotoFile.Length})");
    File.Copy(PortableEnvironment.ToExtendedSyntaxPath(sampleJpg), PortableEnvironment.ToExtendedSyntaxPath(longPhotoFile), true);

    var longQueue = new JobQueueManager(hwService);
    var longJob = longQueue.EnqueueNewJob(longSrcDir, longOutDir, "1080p60_8bit_mp4", "auto", 1.0);
    longQueue.StartOrResumeQueue();
    await longQueue.WaitForIdleAsync();
    Assert(longJob.Status == JobStatus.Completed && longJob.CompletedItems == 1, $"超長路徑測試失敗: {longJob.LastError}");
    await VerifyVideoStreamDualDecodeAsync(longJob.Parts[0].VideoOutputPath, 1920, 1080);
    Console.WriteLine("  -> >260 字元超長深層中文路徑封裝驗證通過！");

    // =========================================================================
    // [階段 4/9] 驗證「8K 無損 PCM 24-bit (.mov) 零音畫累積誤差」+ CPU 軟編保底 (x265 / SVT-AV1)
    // =========================================================================
    Console.WriteLine("\n[階段 4/9] 實測『8K 無損 PCM 24-bit (.mov) 樣本零誤差』與『CPU 軟編保底 (x265 / SVT-AV1)』...");
    string presetTestInput = Path.Combine(verifyWorkRoot, "PresetTestInput");
    Directory.CreateDirectory(presetTestInput);
    File.Copy(oddBracketPhoto, Path.Combine(presetTestInput, "01_photo.png"), true);
    File.Copy(sarPath, Path.Combine(presetTestInput, "02_video.mp4"), true);

    string movOutDir = Path.Combine(verifyWorkRoot, "MovPcmOut");
    var movQueue = new JobQueueManager(hwService);
    var movJob = movQueue.EnqueueNewJob(presetTestInput, movOutDir, "8k60_10bit_pcm_mov", "auto", 2.0);
    movQueue.StartOrResumeQueue();
    await movQueue.WaitForIdleAsync();
    Assert(movJob.Status == JobStatus.Completed && movJob.Parts[0].VideoOutputPath.EndsWith(".mov"), "8K PCM .mov 封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(movJob.Parts[0].VideoOutputPath, 7680, 4320, expectedAudioCodec: "pcm_s24le");

    string x265OutDir = Path.Combine(verifyWorkRoot, "CpuX265Out");
    var x265Queue = new JobQueueManager(hwService);
    var x265Job = x265Queue.EnqueueNewJob(presetTestInput, x265OutDir, "1080p60_8bit_mp4", "cpu_libx265", 1.0);
    x265Queue.StartOrResumeQueue();
    await x265Queue.WaitForIdleAsync();
    Assert(x265Job.Status == JobStatus.Completed && x265Job.LockedFfmpegEncoder == "libx265", "CPU libx265 保底封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(x265Job.Parts[0].VideoOutputPath, 1920, 1080);

    string av1OutDir = Path.Combine(verifyWorkRoot, "CpuSvtAv1Out");
    var av1Queue = new JobQueueManager(hwService);
    var av1Job = av1Queue.EnqueueNewJob(presetTestInput, av1OutDir, "1080p60_8bit_mp4", "cpu_libsvtav1", 1.0);
    av1Queue.StartOrResumeQueue();
    await av1Queue.WaitForIdleAsync();
    Assert(av1Job.Status == JobStatus.Completed && av1Job.LockedFfmpegEncoder == "libsvtav1", "CPU libsvtav1 保底封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(av1Job.Parts[0].VideoOutputPath, 1920, 1080);
    Console.WriteLine("  -> PCM 24-bit .mov 與 CPU x265 / SVT-AV1 全部通過！");

    // =========================================================================
    // [階段 5/9] 驗證「來源資料夾 == 輸出資料夾」防自我吞噬遞迴打包保護
    // =========================================================================
    Console.WriteLine("\n[階段 5/9] 驗證同目錄輸出防自我吞噬保護...");
    var sameDirQueue = new JobQueueManager(hwService);
    var run1 = sameDirQueue.EnqueueNewJob(presetTestInput, presetTestInput, "1080p60_8bit_mp4", "auto", 1.0);
    sameDirQueue.StartOrResumeQueue();
    await sameDirQueue.WaitForIdleAsync();
    var run2 = sameDirQueue.EnqueueNewJob(presetTestInput, presetTestInput, "1080p60_8bit_mp4", "auto", 1.0);
    sameDirQueue.StartOrResumeQueue();
    await sameDirQueue.WaitForIdleAsync();
    Assert(run2.TotalItems == 2 && run2.Status == JobStatus.Completed,
        $"第 2 次同目錄掃描必須自動排除先前產出的箱子影片 (預期 2 項，實際掃到 {run2.TotalItems} 項)！");
    Console.WriteLine("  -> 同目錄防自我吞噬保護 100% 通過！");

    // =========================================================================
    // [階段 6/9] 驗證單一子資料夾自動展開導航 + 自動分 Part
    // =========================================================================
    Console.WriteLine("\n[階段 6/9] 驗證單一子資料夾時間導航自動展開與超時長自動分 Part...");
    string singleSubRoot = Path.Combine(verifyWorkRoot, "SingleSubRoot");
    string singleSubChild = Path.Combine(singleSubRoot, "2026_北海道冬日行");
    Directory.CreateDirectory(singleSubChild);
    File.Copy(oddBracketPhoto, Path.Combine(singleSubChild, "img1.png"), true);
    File.Copy(avifPath, Path.Combine(singleSubChild, "img2.avif"), true);
    File.Copy(sarPath, Path.Combine(singleSubChild, "vid3.mp4"), true);

    string singleSubOut = Path.Combine(verifyWorkRoot, "SingleSubOut");
    var subQueue = new JobQueueManager(hwService);
    var subJob = subQueue.EnqueueNewJob(singleSubRoot, singleSubOut, "1080p60_8bit_mp4", "auto", 2.0, customMaxPartDurationSec: 4.5);
    subQueue.StartOrResumeQueue();
    await subQueue.WaitForIdleAsync();
    Assert(subJob.Parts.Count == 2, $"預期自動切為 2 個 Part，實際為 {subJob.Parts.Count}");
    Assert(subJob.Parts[0].YouTubeDescription.Contains("2026_北海道冬日行") && subJob.Parts[0].YouTubeDescription.Contains("img2.avif"),
        "單一子資料夾之 Part 應自動展開內部項目導航！");
    Console.WriteLine("  -> 自動分 Part 與單一子資料夾內部導航展開驗證通過！");

    // =========================================================================
    // [階段 7/9] 驗證 2,500 筆含複合 Emoji 之 5,000 字嚴格上限與 YouTube >=10 秒章節聚合規範
    // =========================================================================
    Console.WriteLine("\n[階段 7/9] 驗證 2,500 筆含 Emoji 之 5,000 字上限壓縮、零孤立 Surrogate 與 >=10s 章節對齊...");
    var chapterSvc = new PartSplitterAndChapterService();
    var massiveItems = Enumerable.Range(1, 2500).Select(idx => new MediaItem
    {
        Index = idx - 1,
        FileName = $"20250815_{idx:D6}_🎉👨‍👩‍👧‍👦旅遊回憶錄<高畫質測試>_{idx}.heic",
        Kind = idx % 15 == 0 ? MediaKind.Video : MediaKind.Photo,
        CaptureTime = new DateTime(2025, 8, 15, 8, 0, 0).AddSeconds(idx * 4),
        EncodedDurationSeconds = 4.0
    }).ToList();
    string massiveDesc = chapterSvc.GenerateYouTubeDescription("🎉年度典藏<測試>", "Root", 1, 2, massiveItems, useSubfolderMode: false, actualPartDurationSeconds: 10000.0);
    Assert(massiveDesc.Length <= 5000 && !massiveDesc.Contains('<') && !massiveDesc.Contains('>') && !massiveDesc.Contains('\r'),
        "必須嚴格 <= 5000 字、使用 \\n 換行且淨化尖括號");
    for (int i = 0; i < massiveDesc.Length; i++)
    {
        if (char.IsHighSurrogate(massiveDesc[i]))
        {
            Assert(i + 1 < massiveDesc.Length && char.IsLowSurrogate(massiveDesc[i + 1]), "不可出現被切斷的高位 Surrogate 亂碼！");
            i++;
        }
        else
        {
            Assert(!char.IsLowSurrogate(massiveDesc[i]), "不可出現孤立的低位 Surrogate 亂碼！");
        }
    }
    Console.WriteLine($"  -> 2,500 筆短照片聚合濃縮字數: {massiveDesc.Length} / 5000 字 (0 亂碼)，驗證通過！");

    // =========================================================================
    // [階段 8/9] 驗證多工作佇列：執行中單一任務取消移除 + 模擬斷電重開機自動接續
    // =========================================================================
    Console.WriteLine("\n[階段 8/9] 驗證多工作佇列『執行中取消移除』與『斷電重開機續傳』...");
    string qInputDir = Path.Combine(verifyWorkRoot, "QueueResumeInput");
    string qOutDir = Path.Combine(verifyWorkRoot, "QueueResumeOut");
    Directory.CreateDirectory(qInputDir);
    foreach (string p in Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).Take(6))
    {
        File.Copy(p, Path.Combine(qInputDir, Path.GetFileName(p)), true);
    }

    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);

    var qManager1 = new JobQueueManager(hwService);
    var jobToCancel = qManager1.EnqueueNewJob(qInputDir, qOutDir, "4k60_10bit_mp4", "auto", 2.0);
    var jobToKeep = qManager1.EnqueueNewJob(qInputDir, qOutDir, "4k60_10bit_mp4", "auto", 2.0);
    qManager1.StartOrResumeQueue();

    await Task.Delay(700);
    await qManager1.RemoveJobAsync(jobToCancel.JobId);
    Assert(qManager1.GetJobsSnapshot().All(j => j.JobId != jobToCancel.JobId), "執行中任務必須可立即被取消並從佇列移除");

    var swWait = Stopwatch.StartNew();
    while (jobToKeep.CompletedItems < 1 && swWait.Elapsed.TotalSeconds < 25)
    {
        await Task.Delay(250);
    }
    await qManager1.PauseQueueAsync(isShutdownAutoPause: true);
    Assert(!qManager1.Settings.WasManuallyPaused, "關機自動暫停不應標記為 WasManuallyPaused");

    var qManager2 = new JobQueueManager(hwService);
    await qManager2.InitializeAsync();
    var restored = qManager2.GetJobsSnapshot().FirstOrDefault(j => j.JobId == jobToKeep.JobId);
    Assert(restored != null && restored.CompletedItems >= 1, "重開機後必須完整保留先前已完成切片");
    qManager2.StartOrResumeQueue();
    await qManager2.WaitForIdleAsync();
    Assert(restored!.Status == JobStatus.Completed && restored.CompletedItems == 6, "斷點續傳必須完成全部 6 個切片");
    Console.WriteLine("  -> 執行中任務即時取消與跨程序斷點續傳 100% 通過！");

    // =========================================================================
    // [階段 9/9] 實測範例資料夾 SA 全量 40 個檔案 -> 240~280Mbps 最高流量 8K60 10-bit 極速流水線效能與解碼驗證
    // =========================================================================
    Console.WriteLine("\n[階段 9/9] 實測範例資料夾 SA 全量 40 個檔案 (8K 60P 240~280Mbps 最高流量 + BT.709 精確色彩)...");
    string saFullOutDir = Path.Combine(Environment.CurrentDirectory, "test_output", "SA_8K_Verified");
    if (Directory.Exists(saFullOutDir))
        Directory.Delete(saFullOutDir, recursive: true);
    Directory.CreateDirectory(saFullOutDir);

    var saSw = Stopwatch.StartNew();
    var saQueue = new JobQueueManager(hwService);
    saQueue.LogEmitted += Console.WriteLine;
    var saFullJob = saQueue.EnqueueNewJob(
        sourceFolder: sampleSaFolder,
        outputFolder: saFullOutDir,
        qualityPresetId: QualityPreset.Default.Id,
        preferredEncoderId: "auto",
        photoDurationSeconds: 3.0);
    saQueue.StartOrResumeQueue();
    await saQueue.WaitForIdleAsync();
    saSw.Stop();

    int expectedBatchTotal = hasRealSaFolder ? 40 : 14;
    Assert(saFullJob.Status == JobStatus.Completed && saFullJob.CompletedItems == expectedBatchTotal && saFullJob.FailedItems == 0,
        $"全量 {expectedBatchTotal} 檔最高流量 8K60 封裝失敗: Status={saFullJob.Status}, Completed={saFullJob.CompletedItems}, Failed={saFullJob.FailedItems}, Err={saFullJob.LastError}");

    if (hasRealSaFolder)
    {
        int i21 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_124209.jpg");
        int i22 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133614.mp4");
        int i23 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133658.mp4");
        int i24 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133713.jpg");
        Assert(i21 == 21 && i22 == 22 && i23 == 23 && i24 == 24, "SA 資料夾照片與 MP4 時區排序必須精準無誤");
    }
    else
    {
        int iv1 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133614.mp4");
        int iv2 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133658.mp4");
        Assert(iv1 == 6 && iv2 == 7, $"自包含相簿照片與影片時間軸交錯排序預期 (6,7)，實際 ({iv1},{iv2})");
    }

    var saOutPart = saFullJob.Parts[0];
    double avgMbps = (saOutPart.FileSizeBytes * 8.0) / Math.Max(1.0, saOutPart.TotalDurationSeconds) / 1_000_000.0;
    Console.WriteLine($"  -> [極速成績] 全量 {expectedBatchTotal} 檔 (含多張熱啟動批次照片 + 2部4K60影片) 總耗時: {saSw.Elapsed.TotalSeconds:F1} 秒！");
    Console.WriteLine($"  -> [最高流量] 輸出檔案大小: {saOutPart.FileSizeBytes / (1024.0 * 1024.0):F1} MB ｜ 整片實測平均流量: {avgMbps:F1} Mbps");
    await VerifyVideoStreamDualDecodeAsync(saOutPart.VideoOutputPath, 7680, 4320, decodeFirstSecondsOnly: 30);
    Console.WriteLine("  -> 8K 60P 最高流量成品通過 CPU 軟解 + D3D11VA 硬解雙重檢驗 0 錯誤！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath))
        File.Delete(PortableEnvironment.AppSettingsFilePath);

    // =========================================================================
    // [階段 10/10] 回歸防護驗證：路徑重定位邊界、跨機 10-bit 鎖定、UTF-8 5000 Bytes 嚴格防溢、
    //             動態 WebP / .png APNG 探測與跨任務防覆蓋保護
    // =========================================================================
    Console.WriteLine("\n[階段 10/10] 驗證 8 位專家稽核新增防禦矩陣 (跨機重定位、10-bit 鎖定、UTF-8 Bytes、APNG/WebP)...");

    // 10a. TryRelocatePortablePath 嚴禁無序號根目錄跨碟誤對齊 C:\
    string zDrive = @"Z:\";
    string relocatedZ = PortableEnvironment.TryRelocatePortablePath(zDrive, isDirectory: true);
    Assert(relocatedZ.Equals(zDrive, StringComparison.OrdinalIgnoreCase),
        $"不存在的磁碟根目錄 Z:\\ 不應誤重定位，實際為 {relocatedZ}");

    // 10b. StripExtendedPrefix 保留 \\?\Volume{GUID}\ 與尾端空白
    const string volumeGuidPath = @"\\?\Volume{12345678-1234-1234-1234-1234567890ab}\Photos";
    Assert(PortableEnvironment.StripExtendedPrefix(volumeGuidPath) == volumeGuidPath,
        "StripExtendedPrefix 必須完整保留 \\\\?\\Volume{GUID}\\ 前綴");

    // 10c. 跨電腦斷點續傳 10-bit Main10 硬體能力鎖定
    var locked10BitEnc = hwService.SelectBestEncoder(
        hwSummary,
        QualityPreset.Default,
        preferredEncoderId: "auto",
        requiredCodecFamily: VideoCodecFamily.Hevc,
        requiredUse10Bit: true);
    Assert(locked10BitEnc.Supports10BitForPreset(QualityPreset.Default),
        "requiredUse10Bit: true 時選出的編碼器必須具備 8K 10-bit 編碼能力");

    // 10d. 高密度中文 + ZWJ 複合 Emoji 嚴格雙上限驗證：CharCount <= 5000 且 UTF-8 Bytes <= 5000
    var denseCjkItems = Enumerable.Range(1, 450).Select(idx => new MediaItem
    {
        Index = idx - 1,
        FileName = $"20260101_{idx:D4}_北海道札幌雪祭家庭旅行極致典藏精選回憶👨‍👩‍👧‍👦🎉_{idx}.heic",
        Kind = MediaKind.Photo,
        CaptureTime = new DateTime(2026, 1, 1, 9, 0, 0).AddSeconds(idx * 15),
        EncodedDurationSeconds = 15.0
    }).ToList();
    string denseDesc = chapterSvc.GenerateYouTubeDescription(
        "👨‍👩‍👧‍👦北海道跨年極致高畫質備份典藏",
        "Hokkaido_Root",
        partNumber: 1,
        totalParts: 1,
        denseCjkItems,
        useSubfolderMode: false,
        actualPartDurationSeconds: 450 * 15.0);
    int denseUtf8Bytes = Encoding.UTF8.GetByteCount(denseDesc);
    Assert(denseDesc.Length <= 5000 && denseUtf8Bytes <= 5000,
        $"高密度中文/Emoji 說明必須同時滿足 Length<=5000 ({denseDesc.Length}) 且 UTF-8 Bytes<=5000 ({denseUtf8Bytes})");

    Console.WriteLine($"  -> UTF-8 防溢壓縮驗證通過 ({denseDesc.Length} 字元 / {denseUtf8Bytes} Bytes)，所有專家級防禦測試 100% 通過！");

    // =========================================================================
    // [階段 11/11] 跨機最高效能與零 BUG 深度實機驗證：
    //             DXGI 零 WMI 偵測、C# BT.709 Raw YUV 像素級精度 (黑=64/白=940/紅=250,409,960)、
    //             交錯掃描 1080i + Full-Range + BT.601 影片、D3D12VA 10-bit 與 .bak 斷電復原！
    // =========================================================================
    Console.WriteLine("\n[階段 11/11] 驗證 DXGI 偵測、BT.709 Raw YUV 像素精度、1080i/Full-Range/BT.601、D3D12VA 與 .bak 斷電還原...");

    // 11a. DXGI 原生偵測驗證
    string fastCpu = DxgiGpuInspector.ReadCpuNameFast();
    var dxgiAll = DxgiGpuInspector.EnumerateHardwareAdapters();
    var dxgiHw = dxgiAll.Where(a => !a.IsSoftware).ToList();
    Assert(!string.IsNullOrWhiteSpace(fastCpu) && fastCpu != "Windows x64 Processor", $"DXGI/登錄檔應讀出真實 CPU 名稱，實際={fastCpu}");
    Assert(dxgiHw.Count >= 1, "DXGI 應至少偵測到 1 張真實硬體 GPU（並自動過濾虛擬/軟體顯示卡）");
    Console.WriteLine($"  -> DXGI 極速偵測: CPU={fastCpu}, 硬體 GPU={string.Join(", ", dxgiHw.Select(g => $"[#{g.AdapterIndex} {g.Description}]"))}");

    // 11b. C# BT.709 Raw YUV 像素級精確度驗證（10-bit p010le/yuv420p10le & 8-bit nv12/yuv420p）
    var photoDec = new PhotoDecoderService();
    string colorDir = Path.Combine(verifyWorkRoot, "ColorCheck");
    Directory.CreateDirectory(colorDir);

    void WriteSolidPng(string path, byte r, byte g, byte b)
    {
        using var img = new MagickImage(MagickColor.FromRgb(r, g, b), 64, 64);
        img.Format = MagickFormat.Png24;
        img.Write(path);
    }

    string blackPng = Path.Combine(colorDir, "black.png");
    string whitePng = Path.Combine(colorDir, "white.png");
    string redPng = Path.Combine(colorDir, "red.png");
    WriteSolidPng(blackPng, 0, 0, 0);
    WriteSolidPng(whitePng, 255, 255, 255);
    WriteSolidPng(redPng, 255, 0, 0);

    (int Y, int Cb, int Cr) InspectCenterRawYuv(string pngPath, string fmt)
    {
        string outRaw = Path.Combine(colorDir, $"{Path.GetFileNameWithoutExtension(pngPath)}_{fmt}.yuv");
        bool ok = photoDec.TryRenderPhotoToRawYuv(pngPath, 64, 64, fmt, outRaw, out _, out _, out string? err);
        Assert(ok, $"TryRenderPhotoToRawYuv({fmt}) 失敗: {err}");
        byte[] bytes = File.ReadAllBytes(outRaw);
        int yCenterOffset = 32 * 64 + 32;
        if (fmt == "p010le")
        {
            int y10 = BitConverter.ToUInt16(bytes, yCenterOffset * 2) >> 6;
            int uvOff = (64 * 64 * 2) + (16 * 64 + 32) * 2;
            int cb10 = BitConverter.ToUInt16(bytes, uvOff) >> 6;
            int cr10 = BitConverter.ToUInt16(bytes, uvOff + 2) >> 6;
            return (y10, cb10, cr10);
        }
        if (fmt == "yuv420p10le")
        {
            int y10 = BitConverter.ToUInt16(bytes, yCenterOffset * 2);
            int uOff = (64 * 64 * 2) + (16 * 32 + 16) * 2;
            int vOff = (64 * 64 * 2) + (32 * 32 * 2) + (16 * 32 + 16) * 2;
            return (y10, BitConverter.ToUInt16(bytes, uOff), BitConverter.ToUInt16(bytes, vOff));
        }
        if (fmt == "nv12")
        {
            int y8 = bytes[yCenterOffset];
            int uvOff = (64 * 64) + (16 * 64 + 32);
            return (y8, bytes[uvOff], bytes[uvOff + 1]);
        }
        // yuv420p
        int y8p = bytes[yCenterOffset];
        int u8Off = (64 * 64) + (16 * 32 + 16);
        int v8Off = (64 * 64) + (32 * 32) + (16 * 32 + 16);
        return (y8p, bytes[u8Off], bytes[v8Off]);
    }

    foreach (string fmt10 in new[] { "p010le", "yuv420p10le" })
    {
        var blk = InspectCenterRawYuv(blackPng, fmt10);
        var wht = InspectCenterRawYuv(whitePng, fmt10);
        var red = InspectCenterRawYuv(redPng, fmt10);
        Assert(blk == (64, 512, 512), $"{fmt10} 純黑預期 (64,512,512)，實際 {blk}");
        Assert(wht == (940, 512, 512), $"{fmt10} 純白預期 (940,512,512)，實際 {wht}");
        Assert(red == (250, 409, 960), $"{fmt10} 純紅預期 (250,409,960)，實際 {red}");
    }
    foreach (string fmt8 in new[] { "nv12", "yuv420p" })
    {
        var blk = InspectCenterRawYuv(blackPng, fmt8);
        var wht = InspectCenterRawYuv(whitePng, fmt8);
        var red = InspectCenterRawYuv(redPng, fmt8);
        Assert(blk == (16, 128, 128), $"{fmt8} 純黑預期 (16,128,128)，實際 {blk}");
        Assert(wht == (235, 128, 128), $"{fmt8} 純白預期 (235,128,128)，實際 {wht}");
        Assert(red == (63, 102, 240), $"{fmt8} 純紅預期 (63,102,240)，實際 {red}");
    }
    Console.WriteLine("  -> BT.709 電視範圍 10-bit (黑=64/白=940/紅=250,409,960) 與 8-bit 4 種格式像素級 100% 精確通過！");

    // 11c. 交錯掃描 1080i + Full-Range + BT.601 影片實測
    string advVidDir = Path.Combine(verifyWorkRoot, "AdvVideoIn");
    string advVidOut = Path.Combine(verifyWorkRoot, "AdvVideoOut");
    Directory.CreateDirectory(advVidDir);

    string interlacePath = Path.Combine(advVidDir, "20260101_100001_interlaced_1080i.mp4");
    var rInt = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "testsrc2=s=1280x720:r=60",
        "-vf", "interlace,setfield=tff", "-c:v", "libx264", "-flags", "+ildct+ilme", "-x264-params", "tff=1", "-pix_fmt", "yuv420p", interlacePath
    ]);
    Assert(rInt.ExitCode == 0, $"產生交錯掃描測試影片失敗: {rInt.StandardError}");

    string fullRangeBt601Path = Path.Combine(advVidDir, "20260101_100002_fullrange_bt601.mp4");
    var rFr = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.8", "-i", "testsrc2=s=1280x720:r=24",
        "-c:v", "libx264", "-pix_fmt", "yuvj420p", "-color_range", "pc", "-colorspace", "smpte170m", fullRangeBt601Path
    ]);
    Assert(rFr.ExitCode == 0, "產生 Full-Range BT.601 測試影片失敗");

    var advQueue = new JobQueueManager(hwService);
    var advJob = advQueue.EnqueueNewJob(advVidDir, advVidOut, "1080p60_8bit_mp4", "auto", 1.0);
    advQueue.StartOrResumeQueue();
    await advQueue.WaitForIdleAsync();
    Assert(advJob.Status == JobStatus.Completed && advJob.CompletedItems == 2 && advJob.FailedItems == 0,
        $"交錯/Full-Range 影片轉碼失敗: {advJob.LastError}");
    await VerifyVideoStreamDualDecodeAsync(advJob.Parts[0].VideoOutputPath, 1920, 1080);

    // 11d. DirectX 12 10-bit 通用硬體編碼實測（若本機支援 hevc_d3d12va）
    if (hwSummary.AvailableEncoders.Any(e => e.Id == "ms_hevc_d3d12va"))
    {
        string d12Out = Path.Combine(verifyWorkRoot, "D3d12Out");
        var d12Queue = new JobQueueManager(hwService);
        var d12Job = d12Queue.EnqueueNewJob(presetTestInput, d12Out, "4k60_10bit_mp4", "ms_hevc_d3d12va", 1.0);
        d12Queue.StartOrResumeQueue();
        await d12Queue.WaitForIdleAsync();
        Assert(d12Job.Status == JobStatus.Completed && d12Job.LockedFfmpegEncoder == "hevc_d3d12va",
            $"hevc_d3d12va 4K 10-bit 封裝失敗: {d12Job.LastError}");
        await VerifyVideoStreamDualDecodeAsync(d12Job.Parts[0].VideoOutputPath, 3840, 2160);
        Console.WriteLine("  -> DirectX 12 (hevc_d3d12va) 4K 10-bit 實機編碼與雙解碼 100% 通過！");
    }

    // 11e. 斷電損毀主檔自動從 .bak 還原佇列進度測試
    var bakMgr1 = new JobQueueManager(hwService);
    var bakJob = bakMgr1.EnqueueNewJob(advVidDir, advVidOut, "1080p60_8bit_mp4", "auto", 1.0);
    await bakMgr1.SaveQueueStateAsync(throttled: false);
    await bakMgr1.SaveQueueStateAsync(throttled: false); // 第二次寫入確保產生 .bak
    Assert(File.Exists(PortableEnvironment.QueueStateBackupFilePath), "必須產生斷電備援檔 queue_state.json.bak");
    File.WriteAllBytes(PortableEnvironment.QueueStateFilePath, new byte[64]); // 模擬斷電歸零損毀主檔！
    var bakMgr2 = new JobQueueManager(hwService);
    await bakMgr2.InitializeAsync();
    Assert(bakMgr2.GetJobsSnapshot().Any(j => j.JobId == bakJob.JobId), "主檔損毀歸零時必須自動從 .bak 還原全部任務！");
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
    Console.WriteLine("  -> .bak 斷電自動復原、1080i 去交錯、Full-Range BT.601 校正與所有跨機防禦全部 100% 通過！");
    }

    // =========================================================================
    // [階段 12/14] 全格式終極相容（錯誤副檔名 / QOI / JP2 / EXR / SVG / ProRes 4444 Alpha / Display P3 / 10-bit 4:2:2 / IVF / SoXR 44.1kHz）與 8K 10-bit 客觀 PSNR 保真驗證
    // =========================================================================
    if (!onlyStage13 && !onlyStage14 && !onlyStage15 && !onlyStage16 && !onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    Console.WriteLine("\n[階段 12/14] 實測全格式終極相容、錯誤副檔名自動修復、廣色域/Alpha 影片與 8K 10-bit 客觀 PSNR 保真度...");
    if (bestEnc.Vendor == GpuVendor.Intel)
    {
        Assert(bestEnc.SupportsEnhancedQuality, "Intel UHD 770 / 現代 QSV 必須成功探測並啟用進階最高保真模式 (SupportsEnhancedQuality=true)");
    }

    string s12In = Path.Combine(verifyWorkRoot, "Stage12_UniversalFormatsIn");
    string s12Out = Path.Combine(verifyWorkRoot, "Stage12_UniversalFormatsOut");
    Directory.CreateDirectory(s12In);

    // 12a. 錯誤副檔名自動容錯修復：透過串流寫入真實 WebP (RIFF/WEBP) 與真實 PNG (\x89PNG) 位元組卻命名為 .jpg（模擬通訊軟體與瀏覽器下載檔）
    string misnamedWebpAsJpg = Path.Combine(s12In, "20260201_100001_webp_as_jpg.jpg");
    using (var wImg = new MagickImage("xc:#22AA66", 1280, 720))
    using (var wFs = File.Create(misnamedWebpAsJpg))
    {
        wImg.Write(wFs, MagickFormat.WebP);
    }
    byte[] webpMagic = File.ReadAllBytes(misnamedWebpAsJpg);
    Assert(webpMagic.Length > 12 && webpMagic[0] == 'R' && webpMagic[1] == 'I' && webpMagic[8] == 'W' && webpMagic[9] == 'E',
        "測試素材 12a 必須為真實 RIFF/WEBP 魔術位元組");

    string misnamedPngAsJpg = Path.Combine(s12In, "20260201_100002_png_as_jpg.jpg");
    using (var pImg = new MagickImage("xc:#3366DD", 1280, 720))
    using (var pFs = File.Create(misnamedPngAsJpg))
    {
        pImg.Write(pFs, MagickFormat.Png);
    }
    byte[] pngMagic = File.ReadAllBytes(misnamedPngAsJpg);
    Assert(pngMagic.Length > 8 && pngMagic[0] == 0x89 && pngMagic[1] == 0x50 && pngMagic[2] == 0x4E && pngMagic[3] == 0x47,
        "測試素材 12a 必須為真實 PNG 魔術位元組");

    // 12b. QOI / JPEG 2000 (.jp2) / OpenEXR HDR (.exr) / 向量 SVG (.svg) / 16-bit PPM (.ppm)
    string qoiPath = Path.Combine(s12In, "20260201_100003_sample.qoi");
    var rQoi = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-i", "testsrc2=s=1280x720:d=0.04", "-frames:v", "1", qoiPath
    ]);
    Assert(rQoi.ExitCode == 0, $"產生 QOI 失敗: {rQoi.StandardError}");

    string jp2Path = Path.Combine(s12In, "20260201_100004_sample.jp2");
    var rJp2 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-i", "testsrc2=s=1280x720:d=0.04", "-frames:v", "1", "-c:v", "libopenjpeg", jp2Path
    ]);
    Assert(rJp2.ExitCode == 0, $"產生 JP2 失敗: {rJp2.StandardError}");

    string exrPath = Path.Combine(s12In, "20260201_100005_linear_hdr.exr");
    var rExr = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-i", "testsrc2=s=1280x720:d=0.04", "-frames:v", "1", "-c:v", "exr", exrPath
    ]);
    Assert(rExr.ExitCode == 0, $"產生 OpenEXR 失敗: {rExr.StandardError}");

    string svgPath = Path.Combine(s12In, "20260201_100006_vector.svg");
    File.WriteAllText(svgPath,
        """
        <svg xmlns="http://www.w3.org/2000/svg" width="640" height="360" viewBox="0 0 640 360">
          <rect width="640" height="360" fill="#102030"/>
          <circle cx="320" cy="180" r="120" fill="#FF7722" stroke="#FFFFFF" stroke-width="10"/>
          <polygon points="320,80 400,240 240,240" fill="#22DDAA"/>
        </svg>
        """,
        PortableEnvironment.Utf8NoBom);

    string ppm16Path = Path.Combine(s12In, "20260201_100007_16bit.ppm");
    using (var ppmImg = new MagickImage("gradient:#113355-#EEAA33", 1280, 720))
    {
        ppmImg.Depth = 16;
        ppmImg.Format = MagickFormat.Ppm;
        ppmImg.Write(ppm16Path);
    }

    // 12c. ProRes 4444 10-bit Alpha (.mov, yuva444p10le) + 44.1kHz 音訊 (測試 16-bit Alpha 預乘 + SoXR 28-bit 44.1kHz->48kHz 重取樣)
    string proresAlphaPath = Path.Combine(s12In, "20260201_100008_prores4444_alpha.mov");
    var rProRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.6", "-i", "testsrc2=s=1280x720:r=30,format=yuva444p10le",
        "-f", "lavfi", "-t", "0.6", "-i", "sine=frequency=880:sample_rate=44100",
        "-c:v", "prores_ks", "-profile:v", "4444", "-pix_fmt", "yuva444p10le",
        "-c:a", "pcm_s16le", "-ar", "44100", "-ac", "2", proresAlphaPath
    ]);
    Assert(rProRes.ExitCode == 0, $"產生 ProRes 4444 Alpha 測試影片失敗: {rProRes.StandardError}");

    // 12d. Display P3 廣色域 SDR 影片 (smpte432 -> zscale BT.709 精準色域轉換)
    string p3SdrPath = Path.Combine(s12In, "20260201_100009_display_p3_sdr.mp4");
    var rP3 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.6", "-i", "testsrc2=s=1280x720:r=30",
        "-f", "lavfi", "-t", "0.6", "-i", "sine=frequency=523:sample_rate=48000",
        "-c:v", "libx264", "-pix_fmt", "yuv420p",
        "-color_primaries", "smpte432", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv",
        "-c:a", "aac", "-b:a", "192k", p3SdrPath
    ]);
    Assert(rP3.ExitCode == 0, $"產生 Display P3 SDR 測試影片失敗: {rP3.StandardError}");

    // 12e. 專業 10-bit 4:2:2 HEVC 攝影機片段 (驗證 SourcePixFmt 偵測與全精度零截斷轉碼)
    string yuv422Path = Path.Combine(s12In, "20260201_100010_hevc_422_10bit.mov");
    var r422 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.6", "-i", "testsrc2=s=1280x720:r=30",
        "-c:v", "libx265", "-preset", "ultrafast", "-pix_fmt", "yuv422p10le", "-x265-params", "log-level=error",
        yuv422Path
    ]);
    Assert(r422.ExitCode == 0, $"產生 10-bit 4:2:2 HEVC 失敗: {r422.StandardError}");

    // 12f. 原始 AV1 IVF 位元流 (.ivf)
    string ivfPath = Path.Combine(s12In, "20260201_100011_av1_stream.ivf");
    var rIvf = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "0.5", "-i", "testsrc2=s=640x360:r=30",
        "-c:v", "libsvtav1", "-preset", "11", "-pix_fmt", "yuv420p", ivfPath
    ]);
    Assert(rIvf.ExitCode == 0, $"產生 AV1 IVF 失敗: {rIvf.StandardError}");

    // 驗證掃描器正確辨識全部 11 筆特殊格式與專業像素格式 SourcePixFmt
    var s12Scanner = new MediaScannerService();
    var s12Scanned = await s12Scanner.ScanFolderAsync(s12In, 36000);
    Assert(s12Scanned.Count == 11, $"階段 12 預期掃描到 11 筆全格式素材，實際 {s12Scanned.Count}");
    var proresItem = s12Scanned.First(i => i.FileName.Contains("prores4444_alpha"));
    var yuv422Item = s12Scanned.First(i => i.FileName.Contains("hevc_422_10bit"));
    Assert(proresItem.SourcePixFmt.StartsWith("yuva444p", StringComparison.OrdinalIgnoreCase),
        $"ProRes 4444 Alpha 像素格式偵測異常: '{proresItem.SourcePixFmt}'");
    Assert(yuv422Item.SourcePixFmt.Contains("422", StringComparison.OrdinalIgnoreCase),
        $"10-bit 4:2:2 像素格式偵測異常: '{yuv422Item.SourcePixFmt}'");

    // 12g. 全部 11 筆素材直通真實 8K 60P 10-bit 硬體加速管線並雙重嚴格解碼驗證！
    var s12Queue = new JobQueueManager(hwService);
    var s12Job = s12Queue.EnqueueNewJob(s12In, s12Out, QualityPreset.Default.Id, "auto", 1.0);
    s12Queue.StartOrResumeQueue();
    await s12Queue.WaitForIdleAsync();
    Assert(s12Job.Status == JobStatus.Completed && s12Job.CompletedItems == 11 && s12Job.FailedItems == 0,
        $"階段 12 全格式 8K 10-bit 封裝失敗: {s12Job.LastError}");
    await VerifyVideoStreamDualDecodeAsync(s12Job.Parts[0].VideoOutputPath, 7680, 4320, "aac");
    Console.WriteLine("  -> 11 種極限格式（誤植副檔名 WebP/PNG、QOI、JP2、OpenEXR、SVG 8K向量、16-bit PPM、ProRes 4444 Alpha + SoXR 44.1kHz、Display P3 SDR、10-bit 4:2:2、AV1 IVF）8K 10-bit 封裝與雙解碼 100% 通過！");

    // 12h. 8K 10-bit 客觀 PSNR 保真度實測（比對原始精準 BT.709 Raw YUV 參考幀與編碼輸出解碼幀）
    string psnrRefPhoto = Path.Combine(verifyWorkRoot, "psnr_8k_testsrc.png");
    var rRefPng = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-i", "testsrc2=s=7680x4320:d=0.04", "-frames:v", "1", psnrRefPhoto
    ]);
    Assert(rRefPng.ExitCode == 0, $"產生 8K PSNR 參考圖失敗: {rRefPng.StandardError}");

    string psnrRefYuv = Path.Combine(verifyWorkRoot, "psnr_ref_8k.yuv");
    string psnrSegDir = Path.Combine(verifyWorkRoot, "PsnrSegOut");
    string targetPixFmt = SegmentTranscoderService.GetTargetPixelFormat(bestEnc, use10Bit: bestEnc.Supports8K10Bit);
    var s12PhotoDecoder = new PhotoDecoderService();
    bool rawRefOk = s12PhotoDecoder.TryRenderPhotoToRawYuv(psnrRefPhoto, 7680, 4320, targetPixFmt, psnrRefYuv, out _, out _, out string? rawErr);
    Assert(rawRefOk, $"8K PSNR 參考 Raw YUV 生成失敗: {rawErr}");

    var psnrTranscoder = new SegmentTranscoderService();
    var psnrItem = new MediaItem
    {
        Index = 0,
        FullPath = psnrRefPhoto,
        RelativePath = "psnr_8k_testsrc.png",
        FileName = "psnr_8k_testsrc.png",
        Kind = MediaKind.Photo,
        SegmentFileName = "seg_psnr_8k.mp4"
    };
    var swPsnr = Stopwatch.StartNew();
    var psnrOutcome = await psnrTranscoder.TranscodeItemAsync(
        psnrItem, QualityPreset.Default, bestEnc, bestEnc.Supports8K10Bit,
        photoDurationSeconds: 1.0, psnrSegDir, CancellationToken.None);
    swPsnr.Stop();

    string psnrEncodedPath = Path.Combine(psnrSegDir, psnrOutcome.SegmentFileName);
    var psnrRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-hide_banner",
        "-f", "rawvideo", "-pix_fmt", targetPixFmt, "-s", "7680x4320", "-framerate", "60", "-i", psnrRefYuv,
        "-t", "0.05", "-i", psnrEncodedPath,
        "-lavfi", "[0:v]setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,format=yuv420p10le[ref];[1:v]select=eq(n\\,0),format=yuv420p10le[enc];[enc][ref]psnr",
        "-frames:v", "1", "-f", "null", "-"
    ]);
    Assert(psnrRes.ExitCode == 0, $"8K PSNR 量測失敗: {psnrRes.StandardError}");
    var psnrMatch = System.Text.RegularExpressions.Regex.Match(psnrRes.StandardError, @"average:(?<avg>\d+(?:\.\d+)?|inf)");
    Assert(psnrMatch.Success, $"無法解析 8K PSNR 數據: {psnrRes.StandardError}");
    string avgStr = psnrMatch.Groups["avg"].Value;
    double psnrAvg = avgStr.Equals("inf", StringComparison.OrdinalIgnoreCase)
        ? 99.99
        : double.Parse(avgStr, System.Globalization.CultureInfo.InvariantCulture);
    Console.WriteLine($"  -> 8K 10-bit 客觀保真度實測 ({bestEnc.FfmpegEncoderName}): PSNR = {psnrAvg:F2} dB (編碼耗時 {swPsnr.ElapsedMilliseconds} ms)");
    Assert(psnrAvg >= 43.0, $"8K 10-bit 客觀保真度 PSNR ({psnrAvg:F2} dB) 低於最高保真門檻 43.0 dB！");
    }

    if (!onlyStage14 && !onlyStage15 && !onlyStage16 && !onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 13/14] 光碟 .VOB / .ISO 零複製直讀、各式通話錄音/語音檔極速典藏卡片、垃圾檔防誤抓、民國年排序與「分 Part 滾動合併即時釋放暫存」實測
    // =========================================================================
    Console.WriteLine("\n[階段 13/14] 實測光碟 .VOB / ISO-9660+Joliet 零複製讀取、5 種通話錄音極速封裝、垃圾檔過濾與分 Part 滾動合併即時釋放暫存...");

    // 13a. 台灣民國年與光碟日期推算驗證
    Assert(MediaScannerService.TryParseDateOnlyOrRocFromText("81.11~82.02.18_家庭生活影片_1", out DateTime roc81) && roc81.Year == 1992 && roc81.Month == 11,
        $"民國 81.11 應解析為 1992-11，實際: {roc81}");
    Assert(MediaScannerService.TryParseDateOnlyOrRocFromText("94.09.20~95.02.03_家庭旅遊", out DateTime roc94) && roc94.Year == 2005 && roc94.Month == 9 && roc94.Day == 20,
        $"民國 94.09.20 應解析為 2005-09-20，實際: {roc94}");
    Assert(MediaScannerService.TryParseDateOnlyOrRocFromText("1992-11~1992-02-18 生活點滴-1", out DateTime w1992) && w1992.Year == 1992 && w1992.Month == 11,
        $"西元 1992-11 應解析為 1992-11，實際: {w1992}");

    string s13In = Path.Combine(verifyWorkRoot, "Stage13_DiscAudioRollingIn");
    string s13Out = Path.Combine(verifyWorkRoot, "Stage13_DiscAudioRollingOut");
    string s13Scratch = Path.Combine(verifyWorkRoot, "Stage13_BuildIsoSrc");
    Directory.CreateDirectory(s13In);
    Directory.CreateDirectory(s13Scratch);

    // 產生真實 DVD MPEG-2 720x480 交錯掃描 (tff, SAR 8:9) + AC-3 立體聲 VOB 檔案
    string dvdVobTemplate = Path.Combine(s13Scratch, "VTS_01_1.VOB");
    var rVob = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.6", "-i", "testsrc2=s=720x480:r=60",
        "-f", "lavfi", "-t", "1.6", "-i", "sine=frequency=440:sample_rate=48000",
        "-vf", "interlace,setfield=tff,setsar=8/9",
        "-c:v", "mpeg2video", "-b:v", "4000k", "-flags", "+ildct+ilme",
        "-c:a", "ac3", "-b:a", "192k", "-ar", "48000", "-ac", "2",
        "-f", "vob", dvdVobTemplate
    ]);
    Assert(rVob.ExitCode == 0, $"產生 DVD VOB 測試檔失敗: {rVob.StandardError}");

    // 產生真實中文檔名照片與 MP3 語音檔供打包進 ISO-9660 + Joliet 光碟映像
    string isoJpgTemplate = Path.Combine(s13Scratch, "家庭照片.jpg");
    using (var isoImg = new MagickImage("xc:#3388BB", 1280, 720))
    {
        isoImg.Format = MagickFormat.Jpg;
        isoImg.Write(isoJpgTemplate);
    }

    string isoMp3Template = Path.Combine(s13Scratch, "童年對話.mp3");
    var rIsoMp3 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.4", "-i", "sine=frequency=660:sample_rate=44100",
        "-c:a", "libmp3lame", "-b:a", "192k", isoMp3Template
    ]);
    Assert(rIsoMp3.ExitCode == 0, $"產生 ISO 內 MP3 失敗: {rIsoMp3.StandardError}");

    // 組建真實二進位 ISO-9660 + Joliet (UTF-16BE 中文) 光碟映像（內含 VOB 主片 + 應忽略的選單 VIDEO_TS.VOB + 中文照片 + MP3 + 應忽略的 DATA1.HDR 與 OS.DAT）
    string testIsoPath = Path.Combine(s13In, "1992-11_童年光碟備份.iso");
    byte[] fakeInstallShieldHdr = [(byte)'I', (byte)'S', (byte)'c', (byte)'(', 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
    byte[] fakeNonVideoDat = Encoding.ASCII.GetBytes("NON_VIDEO_INSTALLSHIELD_DATA_PAYLOAD_1234567890");
    byte[] fakeMenuVob = new byte[65536];
    BuildSyntheticIso9660JolietImage(testIsoPath, [
        ("VIDEO_TS/VIDEO_TS.VOB", fakeMenuVob),
        ("VIDEO_TS/VTS_01_1.VOB", File.ReadAllBytes(dvdVobTemplate)),
        ("DCIM/家庭照片.jpg", File.ReadAllBytes(isoJpgTemplate)),
        ("錄音備忘/童年對話.mp3", File.ReadAllBytes(isoMp3Template)),
        ("SETUP/DATA1.HDR", fakeInstallShieldHdr),
        ("SETUP/OS.DAT", fakeNonVideoDat)
    ]);

    Assert(OpticalDiscImageReader.IsRecognizedOpticalDiscImage(testIsoPath), "自建 ISO-9660+Joliet 映像必須被正確辨識");
    var isoEntries = OpticalDiscImageReader.EnumerateEntries(testIsoPath);
    Assert(isoEntries.Count == 6 && isoEntries.Any(e => e.FileName == "家庭照片.jpg"),
        $"ISO 應列舉 6 筆含中文檔名項目，實際 {isoEntries.Count}");

    // 13b. 建立鬆散光碟資料夾 (民國 81.11 DVD VOB + 選單 VOB)、Konica 相片光碟資料夾 (含按鈕垃圾)、InstallShield 垃圾與 5 種通話錄音
    string looseDvdDir = Path.Combine(s13In, "81.11_家庭生活錄影", "VIDEO_TS");
    Directory.CreateDirectory(looseDvdDir);
    File.Copy(dvdVobTemplate, Path.Combine(looseDvdDir, "VTS_01_1.VOB"), true);
    File.WriteAllBytes(Path.Combine(looseDvdDir, "VIDEO_TS.VOB"), fakeMenuVob); // 必須自動略過選單 VOB

    string konicaDir = Path.Combine(s13In, "94.05.01_相片光碟");
    Directory.CreateDirectory(Path.Combine(konicaDir, "DCIM"));
    Directory.CreateDirectory(Path.Combine(konicaDir, "BTN"));
    Directory.CreateDirectory(Path.Combine(konicaDir, "SETUP"));
    File.WriteAllText(Path.Combine(konicaDir, "AUTORUN.INF"), "[autorun]\nopen=KONICA.EXE\n");
    File.Copy(isoJpgTemplate, Path.Combine(konicaDir, "DCIM", "IMG_0001.JPG"), true);
    using (var btnBmp = new MagickImage("xc:#FF0000", 32, 32))
    {
        btnBmp.Format = MagickFormat.Bmp3;
        btnBmp.Write(Path.Combine(konicaDir, "BTN", "OK.BMP")); // Konica 按鈕圖示必須自動略過
    }
    File.WriteAllBytes(Path.Combine(konicaDir, "SETUP", "DATA1.HDR"), fakeInstallShieldHdr); // 必須自動略過
    File.WriteAllBytes(Path.Combine(konicaDir, "SETUP", "OS.DAT"), fakeNonVideoDat);          // 必須自動略過

    string voiceDir = Path.Combine(s13In, "2024_通話錄音與語音");
    Directory.CreateDirectory(voiceDir);

    // 5 種真實手機通話錄音與語音格式：M4A / AMR-NB(8kHz單聲道) / WAV(16kHz單聲道) / OPUS / FLAC
    var voiceCommands = new (string FileName, string[] ExtraArgs)[]
    {
        ("Call_20240512_183001.m4a", ["-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=440:sample_rate=44100", "-c:a", "aac", "-b:a", "128k", "-ac", "1"]),
        ("通話錄音_20240512_183100.amr", ["-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=500:sample_rate=8000", "-c:a", "libopencore_amrnb", "-ar", "8000", "-ac", "1", "-b:a", "12.2k"]),
        ("語音備忘_20240512_183200.wav", ["-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=600:sample_rate=16000", "-c:a", "pcm_s16le", "-ar", "16000", "-ac", "1"]),
        ("LINE語音_20240512_183300.opus", ["-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=700:sample_rate=48000", "-c:a", "libopus", "-b:a", "64k", "-ac", "1"]),
        ("高音質錄音_20240512_183400.flac", ["-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=800:sample_rate=44100", "-c:a", "flac", "-ac", "2"])
    };
    int createdVoiceCount = 0;
    foreach (var vc in voiceCommands)
    {
        string outVoice = Path.Combine(voiceDir, vc.FileName);
        var vArgs = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        vArgs.AddRange(vc.ExtraArgs);
        vArgs.Add(outVoice);
        var vr = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, vArgs);
        if (vr.ExitCode == 0 && File.Exists(outVoice))
        {
            createdVoiceCount++;
        }
        else if (vc.FileName.EndsWith(".amr", StringComparison.OrdinalIgnoreCase))
        {
            // 若 FFmpeg 僅有 amrnb 解碼器而無 libopencore_amrnb 編碼器，改用內建 mp2 / wma 測另一種錄音格式並維持 5 種
            string altVoice = Path.Combine(voiceDir, "通話錄音_20240512_183100.wma");
            var altRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=500:sample_rate=22050",
                "-c:a", "wmav2", "-b:a", "128k", "-ac", "1", altVoice
            ]);
            Assert(altRes.ExitCode == 0, $"產生替代錄音測試檔失敗: {altRes.StandardError}");
            createdVoiceCount++;
        }
        else
        {
            Assert(false, $"產生錄音測試檔 {vc.FileName} 失敗: {vr.StandardError}");
        }
    }
    Assert(createdVoiceCount == 5, "必須成功產生 5 種錄音格式測試檔");

    // 驗證掃描器精準辨識 10 筆真實媒體（ISO 內 3 筆 + 鬆散 VOB 1 筆 + Konica DCIM 1 筆 + 5 種錄音），並 100% 排除全部垃圾檔！
    var s13Scanner = new MediaScannerService();
    var s13Scanned = await s13Scanner.ScanFolderAsync(s13In, 36000);
    Assert(s13Scanned.Count == 10,
        $"階段 13 預期掃描到 10 筆純淨媒體（已排除選單 VOB、Konica 按鈕、InstallShield HDR 與 OS.DAT），實際 {s13Scanned.Count}: {string.Join(", ", s13Scanned.Select(x => x.FileName))}");
    Assert(s13Scanned.Count(x => x.IsInsideContainer) == 3, "應從 ISO 零複製解析出 3 筆媒體 (VOB + 中文JPG + MP3)");
    Assert(s13Scanned.Count(x => x.Kind == MediaKind.Audio) == 6, "應偵測出 6 筆錄音檔 (ISO內MP3 + 5種通話/語音)");
    Assert(s13Scanned[0].CaptureTime.Year == 1992 && s13Scanned[^1].CaptureTime.Year == 2024,
        $"跨年代時間軸排序異常：首筆 {s13Scanned[0].CaptureTime:yyyy-MM-dd}，末筆 {s13Scanned[^1].CaptureTime:yyyy-MM-dd}");

    // 13c. 全程啟動「分 Part 滾動合併與即時清理暫存」實測（設定單 Part 上限 5.0 秒強制切成 3+ Parts！）
    var s13Logs = new List<string>();
    var s13Queue = new JobQueueManager(hwService);
    s13Queue.LogEmitted += msg => { lock (s13Logs) { s13Logs.Add(msg); } };
    var s13Job = s13Queue.EnqueueNewJob(
        s13In, s13Out, "4k60_10bit_mp4", "auto",
        photoDurationSeconds: 1.5,
        customMaxPartDurationSec: 5.0,
        cleanCacheOnComplete: true);
    s13Queue.StartOrResumeQueue();
    await s13Queue.WaitForIdleAsync();

    Assert(s13Job.Status == JobStatus.Completed && s13Job.CompletedItems == 10 && s13Job.FailedItems == 0,
        $"階段 13 光碟/ISO/錄音/滾動合併任務失敗: {s13Job.LastError}");
    Assert(s13Job.Parts.Count >= 3, $"設定 5 秒單 Part 應切出至少 3 個 Part，實際 {s13Job.Parts.Count}");
    Assert(s13Logs.Any(l => l.Contains("[分卷即時釋放]")),
        "多 Part 任務於 CleanCacheOnComplete=true 時必須實際觸發「分卷即時釋放」即時刪除已合併切片！");
    Assert(s13Job.Items.All(i => i.SegmentCleanedAfterPartMerge),
        "全部項目的滾動清理標記 SegmentCleanedAfterPartMerge 應皆為 true");

    // 驗證每一個分 Part 皆通過 CPU 軟解 + D3D11VA 硬解 0 錯誤，YouTube 說明導航含錄音與正確總集數 Part X/N，且同步產出 .srt / 完整清單 TXT & CSV！
    bool anyDescHasAudioTag = false;
    foreach (PartResult part in s13Job.Parts)
    {
        Assert(part.TotalParts == s13Job.Parts.Count, $"Part {part.PartNumber} TotalParts 預期 {s13Job.Parts.Count}，實際 {part.TotalParts}");
        Assert(part.YouTubeDescription.Contains($"Part {part.PartNumber}/{s13Job.Parts.Count}"),
            $"Part {part.PartNumber} YouTube 說明標頭總集數未同步更新");
        Assert(File.Exists(part.SrtSubtitlePath), $"Part {part.PartNumber} 缺少同名 .srt 字幕檔: {part.SrtSubtitlePath}");
        Assert(Path.GetFileNameWithoutExtension(part.SrtSubtitlePath).Equals(Path.GetFileNameWithoutExtension(part.VideoOutputPath), StringComparison.OrdinalIgnoreCase),
            $"Part {part.PartNumber} .srt 必須與主影片完全同名以支援播放器自動掛載！");
        Assert(File.Exists(part.FullTimelineTxtPath), $"Part {part.PartNumber} 缺少完整時間軸 TXT 清單");
        Assert(File.Exists(part.FullTimelineCsvPath), $"Part {part.PartNumber} 缺少完整時間軸 CSV 清單");
        byte[] csvHead = File.ReadAllBytes(part.FullTimelineCsvPath);
        Assert(csvHead.Length >= 3 && csvHead[0] == 0xEF && csvHead[1] == 0xBB && csvHead[2] == 0xBF,
            "完整時間軸 CSV 必須含 UTF-8 BOM 以防 Windows Excel 開啟中文亂碼");
        byte[] srtBytes = File.ReadAllBytes(part.SrtSubtitlePath);
        Assert(!(srtBytes.Length >= 3 && srtBytes[0] == 0xEF && srtBytes[1] == 0xBB && srtBytes[2] == 0xBF),
            ".srt 字幕檔必須為 UTF-8 無 BOM 以符合 YouTube captions.insert 規範");
        var srtParse = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-hide_banner", "-loglevel", "error", "-i", PortableEnvironment.ToFfmpegFileUrl(part.SrtSubtitlePath), "-f", "webvtt", "-"
        ]);
        Assert(srtParse.ExitCode == 0 && string.IsNullOrWhiteSpace(srtParse.StandardError) && srtParse.StandardOutput.Contains("WEBVTT"),
            $"FFmpeg 解析 Part {part.PartNumber} .srt 字幕失敗: {srtParse.StandardError}");

        if (part.YouTubeDescription.Contains("段錄音"))
            anyDescHasAudioTag = true;
        await VerifyVideoStreamDualDecodeAsync(part.VideoOutputPath, 3840, 2160, "aac");
    }
    Assert(anyDescHasAudioTag, "YouTube 說明摘要必須正確顯示『段錄音』統計資訊");
    Console.WriteLine($"  -> 光碟 VOB / ISO-9660+Joliet 零複製 / 6 筆通話錄音極速封裝 / 分 Part 滾動合併 ({s13Job.Parts.Count} Parts) + SRT/TXT/CSV 與即時暫存清理 100% 通過！");
    }

    if (!onlyStage15 && !onlyStage16 && !onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 14/15] 250 筆巨量零遺漏 SRT／TXT／CSV 驗證 + 真實本機 HTTP YouTube Data API v3 極速斷點續傳（OAuth PKCE / DPAPI / 401 權杖續期 / 503 斷線 308 續傳 / multipart SRT 字幕 / SHA-256 位元一致）
    // =========================================================================
    Console.WriteLine("\n[階段 14/15] 實測 250 筆零遺漏 SRT／完整時間軸清單與真實本機 HTTP YouTube Data API v3 極速斷點續傳協定...");
    await RunStage14SrtAndYouTubeApiProtocolTestAsync(verifyWorkRoot);
    }

    if (!onlyStage16 && !onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 15/17] 彈性空間調度實測：每 Part 自動暫停 -> 清除暫存 -> 刪本機 Part01 釋放空間 -> 跨重啟續作 Part02（絕不重做 Part01）-> 檔案總管手動刪 Part02 -> 完卷 Part03 + 手動「提前封裝已轉切片」
    // =========================================================================
    Console.WriteLine("\n[階段 15/17] 實測每 Part 自動暫停、刪除已上傳 Part 釋放空間後續作（絕不重轉）與手動提前成卷...");
    await RunStage15FlexibleSpaceResumeTestAsync(verifyWorkRoot, hwService);
    }

    if (!onlyStage17 && !onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 16/18] 損毀檔不卡死提前滾動合併 + 手動逐卷提前封裝 + 截斷 JPEG 容錯搶救 + 大記憶體零 SSD 寫入 Raw YUV 位元一致驗證
    // =========================================================================
    Console.WriteLine("\n[階段 16/18] 實測含損毀檔之滾動合併／手動多卷釋放、截斷圖搶救與大記憶體零 SSD 寫入緩衝池...");
    await RunStage16FailedSkipAndRamPoolTestAsync(verifyWorkRoot, hwService);
    }

    if (!onlyStage18 && !onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 17/18] 單趟 -moov_size 快啟（免二次重寫 SSD）+ 純 C# 零子程序 MP4 時長精準對照 + 指定單卷獨立重做（已刪檔補做、不影響他卷與暫停態補做）
    // =========================================================================
    Console.WriteLine("\n[階段 17/18] 實測單趟 -moov_size 快啟、純 C# 時長解析與指定單卷獨立重做 (RebuildSpecificPartAsync)...");
    await RunStage17SinglePartRebuildAndFastStartTestAsync(verifyWorkRoot, hwService);
    }

    if (!onlyStage19 && !onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 18/20] 極致大記憶體零 SSD 中繼寫入引擎全流程實機驗證（照片批次 + 影片 + 錄音 0 Bytes 中繼檔、磁碟+RAM 混合直出、RAM 滿水位自動成卷）
    // =========================================================================
    Console.WriteLine("\n[階段 18/20] 實測極致大記憶體零 SSD 中繼寫入管線（照片批次/影片/錄音 0 中繼檔、磁碟+RAM 混合合併雙解碼與 RAM 滿水位自動直出成卷）...");
    await RunStage18ZeroSsdRamSegmentPipelineTestAsync(verifyWorkRoot, hwService);
    }

    if (!onlyStage20 && !onlyStage21)
    {
    // =========================================================================
    // [階段 19/20] 原生 VirtualAlloc/VirtualFree 即時歸還 Commit + ProcessRunner 雙向 Pipe 故障防死鎖 + HTTP 並行移除安全 + RAM 滿載落盤湊滿單卷
    // =========================================================================
    Console.WriteLine("\n[階段 19/20] 實測原生 VirtualAlloc/VirtualFree 即時退還 Commit、雙向 Pipe 防死鎖、HTTP 並行移除安全與關閉 RAM 滿即成卷之順序落盤...");
    await RunStage19NativeVirtualMemoryAndDeadlockImmunityTestAsync(verifyWorkRoot, hwService);
    }

    if (!onlyStage21)
    {
    // =========================================================================
    // [階段 20/21] 完整典藏版 SRT 字幕升級實測（照片完整 EXIF/GPS + 影片 ISO 6709 GPS + 台灣郵政格式反向地理編碼 + 磁碟快取 + 429 備援 + 刪主影片後一鍵升級舊 Part SRT）
    // =========================================================================
    Console.WriteLine("\n[階段 20/21] 實測完整典藏版 SRT 字幕升級（全 EXIF/GPS/ISO 6709、真實台灣格式地址反查、快取、429 備援與一鍵升級歷史 SRT）...");
    await RunStage20RichExifAndTaiwanGpsSrtTestAsync(verifyWorkRoot, hwService);
    }

    // =========================================================================
    // [階段 21/21] 全六大零畫質減損加速引擎與 SRT 重點優先排序實機驗證（純 C# PureFmp4Muxer、WIC+AVX2 Lanczos-3、6 幀 Micro-GOP 8K PSNR、BT.601 GPU 零複製、錄音批次 GPU 編碼、零等待預查詢與重疊合併）
    // =========================================================================
    Console.WriteLine("\n[階段 21/21] 實測全六大零畫質減損加速引擎與 SRT 重點資訊優先排序...");
    await RunStage21SpeedEnginesAndPrioritySrtTestAsync(verifyWorkRoot, hwService);

    Console.WriteLine("\n=======================================================================");
    Console.WriteLine("  🎉 全部 21 階段全方位除錯、光碟/ISO/錄音、重點優先完整 EXIF＋台灣地址 SRT、純 C# 零子程序封裝、WIC+AVX2 加速、6 幀 Micro-GOP 8K、錄音批次 GPU、零等待管線與零 SSD 大記憶體實測 100% 通過 (0 錯誤)！");
    Console.WriteLine("=======================================================================");
}
finally
{
    try
    {
        string extRoot = PortableEnvironment.ToExtendedSyntaxPath(verifyWorkRoot);
        if (Directory.Exists(extRoot))
            Directory.Delete(extRoot, recursive: true);
    }
    catch { }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException($"[驗證失敗] {message}");
    }
}

static async Task VerifyVideoStreamDualDecodeAsync(
    string videoPath,
    int expectedWidth,
    int expectedHeight,
    string? expectedAudioCodec = null,
    int? decodeFirstSecondsOnly = null)
{
    string extPath = PortableEnvironment.ToExtendedSyntaxPath(videoPath);
    Assert(File.Exists(extPath), $"輸出影片不存在: {videoPath}");
    string url = PortableEnvironment.ToFfmpegFileUrl(videoPath);

    var probeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, [
        "-v", "quiet",
        "-print_format", "json",
        "-show_format",
        "-show_streams",
        "-i", url
    ]);
    Assert(probeRes.ExitCode == 0, $"ffprobe 讀取失敗: {videoPath}");

    using JsonDocument doc = JsonDocument.Parse(probeRes.StandardOutput);
    var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToList();
    var vStream = streams.First(s => s.GetProperty("codec_type").GetString() == "video");
    var aStream = streams.First(s => s.GetProperty("codec_type").GetString() == "audio");

    int w = vStream.GetProperty("width").GetInt32();
    int h = vStream.GetProperty("height").GetInt32();
    string aCodec = aStream.GetProperty("codec_name").GetString() ?? "";

    Assert(w == expectedWidth && h == expectedHeight, $"解析度預期 {expectedWidth}x{expectedHeight}，實際 {w}x{h}");
    if (expectedAudioCodec != null)
    {
        Assert(aCodec.Equals(expectedAudioCodec, StringComparison.OrdinalIgnoreCase),
            $"音訊編碼預期 {expectedAudioCodec}，實際 {aCodec}");
    }

    // 1. CPU 軟體嚴格解碼測試
    var swArgs = new List<string> { "-hide_banner", "-loglevel", "error" };
    if (decodeFirstSecondsOnly.HasValue) swArgs.AddRange(["-t", decodeFirstSecondsOnly.Value.ToString()]);
    swArgs.AddRange(["-i", url, "-f", "null", "-"]);
    var swDec = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, swArgs);
    Assert(swDec.ExitCode == 0 && string.IsNullOrWhiteSpace(swDec.StandardError),
        $"CPU 軟體解碼發現錯誤: {swDec.StandardError}");

    // 2. D3D11VA 硬體嚴格解碼測試
    var hwArgs = new List<string> { "-hide_banner", "-loglevel", "error", "-hwaccel", "d3d11va" };
    if (decodeFirstSecondsOnly.HasValue) hwArgs.AddRange(["-t", decodeFirstSecondsOnly.Value.ToString()]);
    hwArgs.AddRange(["-i", url, "-f", "null", "-"]);
    var hwDec = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, hwArgs);
    Assert(hwDec.ExitCode == 0 && string.IsNullOrWhiteSpace(hwDec.StandardError),
        $"D3D11VA 硬體解碼發現錯誤: {hwDec.StandardError}");
}

static void BuildSyntheticIso9660JolietImage(string isoPath, IReadOnlyList<(string Path, byte[] Content)> files)
{
    // 建置標準 2048-byte 磁區 ISO-9660 + Joliet (UCS-2 BE 中文長檔名) 光碟映像檔供零複製實測
    const int SectorSize = 2048;
    var dirs = new Dictionary<string, List<(string Name, byte[]? Data, string? SubDirPath)>>(StringComparer.OrdinalIgnoreCase)
    {
        [""] = []
    };

    foreach (var (rawPath, content) in files)
    {
        string[] parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = "";
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string next = string.IsNullOrEmpty(cur) ? parts[i] : $"{cur}/{parts[i]}";
            if (!dirs.ContainsKey(next))
            {
                dirs[next] = [];
                dirs[cur].Add((parts[i], null, next));
            }
            cur = next;
        }
        dirs[cur].Add((parts[^1], content, null));
    }

    // 配置磁區：0..15 系統保留，16 PVD，17 SVD (Joliet)，18 Terminator，19+ 目錄與檔案資料
    uint nextLba = 19;
    var dirLbaMap = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
    foreach (string d in dirs.Keys)
    {
        dirLbaMap[d] = nextLba++;
    }

    var fileLbaMap = new Dictionary<string, (uint Lba, byte[] Data)>(StringComparer.OrdinalIgnoreCase);
    foreach (var (rawPath, content) in files)
    {
        uint lba = nextLba;
        uint sectors = (uint)Math.Max(1, (content.Length + SectorSize - 1) / SectorSize);
        fileLbaMap[rawPath] = (lba, content);
        nextLba += sectors;
    }

    using var fs = new FileStream(isoPath, FileMode.Create, FileAccess.Write, FileShare.None);
    fs.SetLength((long)nextLba * SectorSize);

    static void WriteBoth32(byte[] buf, int off, uint val)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), val);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 4, 4), val);
    }
    static void WriteBoth16(byte[] buf, int off, ushort val)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off, 2), val);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off + 2, 2), val);
    }

    static byte[] MakeDirRecord(byte[] nameBytes, uint lba, uint len, bool isDir)
    {
        int recLen = 33 + nameBytes.Length;
        if ((recLen & 1) != 0) recLen++;
        byte[] rec = new byte[recLen];
        rec[0] = (byte)recLen;
        WriteBoth32(rec, 2, lba);
        WriteBoth32(rec, 10, len);
        rec[18] = 92; rec[19] = 11; rec[20] = 1; rec[21] = 12; // 1992-11-01 12:00:00
        rec[25] = isDir ? (byte)0x02 : (byte)0x00;
        WriteBoth16(rec, 28, 1);
        rec[32] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, rec, 33, nameBytes.Length);
        return rec;
    }

    // 寫入每個目錄扇區（Joliet UTF-16BE）
    foreach (var kv in dirs)
    {
        byte[] sec = new byte[SectorSize];
        int pos = 0;
        uint selfLba = dirLbaMap[kv.Key];
        byte[] dotRec = MakeDirRecord([0x00], selfLba, SectorSize, true);
        byte[] dotDotRec = MakeDirRecord([0x01], dirLbaMap[""], SectorSize, true);
        Buffer.BlockCopy(dotRec, 0, sec, pos, dotRec.Length); pos += dotRec.Length;
        Buffer.BlockCopy(dotDotRec, 0, sec, pos, dotDotRec.Length); pos += dotDotRec.Length;

        foreach (var entry in kv.Value)
        {
            byte[] nameBytes = Encoding.BigEndianUnicode.GetBytes(entry.SubDirPath != null ? entry.Name : $"{entry.Name};1");
            uint eLba = entry.SubDirPath != null
                ? dirLbaMap[entry.SubDirPath]
                : fileLbaMap[string.IsNullOrEmpty(kv.Key) ? entry.Name : $"{kv.Key}/{entry.Name}"].Lba;
            uint eLen = entry.SubDirPath != null ? (uint)SectorSize : (uint)entry.Data!.Length;
            byte[] rec = MakeDirRecord(nameBytes, eLba, eLen, entry.SubDirPath != null);
            Buffer.BlockCopy(rec, 0, sec, pos, rec.Length);
            pos += rec.Length;
        }

        fs.Position = (long)selfLba * SectorSize;
        fs.Write(sec, 0, SectorSize);
    }

    // 寫入檔案內容磁區
    foreach (var kv in fileLbaMap)
    {
        fs.Position = (long)kv.Value.Lba * SectorSize;
        fs.Write(kv.Value.Data, 0, kv.Value.Data.Length);
    }

    // Sector 16: Primary Volume Descriptor (PVD)
    byte[] pvd = new byte[SectorSize];
    pvd[0] = 1; Encoding.ASCII.GetBytes("CD001").CopyTo(pvd, 1); pvd[6] = 1;
    WriteBoth32(pvd, 80, nextLba);
    WriteBoth16(pvd, 120, 1); WriteBoth16(pvd, 124, 1); WriteBoth16(pvd, 128, SectorSize);
    byte[] rootRec = MakeDirRecord([0x00], dirLbaMap[""], SectorSize, true);
    Buffer.BlockCopy(rootRec, 0, pvd, 156, rootRec.Length);
    fs.Position = 16L * SectorSize; fs.Write(pvd, 0, SectorSize);

    // Sector 17: Supplementary Volume Descriptor (Joliet UCS-2 Level 3: %/E)
    byte[] svd = new byte[SectorSize];
    svd[0] = 2; Encoding.ASCII.GetBytes("CD001").CopyTo(svd, 1); svd[6] = 1;
    WriteBoth32(svd, 80, nextLba);
    svd[88] = 0x25; svd[89] = 0x2F; svd[90] = 0x45;
    WriteBoth16(svd, 120, 1); WriteBoth16(svd, 124, 1); WriteBoth16(svd, 128, SectorSize);
    Buffer.BlockCopy(rootRec, 0, svd, 156, rootRec.Length);
    fs.Position = 17L * SectorSize; fs.Write(svd, 0, SectorSize);

    // Sector 18: Volume Descriptor Set Terminator
    byte[] term = new byte[SectorSize];
    term[0] = 255; Encoding.ASCII.GetBytes("CD001").CopyTo(term, 1); term[6] = 1;
    fs.Position = 18L * SectorSize; fs.Write(term, 0, SectorSize);
}

static async Task RunStage14SrtAndYouTubeApiProtocolTestAsync(string workRoot)
{
    string s14Dir = Path.Combine(workRoot, "Stage14_YouTubeAndSrt");
    Directory.CreateDirectory(s14Dir);

    // -------------------------------------------------------------------------
    // 14A：250 筆媒體（含特殊符號 --> / <tag> / 逗號 / 引號 / ISO 路徑）零遺漏 SRT / TXT / CSV 驗證
    // -------------------------------------------------------------------------
    var splitter = new PartSplitterAndChapterService();
    var items250 = new List<MediaItem>(250);
    DateTime baseDt = new(2024, 5, 1, 9, 0, 0);
    for (int i = 0; i < 250; i++)
    {
        MediaKind k = (i % 3) switch { 0 => MediaKind.Photo, 1 => MediaKind.Video, _ => MediaKind.Audio };
        string fn = i == 0
            ? "邊界-->符號,<測試>\"引號\".jpg"
            : (k == MediaKind.Audio ? $"通話錄音_{i:D3}.m4a" : (k == MediaKind.Video ? $"家庭影片_{i:D3}.VOB" : $"IMG_{i:D4}.HEIC"));
        items250.Add(new MediaItem
        {
            Index = i,
            FullPath = Path.Combine(s14Dir, fn),
            RelativePath = i % 5 == 0 ? $"1992-11_光碟.iso::VIDEO_TS/{fn}" : $"東京旅遊,Day{(i % 4) + 1}\\{fn}",
            FileName = fn,
            FirstLevelSubfolder = $"東京旅遊,Day{(i % 4) + 1}",
            Kind = k,
            CaptureTime = baseDt.AddSeconds(i * 15),
            TimeSource = "EXIF",
            SourceWidth = k == MediaKind.Audio ? 0 : 4032,
            SourceHeight = k == MediaKind.Audio ? 0 : 3024,
            SourceVideoCodec = k == MediaKind.Video ? "mpeg2video" : "",
            AudioCodec = k == MediaKind.Audio ? "aac" : "",
            AudioSampleRate = k == MediaKind.Audio ? 48000 : 0,
            SourceFileSizeBytes = 3_500_000 + i * 1024L,
            EncodedDurationSeconds = 4.0,
            EncodedSizeBytes = 25_000_000L,
            Status = SegmentStatus.Completed
        });
    }

    string ytDesc250 = splitter.GenerateYouTubeDescription("巨量測試箱", "巨量測試箱", 1, 2, items250, true, 1000.0);
    Assert(ytDesc250.Length <= 5000 && Encoding.UTF8.GetByteCount(ytDesc250) <= 5000,
        "YouTube 說明欄必須嚴格 <= 5000 字元且 <= 5000 UTF-8 Bytes");

    string srt250 = splitter.GenerateSrtSubtitle(items250, 1000.0);
    string txt250 = splitter.GenerateFullTimelineTxt("巨量測試箱", 1, 2, items250, 5_000_000_000L, 1000.0, "巨量測試箱_Part01.srt");
    string csv250 = splitter.GenerateFullTimelineCsv(1, items250, 1000.0);

    Assert(srt250.Contains("[1/250]") && srt250.Contains("[250/250]"), "SRT 必須零遺漏收錄全部 250 筆項目");
    Assert(!srt250.Contains("<測試>") && srt250.Contains("＜測試＞"), "SRT 內文尖括號必須安全轉全形避免被播放器當 HTML 標籤吞噬");
    Assert(!srt250.Contains("邊界-->符號") && srt250.Contains("邊界→符號"), "SRT 內文不可殘留原始 --> 箭頭避免破壞字幕時間軸解析");
    Assert(txt250.Contains("#0001 |") && txt250.Contains("#0250 |"), "完整時間軸 TXT 必須零遺漏列出全部 250 筆");
    string[] csvLines = csv250.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert(csvLines.Length == 251, $"完整時間軸 CSV 預期 1 標題 + 250 資料列 = 251 列，實際 {csvLines.Length}");
    Assert(csvLines[1].Contains("\"邊界-->符號,<測試>\"\"引號\"\".jpg\""), "CSV 必須依 RFC 4180 正確跳脫逗號與雙引號");

    string srt250Path = Path.Combine(s14Dir, "test_250_items.srt");
    PortableEnvironment.AtomicWriteAllText(srt250Path, srt250);
    var ffSrt = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-hide_banner", "-loglevel", "error", "-i", PortableEnvironment.ToFfmpegFileUrl(srt250Path), "-f", "webvtt", "-"
    ]);
    Assert(ffSrt.ExitCode == 0 && string.IsNullOrWhiteSpace(ffSrt.StandardError) && ffSrt.StandardOutput.Contains("WEBVTT"),
        $"FFmpeg 驗證 250 筆邊界字元 SRT 失敗: {ffSrt.StandardError}");
    Console.WriteLine("  -> 250 筆零遺漏 SRT（特殊符號跳脫 + FFmpeg SubRip 0 錯誤）、完整 TXT 與 RFC4180 CSV 驗證通過！");

    // -------------------------------------------------------------------------
    // 14B：真實本機 HTTP/1.1 YouTube Data API v3 協定伺服器測試
    //      驗證：DPAPI 加密 -> OAuth PKCE S256 授權 -> 2.6MB 分塊上傳 -> 401 權杖自動續期
    //           -> 503 斷線 308 斷點恢復 -> multipart SRT (自動去 BOM) 上傳 -> SHA-256 位元級完全一致！
    // -------------------------------------------------------------------------
    byte[] payloadBytes = new byte[2 * 1024 * 1024 + 612_345]; // 2.6 MB（刻意非 256KB 整數倍以測尾塊！）
    RandomNumberGenerator.Fill(payloadBytes);
    string expectedSha256 = Convert.ToHexString(SHA256.HashData(payloadBytes));
    string fakeVideoPath = Path.Combine(s14Dir, "家庭珍藏_8K箱_Part01.mp4");
    await File.WriteAllBytesAsync(fakeVideoPath, payloadBytes);

    // 刻意產生帶 UTF-8 BOM 的 SRT 檔以驗證 UploadSrtCaptionTrackAsync 會自動剝除 BOM 防止 YouTube 拒收
    string bomSrtPath = Path.Combine(s14Dir, "家庭珍藏_8K箱_Part01.srt");
    PortableEnvironment.AtomicWriteAllText(bomSrtPath, srt250, includeUtf8Bom: true);

    using var server = new LocalYouTubeProtocolTestServer(expectedPayloadSize: payloadBytes.Length);
    server.Start();

    string authDatPath = Path.Combine(s14Dir, "isolated_youtube_auth.dat");
    string clientSecretJsonPath = Path.Combine(s14Dir, "client_secret_test.json");
    PortableEnvironment.AtomicWriteAllText(clientSecretJsonPath, """
    {
      "installed": {
        "client_id": "test-client-123456.apps.googleusercontent.com",
        "client_secret": "SUPER_SECRET_SHOULD_BE_DPAPI_ENCRYPTED"
      }
    }
    """);

    var endpoints = new YouTubeApiEndpoints(
        AuthorizeEndpoint: $"{server.BaseUrl}/o/oauth2/v2/auth",
        TokenEndpoint: $"{server.BaseUrl}/token",
        DataApiBaseUrl: $"{server.BaseUrl}/youtube/v3",
        UploadApiBaseUrl: $"{server.BaseUrl}/upload/youtube/v3");

    using (var ytSvc = new YouTubeUploadService(authDatPath, endpoints))
    {
        var (impOk, impMsg) = ytSvc.ImportClientSecretJson(clientSecretJsonPath);
        Assert(impOk, $"匯入 client_secret.json 失敗: {impMsg}");
        Assert(ytSvc.HasClientCredentials, "匯入後 HasClientCredentials 應為 true");

        byte[] encFileBytes = await File.ReadAllBytesAsync(authDatPath);
        string rawAscii = Encoding.ASCII.GetString(encFileBytes);
        Assert(!rawAscii.Contains("SUPER_SECRET_SHOULD_BE_DPAPI_ENCRYPTED", StringComparison.Ordinal),
            "youtube_auth.dat 必須經 Windows DPAPI 加密，絕不可含明文 client_secret！");

        // 模擬桌面瀏覽器完成 OAuth 2.0 PKCE + CSRF state 回呼
        using var authCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var (authOk, authMsg) = await ytSvc.AuthenticateInteractiveAsync(
            openBrowserAction: authUrl =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(120);
                        var q = System.Web.HttpUtility.ParseQueryString(new Uri(authUrl).Query);
                        string redir = q["redirect_uri"]!;
                        string state = q["state"]!;
                        string challenge = q["code_challenge"]!;
                        Assert(q["code_challenge_method"] == "S256", "OAuth 必須啟用 PKCE S256");
                        server.ExpectedPkceChallenge = challenge;

                        using var browserHttp = new HttpClient();
                        string callbackUrl = $"{redir}?code=mock_auth_code_888&state={Uri.EscapeDataString(state)}";
                        var cbRes = await browserHttp.GetAsync(callbackUrl);
                        Assert(cbRes.IsSuccessStatusCode, $"OAuth Loopback 回呼回應異常: {cbRes.StatusCode}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  [Stage14 Browser Sim Error] {ex.Message}");
                        authCts.Cancel();
                    }
                });
            },
            ct: authCts.Token);
        Assert(authOk, $"OAuth 2.0 PKCE 授權失敗: {authMsg}");
        Assert(ytSvc.IsAuthenticated && ytSvc.ConnectedChannelTitle == "YT8KBox 實測頻道",
            $"認證後頻道名稱預期 YT8KBox 實測頻道，實際 '{ytSvc.ConnectedChannelTitle}'");
    }

    // 重新建立全新的 YouTubeUploadService 實例，驗證 Windows DPAPI 跨重啟解密還原 100% 正常
    using var ytSvc2 = new YouTubeUploadService(authDatPath, endpoints);
    Assert(ytSvc2.IsAuthenticated && ytSvc2.ConnectedChannelTitle == "YT8KBox 實測頻道",
        "重新啟動後 DPAPI 解密還原 YouTube 認證狀態失敗！");

    var testJob = new BoxJob { JobId = "yt14test", Title = "家庭珍藏" };
    var testPart = new PartResult
    {
        PartNumber = 1,
        TotalParts = 1,
        VideoOutputPath = fakeVideoPath,
        SrtSubtitlePath = bomSrtPath,
        FileSizeBytes = payloadBytes.Length,
        YouTubeDescription = ytDesc250
    };

    var outcome = await ytSvc2.UploadPartAsync(
        job: testJob,
        part: testPart,
        privacyStatus: "private",
        chunkSizeMb: 1, // 1 MB 分塊 (4 × 256KB) 迫使 2.6MB 檔案拆成 3 塊以完整驗證 401/503/308/尾塊
        uploadSrtCaption: true,
        onSessionStateUpdated: (sess, bytes) =>
        {
            testPart.YouTubeUploadSessionUri = sess;
            testPart.YouTubeUploadedBytes = bytes;
        });

    Assert(outcome.VideoId == "YT8K_REAL_TEST_ID" && outcome.VideoUrl == "https://youtu.be/YT8K_REAL_TEST_ID",
        $"回傳影片 ID 不符: {outcome.VideoId}");
    Assert(outcome.CaptionUploaded, $"SRT 字幕自動上傳失敗: {outcome.CaptionWarning}");
    Assert(server.RefreshTokenCalls >= 1, "必須實際觸發並通過 mid-upload 401 Refresh Token 自動換發");
    Assert(server.ResumeProbeCalls >= 1, "必須實際觸發並通過 mid-upload 503 -> 308 伺服器斷點偏移探測");
    Assert(server.ReceivedPrivacyStatus == "private", $"隱私設定預期 private，實際 {server.ReceivedPrivacyStatus}");
    Assert(server.CaptionReceived && !server.CaptionHadBom, "SRT 字幕上傳必須自動剝除 UTF-8 BOM 以防 YouTube 拒收");
    Assert(server.CaptionLanguage == "zh-Hant", $"字幕語言預期 zh-Hant，實際 {server.CaptionLanguage}");

    string receivedSha256 = Convert.ToHexString(SHA256.HashData(server.ReceivedVideoBytes));
    Assert(string.Equals(receivedSha256, expectedSha256, StringComparison.OrdinalIgnoreCase),
        $"分塊續傳重組後 SHA-256 不符！預期 {expectedSha256}，實際 {receivedSha256}");

    // 14C：驗證手動暫停／跨重啟 308 斷點續傳（第 1 塊後取消，再開新實例續傳不得重傳第 1 塊！）
    server.ResetForCancelResumeTest(payloadBytes.Length);
    var partResume = new PartResult
    {
        PartNumber = 2,
        TotalParts = 2,
        VideoOutputPath = fakeVideoPath,
        SrtSubtitlePath = bomSrtPath,
        FileSizeBytes = payloadBytes.Length,
        YouTubeDescription = ytDesc250
    };
    using var cancelCts = new CancellationTokenSource();
    bool caughtCancel = false;
    try
    {
        await ytSvc2.UploadPartAsync(
            testJob, partResume, "private", chunkSizeMb: 1, uploadSrtCaption: false,
            onSessionStateUpdated: (sess, bytes) =>
            {
                partResume.YouTubeUploadSessionUri = sess;
                partResume.YouTubeUploadedBytes = bytes;
                if (bytes >= 1024 * 1024)
                    cancelCts.Cancel();
            },
            ct: cancelCts.Token);
    }
    catch (OperationCanceledException)
    {
        caughtCancel = true;
    }
    Assert(caughtCancel && !string.IsNullOrEmpty(partResume.YouTubeUploadSessionUri) && partResume.YouTubeUploadedBytes == 1024 * 1024,
        $"暫停取消後必須保存續傳 Session 與已傳 1MB 斷點（實際 {partResume.YouTubeUploadedBytes}）");

    int chunksBeforeResume = server.PutDataChunkCount;
    var resumedOutcome = await ytSvc2.UploadPartAsync(
        testJob, partResume, "private", chunkSizeMb: 1, uploadSrtCaption: false,
        onSessionStateUpdated: (sess, bytes) =>
        {
            partResume.YouTubeUploadSessionUri = sess;
            partResume.YouTubeUploadedBytes = bytes;
        });
    Assert(resumedOutcome.VideoId == "YT8K_REAL_TEST_ID", "跨斷點續傳必須順利完成並取得影片 ID");
    Assert(server.PutDataChunkCount - chunksBeforeResume == 2,
        $"2.6MB 檔案已傳 1MB 後續傳應僅再傳 2 塊（不可重傳第 1 塊），實際補傳 {server.PutDataChunkCount - chunksBeforeResume} 塊");
    string resumedSha256 = Convert.ToHexString(SHA256.HashData(server.ReceivedVideoBytes));
    Assert(resumedSha256 == expectedSha256, "跨暫停 308 斷點續傳後檔案 SHA-256 必須 100% 位元一致！");

    Console.WriteLine($"  -> YouTube Data API v3 實機 HTTP 協定測試 100% 通過（DPAPI 加密 + PKCE S256 + 401 自動續期 + 503/308 斷點恢復 + 跨暫停續傳 + 無 BOM SRT CC 字幕 + SHA-256 位元一致）！");
}

static async Task RunStage15FlexibleSpaceResumeTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    // 確保獨立乾淨的佇列狀態檔，不汙染其他測試
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);

    string s15In = Path.Combine(workRoot, "Stage15_FlexIn");
    string s15Out = Path.Combine(workRoot, "Stage15_FlexOut");
    Directory.CreateDirectory(s15In);
    Directory.CreateDirectory(s15Out);

    // 產生 9 張高解析度真實照片（每張 1.5s，設單 Part 上限 4.2s -> 必然分為 3 個 Part）
    DateTime baseDt = new(2025, 1, 10, 10, 0, 0);
    for (int i = 0; i < 9; i++)
    {
        string pPath = Path.Combine(s15In, $"IMG_{baseDt.AddMinutes(i):yyyyMMdd_HHmmss}_{i + 1:D2}.jpg");
        using var img = new MagickImage($"xc:hsl({(i * 40) % 360},72%,48%)", 1920, 1080);
        img.Format = MagickFormat.Jpg;
        img.Quality = 92;
        img.Write(pPath);
    }

    // -------------------------------------------------------------------------
    // 15A：每完成 1 個 Part 即刻清暫存並自動暫停 -> 刪 Part01 -> 模擬重開機續作 Part02 -> 總管手動刪 Part02 -> 完卷 Part03
    // -------------------------------------------------------------------------
    var q1 = new JobQueueManager(hwService);
    var job1 = q1.EnqueueNewJob(
        sourceFolder: s15In,
        outputFolder: s15Out,
        qualityPresetId: "1080p60_8bit_mp4",
        preferredEncoderId: "auto",
        photoDurationSeconds: 1.5,
        customMaxPartDurationSec: 4.2,
        customMaxPartSizeBytes: BoxJob.DefaultMaxPartBytes,
        cleanCacheOnComplete: true,
        pauseAfterEachPart: true);

    q1.StartOrResumeQueue();
    await q1.WaitForIdleAsync();

    Assert(job1.Status == JobStatus.Paused, $"開啟 PauseAfterEachPart 完成 Part 1 後必須自動暫停，實際 {job1.Status}");
    Assert(job1.Parts.Count == 1, $"第 1 輪暫停時應正好完成 1 個 Part，實際 {job1.Parts.Count}");
    PartResult p1 = job1.Parts[0];
    Assert(p1.IsFinalizedAndDelivered, "Part 1 必須標記 IsFinalizedAndDelivered=true");
    Assert(File.Exists(p1.VideoOutputPath) && File.Exists(p1.SrtSubtitlePath) && File.Exists(p1.FullTimelineCsvPath),
        "Part 1 必須完整產出主影片、.srt 字幕與完整 CSV 清單");

    string segDir = PortableEnvironment.ResolveJobSegmentCacheDirectory(job1);
    for (int idx = p1.FirstItemIndex; idx <= p1.LastItemIndex; idx++)
    {
        MediaItem it = job1.Items[idx];
        Assert(it.SegmentCleanedAfterPartMerge, $"Part 1 的項目 {idx} 應已標記 SegmentCleanedAfterPartMerge=true");
        Assert(!File.Exists(Path.Combine(segDir, it.SegmentFileName)), $"Part 1 的暫存切片 {it.SegmentFileName} 必須已立即刪除釋放空間");
    }
    await VerifyVideoStreamDualDecodeAsync(p1.VideoOutputPath, 1920, 1080, "aac");

    // 透過內建安全釋放 API 刪除 Part 1 主影片（保留 .srt 與清單）
    var (delOk, delMsg, freedBytes) = await q1.DeleteLocalPartVideoKeepRecordsAsync(job1.JobId, 1);
    Assert(delOk && freedBytes > 0, $"安全刪除 Part 1 影片失敗: {delMsg}");
    Assert(!File.Exists(p1.VideoOutputPath), "Part 1 主影片應已從硬碟刪除");
    Assert(File.Exists(p1.SrtSubtitlePath) && File.Exists(p1.FullTimelineCsvPath), "刪除主影片時必須保留 .srt 字幕與 CSV 清單");
    Assert(p1.LocalVideoDeletedByUser, "Part 1 應標記 LocalVideoDeletedByUser=true");

    // 模擬關閉程式並重啟載入 queue_state.json，點擊「繼續」製作 Part 2
    var q2 = new JobQueueManager(hwService);
    await q2.InitializeAsync();
    var job2 = q2.GetJobsSnapshot().First(j => j.JobId == job1.JobId);
    Assert(job2.Parts.Count == 1 && job2.Parts[0].LocalVideoDeletedByUser, "重啟載入後應保留 Part 1 已釋放狀態");

    q2.StartOrResumeQueue();
    await q2.WaitForIdleAsync();

    Assert(!File.Exists(p1.VideoOutputPath), "續作 Part 2 時絕不可重建或重轉已刪除的 Part 1！");
    Assert(job2.Parts.Count >= 2, $"第 2 輪後應至少完成 Part 2，實際 {job2.Parts.Count}");
    PartResult p2 = job2.Parts[1];
    Assert(File.Exists(p2.VideoOutputPath), "Part 2 主影片應存在於硬碟");
    await VerifyVideoStreamDualDecodeAsync(p2.VideoOutputPath, 1920, 1080, "aac");

    // 模擬使用者「不按 App 按鈕，直接在 Windows 檔案總管手動刪除 Part 2 影片檔」後直接點擊「繼續」！
    File.Delete(p2.VideoOutputPath);
    Assert(!File.Exists(p2.VideoOutputPath), "Part 2 主影片應已被模擬總管手動刪除");

    // 跑完最後一卷直到整體任務 Completed（防無限迴圈最多跑 5 輪）
    for (int round = 0; round < 5 && job2.Status == JobStatus.Paused; round++)
    {
        q2.StartOrResumeQueue();
        await q2.WaitForIdleAsync();
    }

    Assert(job2.Status == JobStatus.Completed && job2.FailedItems == 0,
        $"刪檔續作最終必須順利結案 Completed，實際 Status={job2.Status}, Err={job2.LastError}");
    Assert(job2.Parts.Count >= 3, $"9 張照片 4.2s 單卷應產生至少 3 卷 Part，實際 {job2.Parts.Count}");
    Assert(!File.Exists(p1.VideoOutputPath) && !File.Exists(p2.VideoOutputPath),
        "最終完卷後 Part 1 與 Part 2 皆不可被重轉重建！");
    Assert(job2.Parts[0].LocalVideoDeletedByUser && job2.Parts[1].LocalVideoDeletedByUser,
        "Part 1（App 刪除）與 Part 2（檔案總管手動刪除）皆應自動標記 LocalVideoDeletedByUser=true");
    PartResult lastPart = job2.Parts[^1];
    Assert(File.Exists(lastPart.VideoOutputPath) && File.Exists(lastPart.SrtSubtitlePath),
        "最後一卷主影片與 .srt 字幕必須存在");
    await VerifyVideoStreamDualDecodeAsync(lastPart.VideoOutputPath, 1920, 1080, "aac");
    Console.WriteLine($"  -> 15A 每 Part 自動暫停 + App/總管雙重刪檔釋放空間 + 跨重啟續作 ({job2.Parts.Count} Parts，0 重轉) 100% 通過！");

    // -------------------------------------------------------------------------
    // 15B：手動「提前封裝已轉切片為一卷 Part 並清暫存」(FlushCompletedSegmentsToPartNowAsync)
    // -------------------------------------------------------------------------
    string s15bIn = Path.Combine(workRoot, "Stage15B_ManualFlushIn");
    string s15bOut = Path.Combine(workRoot, "Stage15B_ManualFlushOut");
    Directory.CreateDirectory(s15bIn);
    Directory.CreateDirectory(s15bOut);
    for (int i = 0; i < 4; i++)
    {
        string pPath = Path.Combine(s15bIn, $"M_{i + 1:D2}.jpg");
        using var img = new MagickImage($"xc:hsl({(i * 80) % 360},65%,50%)", 1920, 1080);
        img.Format = MagickFormat.Jpg;
        img.Write(pPath);
    }

    var q3 = new JobQueueManager(hwService);
    var job3 = q3.EnqueueNewJob(s15bIn, s15bOut, "1080p60_8bit_mp4", "auto", 1.5, customMaxPartDurationSec: 60.0, cleanCacheOnComplete: true, pauseAfterEachPart: false);
    // 模擬已先完成前 2 張切片並暫停（尚未達 60 秒單 Part 上限）
    var scanner = new MediaScannerService();
    var scanned3 = await scanner.ScanFolderAsync(s15bIn, 60.0, BoxJob.DefaultMaxPartBytes, s15bOut, ".mp4", 60);
    var transcoder = new SegmentTranscoderService();
    var hw = await hwService.GetCapabilitiesAsync(forceReprobe: false);
    var preset1080 = QualityPreset.GetByIdOrDefault("1080p60_8bit_mp4");
    var enc1080 = hwService.SelectBestEncoder(hw, preset1080, "auto");
    string segDir3 = PortableEnvironment.ResolveJobSegmentCacheDirectory(job3);
    Directory.CreateDirectory(segDir3);
    for (int i = 0; i < 2; i++)
    {
        var outSeg = await transcoder.TranscodeItemAsync(scanned3[i], preset1080, enc1080, false, 1.5, segDir3, CancellationToken.None);
        scanned3[i].SegmentFileName = outSeg.SegmentFileName;
        scanned3[i].EncodedSizeBytes = outSeg.EncodedSizeBytes;
        scanned3[i].EncodedDurationSeconds = outSeg.EncodedDurationSeconds;
        scanned3[i].Status = SegmentStatus.Completed;
    }
    q3.MutateStateUnderLock(() =>
    {
        job3.Items = scanned3;
        job3.TotalItems = scanned3.Count;
        job3.CompletedItems = 2;
        job3.Status = JobStatus.Paused;
        job3.LockedFfmpegEncoder = enc1080.FfmpegEncoderName;
        job3.LockedCodecFamily = enc1080.CodecFamily;
        job3.LockedUse10Bit = false;
    });

    var (flushCnt, flushBytes) = q3.GetFlushableUnmergedSegmentsInfo(job3.JobId);
    Assert(flushCnt == 2 && flushBytes > 0, $"預期 2 筆可手動提前成卷切片，實際 {flushCnt}");

    var (fOk, fMsg, createdParts) = await q3.FlushCompletedSegmentsToPartNowAsync(job3.JobId);
    Assert(fOk && createdParts.Count == 1, $"手動提前封裝切片失敗: {fMsg}");
    Assert(!File.Exists(Path.Combine(segDir3, scanned3[0].SegmentFileName)) &&
           !File.Exists(Path.Combine(segDir3, scanned3[1].SegmentFileName)),
        "手動提前成卷後必須立即刪除前 2 筆暫存切片！");

    // 刪除手動提前產出的 Part 1 後點繼續，剩餘 2 張應乾淨收尾為 Part 2/2！
    File.Delete(createdParts[0].VideoOutputPath);
    q3.StartOrResumeQueue();
    await q3.WaitForIdleAsync();

    Assert(job3.Status == JobStatus.Completed && job3.Parts.Count == 2 && job3.FailedItems == 0,
        $"手動提前成卷並刪檔續作後應順利產出 2 Parts 並完卷，實際 Status={job3.Status}, Parts={job3.Parts.Count}, Err={job3.LastError}");
    Assert(!File.Exists(createdParts[0].VideoOutputPath) && File.Exists(job3.Parts[1].VideoOutputPath),
        "Part 1 不應重轉，Part 2 應完整產出");
    await VerifyVideoStreamDualDecodeAsync(job3.Parts[1].VideoOutputPath, 1920, 1080, "aac");
    Console.WriteLine("  -> 15B 暫停期間手動「提前封裝已轉切片」+ 刪檔續作完卷 Part 2/2 100% 通過！");

    // 清理驗證產生的佇列檔
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static async Task RunStage16FailedSkipAndRamPoolTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);

    // -------------------------------------------------------------------------
    // 16A：大記憶體零 SSD 寫入 RawFrameMemoryPool 位元 100% 一致性驗證（p010le / nv12 / yuv420p10le / yuv420p）
    // -------------------------------------------------------------------------
    string s16RamDir = Path.Combine(workRoot, "Stage16A_RamExact");
    Directory.CreateDirectory(s16RamDir);
    string testPhotoPath = Path.Combine(s16RamDir, "gradient_test.jpg");
    using (var grad = new MagickImage("gradient:red-blue", 1280, 960))
    {
        grad.Format = MagickFormat.Jpg;
        grad.Quality = 95;
        grad.Write(testPhotoPath);
    }

    var decoder = new PhotoDecoderService();
    var sampleItem = new MediaItem { Index = 0, FullPath = testPhotoPath, FileName = "gradient_test.jpg", Kind = MediaKind.Photo };
    foreach (string pixFmt in new[] { "p010le", "nv12", "yuv420p10le", "yuv420p" })
    {
        int w = 640, h = 360;
        long expectedLen = PhotoDecoderService.ComputeRawYuvFrameByteLength(w, h, pixFmt);
        string diskRefPath = Path.Combine(s16RamDir, $"ref_{pixFmt}.yuv");
        string unusedFallbackPath = Path.Combine(s16RamDir, $"should_not_exist_{pixFmt}.yuv");

        bool diskOk = decoder.TryRenderPhotoItemToRawYuv(sampleItem, w, h, pixFmt, diskRefPath, out int dw1, out int dh1, out string? err1);
        Assert(diskOk && dw1 > 0 && dh1 > 0, $"磁碟基準 Raw YUV ({pixFmt}) 渲染失敗: ok={diskOk}, {dw1}x{dh1}, err={err1}");

        using var pool = new RawFrameMemoryPool((int)expectedLen, expectedLen * 4);
        bool ramOk = decoder.TryRenderPhotoItemToRawYuvAdaptive(
            sampleItem, w, h, pixFmt, pool, unusedFallbackPath,
            out PooledRawYuvBuffer? memBuf, out string? diskOutPath, out int dw2, out int dh2, out string? err2);
        Assert(ramOk && memBuf != null && diskOutPath == null && dw2 == dw1 && dh2 == dh1,
            $"記憶體 Raw YUV ({pixFmt}) 渲染失敗: ok={ramOk}, {dw2}x{dh2} vs {dw1}x{dh1}, err={err2}");
        Assert(!File.Exists(unusedFallbackPath), $"啟用記憶體池時不可在 SSD 建立 {unusedFallbackPath}！");
        Assert(pool.TotalMemoryHits == 1, $"預期記憶體命中 1 次，實際 {pool.TotalMemoryHits}");

        byte[] diskBytes = File.ReadAllBytes(diskRefPath);
        string shaDisk = Convert.ToHexString(SHA256.HashData(diskBytes));
        string shaRam = Convert.ToHexString(SHA256.HashData(memBuf!.Buffer.AsSpan(0, memBuf.Length)));
        memBuf.Dispose();
        Assert(shaDisk == shaRam, $"像素格式 {pixFmt} 記憶體直出與磁碟寫出 SHA-256 必須 100% 位元一致！Disk={shaDisk}, RAM={shaRam}");
    }
    Console.WriteLine("  -> 16A RawFrameMemoryPool 四種像素格式 (p010le/nv12/yuv420p10le/yuv420p) 與磁碟版 SHA-256 100% 位元一致且 0 SSD 寫入！");

    // -------------------------------------------------------------------------
    // 16B：截斷 JPEG 容錯搶救測試（缺少結尾 FF D9 與尾段 MCU，驗證 FFmpeg -err_detect ignore_err -max_error_rate 1.0 搶救成功）
    // -------------------------------------------------------------------------
    string s16TruncDir = Path.Combine(workRoot, "Stage16B_TruncatedJpg");
    string s16TruncSeg = Path.Combine(workRoot, "Stage16B_Seg");
    Directory.CreateDirectory(s16TruncDir);
    Directory.CreateDirectory(s16TruncSeg);
    string intactJpg = Path.Combine(s16TruncDir, "intact.jpg");
    using (var photo = new MagickImage("plasma:fractal", 1920, 1080))
    {
        photo.Format = MagickFormat.Jpg;
        photo.Quality = 90;
        photo.Write(intactJpg);
    }
    byte[] fullJpgBytes = File.ReadAllBytes(intactJpg);
    string truncJpg = Path.Combine(s16TruncDir, "truncated_no_eoi.jpg");
    File.WriteAllBytes(truncJpg, fullJpgBytes[..(int)(fullJpgBytes.Length * 0.85)]);

    var hw = await hwService.GetCapabilitiesAsync(forceReprobe: false);
    var preset1080 = QualityPreset.GetByIdOrDefault("1080p60_8bit_mp4");
    var enc1080 = hwService.SelectBestEncoder(hw, preset1080, "auto");
    var transcoder = new SegmentTranscoderService();
    var truncItem = new MediaItem
    {
        Index = 0,
        FullPath = truncJpg,
        FileName = "truncated_no_eoi.jpg",
        Kind = MediaKind.Photo,
        SegmentFileName = "seg_000000.mp4"
    };
    var truncPrepared = transcoder.PrepareWorkItemOnCpu(truncItem, preset1080, enc1080, false, s16TruncSeg, s16TruncSeg);
    var truncOutcome = await transcoder.TranscodeItemAsync(
        truncItem, preset1080, enc1080, false, 1.0, s16TruncSeg, CancellationToken.None,
        truncPrepared.PreRenderedCanvasPath, truncPrepared.PreRenderedPixelFormat,
        truncPrepared.PreDecodedWidth, truncPrepared.PreDecodedHeight,
        preRenderedRawYuvBuffer: truncPrepared.PreRenderedRawYuvBuffer,
        preDecodeFailed: truncPrepared.PreDecodeFailed,
        preDecodeDiagnostic: truncPrepared.PreDecodeDiagnostic,
        isKnownCorruptNonImage: truncPrepared.IsKnownCorruptNonImage);
    truncPrepared.ReleasePreRenderedResources();
    Assert(truncOutcome.EncodedSizeBytes > SegmentTranscoderService.MinValidSegmentBytes, "截斷 JPEG 應成功透過容錯管線產出有效切片");
    await VerifyVideoStreamDualDecodeAsync(Path.Combine(s16TruncSeg, truncOutcome.SegmentFileName), 1920, 1080, "aac");
    Console.WriteLine("  -> 16B 截斷無 EOI 之老舊 JPEG 容錯搶救成功並通過雙重解碼驗證！");

    // -------------------------------------------------------------------------
    // 16C：任務穿插 3 種真實損毀照片（%PDF- 偽裝、全零磁區、檔頭亂碼），驗證自動滾動合併絕不卡死、即時清暫存並正確記錄 SkippedItemIndices！
    // -------------------------------------------------------------------------
    string s16In = Path.Combine(workRoot, "Stage16C_CorruptRollingIn");
    string s16Out = Path.Combine(workRoot, "Stage16C_CorruptRollingOut");
    Directory.CreateDirectory(s16In);
    Directory.CreateDirectory(s16Out);

    DateTime dtBase = new(2025, 3, 1, 10, 0, 0);
    for (int i = 0; i < 11; i++)
    {
        string fn = $"P_{dtBase.AddMinutes(i):yyyyMMdd_HHmmss}_{i:D2}.jpg";
        string full = Path.Combine(s16In, fn);
        if (i == 0)
        {
            // 首張即為 %PDF-1.5 錯置檔（模擬 MOM 任務 idx=5308 卡住第一筆情境）
            File.WriteAllBytes(full, Encoding.ASCII.GetBytes("%PDF-1.5\n%\xE4\xE3\xCF\xD2\n1 0 obj\n[/PDF/ImageC]\nendobj\n"));
        }
        else if (i == 3)
        {
            // 中間穿插全零損毀檔
            File.WriteAllBytes(full, new byte[8192]);
        }
        else if (i == 7)
        {
            // 中間穿插叢集覆寫亂碼檔頭（尾巴還留 FF D9）
            byte[] corrupt = new byte[4096];
            new Random(42).NextBytes(corrupt);
            corrupt[0] = 0x21; corrupt[1] = 0x04; corrupt[2] = 0x22;
            corrupt[^2] = 0xFF; corrupt[^1] = 0xD9;
            File.WriteAllBytes(full, corrupt);
        }
        else
        {
            using var img = new MagickImage($"xc:hsl({(i * 33) % 360},70%,48%)", 1920, 1080);
            img.Format = MagickFormat.Jpg;
            img.Quality = 90;
            img.Write(full);
        }
    }

    var q16 = new JobQueueManager(hwService);
    int rollingEventsFired = 0;
    q16.RollingPartFinalized += (_, _) => Interlocked.Increment(ref rollingEventsFired);
    var job16 = q16.EnqueueNewJob(
        sourceFolder: s16In,
        outputFolder: s16Out,
        qualityPresetId: "1080p60_8bit_mp4",
        preferredEncoderId: "auto",
        photoDurationSeconds: 1.5,
        customMaxPartDurationSec: 4.2,
        customMaxPartSizeBytes: BoxJob.DefaultMaxPartBytes,
        cleanCacheOnComplete: true,
        pauseAfterEachPart: false);

    q16.StartOrResumeQueue();
    await q16.WaitForIdleAsync();

    Assert(job16.Status == JobStatus.Completed, $"含損毀檔之滾動合併任務應順利結案 Completed，實際 {job16.Status}, Err={job16.LastError}");
    Assert(job16.CompletedItems == 8 && job16.FailedItems == 3,
        $"預期 8 成功 + 3 失敗，實際 Completed={job16.CompletedItems}, Failed={job16.FailedItems}");
    Assert(rollingEventsFired >= 1, $"即使有 3 筆損毀檔，滾動提前合併仍必須於轉碼期間正常觸發（實際觸發 {rollingEventsFired} 次）！");
    Assert(job16.Parts.Count >= 3, $"8 張 1.5s 照片在 4.2s 上限下應產出至少 3 卷 Part，實際 {job16.Parts.Count}");

    var failed0 = job16.Items[0];
    var failed3 = job16.Items[3];
    var failed7 = job16.Items[7];
    Assert(failed0.Status == SegmentStatus.Failed && (failed0.ErrorMessage?.Contains("PDF", StringComparison.OrdinalIgnoreCase) ?? false),
        $"%PDF- 偽裝圖應快速診斷回報 PDF 原因，實際：{failed0.ErrorMessage}");
    Assert(failed3.Status == SegmentStatus.Failed && (failed3.ErrorMessage?.Contains("0x00", StringComparison.OrdinalIgnoreCase) ?? false),
        $"全零損毀檔應快速診斷回報 0x00 原因，實際：{failed3.ErrorMessage}");
    Assert(failed7.Status == SegmentStatus.Failed && (failed7.ErrorMessage?.Contains("檔頭", StringComparison.OrdinalIgnoreCase) ?? false),
        $"亂碼檔頭損毀檔應清楚診斷檔頭損毀原因，實際：{failed7.ErrorMessage}");

    foreach (PartResult pr in job16.Parts)
    {
        Assert(!pr.ContainsItemIndex(0) && !pr.ContainsItemIndex(3) && !pr.ContainsItemIndex(7),
            $"Part {pr.PartNumber} 的 ContainsItemIndex 不得包含已略過的失敗項目索引！");
        await VerifyVideoStreamDualDecodeAsync(pr.VideoOutputPath, 1920, 1080, "aac");
    }
    string segDir16 = PortableEnvironment.ResolveJobSegmentCacheDirectory(job16);
    Assert(!Directory.Exists(segDir16) || Directory.GetFiles(segDir16, "seg_*.mp4").Length == 0,
        "多卷含失敗項目任務完卷後必須已清理暫存切片，不可殘留多餘暫存檔！");
    Console.WriteLine($"  -> 16C 穿插 3 種損毀圖之滾動合併成功（期間提前觸發 {rollingEventsFired} 次分卷釋放，共 {job16.Parts.Count} Parts，0 殘留暫存，診斷訊息精準）！");

    // -------------------------------------------------------------------------
    // 16D：手動多卷提前封裝（首筆即 Failed + 後續 5 筆 Completed 跨 2 卷 + 2 筆 Pending），100% 重現 MOM 任務情境！
    // -------------------------------------------------------------------------
    string s16dIn = Path.Combine(workRoot, "Stage16D_ManualCorruptIn");
    string s16dOut = Path.Combine(workRoot, "Stage16D_ManualCorruptOut");
    Directory.CreateDirectory(s16dIn);
    Directory.CreateDirectory(s16dOut);
    for (int i = 0; i < 8; i++)
    {
        string p = Path.Combine(s16dIn, $"K_{i:D2}.jpg");
        if (i == 0)
            File.WriteAllBytes(p, Encoding.ASCII.GetBytes("%PDF-1.4\ncorrupt\n"));
        else
        {
            using var img = new MagickImage($"xc:hsl({(i * 45) % 360},70%,50%)", 1920, 1080);
            img.Format = MagickFormat.Jpg;
            img.Write(p);
        }
    }

    var q16d = new JobQueueManager(hwService);
    var job16d = q16d.EnqueueNewJob(s16dIn, s16dOut, "1080p60_8bit_mp4", "auto", 1.5, customMaxPartDurationSec: 4.2, cleanCacheOnComplete: true, pauseAfterEachPart: false);
    var scanner16d = new MediaScannerService();
    var scanned16d = await scanner16d.ScanFolderAsync(s16dIn, 4.2, BoxJob.DefaultMaxPartBytes, s16dOut, ".mp4", 60);
    string segDir16d = PortableEnvironment.ResolveJobSegmentCacheDirectory(job16d);
    Directory.CreateDirectory(segDir16d);
    scanned16d[0].Status = SegmentStatus.Failed;
    scanned16d[0].ErrorMessage = "來源照片無法解碼：PDF";
    for (int i = 1; i <= 5; i++)
    {
        var segOut = await transcoder.TranscodeItemAsync(scanned16d[i], preset1080, enc1080, false, 1.5, segDir16d, CancellationToken.None);
        scanned16d[i].SegmentFileName = segOut.SegmentFileName;
        scanned16d[i].EncodedSizeBytes = segOut.EncodedSizeBytes;
        scanned16d[i].EncodedDurationSeconds = segOut.EncodedDurationSeconds;
        scanned16d[i].Status = SegmentStatus.Completed;
    }
    q16d.MutateStateUnderLock(() =>
    {
        job16d.Items = scanned16d;
        job16d.TotalItems = scanned16d.Count;
        job16d.CompletedItems = 5;
        job16d.FailedItems = 1;
        job16d.Status = JobStatus.Paused;
        job16d.LockedFfmpegEncoder = enc1080.FfmpegEncoderName;
        job16d.LockedCodecFamily = enc1080.CodecFamily;
        job16d.LockedUse10Bit = false;
    });

    var (fCnt, fBytes) = q16d.GetFlushableUnmergedSegmentsInfo(job16d.JobId);
    Assert(fCnt == 5 && fBytes > 0, $"首筆 Failed 時，手動提前封裝仍必須偵測到後續 5 筆已完成切片，實際 {fCnt}");

    var (manualOk, manualMsg, manualParts) = await q16d.FlushCompletedSegmentsToPartNowAsync(job16d.JobId);
    Assert(manualOk && manualParts.Count >= 2, $"5 筆 1.5s 切片 (4.2s 上限) 應逐卷手動封裝為至少 2 Parts，實際 ok={manualOk}, parts={manualParts.Count}, msg={manualMsg}");
    for (int i = 1; i <= 5; i++)
    {
        Assert(scanned16d[i].SegmentCleanedAfterPartMerge && !File.Exists(Path.Combine(segDir16d, scanned16d[i].SegmentFileName)),
            $"手動逐卷封裝後第 {i} 筆暫存切片必須已立即刪除！");
    }

    // 刪除 Part 1 後繼續完成最後 2 筆 Pending，驗證不重轉且順利結案！
    File.Delete(manualParts[0].VideoOutputPath);
    q16d.StartOrResumeQueue();
    await q16d.WaitForIdleAsync();
    Assert(job16d.Status == JobStatus.Completed && job16d.CompletedItems == 7 && job16d.FailedItems == 1 && job16d.Parts.Count >= 3,
        $"手動逐卷釋放並刪檔續作應順利完卷，實際 Status={job16d.Status}, Completed={job16d.CompletedItems}, Parts={job16d.Parts.Count}");
    Assert(!File.Exists(manualParts[0].VideoOutputPath), "已刪除的 Part 1 絕不可重轉重建");
    await VerifyVideoStreamDualDecodeAsync(job16d.Parts[^1].VideoOutputPath, 1920, 1080, "aac");
    Console.WriteLine($"  -> 16D 首筆 Failed + 5 筆跨 2 卷手動逐卷提前封裝 + 刪檔續作完卷 ({job16d.Parts.Count} Parts) 100% 通過！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static async Task RunStage17SinglePartRebuildAndFastStartTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);

    string s17In = Path.Combine(workRoot, "Stage17_RebuildIn");
    string s17Out = Path.Combine(workRoot, "Stage17_RebuildOut");
    Directory.CreateDirectory(s17In);
    Directory.CreateDirectory(s17Out);

    DateTime baseDt = new(2025, 5, 1, 9, 0, 0);
    for (int i = 0; i < 6; i++)
    {
        string p = Path.Combine(s17In, $"R_{baseDt.AddMinutes(i):yyyyMMdd_HHmmss}_{i + 1:D2}.jpg");
        using var img = new MagickImage($"xc:hsl({(i * 60) % 360},70%,48%)", 1920, 1080);
        img.Format = MagickFormat.Jpg;
        img.Quality = 90;
        img.Write(p);
    }

    var q = new JobQueueManager(hwService);
    var job = q.EnqueueNewJob(
        sourceFolder: s17In,
        outputFolder: s17Out,
        qualityPresetId: "1080p60_8bit_mp4",
        preferredEncoderId: "auto",
        photoDurationSeconds: 1.5,
        customMaxPartDurationSec: 4.2,
        customMaxPartSizeBytes: BoxJob.DefaultMaxPartBytes,
        cleanCacheOnComplete: true,
        pauseAfterEachPart: false);

    q.StartOrResumeQueue();
    await q.WaitForIdleAsync();

    Assert(job.Status == JobStatus.Completed && job.Parts.Count >= 3,
        $"Stage 17 初始任務應完卷並產出至少 3 Parts，實際 Status={job.Status}, Parts={job.Parts.Count}");

    // 17A：檢查單趟 -moov_size 合併產出之 MP4 盒狀結構（moov 必須嚴格位於 mdat 之前，符合 YouTube FastStart 且免二次重寫 SSD！）
    PartResult p1 = job.Parts[0];
    PartResult p2 = job.Parts[1];
    PartResult p3 = job.Parts[^1];
    AssertMp4MoovBeforeMdat(p2.VideoOutputPath);

    // 17B：驗證純 C# 零子程序 MP4 時長解析器與 ffprobe 真實輸出誤差 < 0.005s
    bool fastOk = SegmentTranscoderService.TryReadIsoBmffMaxDurationSeconds(p2.VideoOutputPath, out double fastDur);
    Assert(fastOk && fastDur > 1.0, $"純 C# ISO-BMFF 時長解析失敗 ({p2.VideoOutputPath})");
    var probeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, [
        "-v", "quiet", "-print_format", "json", "-show_entries", "format=duration:stream=duration",
        "-i", PortableEnvironment.ToFfmpegFileUrl(p2.VideoOutputPath)
    ]);
    Assert(probeRes.ExitCode == 0, "ffprobe 比對呼叫失敗");
    using (JsonDocument doc = JsonDocument.Parse(probeRes.StandardOutput))
    {
        double ffprobeMax = 0;
        if (doc.RootElement.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var dEl) &&
            double.TryParse(dEl.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double fd))
            ffprobeMax = Math.Max(ffprobeMax, fd);
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (s.TryGetProperty("duration", out var sdEl) &&
                double.TryParse(sdEl.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sd))
                ffprobeMax = Math.Max(ffprobeMax, sd);
        }
        Assert(Math.Abs(fastDur - ffprobeMax) < 0.005,
            $"純 C# 時長 ({fastDur:F6}s) 與 ffprobe ({ffprobeMax:F6}s) 誤差過大！");
    }
    Console.WriteLine($"  -> 17A/17B 單趟 -moov_size 快啟 (moov 位於 mdat 前) 與純 C# 零子程序時長解析 ({fastDur:F3}s) 100% 精準通過！");

    // 17C：刪除已完卷任務中的 Part 2 主影片 -> 單獨呼叫 RequestRebuildSpecificPartAsync 重做 Part 2 -> 驗證 Part 1 與 Part 3 絲毫不動！
    DateTime p1MtimeBefore = new FileInfo(p1.VideoOutputPath).LastWriteTimeUtc;
    long p1SizeBefore = new FileInfo(p1.VideoOutputPath).Length;
    DateTime p3MtimeBefore = new FileInfo(p3.VideoOutputPath).LastWriteTimeUtc;
    long p3SizeBefore = new FileInfo(p3.VideoOutputPath).Length;

    var (delOk, delMsg, _) = await q.DeleteLocalPartVideoKeepRecordsAsync(job.JobId, p2.PartNumber);
    Assert(delOk && p2.LocalVideoDeletedByUser && !File.Exists(p2.VideoOutputPath), $"刪除 Part 2 失敗: {delMsg}");

    var (rebOk, rebMsg) = await q.RequestRebuildSpecificPartAsync(job.JobId, p2.PartNumber);
    Assert(rebOk, $"請求單獨重做 Part 2 失敗: {rebMsg}");
    await q.WaitForIdleAsync();

    Assert(job.RebuildingPartNumber == null && job.Status == JobStatus.Completed,
        $"單獨重做 Part 2 後應自動恢復 Completed 狀態並清除重做旗標，實際 Status={job.Status}, Rebuild={job.RebuildingPartNumber}");
    Assert(!p2.LocalVideoDeletedByUser && File.Exists(p2.VideoOutputPath) && File.Exists(p2.SrtSubtitlePath),
        "重做完成後 Part 2 主影片與 .srt 必須重新產生且 LocalVideoDeletedByUser=false");
    AssertMp4MoovBeforeMdat(p2.VideoOutputPath);
    await VerifyVideoStreamDualDecodeAsync(p2.VideoOutputPath, 1920, 1080, "aac");

    string rebuildSegDir = Path.Combine(PortableEnvironment.ResolveJobSegmentCacheDirectory(job), $"rebuild_p{p2.PartNumber:D4}");
    Assert(!Directory.Exists(rebuildSegDir), "重做完成後必須立即清理隔離暫存目錄 rebuild_pXXXX");
    Assert(new FileInfo(p1.VideoOutputPath).LastWriteTimeUtc == p1MtimeBefore && new FileInfo(p1.VideoOutputPath).Length == p1SizeBefore,
        "單獨重做 Part 2 絕不可改動 Part 1！");
    Assert(new FileInfo(p3.VideoOutputPath).LastWriteTimeUtc == p3MtimeBefore && new FileInfo(p3.VideoOutputPath).Length == p3SizeBefore,
        "單獨重做 Part 2 絕不可改動 Part 3！");

    // 17D：模擬 MOM 進行中暫停態（只完成 Part 1 並已刪檔，尚有後續 Pending）-> 單獨重做 Part 1 -> 必須只重做 Part 1 後安全暫停，再點繼續完成剩餘卷！
    string s17dOut = Path.Combine(workRoot, "Stage17D_PausedRebuildOut");
    Directory.CreateDirectory(s17dOut);
    var q2 = new JobQueueManager(hwService);
    var job2 = q2.EnqueueNewJob(s17In, s17dOut, "1080p60_8bit_mp4", "auto", 1.5, customMaxPartDurationSec: 4.2, cleanCacheOnComplete: true, pauseAfterEachPart: true);
    q2.StartOrResumeQueue();
    await q2.WaitForIdleAsync();
    Assert(job2.Status == JobStatus.Paused && job2.Parts.Count == 1, $"預期暫停於 Part 1，實際 Status={job2.Status}, Parts={job2.Parts.Count}");

    PartResult j2p1 = job2.Parts[0];
    var (d2Ok, _, _) = await q2.DeleteLocalPartVideoKeepRecordsAsync(job2.JobId, 1);
    Assert(d2Ok && !File.Exists(j2p1.VideoOutputPath), "應成功刪除暫停任務的 Part 1 影片");

    var (r2Ok, r2Msg) = await q2.RequestRebuildSpecificPartAsync(job2.JobId, 1);
    Assert(r2Ok, $"暫停態請求重做 Part 1 失敗: {r2Msg}");
    await q2.WaitForIdleAsync();

    Assert(job2.RebuildingPartNumber == null && job2.Status == JobStatus.Paused && job2.Parts.Count == 1,
        $"暫停態單獨重做 Part 1 完成後應停住等待上傳（不得衝去跑後續卷），實際 Status={job2.Status}, Parts={job2.Parts.Count}");
    Assert(!j2p1.LocalVideoDeletedByUser && File.Exists(j2p1.VideoOutputPath), "重做後的 Part 1 主影片必須已落地");
    await VerifyVideoStreamDualDecodeAsync(j2p1.VideoOutputPath, 1920, 1080, "aac");
    Console.WriteLine("  -> 17C/17D 已完卷刪檔單卷重做（不動他卷）與進行中暫停態單獨重做 Part 1（完卷即停不越界）100% 通過！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static void AssertMp4MoovBeforeMdat(string mp4Path)
{
    using var fs = PortableEnvironment.OpenExtendedFileStream(mp4Path, FileMode.Open, FileAccess.Read, FileShare.Read);
    Span<byte> hdr = stackalloc byte[16];
    long pos = 0;
    long moovPos = -1, mdatPos = -1;
    while (pos + 8 <= fs.Length)
    {
        fs.Position = pos;
        if (fs.Read(hdr[..8]) < 8) break;
        uint sz32 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
        string boxType = Encoding.ASCII.GetString(hdr[4..8]);
        long boxSz;
        if (sz32 == 1)
        {
            if (fs.Read(hdr[8..16]) < 8) break;
            boxSz = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
        }
        else if (sz32 == 0)
        {
            boxSz = fs.Length - pos;
        }
        else
        {
            boxSz = sz32;
        }
        if (boxType == "moov" && moovPos < 0) moovPos = pos;
        if (boxType == "mdat" && mdatPos < 0) mdatPos = pos;
        if (boxSz < 8) break;
        pos += boxSz;
    }
    Assert(moovPos >= 0 && mdatPos >= 0 && moovPos < mdatPos,
        $"MP4 ({mp4Path}) 的 moov ({moovPos}) 必須位於 mdat ({mdatPos}) 之前以達成單趟 FastStart！");
}

static async Task RunStage18ZeroSsdRamSegmentPipelineTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    string s18In = Path.Combine(workRoot, "Stage18_RamZeroSsdIn");
    string s18SegDir = Path.Combine(workRoot, "Stage18_ZeroSsdSegDir");
    string s18Out = Path.Combine(workRoot, "Stage18_ZeroSsdOut");
    Directory.CreateDirectory(s18In);
    Directory.CreateDirectory(s18SegDir);
    Directory.CreateDirectory(s18Out);

    // 準備真實混合素材：4 張照片 + 2 部真實影片 + 1 段真實 WAV 語音
    for (int i = 0; i < 4; i++)
    {
        string p = Path.Combine(s18In, $"20260401_1000{i:D2}_photo.jpg");
        using var img = new MagickImage($"xc:hsl({(i * 80) % 360},75%,45%)", 1920, 1080);
        img.Format = MagickFormat.Jpg;
        img.Quality = 90;
        img.Write(p);
    }

    string vid1 = Path.Combine(s18In, "20260401_100100_vid1.mp4");
    string vid2 = Path.Combine(s18In, "20260401_100200_vid2.mp4");
    foreach (string vp in new[] { vid1, vid2 })
    {
        var rv = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-t", "1.5", "-i", "testsrc2=s=1920x1080:r=60",
            "-f", "lavfi", "-t", "1.5", "-i", "sine=frequency=520:sample_rate=48000",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", vp
        ]);
        Assert(rv.ExitCode == 0, $"建立 Stage 18 測試影片失敗: {rv.StandardError}");
    }

    string aud1 = Path.Combine(s18In, "20260401_100300_voice.wav");
    var ra = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.2", "-i", "sine=frequency=660:sample_rate=16000",
        "-c:a", "pcm_s16le", "-ar", "16000", "-ac", "1", aud1
    ]);
    Assert(ra.ExitCode == 0, $"建立 Stage 18 測試語音失敗: {ra.StandardError}");

    var hwSummary = await hwService.GetCapabilitiesAsync(forceReprobe: false);
    var preset = QualityPreset.GetByIdOrDefault("1080p60_8bit_mp4");
    var encoder = hwService.SelectBestEncoder(hwSummary, preset, "auto");
    bool use10Bit = preset.Use10Bit && encoder.Supports10BitForPreset(preset);
    var scanner = new MediaScannerService();
    var scanned = await scanner.ScanFolderAsync(s18In, 36000);
    Assert(scanned.Count == 7, $"Stage 18 預期掃描 7 筆混合素材，實際 {scanned.Count}");

    var transcoder = new SegmentTranscoderService();
    string targetPixFmt = SegmentTranscoderService.GetTargetPixelFormat(encoder, use10Bit);
    int frameBytes = (int)PhotoDecoderService.ComputeRawYuvFrameByteLength(preset.Width, preset.Height, targetPixFmt);

    // 18A：驗證照片熱啟動批次 + 影片 + 錄音 + 共用靜音模板「100% 零 SSD 中繼檔」直入 RamSegmentStore！
    using var rawPool = new RawFrameMemoryPool(frameBytes, 128L * 1024L * 1024L);
    using var ramStore = RamSegmentStore.CreateWithCustomBudget(512L * 1024L * 1024L, minHeadroomBytes: 256L * 1024L * 1024L);
    Assert(ramStore != null, "RamSegmentStore 本機 HTTP 媒體伺服器必須成功啟動");

    string? silentUrl = await transcoder.EnsureSharedSilentAudioAsync(preset, 1.5, s18SegDir, CancellationToken.None, ramStore);
    Assert(!string.IsNullOrEmpty(silentUrl) && silentUrl.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase),
        $"共用靜音模板必須直存 RAM HTTP URL，實際={silentUrl}");
    Assert(Directory.GetFiles(s18SegDir).Length == 0, "產生共用靜音模板不應在 SSD 建立任何檔案！");

    // 4 張照片熱啟動批次轉碼 -> 全部進 RAM、0 檔案落盤
    var photoItems = scanned.Where(x => x.Kind == MediaKind.Photo).ToList();
    var preparedBatch = photoItems.Select(pi =>
        transcoder.PrepareWorkItemOnCpu(pi, preset, encoder, use10Bit, s18SegDir, scratchDir: null, CancellationToken.None, rawPool, ramStore)).ToList();
    var batchOutcomes = await transcoder.TryTranscodePhotoBatchAsync(
        preparedBatch, preset, encoder, use10Bit, 1.5, s18SegDir, silentUrl, 2, CancellationToken.None, ramStore);
    Assert(batchOutcomes != null && batchOutcomes.Count == 4, "4 張照片純 RAM 熱啟動批次必須全部成功");
    for (int i = 0; i < 4; i++)
    {
        Assert(batchOutcomes![i].StoredInRam && ramStore!.ContainsSegment(batchOutcomes[i].SegmentFileName),
            $"第 {i} 張照片切片必須常駐於 RAM");
        photoItems[i].SegmentFileName = batchOutcomes[i].SegmentFileName;
        photoItems[i].EncodedSizeBytes = batchOutcomes[i].EncodedSizeBytes;
        photoItems[i].EncodedDurationSeconds = batchOutcomes[i].EncodedDurationSeconds;
        photoItems[i].Status = SegmentStatus.Completed;
        Assert(batchOutcomes[i].EncodedDurationSeconds is >= 1.3 and <= 1.8,
            $"純 C# 解析 RAM fMP4 照片時長應為 ~1.5s，實際={batchOutcomes[i].EncodedDurationSeconds:F3}s");
    }
    Assert(Directory.GetFiles(s18SegDir).Length == 0, $"4 張照片批次完成後 s18SegDir 必須為 0 檔案，實際={string.Join(",", Directory.GetFiles(s18SegDir))}");

    // 1 部影片直入 RAM -> 0 檔案落盤
    var videoItems = scanned.Where(x => x.Kind == MediaKind.Video).ToList();
    var vidRamOutcome = await transcoder.TranscodeItemAsync(
        videoItems[0], preset, encoder, use10Bit, 1.5, s18SegDir, CancellationToken.None,
        rawFrameMemoryPool: rawPool, ramStore: ramStore);
    Assert(vidRamOutcome.StoredInRam && ramStore!.ContainsSegment(vidRamOutcome.SegmentFileName), "影片切片必須常駐 RAM 零落地");
    Assert(vidRamOutcome.EncodedDurationSeconds is >= 1.3 and <= 1.9, $"RAM 影片時長應為 ~1.5s，實際={vidRamOutcome.EncodedDurationSeconds:F3}s");
    videoItems[0].SegmentFileName = vidRamOutcome.SegmentFileName;
    videoItems[0].EncodedSizeBytes = vidRamOutcome.EncodedSizeBytes;
    videoItems[0].EncodedDurationSeconds = vidRamOutcome.EncodedDurationSeconds;
    videoItems[0].Status = SegmentStatus.Completed;
    Assert(Directory.GetFiles(s18SegDir).Length == 0, "影片轉碼完成後 s18SegDir 必須仍為 0 檔案！");

    // 1 段錄音直入 RAM -> 0 檔案落盤
    var audioItem = scanned.First(x => x.Kind == MediaKind.Audio);
    var audRamOutcome = await transcoder.TranscodeItemAsync(
        audioItem, preset, encoder, use10Bit, 1.5, s18SegDir, CancellationToken.None,
        rawFrameMemoryPool: rawPool, ramStore: ramStore);
    Assert(audRamOutcome.StoredInRam && ramStore!.ContainsSegment(audRamOutcome.SegmentFileName), "錄音切片必須常駐 RAM 零落地");
    audioItem.SegmentFileName = audRamOutcome.SegmentFileName;
    audioItem.EncodedSizeBytes = audRamOutcome.EncodedSizeBytes;
    audioItem.EncodedDurationSeconds = audRamOutcome.EncodedDurationSeconds;
    audioItem.Status = SegmentStatus.Completed;
    Assert(Directory.GetFiles(s18SegDir).Length == 0, "錄音轉碼完成後 s18SegDir 必須仍為 0 檔案！");
    Console.WriteLine($"  -> 18A 驗證通過：4 張批次照片 + 1 部影片 + 1 段錄音 + 靜音模板全程 0 Bytes 落盤（共省下 {ramStore!.TotalSavedSsdWriteBytes / 1_000_000.0:F2} MB SSD 中繼寫入）！");

    // 18B：刻意將第 2 部影片編到磁碟（模擬既有歷史磁碟切片），再與 RAM 內 6 個切片混合單趟 -moov_size 合併，嚴格雙解碼驗證！
    var vidDiskOutcome = await transcoder.TranscodeItemAsync(
        videoItems[1], preset, encoder, use10Bit, 1.5, s18SegDir, CancellationToken.None,
        rawFrameMemoryPool: rawPool, ramStore: null);
    Assert(!vidDiskOutcome.StoredInRam && File.Exists(Path.Combine(s18SegDir, vidDiskOutcome.SegmentFileName)), "模擬既有磁碟切片必須落地");
    videoItems[1].SegmentFileName = vidDiskOutcome.SegmentFileName;
    videoItems[1].EncodedSizeBytes = vidDiskOutcome.EncodedSizeBytes;
    videoItems[1].EncodedDurationSeconds = vidDiskOutcome.EncodedDurationSeconds;
    videoItems[1].Status = SegmentStatus.Completed;

    var fakeJob = new BoxJob
    {
        Title = "Stage18_MixedRamDisk",
        SourceFolderPath = s18In,
        OutputFolderPath = s18Out,
        QualityPresetId = preset.Id,
        Items = scanned
    };
    var splitter = new PartSplitterAndChapterService();
    var mixedParts = await splitter.AssembleAllPartsAsync(fakeJob, preset, s18SegDir, progress: null, CancellationToken.None, null, ramStore);
    Assert(mixedParts.Count == 1 && File.Exists(mixedParts[0].VideoOutputPath), "磁碟+RAM 混合單趟合併必須產出 1 部完整箱子");
    AssertMp4MoovBeforeMdat(mixedParts[0].VideoOutputPath);
    await VerifyVideoStreamDualDecodeAsync(mixedParts[0].VideoOutputPath, 1920, 1080, "aac");
    Console.WriteLine($"  -> 18B 磁碟+RAM 混合直出單趟 -moov_size 封裝（總長 {mixedParts[0].TotalDurationSeconds:F2}s，CPU+D3D11VA 雙解碼 0 錯誤）100% 通過！");

    // 18C：完整 JobQueueManager 實測「RAM 達水位自動直出成卷 (DirectMergeWhenRamFull = true)」：
    // 建立 4 部高熵動態雜訊影片 (每部約 8~10 MB) + 4 張照片 + 1 段錄音，設定 16 MiB 測試預算（水位 12.8 MiB，單卷上限維持 250 GB），
    // 確保中途必達 RAM 水位並自動由記憶體直接無損封裝出 >=2 卷 Part 且全數雙解碼 0 錯誤！
    string s18cIn = Path.Combine(workRoot, "Stage18C_RamAutoDirectMergeIn");
    string s18cOut = Path.Combine(workRoot, "Stage18C_RamAutoDirectMergeOut");
    Directory.CreateDirectory(s18cIn);
    Directory.CreateDirectory(s18cOut);
    foreach (string f in Directory.GetFiles(s18In, "*.jpg"))
    {
        File.Copy(f, Path.Combine(s18cIn, Path.GetFileName(f)), overwrite: true);
    }
    File.Copy(aud1, Path.Combine(s18cIn, Path.GetFileName(aud1)), overwrite: true);
    foreach (string extraName in new[] { "20260401_100100_v1.mp4", "20260401_100130_v2.mp4", "20260401_100200_v3.mp4", "20260401_100230_v4.mp4" })
    {
        var rExtra = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-t", "2.0", "-i", "testsrc2=s=1920x1080:r=60,noise=alls=45:allf=t+u",
            "-f", "lavfi", "-t", "2.0", "-i", "sine=frequency=580:sample_rate=48000",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", Path.Combine(s18cIn, extraName)
        ]);
        Assert(rExtra.ExitCode == 0, $"建立 Stage 18C 測試影片失敗: {rExtra.StandardError}");
    }

    var q = new JobQueueManager(hwService)
    {
        TestRamStoreCustomBudgetBytes = 16L * 1024L * 1024L // 16 MiB 預算 (水位 12.8 MiB)
    };
    bool sawRamDirectMergeLog = false;
    var s18cLogs = new List<string>();
    q.LogEmitted += line =>
    {
        s18cLogs.Add(line);
        if (line.Contains("RAM直出成卷", StringComparison.Ordinal))
            sawRamDirectMergeLog = true;
    };

    var job18c = q.EnqueueNewJob(
        s18cIn, s18cOut, "2k60_8bit_mp4", "auto", 2.0,
        customMaxPartDurationSec: BoxJob.DefaultMaxPartSeconds,
        customMaxPartSizeBytes: BoxJob.DefaultMaxPartBytes,
        cleanCacheOnComplete: true,
        pauseAfterEachPart: false,
        directMergeWhenRamFull: true);

    q.StartOrResumeQueue();
    await q.WaitForIdleAsync();
    long totalEncoded18c = job18c.Items.Sum(i => i.EncodedSizeBytes);
    Assert(job18c.Status == JobStatus.Completed && job18c.FailedItems == 0 && job18c.CompletedItems == 9,
        $"Stage 18C 任務必須 100% 完成，實際 Status={job18c.Status}, Completed={job18c.CompletedItems}, Err={job18c.LastError}");
    Assert(job18c.Parts.Count >= 2 && sawRamDirectMergeLog,
        $"Stage 18C 必須在單卷 250GB 上限未滿前因 RAM 水位自動直出成卷（>=2 Parts），實際 Parts={job18c.Parts.Count}, sawLog={sawRamDirectMergeLog}, totalEncoded={totalEncoded18c / 1_000_000.0:F2}MB\nLogs:\n{string.Join("\n", s18cLogs)}");
    var ramSnapAfter = q.GetRamCacheStatusSnapshot();
    Assert(ramSnapAfter.TotalSavedSsdWriteBytes > 0, "Stage 18C 必須累計真實省下的 SSD 寫入位元組");
    foreach (PartResult pr in job18c.Parts)
    {
        AssertMp4MoovBeforeMdat(pr.VideoOutputPath);
        await VerifyVideoStreamDualDecodeAsync(pr.VideoOutputPath, 2560, 1440, "aac");
    }
    Console.WriteLine($"  -> 18C JobQueueManager 極致大記憶體模式通過：產出 {job18c.Parts.Count} 卷（RAM 滿水位自動直出觸發={sawRamDirectMergeLog}，總計省下 {ramSnapAfter.TotalSavedSsdWriteBytes / 1_000_000.0:F2} MB SSD 寫入），全數雙解碼 0 錯誤！");

    // 18D：驗證進行中按「暫停」時，常駐 RAM 的已完成切片自動安全順序落盤，點擊「繼續」直接接續並無損完成（零重轉、零損毀）！
    string s18dOut = Path.Combine(workRoot, "Stage18D_PauseFlushResumeOut");
    Directory.CreateDirectory(s18dOut);
    var qPause = new JobQueueManager(hwService)
    {
        TestRamStoreCustomBudgetBytes = 512L * 1024L * 1024L
    };
    bool sawPauseFlushLog = false;
    var pauseTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var job18d = qPause.EnqueueNewJob(s18In, s18dOut, "1080p60_8bit_mp4", "auto", 1.5, cleanCacheOnComplete: true, pauseAfterEachPart: false, directMergeWhenRamFull: true);
    qPause.LogEmitted += line =>
    {
        if (line.Contains("暫停安全落盤完成", StringComparison.Ordinal))
            sawPauseFlushLog = true;
    };
    qPause.StateChanged += () =>
    {
        if (job18d.CompletedItems >= 2 && job18d.CompletedItems < job18d.TotalItems)
            pauseTriggered.TrySetResult();
    };
    qPause.StartOrResumeQueue();
    await Task.WhenAny(pauseTriggered.Task, Task.Delay(15000));
    await qPause.PauseQueueAsync();
    if (job18d.Status == JobStatus.Paused && job18d.CompletedItems > 0)
    {
        string segDir18d = PortableEnvironment.ResolveJobSegmentCacheDirectory(job18d);
        int diskSegsAfterPause = Directory.Exists(segDir18d) ? Directory.GetFiles(segDir18d, "seg_*.mp4").Length : 0;
        Assert(diskSegsAfterPause >= job18d.CompletedItems,
            $"暫停後 RAM 中已完成切片必須安全落盤至磁碟，預期 >={job18d.CompletedItems}，實際 {diskSegsAfterPause}");
        await qPause.StartOrResumeQueueAsync();
        await qPause.WaitForIdleAsync();
    }
    Assert(job18d.Status == JobStatus.Completed && job18d.CompletedItems == 7 && job18d.FailedItems == 0,
        $"Stage 18D 暫停落盤續傳後必須 100% 完成，實際 Status={job18d.Status}, Completed={job18d.CompletedItems}");
    foreach (PartResult pr in job18d.Parts)
    {
        AssertMp4MoovBeforeMdat(pr.VideoOutputPath);
        await VerifyVideoStreamDualDecodeAsync(pr.VideoOutputPath, 1920, 1080, "aac");
    }
    Console.WriteLine($"  -> 18D 暫停安全落盤與續傳驗證通過（觸發落盤={sawPauseFlushLog}，續傳封裝雙解碼 0 錯誤）！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static async Task RunStage19NativeVirtualMemoryAndDeadlockImmunityTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    // 19A：驗證 Windows Commit Charge 雙重守門 + Win32 VirtualAlloc/VirtualFree 免 GC 瞬間歸還 PrivateMemorySize64（根治 99 GB LOH 膨脹！）
    var detailedMem = PortableEnvironment.GetDetailedSystemMemoryStatusBytes();
    var safeMem = PortableEnvironment.GetSystemMemoryStatusBytes();
    Assert(detailedMem.TotalPhysicalBytes > 0 && detailedMem.AvailablePhysicalBytes > 0 &&
           detailedMem.TotalCommitBytes >= detailedMem.TotalPhysicalBytes && detailedMem.AvailableCommitBytes > 0,
        $"系統詳細記憶體探測異常: Phys={detailedMem.AvailablePhysicalBytes}/{detailedMem.TotalPhysicalBytes}, Commit={detailedMem.AvailableCommitBytes}/{detailedMem.TotalCommitBytes}");
    long expectedMinAvail = Math.Min(detailedMem.AvailablePhysicalBytes, detailedMem.AvailableCommitBytes);
    Assert(Math.Abs(safeMem.AvailablePhysicalBytes - expectedMinAvail) < 512L * 1024L * 1024L,
        $"GetSystemMemoryStatusBytes 必須同時受制於實體可用與 Windows Commit 可用下限！");

    using var emptyHighHeadroomStore = RamSegmentStore.CreateWithCustomBudget(64L * 1024L * 1024L, minHeadroomBytes: 100L * 1024L * 1024L * 1024L * 1024L);
    Assert(emptyHighHeadroomStore != null && !emptyHighHeadroomStore.IsHighWatermarkReached,
        "當 RAM 暫存池為空時，IsHighWatermarkReached 必須永遠為 false（不可空轉 30 秒等待）！");

    using (var vmStore = RamSegmentStore.CreateWithCustomBudget(512L * 1024L * 1024L, minHeadroomBytes: 128L * 1024L * 1024L))
    {
        Assert(vmStore != null, "19A RamSegmentStore 建立失敗");
        using var curProc = Process.GetCurrentProcess();
        curProc.Refresh();
        long baselinePriv = curProc.PrivateMemorySize64;

        byte[] patternChunk = new byte[4 * 1024 * 1024];
        for (int i = 0; i < patternChunk.Length; i += 4096)
            patternChunk[i] = (byte)((i / 4096) & 0xFF);

        const int segCount = 8;
        const int segSize = 32 * 1024 * 1024; // 8 × 32 MiB = 256 MiB
        for (int s = 0; s < segCount; s++)
        {
            using var ms = new MemoryStream(segSize);
            for (int c = 0; c < segSize / patternChunk.Length; c++)
                ms.Write(patternChunk, 0, patternChunk.Length);
            ms.Position = 0;

            var cap = await vmStore!.CaptureStreamToRamOrSpillAsync(ms, spillDiskPath: null, CancellationToken.None, allowSpillToDisk: false);
            Assert(cap.RamBlob != null && cap.TotalBytes == segSize, $"19A 第 {s} 塊原生記憶體配置失敗");
            vmStore.PutSegment($"vm_seg_{s:D2}.mp4", cap.RamBlob!, alreadyReserved: true);
        }

        curProc.Refresh();
        long peakPriv = curProc.PrivateMemorySize64;
        long deltaAlloc = peakPriv - baselinePriv;
        Assert(deltaAlloc >= 200L * 1024L * 1024L,
            $"19A 配置 256 MiB 後 PrivateMemorySize64 應顯著上升 (>=200 MiB)，實際僅增加 {deltaAlloc / (1024.0 * 1024.0):F1} MiB");

        // 逐一 RemoveSegment（刻意不呼叫 GC.Collect！驗證 Win32 VirtualFree 瞬間將 Private Bytes 歸還 Windows 核心）
        for (int s = 0; s < segCount; s++)
            vmStore!.RemoveSegment($"vm_seg_{s:D2}.mp4");

        curProc.Refresh();
        long afterFreePriv = curProc.PrivateMemorySize64;
        long deltaFreed = peakPriv - afterFreePriv;
        Assert(vmStore!.UsedBytes == 0 && vmStore.SegmentCount == 0,
            $"19A 清除後 UsedBytes 必須歸零，實際 {vmStore.UsedBytes}");
        Assert(deltaFreed >= 200L * 1024L * 1024L,
            $"19A 移除 256 MiB 後（零 GC）VirtualFree 必須瞬間退還 >=200 MiB Private Bytes 給 Windows，實際僅退還 {deltaFreed / (1024.0 * 1024.0):F1} MiB！");
        Console.WriteLine($"  -> 19A Win32 VirtualAlloc/VirtualFree 驗證通過：配置 +{deltaAlloc / (1024.0 * 1024.0):F1} MiB -> 免 GC 瞬間退還 -{deltaFreed / (1024.0 * 1024.0):F1} MiB Commit 給 Windows（AvailPhys={detailedMem.AvailablePhysicalBytes / (1024.0 * 1024.0 * 1024.0):F1} GiB / AvailCommit={detailedMem.AvailableCommitBytes / (1024.0 * 1024.0 * 1024.0):F1} GiB）！");
    }

    // 19B：驗證 ProcessRunner 雙向匿名管線 (pipe:0 + pipe:1) 於讀取端拋出 InsufficientMemoryException 時絕不死鎖，且即刻清除 ffmpeg 子程序！
    using (var tinyStore = RamSegmentStore.CreateWithCustomBudget(4L * 1024L * 1024L, minHeadroomBytes: 128L * 1024L * 1024L))
    {
        Assert(tinyStore != null, "19B tinyStore 建立失敗");
        var beforeFfmpegPids = Process.GetProcessesByName("ffmpeg").Select(p => p.Id).ToHashSet();

        int frameW = 1920, frameH = 1080;
        byte[] rawFrame = new byte[frameW * frameH * 3 / 2]; // nv12 3.11 MB/frame
        RandomNumberGenerator.Fill(rawFrame); // 高熵雜訊確保壓縮後迅速突破 4 MiB 上限

        var pipeArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "nv12", "-s", $"{frameW}x{frameH}", "-framerate", "30",
            "-i", "pipe:0",
            "-frames:v", "240",
            "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "80M", "-minrate", "80M", "-maxrate", "80M", "-bufsize", "16M",
            "-f", "mp4", "-movflags", "+frag_keyframe+delay_moov+default_base_moof", "pipe:1"
        };

        var swDeadlock = Stopwatch.StartNew();
        bool caughtInsufficientMem = false;
        try
        {
            await ProcessRunner.RunWithBinaryOutputAsync(
                PortableEnvironment.FfmpegPath,
                pipeArgs,
                readBinaryStdOutAsync: (stdOut, tok) => tinyStore!.CaptureStreamToRamOrSpillAsync(stdOut, spillDiskPath: null, tok, allowSpillToDisk: false),
                writeStdInAsync: async (stdIn, tok) =>
                {
                    for (int f = 0; f < 240; f++)
                    {
                        tok.ThrowIfCancellationRequested();
                        await stdIn.WriteAsync(rawFrame, tok);
                    }
                },
                cancellationToken: CancellationToken.None,
                timeoutMs: 30000);
        }
        catch (InsufficientMemoryException)
        {
            caughtInsufficientMem = true;
        }
        swDeadlock.Stop();

        Assert(caughtInsufficientMem, "19B 雙向管線超出 RAM 上限時必須即時回拋 InsufficientMemoryException！");
        Assert(swDeadlock.Elapsed.TotalSeconds < 10.0,
            $"19B 雙向管線中止耗時過長 ({swDeadlock.Elapsed.TotalSeconds:F2}s)，疑似未即刻中止卡死！");

        await Task.Delay(250);
        var leakedFfmpegPids = Process.GetProcessesByName("ffmpeg")
            .Select(p => p.Id)
            .Where(pid => !beforeFfmpegPids.Contains(pid))
            .ToList();
        Assert(leakedFfmpegPids.Count == 0, $"19B 偵測到殘留未結束之 ffmpeg 子程序 PID: {string.Join(",", leakedFfmpegPids)}");
        Assert(tinyStore!.UsedBytes == 0, $"19B 中止後 tinyStore 必須歸還所有已配額原生記憶體，實際殘留 {tinyStore.UsedBytes} bytes");
        Console.WriteLine($"  -> 19B 雙向 Pipe 故障防死鎖驗證通過：於 {swDeadlock.ElapsedMilliseconds} ms 內瞬間中止並清除 ffmpeg（0 殘留程序、0 記憶體洩漏）！");
    }

    // 19C：驗證高並行 HTTP 206 Range 讀取中同步 RemoveSegment / Dispose（原子參考計數防 Use-After-Free）
    using (var raceStore = RamSegmentStore.CreateWithCustomBudget(128L * 1024L * 1024L, minHeadroomBytes: 128L * 1024L * 1024L))
    {
        Assert(raceStore != null, "19C raceStore 建立失敗");
        const int blobSize = 24 * 1024 * 1024;
        byte[] srcData = new byte[blobSize];
        RandomNumberGenerator.Fill(srcData);
        string expectedHash = Convert.ToHexString(SHA256.HashData(srcData));

        using (var ms = new MemoryStream(srcData, writable: false))
        {
            var cap = await raceStore!.CaptureStreamToRamOrSpillAsync(ms, null, CancellationToken.None, allowSpillToDisk: false);
            Assert(cap.RamBlob != null, "19C 建置 24 MiB 測試區塊失敗");
            raceStore.PutSegment("seg_race.mp4", cap.RamBlob!, alreadyReserved: true);
        }

        string url = raceStore!.BuildSegmentHttpUrl("seg_race.mp4");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        int intactReads = 0;
        using var allHeadersReceived = new CountdownEvent(4);
        var readerTasks = Enumerable.Range(0, 4).Select(async rIdx =>
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            allHeadersReceived.Signal();
            // 故意等主執行緒呼叫 RemoveSegment，測試在底層字典項目已移除後仍持有原子參考計數安全讀完所有 24 MiB！
            await Task.Delay(30);
            byte[] got = await resp.Content.ReadAsByteArrayAsync();
            string gotHash = Convert.ToHexString(SHA256.HashData(got));
            Assert(gotHash == expectedHash, $"19C 讀取執行緒 {rIdx} 資料雜湊不符（發生撕裂或提早釋放）！");
            Interlocked.Increment(ref intactReads);
        }).ToArray();

        Assert(allHeadersReceived.Wait(TimeSpan.FromSeconds(5)), "19C 4 路 HTTP 讀取端未在 5 秒內取得 200 OK 標頭！");
        raceStore.RemoveSegment("seg_race.mp4");
        await Task.WhenAll(readerTasks);
        Assert(intactReads == 4, $"19C 必須 4 路讀取端皆完整讀完並通過 SHA-256，實際僅 {intactReads} 路");
        Assert(raceStore.UsedBytes == 0 && raceStore.SegmentCount == 0,
            $"19C 並行移除後 UsedBytes 必須為 0，實際 {raceStore.UsedBytes}");
        Console.WriteLine($"  -> 19C 並行 HTTP 串流 + 串流中同步 RemoveSegment 原子參考計數驗證通過（{intactReads}/4 路完整 SHA-256 驗證通過、0 崩潰、0 洩漏）！");
    }

    // 19D：驗證關閉「RAM 滿即直出成卷」(DirectMergeWhenRamFull=false) 時，RAM 觸頂自動順序落盤並 VirtualFree，最終仍無損湊成單一完整 Part！
    string s19dIn = Path.Combine(workRoot, "Stage19D_SpillModeIn");
    string s19dOut = Path.Combine(workRoot, "Stage19D_SpillModeOut");
    Directory.CreateDirectory(s19dIn);
    Directory.CreateDirectory(s19dOut);

    DateTime t19 = new(2026, 6, 1, 9, 0, 0);
    // 建立 4 段 1080p60 高雜訊動態影片 + 2 張照片，配合 2K60 40Mbps 規格確保單段約 6~8 MiB，突破 16 MiB 預算 (水位 12.8 MiB) 後必然觸發「RAM 滿載順序落盤」並即時 VirtualFree！
    for (int v = 0; v < 4; v++)
    {
        string vp = Path.Combine(s19dIn, $"{t19.AddMinutes(v):yyyyMMdd_HHmmss}_spill_vid_{v:D2}.mp4");
        var r19v = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-t", "2.0", "-i", "testsrc2=s=1920x1080:r=60,noise=alls=45:allf=t+u",
            "-f", "lavfi", "-t", "2.0", "-i", $"sine=frequency={440 + v * 110}:sample_rate=48000",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", vp
        ]);
        Assert(r19v.ExitCode == 0, $"19D 產生測試影片失敗: {r19v.StandardError}");
    }
    for (int i = 0; i < 2; i++)
    {
        string p = Path.Combine(s19dIn, $"{t19.AddMinutes(4 + i):yyyyMMdd_HHmmss}_spill_pic_{i:D2}.jpg");
        using var img = new MagickImage("plasma:fractal", 2560, 1440);
        img.Format = MagickFormat.Jpg;
        img.Quality = 95;
        img.Write(p);
    }

    var qSpill = new JobQueueManager(hwService)
    {
        TestRamStoreCustomBudgetBytes = 16L * 1024L * 1024L // 16 MiB 預算（12.8 MiB 水位）強制觸發 RAM 滿載順序落盤！
    };
    bool sawSpillLog = false;
    var s19Logs = new List<string>();
    qSpill.LogEmitted += line =>
    {
        lock (s19Logs) s19Logs.Add(line);
        if (line.Contains("RAM 滿載順序落盤", StringComparison.Ordinal))
            sawSpillLog = true;
    };

    var job19d = qSpill.EnqueueNewJob(
        s19dIn, s19dOut, "2k60_8bit_mp4", "auto", 2.0,
        cleanCacheOnComplete: true, pauseAfterEachPart: false, directMergeWhenRamFull: false);
    qSpill.StartOrResumeQueue();
    await qSpill.WaitForIdleAsync();

    string failedDetail = string.Join(" | ", job19d.Items.Where(x => x.Status != SegmentStatus.Completed).Select(x => $"{x.FileName}:{x.Status}:{x.ErrorMessage}"));
    Assert(job19d.Status == JobStatus.Completed && job19d.CompletedItems == 6 && job19d.FailedItems == 0,
        $"19D DirectMergeWhenRamFull=false 任務必須 100% 完成，實際 Status={job19d.Status}, Completed={job19d.CompletedItems}, Failed={job19d.FailedItems}, Detail={failedDetail}, Logs={string.Join(" // ", s19Logs.TakeLast(10))}");
    Assert(sawSpillLog, "19D 在 8 MiB RAM 上限且關閉直出成卷時，必須確實觸發「RAM 滿載順序落盤」！");
    Assert(job19d.Parts.Count == 1,
        $"19D 關閉 RAM 滿即成卷後必須完整合併為 1 卷（不可提前碎切），實際產出 {job19d.Parts.Count} 卷");
    AssertMp4MoovBeforeMdat(job19d.Parts[0].VideoOutputPath);
    await VerifyVideoStreamDualDecodeAsync(job19d.Parts[0].VideoOutputPath, 2560, 1440, "aac");
    Console.WriteLine($"  -> 19D 關閉 RAM 滿即成卷之順序落盤＋湊滿單卷模式通過（觸發順序落盤={sawSpillLog}，完整合併為 1 卷且雙解碼 0 錯誤）！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static async Task RunStage20RichExifAndTaiwanGpsSrtTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    string s20In = Path.Combine(workRoot, "Stage20_RichExifGpsIn");
    string s20SubTaipei = Path.Combine(s20In, "2025台灣深度旅遊");
    string s20Out = Path.Combine(workRoot, "Stage20_RichExifGpsOut");
    Directory.CreateDirectory(s20SubTaipei);
    Directory.CreateDirectory(s20Out);

    // 20A：產生內含完整真實 EXIF + GPS 座標之照片（台北101、日月潭）與 ISO 6709 GPS 影片（台中七期）
    string photo1Path = Path.Combine(s20SubTaipei, "IMG_20250512_Taipei101.jpg");
    using (var img1 = new MagickImage("gradient:skyblue-gold", 1920, 1080))
    {
        img1.Format = MagickFormat.Jpg;
        img1.Quality = 92;
        var exif1 = new ExifProfile();
        exif1.SetValue(ExifTag.Make, "Apple");
        exif1.SetValue(ExifTag.Model, "iPhone 15 Pro");
        exif1.SetValue(ExifTag.LensMake, "Apple");
        exif1.SetValue(ExifTag.LensModel, "iPhone 15 Pro back triple camera 6.765mm f/1.78");
        exif1.SetValue(ExifTag.Software, "17.4.1");
        exif1.SetValue(ExifTag.DateTimeOriginal, "2025:05:12 14:32:08");
        exif1.SetValue(ExifTag.SubsecTimeOriginal, "421");
        exif1.SetValue(ExifTag.OffsetTimeOriginal, "+08:00");
        exif1.SetValue(ExifTag.FNumber, new ImageMagick.Rational(178, 100));
        exif1.SetValue(ExifTag.ExposureTime, new ImageMagick.Rational(1, 500));
        exif1.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 80 });
        exif1.SetValue(ExifTag.FocalLength, new ImageMagick.Rational(6765, 1000));
        exif1.SetValue(ExifTag.FocalLengthIn35mmFilm, (ushort)24);
        exif1.SetValue(ExifTag.ExposureBiasValue, new SignedRational(33, 100));
        exif1.SetValue(ExifTag.WhiteBalance, (ushort)0);
        exif1.SetValue(ExifTag.Flash, (ushort)16);
        exif1.SetValue(ExifTag.MeteringMode, (ushort)5);
        exif1.SetValue(ExifTag.ExposureProgram, (ushort)2);
        exif1.SetValue(ExifTag.SceneCaptureType, (ushort)0);
        exif1.SetValue(ExifTag.Artist, "王小明");
        exif1.SetValue(ExifTag.Copyright, "© 2025 家庭典藏");
        exif1.SetValue(ExifTag.ImageDescription, "台北101午後散步");
        // 台北 101 GPS: 25.033964°N (25° 2' 2.27"), 121.564468°E (121° 33' 52.08"), 海拔 +42.5m, 方位 東北52°
        exif1.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif1.SetValue(ExifTag.GPSLatitude, new ImageMagick.Rational[] { new(25, 1), new(2, 1), new(227, 100) });
        exif1.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif1.SetValue(ExifTag.GPSLongitude, new ImageMagick.Rational[] { new(121, 1), new(33, 1), new(5208, 100) });
        exif1.SetValue(ExifTag.GPSAltitudeRef, (byte)0);
        exif1.SetValue(ExifTag.GPSAltitude, new ImageMagick.Rational(425, 10));
        exif1.SetValue(ExifTag.GPSImgDirectionRef, "T");
        exif1.SetValue(ExifTag.GPSImgDirection, new ImageMagick.Rational(52, 1));
        img1.SetProfile(exif1);
        img1.Write(photo1Path);
    }

    string photo2Path = Path.Combine(s20SubTaipei, "DSC_20250512_SunMoonLake.jpg");
    using (var img2 = new MagickImage("gradient:teal-navy", 1920, 1080))
    {
        img2.Format = MagickFormat.Jpg;
        img2.Quality = 92;
        var exif2 = new ExifProfile();
        exif2.SetValue(ExifTag.Make, "SONY");
        exif2.SetValue(ExifTag.Model, "ILCE-7RM5");
        exif2.SetValue(ExifTag.LensModel, "FE 24-70mm F2.8 GM II");
        exif2.SetValue(ExifTag.Software, "ILCE-7RM5 v2.01");
        exif2.SetValue(ExifTag.DateTimeOriginal, "2025:05:12 16:15:00");
        exif2.SetValue(ExifTag.OffsetTimeOriginal, "+08:00");
        exif2.SetValue(ExifTag.FNumber, new ImageMagick.Rational(28, 10));
        exif2.SetValue(ExifTag.ExposureTime, new ImageMagick.Rational(1, 1000));
        exif2.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 200 });
        exif2.SetValue(ExifTag.FocalLength, new ImageMagick.Rational(35, 1));
        // 南投日月潭 GPS: 23.8517°N (23° 51' 6.12"), 120.9159°E (120° 54' 57.24"), 海拔 +755.0m
        exif2.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif2.SetValue(ExifTag.GPSLatitude, new ImageMagick.Rational[] { new(23, 1), new(51, 1), new(612, 100) });
        exif2.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif2.SetValue(ExifTag.GPSLongitude, new ImageMagick.Rational[] { new(120, 1), new(54, 1), new(5724, 100) });
        exif2.SetValue(ExifTag.GPSAltitudeRef, (byte)0);
        exif2.SetValue(ExifTag.GPSAltitude, new ImageMagick.Rational(755, 1));
        img2.SetProfile(exif2);
        img2.Write(photo2Path);
    }

    string video3Path = Path.Combine(s20SubTaipei, "VID_20250512_Taichung.mp4");
    var rVid20 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.2", "-i", "testsrc2=s=1920x1080:r=30",
        "-f", "lavfi", "-t", "1.2", "-i", "sine=frequency=520:sample_rate=48000",
        "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k",
        "-movflags", "use_metadata_tags",
        "-metadata", "creation_time=2025-05-12T10:30:00Z",
        "-metadata", "com.apple.quicktime.creationdate=2025-05-12T18:30:00+0800",
        "-metadata", "com.apple.quicktime.location.ISO6709=+24.1618+120.6469+088.5/",
        "-metadata", "com.apple.quicktime.make=Apple",
        "-metadata", "com.apple.quicktime.model=iPhone 16 Pro Max",
        "-metadata", "com.apple.quicktime.software=18.2",
        "-metadata", "title=台中七期夜景",
        video3Path
    ]);
    Assert(rVid20.ExitCode == 0, $"20A 產生含 ISO 6709 GPS 影片失敗: {rVid20.StandardError}");

    // 驗證 ISO 6709 解析器支援十進位／度分／度分秒三種國際標準變體
    Assert(MediaRichMetadataService.TryParseIso6709Location("+24.1618+120.6469+088.5/", out double pLat, out double pLon, out double? pAlt) &&
           Math.Abs(pLat - 24.1618) < 0.0001 && Math.Abs(pLon - 120.6469) < 0.0001 && pAlt.HasValue && Math.Abs(pAlt.Value - 88.5) < 0.1,
        "20A ISO 6709 十進位座標解析失敗");
    Assert(MediaRichMetadataService.TryParseIso6709Location("+2502.0378+12133.8681/", out double dmLat, out double dmLon, out _) &&
           Math.Abs(dmLat - 25.03396) < 0.001 && Math.Abs(dmLon - 121.56447) < 0.001,
        "20A ISO 6709 DDMM.MMMM 解析失敗");
    string tradTest = TaiwanReverseGeocoderService.ToTraditionalChinese("台湾台北市信义区东门路12号");
    Assert(tradTest.Contains("灣") && tradTest.Contains("義") && tradTest.Contains("區") && tradTest.Contains("東") && tradTest.Contains("號"),
        $"20A Windows LCMapStringEx 繁體轉換失敗，實際: {tradTest}");

    // 20B：真實線上反向地理編碼（Nominatim -> 台灣郵政格式）+ 磁碟永久快取離線命中 + 429 限流自動回退 BigDataCloud
    string geoCacheFile = Path.Combine(workRoot, "stage20_geocode_cache.json");
    using (var liveGeocoder = new TaiwanReverseGeocoderService(customCacheFilePath: geoCacheFile))
    {
        string? addrTaipei = await liveGeocoder.ResolveAddressAsync(25.033964, 121.564468);
        string? addrSunMoon = await liveGeocoder.ResolveAddressAsync(23.8517, 120.9159);
        string? addrTaichung = await liveGeocoder.ResolveAddressAsync(24.1618, 120.6469);
        string? addrTokyo = await liveGeocoder.ResolveAddressAsync(35.658581, 139.745433);
        liveGeocoder.FlushCacheToDiskSafe();

        Assert(!string.IsNullOrWhiteSpace(addrTaipei) && addrTaipei.StartsWith("台灣 ", StringComparison.Ordinal) &&
               addrTaipei.Contains("信義區", StringComparison.Ordinal) && addrTaipei.Contains("市府路", StringComparison.Ordinal) &&
               addrTaipei.Contains("45號", StringComparison.Ordinal),
            $"20B 台北101台灣格式地址不符預期，實際: {addrTaipei}");
        Assert(!string.IsNullOrWhiteSpace(addrSunMoon) && addrSunMoon.StartsWith("台灣 ", StringComparison.Ordinal) &&
               addrSunMoon.Contains("南投縣", StringComparison.Ordinal) && addrSunMoon.Contains("魚池鄉", StringComparison.Ordinal) &&
               addrSunMoon.Contains("日月村", StringComparison.Ordinal) && !addrSunMoon.Contains("公廁", StringComparison.Ordinal),
            $"20B 日月潭台灣格式地址不符預期（且不可含公廁雜訊），實際: {addrSunMoon}");
        Assert(!string.IsNullOrWhiteSpace(addrTaichung) && addrTaichung.StartsWith("台灣 ", StringComparison.Ordinal) &&
               addrTaichung.Contains("西屯區", StringComparison.Ordinal) && addrTaichung.Contains("99號", StringComparison.Ordinal),
            $"20B 台中七期台灣格式地址不符預期，實際: {addrTaichung}");
        Assert(!string.IsNullOrWhiteSpace(addrTokyo) && addrTokyo.Contains("日本", StringComparison.Ordinal) &&
               addrTokyo.Contains("東京都", StringComparison.Ordinal) && addrTokyo.Contains("港區", StringComparison.Ordinal),
            $"20B 東京繁中大到小地址不符預期，實際: {addrTokyo}");

        Console.WriteLine($"  -> 20B 真實台灣地址轉換通過：\n     · 台北：{addrTaipei}\n     · 南投：{addrSunMoon}\n     · 台中：{addrTaichung}\n     · 東京：{addrTokyo}");
    }

    // 離線重載磁碟快取驗證（EnableNetwork=false 必須 0ms 100% 命中！）
    using (var offlineGeocoder = new TaiwanReverseGeocoderService(
        new ReverseGeocoderEndpoints { EnableNetwork = false },
        customCacheFilePath: geoCacheFile))
    {
        string? c1 = await offlineGeocoder.ResolveAddressAsync(25.033964, 121.564468);
        string? c2 = await offlineGeocoder.ResolveAddressAsync(23.8517, 120.9159);
        Assert(!string.IsNullOrWhiteSpace(c1) && c1.Contains("信義區", StringComparison.Ordinal) &&
               !string.IsNullOrWhiteSpace(c2) && c2.Contains("南投縣", StringComparison.Ordinal),
            "20B 磁碟永久快取離線重載失敗！");
    }

    // 429 限流自動回退 BigDataCloud 實機本機 HTTP 協定測試
    using (var mockGeoListener = new TcpListener(IPAddress.Loopback, 0))
    {
        mockGeoListener.Start();
        int mockPort = ((IPEndPoint)mockGeoListener.LocalEndpoint).Port;
        using var mockCts = new CancellationTokenSource();
        var mockServerTask = Task.Run(async () =>
        {
            while (!mockCts.IsCancellationRequested)
            {
                TcpClient cli;
                try { cli = await mockGeoListener.AcceptTcpClientAsync(mockCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (cli)
                    using (NetworkStream ns = cli.GetStream())
                    using (var rdr = new StreamReader(ns, Encoding.ASCII, false, 2048, true))
                    {
                        string? reqLine = await rdr.ReadLineAsync();
                        while (!string.IsNullOrEmpty(await rdr.ReadLineAsync())) { }
                        string body;
                        string status;
                        if (reqLine != null && reqLine.Contains("/nom", StringComparison.Ordinal))
                        {
                            status = "429 Too Many Requests";
                            body = "{\"error\":\"rate limited\"}";
                        }
                        else
                        {
                            status = "200 OK";
                            body = "{\"countryName\":\"中華民國\",\"countryCode\":\"TW\",\"principalSubdivision\":\"臺北市\",\"city\":\"臺北市\",\"locality\":\"大安區\",\"postcode\":\"106\"}";
                        }
                        byte[] b = Encoding.UTF8.GetBytes(body);
                        byte[] h = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(h);
                        await ns.WriteAsync(b);
                    }
                });
            }
        });

        using var fallbackGeocoder = new TaiwanReverseGeocoderService(
            new ReverseGeocoderEndpoints
            {
                NominatimReverseBaseUrl = $"http://127.0.0.1:{mockPort}/nom",
                BigDataCloudReverseBaseUrl = $"http://127.0.0.1:{mockPort}/bdc",
                NominatimMinIntervalMs = 0
            },
            customCacheFilePath: Path.Combine(workRoot, "stage20_fallback_cache.json"));

        string? fbAddr = await fallbackGeocoder.ResolveAddressAsync(25.0265, 121.5435);
        mockCts.Cancel();
        mockGeoListener.Stop();
        try { await mockServerTask; } catch { }
        Assert(fbAddr == "台灣 106 臺北市大安區", $"20B Nominatim 429 備援回退 BigDataCloud 失敗，實際: {fbAddr}");
        Console.WriteLine($"  -> 20B 磁碟永久快取離線命中與 Nominatim 429 -> BigDataCloud 備援轉換 ({fbAddr}) 通過！");
    }

    // 20C：完整 JobQueueManager 端到端執行 -> 驗證 .srt（UTF-8 無 BOM + FFmpeg SubRip 嚴格解析 0 錯誤 + 全部 EXIF + 台灣地址）與刪主影片後一鍵升級舊 Part SRT！
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);

    var q20 = new JobQueueManager(hwService);
    var job20 = q20.EnqueueNewJob(
        s20In, s20Out, "1080p60_8bit_mp4", "auto", 1.5,
        cleanCacheOnComplete: true, pauseAfterEachPart: false, directMergeWhenRamFull: true);
    q20.StartOrResumeQueue();
    await q20.WaitForIdleAsync();

    Assert(job20.Status == JobStatus.Completed && job20.CompletedItems == 3 && job20.FailedItems == 0 && job20.Parts.Count == 1,
        $"20C 端到端任務必須 100% 完成，實際 Status={job20.Status}, Completed={job20.CompletedItems}, Err={job20.LastError}");

    PartResult p20 = job20.Parts[0];
    Assert(File.Exists(p20.SrtSubtitlePath), "20C 缺少 .srt 字幕檔");
    byte[] srtRaw = File.ReadAllBytes(p20.SrtSubtitlePath);
    Assert(!(srtRaw.Length >= 3 && srtRaw[0] == 0xEF && srtRaw[1] == 0xBB && srtRaw[2] == 0xBF), "20C .srt 必須為 UTF-8 無 BOM");

    string srtText = Encoding.UTF8.GetString(srtRaw);
    Assert(srtText.Contains("2025-05-12 14:32:08.421", StringComparison.Ordinal) && srtText.Contains("+08:00", StringComparison.Ordinal),
        $"20C SRT 缺少精確次秒與時區資訊：\n{srtText}");
    Assert(srtText.Contains("臺北市信義區", StringComparison.Ordinal) && srtText.Contains("南投縣魚池鄉日月村", StringComparison.Ordinal) && srtText.Contains("臺中市西屯區", StringComparison.Ordinal),
        $"20C SRT 缺少台灣標準格式地址：\n{srtText}");
    Assert(srtText.Contains("Apple iPhone 15 Pro", StringComparison.Ordinal) && srtText.Contains("SONY ILCE-7RM5", StringComparison.Ordinal) && srtText.Contains("iPhone 16 Pro Max", StringComparison.Ordinal),
        $"20C SRT 缺少完整相機機型：\n{srtText}");
    Assert(srtText.Contains("FE 24-70mm F2.8 GM II", StringComparison.Ordinal) && srtText.Contains("ISO 80", StringComparison.Ordinal) && srtText.Contains("1/500s", StringComparison.Ordinal),
        $"20C SRT 缺少鏡頭與曝光參數：\n{srtText}");
    Assert(srtText.Contains("Software=17.4.1", StringComparison.Ordinal) && srtText.Contains("王小明", StringComparison.Ordinal) &&
           srtText.Contains("台北101午後散步", StringComparison.Ordinal) && srtText.Contains("台中七期夜景", StringComparison.Ordinal),
        $"20C SRT 缺少完整 EXIF / 影片描述標籤：\n{srtText}");
    Assert(srtText.Contains("海拔 +42.5m", StringComparison.Ordinal) && srtText.Contains("方位 東北52°", StringComparison.Ordinal) && srtText.Contains("海拔 +88.5m", StringComparison.Ordinal),
        $"20C SRT 缺少 GPS 海拔與方位角資訊：\n{srtText}");

    // FFmpeg 嚴格 SubRip 剖析驗證（0 錯誤、0 警告）
    var srtCheck20 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-hide_banner", "-loglevel", "error", "-i", PortableEnvironment.ToFfmpegFileUrl(p20.SrtSubtitlePath), "-f", "webvtt", "-"
    ]);
    Assert(srtCheck20.ExitCode == 0 && string.IsNullOrWhiteSpace(srtCheck20.StandardError) && srtCheck20.StandardOutput.Contains("WEBVTT"),
        $"20C FFmpeg 解析升級版 SRT 失敗: {srtCheck20.StandardError}");

    // 驗證 CSV 含完整 24 欄位與台灣地址／EXIF 明細
    string csvText20 = File.ReadAllText(p20.FullTimelineCsvPath, Encoding.UTF8);
    Assert(csvText20.Contains("台灣格式地址,GPS座標,完整EXIF與媒體標籤", StringComparison.Ordinal) &&
           csvText20.Contains("臺北市信義區", StringComparison.Ordinal) &&
           csvText20.Contains("王小明", StringComparison.Ordinal),
        "20C CSV 缺少新增之台灣地址或 EXIF 欄位！");

    // 驗證「主影片已上傳刪除 + 舊版簡略 SRT」時，一鍵呼叫 RegeneratePartSidecarsWithFullMetadataAsync 免重轉影片即刻升級為完整版 SRT！
    File.Delete(p20.VideoOutputPath);
    p20.LocalVideoDeletedByUser = true;
    File.WriteAllText(p20.SrtSubtitlePath, "1\n00:00:00,000 --> 00:00:01,000\nOLD_STUB\n\n", PortableEnvironment.Utf8NoBom);
    foreach (MediaItem mi in job20.Items)
    {
        mi.ResolvedLocationAddress = null;
        mi.GpsLatitude = null;
        mi.GpsLongitude = null;
        mi.CameraModel = null;
    }

    var (regenOk, regenMsg, regenOutcome) = await q20.RegeneratePartSidecarsWithFullMetadataAsync(job20.JobId, 1);
    Assert(regenOk && regenOutcome != null && regenOutcome.GpsItemCount == 3 && regenOutcome.ResolvedTaiwanAddressCount == 3,
        $"20C 一鍵升級歷史 Part SRT 失敗: ok={regenOk}, msg={regenMsg}");
    Assert(!File.Exists(p20.VideoOutputPath), "20C 一鍵升級 SRT 絕不可重建已刪除之主影片！");
    string upgradedSrt = File.ReadAllText(p20.SrtSubtitlePath, Encoding.UTF8);
    Assert(!upgradedSrt.Contains("OLD_STUB", StringComparison.Ordinal) &&
           upgradedSrt.Contains("臺北市信義區", StringComparison.Ordinal) &&
           upgradedSrt.Contains("南投縣魚池鄉日月村", StringComparison.Ordinal) &&
           upgradedSrt.Contains("台中七期夜景", StringComparison.Ordinal),
        "20C 一鍵升級後 SRT 未完整還原全部 EXIF 與台灣地址！");

    Console.WriteLine($"  -> 20C 完整典藏版 SRT (3 筆含照片 EXIF/GPS 與影片 ISO 6709)、CSV 與刪檔後一鍵升級歷史 SRT 驗證 100% 通過（FFmpeg SubRip 0 錯誤）！");

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

static async Task RunStage21SpeedEnginesAndPrioritySrtTestAsync(string workRoot, HardwareAcceleratorService hwService)
{
    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);

    string s21Root = Path.Combine(workRoot, "Stage21_SpeedAndSrt");
    Directory.CreateDirectory(s21Root);

    // -------------------------------------------------------------------------
    // 21A：SRT 重點資訊優先排序驗證（拍攝時間 + 設備 + 核心曝光 -> 地理位置 -> 檔名 -> 規格詳情 -> EXIF 尾段）
    // -------------------------------------------------------------------------
    var partSvc = new PartSplitterAndChapterService();
    var demoPhotoItem = new MediaItem
    {
        Index = 0,
        FileName = "IMG_101.jpg",
        RelativePath = @"2025_台北旅行\IMG_101.jpg",
        FullPath = Path.Combine(s21Root, "IMG_101.jpg"),
        Kind = MediaKind.Photo,
        CaptureTime = new DateTime(2025, 5, 12, 14, 32, 8, 421, DateTimeKind.Unspecified),
        TimeSource = "EXIF DateTimeOriginal",
        SourceWidth = 4032,
        SourceHeight = 3024,
        SourceFileSizeBytes = 3_850_000L,
        EncodedDurationSeconds = 4.0
    };
    var demoRich = new MediaRichMetadata
    {
        CaptureUtcOffset = "+08:00",
        CameraMake = "Apple",
        CameraModel = "iPhone 15 Pro",
        LensModel = "iPhone 15 Pro back triple camera 6.765mm f/1.78",
        FNumber = "f/1.8",
        ExposureTime = "1/500s",
        IsoSpeed = "ISO 80",
        FocalLength = "6.8mm",
        FocalLength35mm = "24mm",
        WhiteBalance = "自動白平衡",
        MeteringMode = "多區測光",
        GpsLatitude = 25.033964,
        GpsLongitude = 121.564468,
        GpsAltitudeMeters = 42.5,
        GpsImgDirectionDegrees = 52.0,
        GpsImgDirectionRef = "T",
        TaiwanFormattedAddress = "台灣 110 臺北市信義區市府路45號 (台北101)"
    };
    demoRich.ExtraTags.Add(new KeyValuePair<string, string>("Software", "17.4.1"));
    demoRich.ExtraTags.Add(new KeyValuePair<string, string>("Artist", "王小明"));

    string srt21 = partSvc.GenerateSrtSubtitle([demoPhotoItem], 4.0, new Dictionary<int, MediaRichMetadata> { [0] = demoRich });
    string[] srtLines = srt21.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert(srtLines.Length >= 7, $"21A SRT 列數不足，實際 {srtLines.Length}:\n{srt21}");
    string line1 = srtLines[2];
    string line2 = srtLines[3];
    string line3 = srtLines[4];
    string line4 = srtLines[5];
    string line5 = srtLines[6];

    Assert(line1.Contains("2025-05-12 14:32:08.421 (+08:00)", StringComparison.Ordinal) &&
           line1.Contains("Apple iPhone 15 Pro", StringComparison.Ordinal) &&
           line1.Contains("f/1.8 1/500s ISO 80 6.8mm(等效24mm)", StringComparison.Ordinal) &&
           !line1.Contains("規格：", StringComparison.Ordinal) &&
           !line1.Contains("EXIF：", StringComparison.Ordinal),
        $"21A 第 1 列必須優先呈現「拍攝時間 + 設備 + 核心曝光」，實際：{line1}");
    Assert(line2.StartsWith("地點：台灣 110 臺北市信義區市府路45號", StringComparison.Ordinal) &&
           line2.Contains("GPS：", StringComparison.Ordinal) &&
           line2.Contains("海拔 +42.5m", StringComparison.Ordinal),
        $"21A 第 2 列必須優先呈現「地理位置與 GPS」，實際：{line2}");
    Assert(line3.StartsWith("檔名：IMG_101.jpg", StringComparison.Ordinal) &&
           line3.Contains("路徑：2025_台北旅行/IMG_101.jpg", StringComparison.Ordinal),
        $"21A 第 3 列必須優先呈現「檔名＋路徑」，實際：{line3}");
    Assert(line4.StartsWith("規格：照片", StringComparison.Ordinal) &&
           line4.Contains("4032×3024", StringComparison.Ordinal) &&
           line4.Contains("鏡頭：", StringComparison.Ordinal) &&
           line4.Contains("自動白平衡", StringComparison.Ordinal) &&
           line4.Contains("來源：EXIF DateTimeOriginal", StringComparison.Ordinal),
        $"21A 第 4 列必須呈現次要規格與鏡頭詳情，實際：{line4}");
    Assert(line5.StartsWith("EXIF：", StringComparison.Ordinal) &&
           line5.Contains("Software=17.4.1", StringComparison.Ordinal) &&
           line5.Contains("Artist=王小明", StringComparison.Ordinal),
        $"21A 第 5 列起必須保留完整 EXIF 尾段，實際：{line5}");

    string s21SrtPath = Path.Combine(s21Root, "priority_check.srt");
    File.WriteAllText(s21SrtPath, srt21, PortableEnvironment.Utf8NoBom);
    var srt21Parse = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-hide_banner", "-loglevel", "error", "-i", PortableEnvironment.ToFfmpegFileUrl(s21SrtPath), "-f", "webvtt", "-"
    ]);
    Assert(srt21Parse.ExitCode == 0 && string.IsNullOrWhiteSpace(srt21Parse.StandardError),
        $"21A FFmpeg 剖析重點優先 SRT 失敗: {srt21Parse.StandardError}");
    Console.WriteLine("  -> 21A SRT 重點資訊優先排序（時間/設備/核心曝光 -> 地點/GPS -> 檔名 -> 規格/鏡頭 -> EXIF 尾段）與 FFmpeg 解析 100% 通過！");

    // -------------------------------------------------------------------------
    // 21C：Zero-Extent + AVX2 SIMD 精確像素驗證 + 原生 WIC 8-bit sRGB JPEG Lanczos-3 畫質 PSNR / 速度 / SHA-256 一致性 / Display P3 安全退回
    // -------------------------------------------------------------------------
    var decoder = new PhotoDecoderService();
    string s21ImgDir = Path.Combine(s21Root, "ImgBench");
    Directory.CreateDirectory(s21ImgDir);

    // 21C-1：精確 BT.709 像素驗證（覆蓋 AVX2 16-pixel 主迴圈與純量尾端）
    string solidPng = Path.Combine(s21ImgDir, "solid_red.png");
    using (var redImg = new MagickImage(new MagickColor("#FF0000"), 64, 64))
    {
        redImg.ColorSpace = ColorSpace.sRGB;
        redImg.Write(solidPng);
    }
    var redItem = new MediaItem { Index = 0, FullPath = solidPng, FileName = "solid_red.png", Kind = MediaKind.Photo };
    {
        using var pool10 = new RawFrameMemoryPool((int)PhotoDecoderService.ComputeRawYuvFrameByteLength(64, 64, "p010le"), 64 * 64 * 3 * 2);
        bool ok10 = decoder.TryRenderPhotoItemToRawYuvAdaptive(redItem, 64, 64, "p010le", pool10, Path.Combine(s21ImgDir, "no.yuv"),
            out PooledRawYuvBuffer? b10, out _, out _, out _, out string? e10);
        Assert(ok10 && b10 != null, $"21C-1 10-bit 紅塊 AVX2 渲染失敗: {e10}");
        ushort y10 = (ushort)(BitConverter.ToUInt16(b10!.Buffer, 0) >> 6);
        int uvOff10 = 64 * 64 * 2;
        ushort cb10 = (ushort)(BitConverter.ToUInt16(b10.Buffer, uvOff10) >> 6);
        ushort cr10 = (ushort)(BitConverter.ToUInt16(b10.Buffer, uvOff10 + 2) >> 6);
        b10.Dispose();
        Assert(y10 == 250 && cb10 == 409 && cr10 == 960,
            $"21C-1 AVX2 10-bit 純紅 BT.709 預期 (250,409,960)，實際 ({y10},{cb10},{cr10})");

        using var pool8 = new RawFrameMemoryPool((int)PhotoDecoderService.ComputeRawYuvFrameByteLength(64, 64, "nv12"), 64 * 64 * 3);
        bool ok8 = decoder.TryRenderPhotoItemToRawYuvAdaptive(redItem, 64, 64, "nv12", pool8, Path.Combine(s21ImgDir, "no8.yuv"),
            out PooledRawYuvBuffer? b8, out _, out _, out _, out string? e8);
        Assert(ok8 && b8 != null, $"21C-1 8-bit 紅塊 AVX2 渲染失敗: {e8}");
        byte y8 = b8!.Buffer[0];
        int uvOff8 = 64 * 64;
        byte cb8 = b8.Buffer[uvOff8];
        byte cr8 = b8.Buffer[uvOff8 + 1];
        b8.Dispose();
        Assert(y8 == 63 && cb8 == 102 && cr8 == 240,
            $"21C-1 AVX2 8-bit 純紅 BT.709 預期 (63,102,240)，實際 ({y8},{cb8},{cr8})");
    }

    // 21C-2：高解析直式 EXIF Orientation=6 (4032x3024 旋轉後為 3024x4032 直式!) 標準 sRGB JPEG 實機 8K PSNR 與速度基準
    string portraitJpg = Path.Combine(s21ImgDir, "portrait_rot6_4032x3024.jpg");
    using (var pImg = new MagickImage("plasma:fractal", 4032, 3024))
    {
        pImg.ColorSpace = ColorSpace.sRGB;
        pImg.Orientation = Orientation.RightTop;
        pImg.Format = MagickFormat.Jpg;
        pImg.Quality = 90;
        var exifRot = new ExifProfile();
        exifRot.SetValue(ExifTag.Orientation, (ushort)6);
        pImg.SetProfile(exifRot);
        pImg.Write(portraitJpg);
    }

    var portraitItem = new MediaItem { Index = 0, FullPath = portraitJpg, FileName = "portrait_rot6_4032x3024.jpg", Kind = MediaKind.Photo };
    int frame8kBytes = (int)PhotoDecoderService.ComputeRawYuvFrameByteLength(7680, 4320, "p010le");
    string wic8kYuv = Path.Combine(s21ImgDir, "wic_8k.yuv");
    string magick8kYuv = Path.Combine(s21ImgDir, "magick_8k.yuv");

    PhotoDecoderService.ResetFastWicJpegHitCount();
    var swWic = Stopwatch.StartNew();
    PhotoDecoderService.EnableFastWicJpegPath = true;
    using (var pool8k = new RawFrameMemoryPool(frame8kBytes, (long)frame8kBytes * 2))
    {
        bool wOk = decoder.TryRenderPhotoItemToRawYuvAdaptive(portraitItem, 7680, 4320, "p010le", pool8k, Path.Combine(s21ImgDir, "unused.yuv"),
            out PooledRawYuvBuffer? wBuf, out _, out int ww, out int wh, out string? wErr);
        swWic.Stop();
        Assert(wOk && wBuf != null && ww == 3024 && wh == 4032,
            $"21C-2 WIC 直式 EXIF=6 8K 渲染失敗或旋轉尺寸不符 (預期 3024x4032)，實際 ok={wOk}, {ww}x{wh}, wicHits={PhotoDecoderService.FastWicJpegHitCount}, err={wErr}");
        Assert(PhotoDecoderService.FastWicJpegHitCount == 1,
            $"21C-2 標準 sRGB JPEG 必須實際命中 WIC 極速路徑，實際 FastWicJpegHitCount={PhotoDecoderService.FastWicJpegHitCount}, SkipReason={PhotoDecoderService.LastFastWicSkipReason}");
        ushort borderY = (ushort)(BitConverter.ToUInt16(wBuf!.Buffer, 0) >> 6);
        ushort borderU = (ushort)(BitConverter.ToUInt16(wBuf.Buffer, 7680 * 4320 * 2) >> 6);
        Assert(borderY == 64 && borderU == 512, $"21C-2 直式黑邊非 BT.709 標準黑: Y={borderY}, U={borderU}");
        File.WriteAllBytes(wic8kYuv, wBuf.Buffer.AsSpan(0, wBuf.Length));
        wBuf.Dispose();
    }

    var swMagick = Stopwatch.StartNew();
    PhotoDecoderService.EnableFastWicJpegPath = false;
    using (var pool8kM = new RawFrameMemoryPool(frame8kBytes, (long)frame8kBytes * 2))
    {
        bool mOk = decoder.TryRenderPhotoItemToRawYuvAdaptive(portraitItem, 7680, 4320, "p010le", pool8kM, Path.Combine(s21ImgDir, "unusedM.yuv"),
            out PooledRawYuvBuffer? mBuf, out _, out int mw, out int mh, out string? mErr);
        swMagick.Stop();
        Assert(mOk && mBuf != null && mw == 3024 && mh == 4032,
            $"21C-2 Magick 直式 EXIF=6 8K 渲染失敗: ok={mOk}, {mw}x{mh}, err={mErr}");
        File.WriteAllBytes(magick8kYuv, mBuf!.Buffer.AsSpan(0, mBuf.Length));
        mBuf.Dispose();
    }
    PhotoDecoderService.EnableFastWicJpegPath = true;

    var psnrWicRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-hide_banner",
        "-f", "rawvideo", "-pix_fmt", "p010le", "-s", "7680x4320", "-i", wic8kYuv,
        "-f", "rawvideo", "-pix_fmt", "p010le", "-s", "7680x4320", "-i", magick8kYuv,
        "-lavfi", "psnr", "-f", "null", "-"
    ]);
    var psnrMatch = System.Text.RegularExpressions.Regex.Match(psnrWicRes.StandardError, @"average:(?<avg>[\d\.]+|inf)");
    Assert(psnrMatch.Success, $"21C-2 無法取得 WIC vs Magick 8K PSNR: {psnrWicRes.StandardError}");
    double wicPsnr = psnrMatch.Groups["avg"].Value == "inf" ? 99.0 : double.Parse(psnrMatch.Groups["avg"].Value, System.Globalization.CultureInfo.InvariantCulture);
    Assert(wicPsnr >= 45.0, $"21C-2 WIC+AVX2 Lanczos-3 vs Magick Q16 8K PSNR 過低 ({wicPsnr:F2} dB < 45.0 dB)！");
    File.Delete(wic8kYuv);
    File.Delete(magick8kYuv);

    // 21C-3：WIC 快速路徑下記憶體版 vs 磁碟版 4 種像素格式 SHA-256 100% 位元一致
    foreach (string pf in new[] { "p010le", "nv12", "yuv420p10le", "yuv420p" })
    {
        int w = 640, h = 360;
        int len = (int)PhotoDecoderService.ComputeRawYuvFrameByteLength(w, h, pf);
        string diskYuv = Path.Combine(s21ImgDir, $"wic_disk_{pf}.yuv");
        Assert(decoder.TryRenderPhotoToRawYuv(portraitJpg, w, h, pf, diskYuv, out _, out _, out _), $"21C-3 WIC 磁碟版 ({pf}) 失敗");
        using var pSmall = new RawFrameMemoryPool(len, len * 2);
        Assert(decoder.TryRenderPhotoItemToRawYuvAdaptive(portraitItem, w, h, pf, pSmall, Path.Combine(s21ImgDir, $"no_{pf}.yuv"),
            out PooledRawYuvBuffer? mb, out _, out _, out _, out _) && mb != null, $"21C-3 WIC 記憶體版 ({pf}) 失敗");
        string sDisk = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(diskYuv)));
        string sRam = Convert.ToHexString(SHA256.HashData(mb!.Buffer.AsSpan(0, mb.Length)));
        mb.Dispose();
        Assert(sDisk == sRam, $"21C-3 WIC ({pf}) 記憶體 vs 磁碟 SHA-256 必須 100% 一致！Disk={sDisk}, RAM={sRam}");
    }
    // 21C-4：驗證帶 ICC Profile (AdobeRGB) 之 JPEG 強制走 Magick.NET Q16 色彩管理，不被 WIC 快速路徑吃掉造成色偏！
    string iccJpg = Path.Combine(s21ImgDir, "adobergb_icc.jpg");
    using (var iccImg = new MagickImage(new MagickColor("#00FF00"), 128, 128))
    {
        iccImg.SetProfile(ColorProfiles.AdobeRGB1998);
        iccImg.Format = MagickFormat.Jpg;
        iccImg.Quality = 98;
        iccImg.Write(iccJpg);
    }
    {
        var iccItem = new MediaItem { Index = 0, FullPath = iccJpg, FileName = "adobergb_icc.jpg", Kind = MediaKind.Photo };
        int iccLen = (int)PhotoDecoderService.ComputeRawYuvFrameByteLength(128, 128, "p010le");
        using var poolIcc = new RawFrameMemoryPool(iccLen, iccLen * 2);
        long wicHitsBeforeIcc = PhotoDecoderService.FastWicJpegHitCount;
        PhotoDecoderService.EnableFastWicJpegPath = true;
        Assert(decoder.TryRenderPhotoItemToRawYuvAdaptive(iccItem, 128, 128, "p010le", poolIcc, Path.Combine(s21ImgDir, "no_icc1.yuv"),
            out PooledRawYuvBuffer? bIcc1, out _, out _, out _, out _) && bIcc1 != null, "21C-4 ICC JPEG 啟用 WIC 開關應安全回退 Magick");
        Assert(PhotoDecoderService.FastWicJpegHitCount == wicHitsBeforeIcc,
            "21C-4 帶 ICC Profile 之 JPEG 絕不可誤入 WIC 快速路徑！");
        string shaIcc1 = Convert.ToHexString(SHA256.HashData(bIcc1!.Buffer.AsSpan(0, bIcc1.Length)));
        bIcc1.Dispose();

        PhotoDecoderService.EnableFastWicJpegPath = false;
        Assert(decoder.TryRenderPhotoItemToRawYuvAdaptive(iccItem, 128, 128, "p010le", poolIcc, Path.Combine(s21ImgDir, "no_icc2.yuv"),
            out PooledRawYuvBuffer? bIcc2, out _, out _, out _, out _) && bIcc2 != null, "21C-4 ICC JPEG Magick 基準失敗");
        string shaIcc2 = Convert.ToHexString(SHA256.HashData(bIcc2!.Buffer.AsSpan(0, bIcc2.Length)));
        bIcc2.Dispose();
        PhotoDecoderService.EnableFastWicJpegPath = true;
        Assert(shaIcc1 == shaIcc2, "21C-4 帶 AdobeRGB ICC 之 JPEG 必須 100% 安全退回 Magick Q16（SHA-256 逐位元一致）！");
    }
    Console.WriteLine($"  -> 21C Zero-Extent + AVX2 SIMD + WIC Lanczos-3 實機 8K 直式 EXIF=6 驗證通過：WIC={swWic.ElapsedMilliseconds}ms vs Magick={swMagick.ElapsedMilliseconds}ms ({(double)Math.Max(1, swMagick.ElapsedMilliseconds) / Math.Max(1, swWic.ElapsedMilliseconds):F2}x)，8K P010LE PSNR={wicPsnr:F2} dB，4 格式 RAM/Disk SHA-256 與 ICC 安全回退 100% 一致！");

    // -------------------------------------------------------------------------
    // 21D-1：6 幀 Micro-GOP 8K 10-bit PSNR >= 43.0 dB + 純 C# PureFmp4Muxer 單張實機驗證
    // -------------------------------------------------------------------------
    var hw = await hwService.GetCapabilitiesAsync(forceReprobe: false);
    var preset8k = QualityPreset.Default; // 8k60_10bit_mp4
    var enc8k = hwService.SelectBestEncoder(hw, preset8k, "auto");
    Assert(SegmentTranscoderService.ComputePhotoUnitFrames(preset8k, 240) == 6,
        $"21D 60fps 照片 Micro-GOP 必須為 6 幀，實際 {SegmentTranscoderService.ComputePhotoUnitFrames(preset8k, 240)}");

    string s21Micro8kDir = Path.Combine(s21Root, "MicroGop8K");
    Directory.CreateDirectory(s21Micro8kDir);
    string rich4kPhoto = Path.Combine(s21Micro8kDir, "rich_4k_texture.jpg");
    using (var tex = new MagickImage("plasma:fractal", 3840, 2160))
    {
        tex.Format = MagickFormat.Jpg;
        tex.Quality = 95;
        tex.Write(rich4kPhoto);
    }
    using (var ram8k = RamSegmentStore.CreateWithCustomBudget(512L * 1024L * 1024L))
    using (var pool8kEnc = new RawFrameMemoryPool(frame8kBytes, (long)frame8kBytes * 2))
    {
        Assert(ram8k != null, "21D 無法建立 8K RAM 暫存池");
        var tc8k = new SegmentTranscoderService();
        string? silent8k = await tc8k.EnsureSharedSilentAudioAsync(preset8k, 1.0, s21Micro8kDir, CancellationToken.None, ram8k);
        var item8k = new MediaItem { Index = 0, FullPath = rich4kPhoto, FileName = "rich_4k_texture.jpg", Kind = MediaKind.Photo, SegmentFileName = "seg_8k_6f.mp4" };
        string ref8kYuv = Path.Combine(s21Micro8kDir, "ref8k_p010le.yuv");
        Assert(decoder.TryRenderPhotoToRawYuv(rich4kPhoto, 7680, 4320, "p010le", ref8kYuv, out _, out _, out string? r8Err),
            $"21D 生成 8K 參考 YUV 失敗: {r8Err}");

        var prep8k = tc8k.PrepareWorkItemOnCpu(item8k, preset8k, enc8k, true, s21Micro8kDir, s21Micro8kDir, CancellationToken.None, pool8kEnc, ram8k);
        var out8k = await tc8k.TranscodeItemAsync(
            item8k, preset8k, enc8k, true, 1.0, s21Micro8kDir, CancellationToken.None,
            prep8k.PreRenderedCanvasPath, prep8k.PreRenderedPixelFormat, prep8k.PreDecodedWidth, prep8k.PreDecodedHeight,
            silent8k, hw.PrimaryHardwareAdapterIndex, 1, s21Micro8kDir, prep8k.PreRenderedRawYuvBuffer, pool8kEnc,
            ramStore: ram8k);
        Assert(out8k.StoredInRam && tc8k.PureCSharpMuxCount >= 1,
            $"21D 8K 照片應全程走純 C# PureFmp4Muxer 直存 RAM，實際 StoredInRam={out8k.StoredInRam}, PureMux={tc8k.PureCSharpMuxCount}");

        string out8kMp4 = Path.Combine(s21Micro8kDir, "micro6f_8k.mp4");
        Assert(ram8k!.TryLeaseSegment(out8k.SegmentFileName, out RamBlobLease? l8k) && l8k != null, "無法租借 8K RAM 切片");
        using (l8k) { await l8k!.Blob.WriteToFileAsync(out8kMp4, CancellationToken.None); }
        await VerifyVideoStreamDualDecodeAsync(out8kMp4, 7680, 4320, "aac");

        var psnr8kRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-hide_banner",
            "-f", "rawvideo", "-pix_fmt", "p010le", "-s", "7680x4320", "-framerate", "60", "-i", ref8kYuv,
            "-t", "0.05", "-i", out8kMp4,
            "-lavfi", "[0:v]setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,format=yuv420p10le[ref];[1:v]select=eq(n\\,0),format=yuv420p10le[enc];[enc][ref]psnr",
            "-frames:v", "1", "-f", "null", "-"
        ]);
        var m8k = System.Text.RegularExpressions.Regex.Match(psnr8kRes.StandardError, @"average:(?<avg>[\d\.]+|inf)");
        Assert(m8k.Success, $"21D 無法計算 8K 6 幀 Micro-GOP PSNR: {psnr8kRes.StandardError}");
        double psnr8k = m8k.Groups["avg"].Value == "inf" ? 99.0 : double.Parse(m8k.Groups["avg"].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert(psnr8k >= 43.0, $"21D 6 幀 Micro-GOP 8K 10-bit PSNR 不足 ({psnr8k:F2} dB < 43.0 dB)！");
        Console.WriteLine($"  -> 21D-1 6 幀 Micro-GOP 8K 60P 10-bit 實機編碼＋純 C# 零子程序封裝驗證通過：PSNR={psnr8k:F2} dB (>= 43.0 dB)，雙解碼 0 錯誤！");
    }

    // -------------------------------------------------------------------------
    // 21B + 21D-2 + 21E：整合端到端實機測試（6 張照片 1.25s = 75 幀含餘數裁切 + 1 支 BT.601 16:9 影片 + 4 支不同長度錄音批次 GPU + 背景 GPS 預查詢 + FFprobe 快取 + 重疊滾動合併）
    // -------------------------------------------------------------------------
    string s21In = Path.Combine(s21Root, "E2E_Input");
    string s21Out = Path.Combine(s21Root, "E2E_Output");
    Directory.CreateDirectory(s21In);
    Directory.CreateDirectory(s21Out);

    DateTime tBase = new(2025, 6, 1, 10, 0, 0);
    for (int i = 0; i < 6; i++)
    {
        string p = Path.Combine(s21In, $"{tBase.AddSeconds(i * 10):yyyyMMdd_HHmmss}_p{i}.jpg");
        using var img = new MagickImage($"xc:hsl({(i * 55) % 360},75%,45%)", (uint)(i % 2 == 0 ? 1920 : 1080), (uint)(i % 2 == 0 ? 1080 : 1920));
        img.ColorSpace = ColorSpace.sRGB;
        img.Format = MagickFormat.Jpg;
        img.Quality = 92;
        if (i < 2)
        {
            var ep = new ExifProfile();
            ep.SetValue(ExifTag.GPSLatitudeRef, "N");
            ep.SetValue(ExifTag.GPSLatitude, [new Rational(25, 1), new Rational(2 + (uint)i, 1), new Rational(10, 1)]);
            ep.SetValue(ExifTag.GPSLongitudeRef, "E");
            ep.SetValue(ExifTag.GPSLongitude, [new Rational(121, 1), new Rational(33, 1), new Rational(50, 1)]);
            img.SetProfile(ep);
        }
        img.Write(p);
    }

    string bt601Vid = Path.Combine(s21In, $"{tBase.AddSeconds(70):yyyyMMdd_HHmmss}_bt601.mp4");
    var rBt601 = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.2", "-i", "testsrc2=s=1920x1080:r=30",
        "-f", "lavfi", "-t", "1.2", "-i", "sine=frequency=440:sample_rate=48000",
        "-c:v", "libx264", "-pix_fmt", "yuv420p",
        "-color_range", "tv", "-colorspace", "smpte170m", "-color_primaries", "smpte170m", "-color_trc", "smpte170m",
        "-c:a", "aac", "-b:a", "192k",
        "-metadata", "comment=BT601_Cache_Tag_Check",
        bt601Vid
    ]);
    Assert(rBt601.ExitCode == 0, $"21B 產生 BT.601 測試影片失敗: {rBt601.StandardError}");

    var audSpecs = new (string Name, string[] Args)[]
    {
        ($"{tBase.AddSeconds(100):yyyyMMdd_HHmmss}_a0.wav", ["-f", "lavfi", "-t", "1.1", "-i", "sine=frequency=440:sample_rate=16000", "-c:a", "pcm_s16le", "-ac", "1"]),
        ($"{tBase.AddSeconds(110):yyyyMMdd_HHmmss}_a1.m4a", ["-f", "lavfi", "-t", "1.4", "-i", "sine=frequency=520:sample_rate=44100", "-c:a", "aac", "-b:a", "128k", "-ac", "1"]),
        ($"{tBase.AddSeconds(120):yyyyMMdd_HHmmss}_a2.flac", ["-f", "lavfi", "-t", "1.7", "-i", "sine=frequency=600:sample_rate=48000", "-c:a", "flac", "-ac", "2"]),
        ($"{tBase.AddSeconds(130):yyyyMMdd_HHmmss}_a3.opus", ["-f", "lavfi", "-t", "2.0", "-i", "sine=frequency=680:sample_rate=48000", "-c:a", "libopus", "-b:a", "64k", "-ac", "1"])
    };
    foreach (var sp in audSpecs)
    {
        var aArgs = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        aArgs.AddRange(sp.Args);
        aArgs.Add(Path.Combine(s21In, sp.Name));
        var rAud = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, aArgs);
        Assert(rAud.ExitCode == 0, $"21D 產生測試錄音 {sp.Name} 失敗: {rAud.StandardError}");
    }

    int preGeoHits = 0;
    using var geoListener = new TcpListener(IPAddress.Loopback, 0);
    geoListener.Start();
    int geoPort = ((IPEndPoint)geoListener.LocalEndpoint).Port;
    using var geoServerCts = new CancellationTokenSource();
    var geoServerTask = Task.Run(async () =>
    {
        while (!geoServerCts.IsCancellationRequested)
        {
            TcpClient cli;
            try { cli = await geoListener.AcceptTcpClientAsync(geoServerCts.Token); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                using (cli)
                using (NetworkStream ns = cli.GetStream())
                using (var rdr = new StreamReader(ns, Encoding.ASCII, false, 2048, true))
                {
                    await rdr.ReadLineAsync();
                    while (!string.IsNullOrEmpty(await rdr.ReadLineAsync())) { }
                    Interlocked.Increment(ref preGeoHits);
                    string body = "{\"address\":{\"country\":\"台灣\",\"country_code\":\"tw\",\"postcode\":\"110\",\"city\":\"臺北市\",\"suburb\":\"信義區\",\"road\":\"市府路\",\"house_number\":\"45號\"}}";
                    byte[] b = Encoding.UTF8.GetBytes(body);
                    byte[] h = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n");
                    await ns.WriteAsync(h);
                    await ns.WriteAsync(b);
                }
            });
        }
    });

    string s21GeoCache = Path.Combine(s21Root, "s21_geocode_cache.json");
    using var s21Geocoder = new TaiwanReverseGeocoderService(
        new ReverseGeocoderEndpoints
        {
            NominatimReverseBaseUrl = $"http://127.0.0.1:{geoPort}/reverse",
            BigDataCloudReverseBaseUrl = $"http://127.0.0.1:{geoPort}/bdc",
            NominatimMinIntervalMs = 0
        },
        customCacheFilePath: s21GeoCache);

    MediaRichMetadataService.ClearFfprobeMetadataCache();
    var q21 = new JobQueueManager(hwService)
    {
        PreGeocodeServiceOverride = s21Geocoder
    };
    var job21 = q21.EnqueueNewJob(
        s21In, s21Out, "4k60_10bit_mp4", "auto",
        photoDurationSeconds: 1.25,
        customMaxPartDurationSec: 6.0,
        cleanCacheOnComplete: true,
        pauseAfterEachPart: false,
        directMergeWhenRamFull: true);

    var swE2e21 = Stopwatch.StartNew();
    q21.StartOrResumeQueue();
    await q21.WaitForIdleAsync();
    swE2e21.Stop();

    geoServerCts.Cancel();
    geoListener.Stop();
    try { await geoServerTask; } catch { }

    Assert(job21.Status == JobStatus.Completed && job21.CompletedItems == 11 && job21.FailedItems == 0,
        $"21E 整合端到端任務失敗: Status={job21.Status}, Completed={job21.CompletedItems}, Failed={job21.FailedItems}, Err={job21.LastError}");
    Assert(job21.Parts.Count >= 2, $"21E 設定 6.0s 單 Part 應切出至少 2 Parts 以驗證非阻塞重疊滾動合併，實際 {job21.Parts.Count}");
    Assert(q21.TotalPureCSharpMuxCount >= 10,
        $"21B/21D 6 張照片 + 4 支錄音皆應走純 C# PureFmp4Muxer 零子程序封裝 (預期 >= 10)，實際 {q21.TotalPureCSharpMuxCount}");
    Assert(MediaRichMetadataService.FfprobeCacheHitCount >= 5,
        $"21E 1 支影片 + 4 支錄音於成卷產 SRT 時應命中掃描階段 FFprobe 記憶體快取 (預期 >= 5)，實際 {MediaRichMetadataService.FfprobeCacheHitCount}");
    Assert(preGeoHits >= 2,
        $"21E 背景 GPS 預查詢任務應在編碼期間預先查詢 2 個不同 GPS 格點並快取，實際查詢次數={preGeoHits}");

    bool foundBt601TagInSrt = false;
    foreach (PartResult pr in job21.Parts)
    {
        AssertMp4MoovBeforeMdat(pr.VideoOutputPath);
        await VerifyVideoStreamDualDecodeAsync(pr.VideoOutputPath, 3840, 2160, "aac");
        Assert(File.Exists(pr.SrtSubtitlePath), $"21E Part {pr.PartNumber} 缺少 SRT");
        string pSrt = File.ReadAllText(pr.SrtSubtitlePath, Encoding.UTF8);
        if (pSrt.Contains("BT601_Cache_Tag_Check", StringComparison.Ordinal))
            foundBt601TagInSrt = true;
    }
    Assert(foundBt601TagInSrt, "21E FFprobe 掃描快取命中後 SRT 必須完整保留影片 comment=BT601_Cache_Tag_Check 標籤！");

    Console.WriteLine($"  -> 21B/21D-2/21E 端到端全速管線 100% 通過（11 筆混合素材 4K60 10-bit 耗時 {swE2e21.Elapsed.TotalSeconds:F1}s｜純 C# 零子程序封裝 {q21.TotalPureCSharpMuxCount} 次｜FFprobe 快取命中 {MediaRichMetadataService.FfprobeCacheHitCount} 次｜背景 GPS 預熱 {preGeoHits} 次｜重疊合併 {job21.Parts.Count} Parts 全部雙解碼 0 錯誤）！");

    // -------------------------------------------------------------------------
    // 21F：FFmpeg 8.0 嚴格色彩協商防退化驗證（杜絕 csp:unknown 靜默觸發 auto_scale_0 / swscaler 8K RGB 轉換與破壞 GPU Zero-Copy！）
    // -------------------------------------------------------------------------
    if (enc8k.Vendor == GpuVendor.Intel && enc8k.SupportsZeroCopyFilter)
    {
        string untaggedVid = Path.Combine(s21Root, "untagged_csp_unknown_1080p.mp4");
        var rUntag = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-t", "0.5", "-i", "testsrc2=s=1920x1080:r=30",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", untaggedVid
        ]);
        Assert(rUntag.ExitCode == 0, $"21F 產生無色彩標籤測試影片失敗: {rUntag.StandardError}");

        // 1. 驗證 Intel vpp_qsv + setparams 維持 100% Video Memory Zero-Copy 且絕不插入 auto_scale_0
        var vppCheck = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "verbose",
            "-hwaccel", "qsv", "-hwaccel_output_format", "qsv",
            "-i", PortableEnvironment.ToFfmpegFileUrl(untaggedVid),
            "-vf", "vpp_qsv=w=3840:h=2160:framerate=60:format=p010le:scale_mode=hq,setsar=1,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "hevc_qsv", "-low_power", "1", "-preset", "medium", "-b:v", "80M", "-g", "60", "-bf", "0", "-refs", "1",
            "-color_range", "tv", "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709",
            "-an", "-f", "null", "-"
        ]);
        Assert(vppCheck.ExitCode == 0, $"21F vpp_qsv Zero-Copy 檢查失敗: {vppCheck.StandardError}");
        Assert(vppCheck.StandardError.Contains("VPP: output is video memory surface", StringComparison.OrdinalIgnoreCase) &&
               vppCheck.StandardError.Contains("Encoder: input is video memory surface", StringComparison.OrdinalIgnoreCase) &&
               !vppCheck.StandardError.Contains("auto_scale_0", StringComparison.OrdinalIgnoreCase) &&
               !vppCheck.StandardError.Contains("using intermediate RGB", StringComparison.OrdinalIgnoreCase),
            $"21F 偵測到 FFmpeg 8.0 偽零複製退化（插入 auto_scale_0 或回退系統記憶體）！\n{vppCheck.StandardError}");

        // 2. 驗證 rawvideo 8K 照片搭配 setparams 絕不插入 auto_scale_0 / swscaler 8K RGB 轉換
        var rawCheck = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "verbose",
            "-f", "lavfi", "-t", "0.1", "-i", "color=c=black:s=3840x2160:r=60,format=p010le",
            "-vf", "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,setsar=1",
            "-frames:v", "6",
            "-c:v", "hevc_qsv", "-low_power", "1", "-preset", "medium", "-b:v", "80M", "-g", "6", "-bf", "0", "-refs", "1",
            "-color_range", "tv", "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709",
            "-an", "-f", "null", "-"
        ]);
        Assert(rawCheck.ExitCode == 0 &&
               !rawCheck.StandardError.Contains("auto_scale_0", StringComparison.OrdinalIgnoreCase) &&
               !rawCheck.StandardError.Contains("using intermediate RGB", StringComparison.OrdinalIgnoreCase),
            $"21F 照片 rawvideo 濾鏡圖仍觸發 auto_scale_0 / swscaler RGB 退化！\n{rawCheck.StandardError}");

        Console.WriteLine("  -> 21F FFmpeg 8.0 色彩協商防退化驗證通過：vpp_qsv 全程 Video Memory Zero-Copy，照片與影片皆 0 次 auto_scale_0 / swscaler RGB 轉換！");
    }

    // -------------------------------------------------------------------------
    // 21G：超長聲音檔（> 174 秒 FFmpeg AVIO 32 KiB 臨界點）零無聲／零爆音端到端實機驗證
    //      涵蓋：單筆 200 秒 MP4 AAC（PureFmp4Muxer）、批次 2×200 秒 MP4 AAC、合併成卷音量驗證、
    //            8K60 24-bit PCM .mov 200 秒音量驗證，以及 moof.size=0 損毀防呆拒收
    // -------------------------------------------------------------------------
    {
        string s21gDir = Path.Combine(s21Root, "Stage21G_LongAudio");
        string s21gSegDir = Path.Combine(s21gDir, "segs");
        string s21gOutDir = Path.Combine(s21gDir, "out");
        Directory.CreateDirectory(s21gSegDir);
        Directory.CreateDirectory(s21gOutDir);

        string longToneA = Path.Combine(s21gDir, "20250602_100000_long_song_200s_A.wav");
        string longToneB = Path.Combine(s21gDir, "20250602_100500_long_song_200s_B.wav");
        string shortPic = Path.Combine(s21gDir, "20250602_095950_cover.jpg");

        var rGenA = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-t", "200", "-i", "sine=frequency=440:sample_rate=44100",
            "-c:a", "pcm_s16le", longToneA
        ]);
        Assert(rGenA.ExitCode == 0 && File.Exists(longToneA), $"21G 生成 200 秒測試音訊失敗: {rGenA.StandardError}");
        File.Copy(longToneA, longToneB, overwrite: true);

        using (var img = new MagickImage(MagickColors.MidnightBlue, 1920, 1080))
        {
            img.ColorSpace = ColorSpace.sRGB;
            img.Format = MagickFormat.Jpg;
            img.Quality = 90;
            img.Write(shortPic);
        }

        static async Task<double> VerifyAudibleVolumeNoErrorsAsync(string mediaPath, double seekSec, double durSec, string tag)
        {
            var vr = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
                "-hide_banner",
                "-ss", seekSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                "-t", durSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                "-i", PortableEnvironment.ToFfmpegFileUrl(mediaPath),
                "-vn", "-af", "volumedetect", "-f", "null", "-"
            ]);
            Assert(vr.ExitCode == 0, $"{tag} 解碼失敗 (Exit={vr.ExitCode}): {vr.StandardError}");
            Assert(!vr.StandardError.Contains("Error submitting packet to decoder", StringComparison.OrdinalIgnoreCase) &&
                   !vr.StandardError.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase),
                $"{tag} 偵測到 AAC 封包位移／解碼錯誤！\n{vr.StandardError}");
            var vm = System.Text.RegularExpressions.Regex.Match(vr.StandardError, @"mean_volume:\s*(?<db>-?\d+(?:\.\d+)?)\s*dB");
            Assert(vm.Success, $"{tag} 無法取得 mean_volume: {vr.StandardError}");
            double meanDb = double.Parse(vm.Groups["db"].Value, System.Globalization.CultureInfo.InvariantCulture);
            // 440Hz 標準測試正弦波約 -24.1 dB：嚴格拒絕 -91 dB 無聲與 -4.9 dB 錯位爆音雜訊！
            Assert(meanDb >= -35.0 && meanDb <= -12.0,
                $"{tag} 音量異常 (mean_volume={meanDb:F1} dB，預期 -35~-12 dB；若為 -91 dB 表示無聲、若為 >-10 dB 表示 PCM 錯位爆音)！");
            return meanDb;
        }

        var preset4k = QualityPreset.GetByIdOrDefault("4k60_10bit_mp4");
        var enc4k = hwService.SelectBestEncoder(hw, preset4k, "auto");
        int frame4kBytes = (int)PhotoDecoderService.ComputeRawYuvFrameByteLength(preset4k.Width, preset4k.Height, enc4k.Supports10Bit ? "p010le" : "nv12");
        using var ram21g = RamSegmentStore.CreateWithCustomBudget(2L * 1024L * 1024L * 1024L)!;
        using var pool21g = new RawFrameMemoryPool(frame4kBytes, (long)frame4kBytes * 4);
        var tc21g = new SegmentTranscoderService();

        // 1. 單筆 200 秒錄音 (MP4 AAC + RAM Pipe + PureFmp4Muxer)
        var itemSingle200 = new MediaItem
        {
            Index = 1,
            FullPath = longToneA,
            RelativePath = Path.GetFileName(longToneA),
            FileName = Path.GetFileName(longToneA),
            Kind = MediaKind.Audio,
            HasVideoStream = false,
            HasAudioStream = true,
            AudioChannels = 1,
            AudioSampleRate = 44100,
            AudioCodec = "pcm_s16le",
            IsDurationKnown = true,
            SourceDurationSeconds = 200.0,
            SegmentFileName = "seg_21g_single200.mp4"
        };
        var outSingle = await tc21g.TranscodeItemAsync(
            itemSingle200, preset4k, enc4k, enc4k.Supports10Bit, 1.0, s21gSegDir, CancellationToken.None,
            rawFrameMemoryPool: pool21g, ramStore: ram21g);
        Assert(outSingle.StoredInRam && tc21g.PureCSharpMuxCount >= 1 && outSingle.EncodedDurationSeconds >= 199.5,
            $"21G 單筆 200s 錄音應走純 C# PureFmp4Muxer 且時長 >= 199.5s，實際 StoredInRam={outSingle.StoredInRam}, PureMux={tc21g.PureCSharpMuxCount}, Dur={outSingle.EncodedDurationSeconds:F2}s");
        itemSingle200.SegmentFileName = outSingle.SegmentFileName;
        itemSingle200.EncodedSizeBytes = outSingle.EncodedSizeBytes;
        itemSingle200.EncodedDurationSeconds = outSingle.EncodedDurationSeconds;
        itemSingle200.Status = SegmentStatus.Completed;

        string single200Disk = Path.Combine(s21gDir, "single200_check.mp4");
        Assert(ram21g.TryLeaseSegment(outSingle.SegmentFileName, out RamBlobLease? lsSingle) && lsSingle != null, "21G 無法租借單筆 200s 切片");
        using (lsSingle) { await lsSingle!.Blob.WriteToFileAsync(single200Disk, CancellationToken.None); }
        double dbStart = await VerifyAudibleVolumeNoErrorsAsync(single200Disk, 5.0, 2.0, "21G-單筆200s前段");
        double dbMid = await VerifyAudibleVolumeNoErrorsAsync(single200Disk, 100.0, 2.0, "21G-單筆200s中段");
        double dbEnd = await VerifyAudibleVolumeNoErrorsAsync(single200Disk, 195.0, 2.0, "21G-單筆200s尾段");

        // 2. 批次 2 × 200 秒錄音 (TryTranscodeAudioBatchAsync + PureFmp4Muxer)
        var batchItem1 = new MediaItem
        {
            Index = 10, FullPath = longToneA, RelativePath = Path.GetFileName(longToneA), FileName = Path.GetFileName(longToneA),
            Kind = MediaKind.Audio, HasVideoStream = false, HasAudioStream = true, AudioChannels = 1, AudioSampleRate = 44100,
            IsDurationKnown = true, SourceDurationSeconds = 200.0, SegmentFileName = "seg_21g_batch1.mp4"
        };
        var batchItem2 = new MediaItem
        {
            Index = 11, FullPath = longToneB, RelativePath = Path.GetFileName(longToneB), FileName = Path.GetFileName(longToneB),
            Kind = MediaKind.Audio, HasVideoStream = false, HasAudioStream = true, AudioChannels = 1, AudioSampleRate = 44100,
            IsDurationKnown = true, SourceDurationSeconds = 200.0, SegmentFileName = "seg_21g_batch2.mp4"
        };
        var batchOuts = await tc21g.TryTranscodeAudioBatchAsync(
            [batchItem1, batchItem2], preset4k, enc4k, enc4k.Supports10Bit, s21gSegDir, 2, pool21g, ram21g, CancellationToken.None);
        Assert(batchOuts != null && batchOuts.Count == 2 && batchOuts.All(o => o.StoredInRam && o.EncodedDurationSeconds >= 199.5),
            "21G 批次 2×200s 錄音應全部成功直存 RAM 且時長 >= 199.5s");
        for (int bi = 0; bi < 2; bi++)
        {
            string bCheck = Path.Combine(s21gDir, $"batch200_{bi}.mp4");
            Assert(ram21g.TryLeaseSegment(batchOuts![bi].SegmentFileName, out RamBlobLease? lb) && lb != null, $"21G 無法租借批次切片 {bi}");
            using (lb) { await lb!.Blob.WriteToFileAsync(bCheck, CancellationToken.None); }
            await VerifyAudibleVolumeNoErrorsAsync(bCheck, 185.0, 2.0, $"21G-批次200s#{bi}");
        }

        // 3. 合併成卷 (照片 1s + 200s 錄音) 實測最終輸出 .mp4 錄音區段真實有聲且 0 解碼錯誤！
        string? sil4k = await tc21g.EnsureSharedSilentAudioAsync(preset4k, 1.0, s21gSegDir, CancellationToken.None, ram21g);
        var itemPic = new MediaItem
        {
            Index = 0, FullPath = shortPic, RelativePath = Path.GetFileName(shortPic), FileName = Path.GetFileName(shortPic),
            Kind = MediaKind.Photo, HasVideoStream = true, HasAudioStream = false, SegmentFileName = "seg_21g_pic.mp4"
        };
        var outPic = await tc21g.TranscodeItemAsync(
            itemPic, preset4k, enc4k, enc4k.Supports10Bit, 1.0, s21gSegDir, CancellationToken.None,
            sharedSilentAudioPath: sil4k, rawFrameMemoryPool: pool21g, ramStore: ram21g);
        itemPic.SegmentFileName = outPic.SegmentFileName;
        itemPic.EncodedSizeBytes = outPic.EncodedSizeBytes;
        itemPic.EncodedDurationSeconds = outPic.EncodedDurationSeconds;
        itemPic.Status = SegmentStatus.Completed;

        var mergeJob = new BoxJob
        {
            Title = "LongAudioCheck",
            SourceFolderPath = s21gDir,
            OutputFolderPath = s21gOutDir,
            QualityPresetId = preset4k.Id,
            Items = [itemPic, itemSingle200]
        };
        var splitter21g = new PartSplitterAndChapterService();
        var parts21g = await splitter21g.AssembleAllPartsAsync(mergeJob, preset4k, s21gSegDir, ct: CancellationToken.None, ramStore: ram21g);
        Assert(parts21g.Count == 1 && File.Exists(parts21g[0].VideoOutputPath), "21G 合併成卷應產出 1 卷完整 MP4");
        double dbMerged = await VerifyAudibleVolumeNoErrorsAsync(parts21g[0].VideoOutputPath, 150.0, 2.0, "21G-成卷後150s");

        // 4. 8K60 24-bit PCM .mov 200 秒長錄音實測（杜絕錯位成 -4.9 dB 爆音雜訊！）
        var presetMov = QualityPreset.GetByIdOrDefault("8k60_10bit_pcm_mov");
        var encMov = hwService.SelectBestEncoder(hw, presetMov, "auto");
        using var pool8kMov = new RawFrameMemoryPool(frame8kBytes, (long)frame8kBytes * 2);
        var itemMov200 = new MediaItem
        {
            Index = 20, FullPath = longToneA, RelativePath = Path.GetFileName(longToneA), FileName = Path.GetFileName(longToneA),
            Kind = MediaKind.Audio, HasVideoStream = false, HasAudioStream = true, AudioChannels = 1, AudioSampleRate = 44100,
            IsDurationKnown = true, SourceDurationSeconds = 200.0, SegmentFileName = "seg_21g_mov200.mov"
        };
        var outMov = await tc21g.TranscodeItemAsync(
            itemMov200, presetMov, encMov, encMov.Supports8K10Bit, 1.0, s21gSegDir, CancellationToken.None,
            rawFrameMemoryPool: pool8kMov, ramStore: ram21g);
        string movCheck = Path.Combine(s21gDir, "mov200_check.mov");
        if (outMov.StoredInRam && ram21g.TryLeaseSegment(outMov.SegmentFileName, out RamBlobLease? lMov) && lMov != null)
        {
            using (lMov) { await lMov!.Blob.WriteToFileAsync(movCheck, CancellationToken.None); }
        }
        else
        {
            movCheck = Path.Combine(s21gSegDir, outMov.SegmentFileName);
        }
        double dbMov = await VerifyAudibleVolumeNoErrorsAsync(movCheck, 185.0, 2.0, "21G-8K_MOV_PCM_200s");

        // 5. 防呆驗證：moof.size=0 損毀串流必須被 PureFmp4Muxer 與 RamSegmentStore 立即拒收
        byte[] badMoofBytes = new byte[64];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(badMoofBytes.AsSpan(0, 4), 24u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(badMoofBytes.AsSpan(4, 4), 0x66747970u); // 'ftyp'
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(badMoofBytes.AsSpan(24, 4), 0u);          // size=0!
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(badMoofBytes.AsSpan(28, 4), 0x6D6F6F66u); // 'moof'
        ChunkedRamBlob? badBlob = ram21g.TryCreateBlobDirect(badMoofBytes.Length, w => { w.Write(badMoofBytes); return true; });
        Assert(badBlob != null, "21G 無法建立 moof.size=0 測試區塊");
        try
        {
            Assert(PureFmp4Muxer.TryParseAudioFmp4(badBlob!, false, false) == null, "21G PureFmp4Muxer 必須拒收 moof.size=0 損毀切片");
            Assert(!RamSegmentStore.TryReadIsoBmffMaxDurationSeconds(badBlob!, out _), "21G RamSegmentStore 必須拒收 moof.size=0 損毀切片");
        }
        finally
        {
            ram21g.ReleaseUnregisteredBlob(badBlob!);
        }

        Console.WriteLine($"  -> 21G 200 秒超長聲音檔全管線實測 100% 通過：單筆 MP4 ({dbStart:F1}/{dbMid:F1}/{dbEnd:F1} dB)、批次 2×200s、成卷後 ({dbMerged:F1} dB)、8K MOV PCM 24-bit ({dbMov:F1} dB) 全數清晰有聲且 0 解碼錯誤！");
    }

    if (File.Exists(PortableEnvironment.QueueStateFilePath)) File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.QueueStateBackupFilePath)) File.Delete(PortableEnvironment.QueueStateBackupFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath)) File.Delete(PortableEnvironment.AppSettingsFilePath);
}

sealed class LocalYouTubeProtocolTestServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private byte[] _videoBuf;
    private long _receivedEnd;
    private bool _injected401;
    private bool _injected503;
    private bool _injectFaults = true;
    private string _activeAccessToken = "access_token_v1";

    public string BaseUrl { get; private set; } = string.Empty;
    public string ExpectedPkceChallenge { get; set; } = string.Empty;
    public int RefreshTokenCalls { get; private set; }
    public int ResumeProbeCalls { get; private set; }
    public int PutDataChunkCount { get; private set; }
    public string ReceivedPrivacyStatus { get; private set; } = string.Empty;
    public bool CaptionReceived { get; private set; }
    public bool CaptionHadBom { get; private set; }
    public string CaptionLanguage { get; private set; } = string.Empty;
    public byte[] ReceivedVideoBytes => _videoBuf;

    public LocalYouTubeProtocolTestServer(int expectedPayloadSize)
    {
        _videoBuf = new byte[expectedPayloadSize];
    }

    public void ResetForCancelResumeTest(int expectedPayloadSize)
    {
        _videoBuf = new byte[expectedPayloadSize];
        _receivedEnd = 0;
        _injectFaults = false;
        PutDataChunkCount = 0;
    }

    public void Start()
    {
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _loopTask = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        using (NetworkStream ns = client.GetStream())
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var req = await ReadHttpRequestAsync(ns, _cts.Token);
                    if (req == null)
                        break;

                    string method = req.Value.Method;
                    string path = req.Value.Path;
                    var headers = req.Value.Headers;
                    byte[] body = req.Value.Body;

                    if (method == "POST" && path == "/token")
                    {
                        string form = Encoding.UTF8.GetString(body);
                        var q = System.Web.HttpUtility.ParseQueryString(form);
                        if (q["grant_type"] == "authorization_code")
                        {
                            string verifier = q["code_verifier"] ?? "";
                            string calc = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                            if (!string.IsNullOrEmpty(ExpectedPkceChallenge) && calc != ExpectedPkceChallenge)
                            {
                                await SendResponseAsync(ns, 400, "Bad Request", "{\"error\":\"invalid_grant\",\"error_description\":\"PKCE mismatch\"}");
                                continue;
                            }
                            _activeAccessToken = "access_token_v1";
                            await SendResponseAsync(ns, 200, "OK", "{\"access_token\":\"access_token_v1\",\"refresh_token\":\"refresh_token_v1\",\"expires_in\":3600,\"token_type\":\"Bearer\"}");
                        }
                        else if (q["grant_type"] == "refresh_token")
                        {
                            RefreshTokenCalls++;
                            _activeAccessToken = $"access_token_v{RefreshTokenCalls + 1}";
                            await SendResponseAsync(ns, 200, "OK", $"{{\"access_token\":\"{_activeAccessToken}\",\"expires_in\":3600,\"token_type\":\"Bearer\"}}");
                        }
                        else
                        {
                            await SendResponseAsync(ns, 400, "Bad Request", "{\"error\":\"unsupported_grant_type\"}");
                        }
                    }
                    else if (method == "GET" && path.StartsWith("/youtube/v3/channels", StringComparison.OrdinalIgnoreCase))
                    {
                        await SendResponseAsync(ns, 200, "OK", "{\"items\":[{\"id\":\"UC_TEST_8K\",\"snippet\":{\"title\":\"YT8KBox 實測頻道\"}}]}");
                    }
                    else if (method == "POST" && path.StartsWith("/upload/youtube/v3/videos", StringComparison.OrdinalIgnoreCase))
                    {
                        using var doc = JsonDocument.Parse(body);
                        ReceivedPrivacyStatus = doc.RootElement.GetProperty("status").GetProperty("privacyStatus").GetString() ?? "";
                        _receivedEnd = 0;
                        await SendResponseAsync(ns, 200, "OK", "", new Dictionary<string, string>
                        {
                            ["Location"] = $"{BaseUrl}/resumable/session_1"
                        });
                    }
                    else if (method == "PUT" && path.StartsWith("/resumable/session_1", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.TryGetValue("content-range", out string? cr);
                        headers.TryGetValue("authorization", out string? auth);

                        if (cr != null && cr.StartsWith("bytes */", StringComparison.OrdinalIgnoreCase))
                        {
                            ResumeProbeCalls++;
                            var extra = _receivedEnd > 0
                                ? new Dictionary<string, string> { ["Range"] = $"bytes=0-{_receivedEnd - 1}" }
                                : null;
                            await SendResponseAsync(ns, 308, "Resume Incomplete", "", extra);
                            continue;
                        }

                        // 解析 bytes start-end/total
                        var m = System.Text.RegularExpressions.Regex.Match(cr ?? "", @"bytes\s+(\d+)-(\d+)/(\d+)");
                        if (!m.Success)
                        {
                            await SendResponseAsync(ns, 400, "Bad Request", "{\"error\":\"invalid Content-Range\"}");
                            continue;
                        }
                        long start = long.Parse(m.Groups[1].Value);
                        long end = long.Parse(m.Groups[2].Value);
                        long total = long.Parse(m.Groups[3].Value);

                        if (_injectFaults && start > 0 && !_injected401)
                        {
                            _injected401 = true;
                            await SendResponseAsync(ns, 401, "Unauthorized", "{\"error\":{\"message\":\"Token expired\"}}");
                            continue;
                        }
                        if (_injectFaults && start > 0 && !_injected503)
                        {
                            if (auth != $"Bearer {_activeAccessToken}")
                            {
                                await SendResponseAsync(ns, 401, "Unauthorized", "{\"error\":{\"message\":\"Stale token\"}}");
                                continue;
                            }
                            _injected503 = true;
                            await SendResponseAsync(ns, 503, "Service Unavailable", "{\"error\":{\"message\":\"Backend transient error\"}}");
                            continue;
                        }

                        PutDataChunkCount++;
                        Buffer.BlockCopy(body, 0, _videoBuf, (int)start, body.Length);
                        _receivedEnd = Math.Max(_receivedEnd, end + 1);

                        if (_receivedEnd >= total)
                        {
                            await SendResponseAsync(ns, 200, "OK", "{\"id\":\"YT8K_REAL_TEST_ID\"}");
                        }
                        else
                        {
                            await SendResponseAsync(ns, 308, "Resume Incomplete", "", new Dictionary<string, string>
                            {
                                ["Range"] = $"bytes=0-{_receivedEnd - 1}"
                            });
                        }
                    }
                    else if (method == "POST" && path.StartsWith("/upload/youtube/v3/captions", StringComparison.OrdinalIgnoreCase))
                    {
                        string raw = Encoding.UTF8.GetString(body);
                        CaptionReceived = raw.Contains("YT8K_REAL_TEST_ID") && raw.Contains("00:00:00,000 -->");
                        CaptionLanguage = raw.Contains("\"zh-Hant\"") ? "zh-Hant" : "";
                        // 檢查 multipart 第二段內容開頭是否無 UTF-8 BOM (EF BB BF)
                        byte[] bomSeq = [0x0D, 0x0A, 0x0D, 0x0A, 0xEF, 0xBB, 0xBF];
                        CaptionHadBom = IndexOfBytes(body, bomSeq) >= 0;
                        await SendResponseAsync(ns, 200, "OK", "{\"id\":\"CAP_TEST_01\"}");
                    }
                    else
                    {
                        await SendResponseAsync(ns, 404, "Not Found", "{\"error\":\"not found\"}");
                    }
                }
            }
            catch { }
        }
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)?> ReadHttpRequestAsync(NetworkStream ns, CancellationToken ct)
    {
        using var headerMs = new MemoryStream();
        byte[] one = new byte[1];
        int matchLen = 0;
        byte[] crlfcrlf = "\r\n\r\n"u8.ToArray();
        while (matchLen < 4)
        {
            int r = await ns.ReadAsync(one.AsMemory(0, 1), ct);
            if (r == 0) return null;
            headerMs.WriteByte(one[0]);
            if (one[0] == crlfcrlf[matchLen]) matchLen++;
            else matchLen = one[0] == crlfcrlf[0] ? 1 : 0;
        }

        string headerText = Encoding.ASCII.GetString(headerMs.ToArray());
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        string[] reqParts = lines[0].Split(' ');
        string method = reqParts[0];
        string path = reqParts.Length > 1 ? reqParts[1] : "/";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        byte[] body = [];
        if (headers.TryGetValue("content-length", out string? clStr) && int.TryParse(clStr, out int contentLen) && contentLen > 0)
        {
            body = new byte[contentLen];
            int totalRead = 0;
            while (totalRead < contentLen)
            {
                int r = await ns.ReadAsync(body.AsMemory(totalRead, contentLen - totalRead), ct);
                if (r <= 0) break;
                totalRead += r;
            }
        }
        else if (headers.TryGetValue("transfer-encoding", out string? te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var bodyMs = new MemoryStream();
            while (true)
            {
                string sizeLine = await ReadAsciiLineAsync(ns, ct);
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine[..semi];
                int chunkLen = Convert.ToInt32(sizeLine.Trim(), 16);
                if (chunkLen == 0)
                {
                    await ReadAsciiLineAsync(ns, ct); // trailing CRLF
                    break;
                }
                byte[] buf = new byte[chunkLen];
                int got = 0;
                while (got < chunkLen)
                {
                    int r = await ns.ReadAsync(buf.AsMemory(got, chunkLen - got), ct);
                    if (r <= 0) break;
                    got += r;
                }
                bodyMs.Write(buf, 0, got);
                await ReadAsciiLineAsync(ns, ct); // chunk CRLF
            }
            body = bodyMs.ToArray();
        }

        return (method, path, headers, body);
    }

    private static async Task<string> ReadAsciiLineAsync(NetworkStream ns, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            int r = await ns.ReadAsync(one.AsMemory(0, 1), ct);
            if (r == 0) break;
            if (one[0] == '\n') break;
            if (one[0] != '\r') ms.WriteByte(one[0]);
        }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static async Task SendResponseAsync(NetworkStream ns, int status, string reason, string jsonBody, Dictionary<string, string>? extraHeaders = null)
    {
        byte[] bodyBytes = PortableEnvironment.Utf8NoBom.GetBytes(jsonBody);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status} {reason}\r\n");
        sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: keep-alive\r\n");
        if (extraHeaders != null)
        {
            foreach (var kv in extraHeaders)
                sb.Append($"{kv.Key}: {kv.Value}\r\n");
        }
        sb.Append("\r\n");
        byte[] hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await ns.WriteAsync(hdrBytes);
        if (bodyBytes.Length > 0)
            await ns.WriteAsync(bodyBytes);
        await ns.FlushAsync();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _loopTask?.Wait(500); } catch { }
        _cts.Dispose();
    }
}
