using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ImageMagick;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

Console.OutputEncoding = PortableEnvironment.Utf8NoBom;
Console.WriteLine("=======================================================================");
Console.WriteLine("  YT8KBox 全方位 7 專家稽核修復與 9 階段魔鬼邊界真實硬體驗證套件");
Console.WriteLine("=======================================================================");

string sampleSaFolder = @"C:\Users\yidel\Pictures\SA";
bool onlyStage12 = args.Contains("--stage12", StringComparer.OrdinalIgnoreCase);
bool onlyStage13 = args.Contains("--stage13", StringComparer.OrdinalIgnoreCase);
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

    if (!onlyStage12 && !onlyStage13)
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
    // [階段 12/13] 全格式終極相容（錯誤副檔名 / QOI / JP2 / EXR / SVG / ProRes 4444 Alpha / Display P3 / 10-bit 4:2:2 / IVF / SoXR 44.1kHz）與 8K 10-bit 客觀 PSNR 保真驗證
    // =========================================================================
    if (!onlyStage13)
    {
    Console.WriteLine("\n[階段 12/13] 實測全格式終極相容、錯誤副檔名自動修復、廣色域/Alpha 影片與 8K 10-bit 客觀 PSNR 保真度...");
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
        "-lavfi", "[0:v]format=yuv420p10le[ref];[1:v]select=eq(n\\,0),format=yuv420p10le[enc];[enc][ref]psnr",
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

    // =========================================================================
    // [階段 13/13] 光碟 .VOB / .ISO 零複製直讀、各式通話錄音/語音檔極速典藏卡片、垃圾檔防誤抓、民國年排序與「分 Part 滾動合併即時釋放暫存」實測
    // =========================================================================
    Console.WriteLine("\n[階段 13/13] 實測光碟 .VOB / ISO-9660+Joliet 零複製讀取、5 種通話錄音極速封裝、垃圾檔過濾與分 Part 滾動合併即時釋放暫存...");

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

    // 驗證每一個分 Part 皆通過 CPU 軟解 + D3D11VA 硬解 0 錯誤，且 YouTube 說明導航含錄音與正確總集數 Part X/N！
    bool anyDescHasAudioTag = false;
    foreach (PartResult part in s13Job.Parts)
    {
        Assert(part.TotalParts == s13Job.Parts.Count, $"Part {part.PartNumber} TotalParts 預期 {s13Job.Parts.Count}，實際 {part.TotalParts}");
        Assert(part.YouTubeDescription.Contains($"Part {part.PartNumber}/{s13Job.Parts.Count}"),
            $"Part {part.PartNumber} YouTube 說明標頭總集數未同步更新");
        if (part.YouTubeDescription.Contains("段錄音"))
            anyDescHasAudioTag = true;
        await VerifyVideoStreamDualDecodeAsync(part.VideoOutputPath, 3840, 2160, "aac");
    }
    Assert(anyDescHasAudioTag, "YouTube 說明摘要必須正確顯示『段錄音』統計資訊");
    Console.WriteLine($"  -> 光碟 VOB / ISO-9660+Joliet 零複製 / 6 筆通話錄音極速封裝 / 分 Part 滾動合併 ({s13Job.Parts.Count} Parts) 與即時暫存清理 100% 通過！");

    Console.WriteLine("\n=======================================================================");
    Console.WriteLine("  🎉 全部 13 階段全方位深度除錯、光碟/ISO/錄音全支援、滾動清理與客觀 PSNR 保真驗證 100% 通過 (0 錯誤)！");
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
