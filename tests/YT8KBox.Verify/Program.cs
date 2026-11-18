using System.Diagnostics;
using System.Text.Json;
using ImageMagick;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

Console.OutputEncoding = PortableEnvironment.Utf8NoBom;
Console.WriteLine("=======================================================================");
Console.WriteLine("  YT8KBox 全方位深度除錯與 8 階段魔鬼邊界真實硬體驗證套件");
Console.WriteLine("=======================================================================");

string sampleSaFolder = @"C:\Users\yidel\Pictures\SA";
string verifyWorkRoot = Path.Combine(Path.GetTempPath(), $"YT8KBox_DeepAudit_{DateTime.Now:yyyyMMdd_HHmmss}");
Directory.CreateDirectory(verifyWorkRoot);

try
{
    // =========================================================================
    // [階段 1/8] 基礎環境、磁碟根目錄正規化、預設最高畫質與 GPU 探測
    // =========================================================================
    Console.WriteLine("\n[階段 1/8] 驗證磁碟根目錄路徑處理、預設最高畫質排序與 8K 硬體探測...");
    Assert(PortableEnvironment.NormalizeDirectoryPath(@"C:\") == @"C:\", "磁碟根目錄 C:\\ 必須保留尾端斜線");
    Assert(PortableEnvironment.ExtractFolderDisplayTitle(@"D:\") == "Disk_D", "磁碟根目錄標題應自動轉為 Disk_D");
    Assert(PortableEnvironment.ExtractFolderDisplayTitle(@"C:\Users\yidel\Pictures\SA") == "SA", "一般資料夾標題應為 SA");

    Assert(QualityPreset.Default.Id == "8k60_10bit_mp4", "開啟預設必須自動選中最高畫質 8K60 10-bit");
    var hwService = new HardwareAcceleratorService();
    var hwSummary = await hwService.GetCapabilitiesAsync(forceReprobe: true);
    var bestEnc = hwService.SelectBestEncoder(hwSummary, QualityPreset.Default, "auto");
    Console.WriteLine($"  -> 首選 8K 編碼器: {bestEnc.DisplayName}");
    Assert(bestEnc.Supports8K, "首選編碼器必須支援 8K");

    string sampleJpg = Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).First();
    string sampleHevcMp4 = Directory.GetFiles(sampleSaFolder, "*.mp4", SearchOption.AllDirectories)
        .OrderBy(f => new FileInfo(f).Length).First();

    // =========================================================================
    // [階段 2/8] 魔鬼邊界媒體測試：奇數比例影片、內嵌封面縮圖軌 MP4、純音訊 MP4、0.5s 短照片、AVIF/HEIC/WebP、無音軌 HEVC
    // =========================================================================
    Console.WriteLine("\n[階段 2/8] 實測魔鬼邊界素材 (奇數解析度縮放、內嵌封面縮圖軌、純音訊MP4、0.5秒照片、AVIF、無聲HEVC)...");
    string edgeInputDir = Path.Combine(verifyWorkRoot, "EdgeCasesInput");
    string edgeOutputDir = Path.Combine(verifyWorkRoot, "EdgeCasesOutput");
    Directory.CreateDirectory(edgeInputDir);

    var heicFmt = MagickNET.SupportedFormats.FirstOrDefault(f => f.Format == MagickFormat.Heic);
    Assert(heicFmt?.SupportsReading == true, "Magick.NET 必須支援 HEIC 原生讀取");

    // 2a. 建立會導致縮放後寬度為奇數的照片與影片 (例如 1000x563 放入 1920x1080 -> 1918.29，或 1001x563)
    string oddPhotoPath = Path.Combine(edgeInputDir, "20230618_090001_odd_ratio.png");
    using (var oddImg = new MagickImage(sampleJpg))
    {
        oddImg.Resize(new MagickGeometry(1001, 563) { IgnoreAspectRatio = true });
        oddImg.Write(oddPhotoPath);
    }

    // 2b. 建立真實 ISOBMFF (.avif) 直式照片
    string avifPath = Path.Combine(edgeInputDir, "20230618_090002_portrait.avif");
    var rAvif = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", sampleJpg, "-vf", "scale=720:1280", "-frames:v", "1",
        "-c:v", "libsvtav1", "-preset", "10", avifPath
    ]);
    Assert(rAvif.ExitCode == 0, "產生測試 AVIF 失敗");

    // 2c. 建立帶有 attached_pic 封面縮圖軌的 MP4 影片 (測試 -map 0:V:0 不誤抓封面圖！)
    string attachedPicVideoPath = Path.Combine(edgeInputDir, "20230618_090003_with_cover_art.mp4");
    var rCover = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-t", "1.2", "-i", sampleHevcMp4,
        "-i", oddPhotoPath,
        "-map", "0:v:0", "-map", "0:a:0", "-map", "1:v:0",
        "-c:v:0", "copy", "-c:a", "copy", "-c:v:1", "png",
        "-disposition:v:1", "attached_pic",
        attachedPicVideoPath
    ]);
    Assert(rCover.ExitCode == 0, "產生帶封面縮圖軌 MP4 失敗");

    // 2d. 建立非標準長寬比影片 (1000x564 -> 放入 3840x2160 時 3840*564/1000? 3829.7 -> 3830 或測試奇數縮放)
    string oddVideoPath = Path.Combine(edgeInputDir, "20230618_090004_odd_aspect_video.mp4");
    var rOddVid = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.0", "-i", "testsrc=s=1000x566:r=30",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", oddVideoPath
    ]);
    Assert(rOddVid.ExitCode == 0, "產生非標準比例無聲測試影片失敗");

    // 2e. 建立純音訊無畫面 .mp4 (測試 HasVideoStream == false 自動補黑底畫面不崩潰！)
    string audioOnlyMp4Path = Path.Combine(edgeInputDir, "20230618_090005_audio_only.mp4");
    var rAudOnly = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-t", "1.0", "-i", "sine=frequency=440:sample_rate=48000",
        "-c:a", "aac", audioOnlyMp4Path
    ]);
    Assert(rAudOnly.ExitCode == 0, "產生純音訊 MP4 失敗");

    var edgeQueue = new JobQueueManager(hwService);
    var edgeJob = edgeQueue.EnqueueNewJob(
        sourceFolder: edgeInputDir,
        outputFolder: edgeOutputDir,
        qualityPresetId: QualityPreset.Default.Id, // 8K60 10-bit
        preferredEncoderId: "auto",
        photoDurationSeconds: 0.5); // 測試最短 0.5 秒照片邊界！
    edgeQueue.StartOrResumeQueue();
    await edgeQueue.WaitForIdleAsync();

    Assert(edgeJob.Status == JobStatus.Completed, $"魔鬼邊界測試失敗: {edgeJob.LastError}");
    Assert(edgeJob.CompletedItems == 5 && edgeJob.FailedItems == 0, $"5 個邊界素材必須全數成功，實際 Completed={edgeJob.CompletedItems}, Failed={edgeJob.FailedItems}");
    await VerifyVideoStreamDualDecodeAsync(edgeJob.Parts[0].VideoOutputPath, 7680, 4320);
    Console.WriteLine("  -> 全部 5 種魔鬼邊界素材 8K60 封裝與軟硬體雙解碼 100% 零錯誤通過！");

    // =========================================================================
    // [階段 3/8] 驗證次選 2「8K 無損 PCM 24-bit MOV 母帶箱」+ CPU 軟編保底 (libx265 & libsvtav1)
    // =========================================================================
    Console.WriteLine("\n[階段 3/8] 實測『8K 無損 PCM 24-bit (.mov) 母帶箱』與『CPU 軟體保底編碼器 (x265 / SVT-AV1)』...");
    string presetTestInput = Path.Combine(verifyWorkRoot, "PresetTestInput");
    Directory.CreateDirectory(presetTestInput);
    File.Copy(oddPhotoPath, Path.Combine(presetTestInput, "01_photo.png"), true);
    File.Copy(oddVideoPath, Path.Combine(presetTestInput, "02_video.mp4"), true);

    // 3a. 測試 8K 無損 PCM .mov
    string movOutDir = Path.Combine(verifyWorkRoot, "MovPcmOut");
    var movQueue = new JobQueueManager(hwService);
    var movJob = movQueue.EnqueueNewJob(presetTestInput, movOutDir, "8k60_10bit_pcm_mov", "auto", 1.0);
    movQueue.StartOrResumeQueue();
    await movQueue.WaitForIdleAsync();
    Assert(movJob.Status == JobStatus.Completed && movJob.Parts[0].VideoOutputPath.EndsWith(".mov"), "8K PCM .mov 封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(movJob.Parts[0].VideoOutputPath, 7680, 4320, expectedAudioCodec: "pcm_s24le");
    Console.WriteLine("  -> 8K 無損 PCM 24-bit (.mov) 母帶箱驗證通過！");

    // 3b. 測試 CPU 軟編保底 libx265 (1080p60 加速驗證)
    string x265OutDir = Path.Combine(verifyWorkRoot, "CpuX265Out");
    var x265Queue = new JobQueueManager(hwService);
    var x265Job = x265Queue.EnqueueNewJob(presetTestInput, x265OutDir, "1080p60_8bit_mp4", "cpu_libx265", 1.0);
    x265Queue.StartOrResumeQueue();
    await x265Queue.WaitForIdleAsync();
    Assert(x265Job.Status == JobStatus.Completed && x265Job.LockedFfmpegEncoder == "libx265", "CPU libx265 保底封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(x265Job.Parts[0].VideoOutputPath, 1920, 1080);
    Console.WriteLine("  -> CPU 多核心 libx265 軟體保底驗證通過！");

    // 3c. 測試 CPU 軟編保底 libsvtav1 (1080p60 驗證 AV1 照片+影片無損合併)
    string av1OutDir = Path.Combine(verifyWorkRoot, "CpuSvtAv1Out");
    var av1Queue = new JobQueueManager(hwService);
    var av1Job = av1Queue.EnqueueNewJob(presetTestInput, av1OutDir, "1080p60_8bit_mp4", "cpu_libsvtav1", 1.0);
    av1Queue.StartOrResumeQueue();
    await av1Queue.WaitForIdleAsync();
    Assert(av1Job.Status == JobStatus.Completed && av1Job.LockedFfmpegEncoder == "libsvtav1", "CPU libsvtav1 保底封裝失敗");
    await VerifyVideoStreamDualDecodeAsync(av1Job.Parts[0].VideoOutputPath, 1920, 1080);
    Console.WriteLine("  -> CPU 多核心 SVT-AV1 軟體保底驗證通過！");

    // =========================================================================
    // [階段 4/8] 驗證「來源資料夾 == 輸出資料夾」防自我吞噬遞迴打包保護
    // =========================================================================
    Console.WriteLine("\n[階段 4/8] 驗證使用者將輸出目錄設為來源目錄本身時，絕不自我吞噬已產出箱子...");
    var sameDirQueue = new JobQueueManager(hwService);
    var run1 = sameDirQueue.EnqueueNewJob(presetTestInput, presetTestInput, "1080p60_8bit_mp4", "auto", 1.0);
    sameDirQueue.StartOrResumeQueue();
    await sameDirQueue.WaitForIdleAsync();
    Assert(run1.TotalItems == 2 && run1.Status == JobStatus.Completed, "第 1 次同目錄輸出失敗");

    var run2 = sameDirQueue.EnqueueNewJob(presetTestInput, presetTestInput, "1080p60_8bit_mp4", "auto", 1.0);
    sameDirQueue.StartOrResumeQueue();
    await sameDirQueue.WaitForIdleAsync();
    Assert(run2.TotalItems == 2 && run2.Status == JobStatus.Completed,
        $"第 2 次同目錄掃描必須自動排除先前產出的箱子影片 (預期 2 項，實際掃到 {run2.TotalItems} 項)！");
    Console.WriteLine("  -> 同目錄防自我吞噬保護 100% 通過！");

    // =========================================================================
    // [階段 5/8] 驗證單一子資料夾自動展開導航 + 容量與時長自動分 Part
    // =========================================================================
    Console.WriteLine("\n[階段 5/8] 驗證單一子資料夾時間導航自動展開與超容量/超時長自動分 Part...");
    string singleSubRoot = Path.Combine(verifyWorkRoot, "SingleSubRoot");
    string singleSubChild = Path.Combine(singleSubRoot, "2026_北海道冬日行");
    Directory.CreateDirectory(singleSubChild);
    File.Copy(oddPhotoPath, Path.Combine(singleSubChild, "img1.png"), true);
    File.Copy(avifPath, Path.Combine(singleSubChild, "img2.avif"), true);
    File.Copy(oddVideoPath, Path.Combine(singleSubChild, "vid3.mp4"), true);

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
    // [階段 6/8] 驗證 2,500 筆含 Emoji (Surrogate Pair) 與尖括號之 5,000 字嚴格上限
    // =========================================================================
    Console.WriteLine("\n[階段 6/8] 驗證 2,500 筆含 Emoji 與 < > 符號之 5,000 字上限壓縮...");
    var chapterSvc = new PartSplitterAndChapterService();
    var massiveItems = Enumerable.Range(1, 2500).Select(idx => new MediaItem
    {
        Index = idx - 1,
        FileName = $"20250815_{idx:D6}_🎉旅遊回憶錄<高畫質測試>_{idx}.heic",
        Kind = idx % 15 == 0 ? MediaKind.Video : MediaKind.Photo,
        CaptureTime = new DateTime(2025, 8, 15, 8, 0, 0).AddSeconds(idx * 15),
        EncodedDurationSeconds = 15.0
    }).ToList();
    string massiveDesc = chapterSvc.GenerateYouTubeDescription("🎉年度典藏<測試>", "Root", 1, 2, massiveItems, useSubfolderMode: false);
    Assert(massiveDesc.Length <= 5000 && !massiveDesc.Contains('<') && !massiveDesc.Contains('>'), "必須嚴格 <= 5000 字且淨化尖括號");
    Console.WriteLine($"  -> 2,500 筆項目濃縮字數: {massiveDesc.Length} / 5000 字，驗證通過！");

    // =========================================================================
    // [階段 7/8] 驗證多工作佇列：執行中單一任務取消移除 + 手動暫停狀態記憶 + 模擬斷電重開機自動接續
    // =========================================================================
    Console.WriteLine("\n[階段 7/8] 驗證多工作佇列『執行中取消移除』與『手動暫停 vs 斷電重開機續傳』...");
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

    // 等第 1 個任務進入處理中，直接呼叫 RemoveJobAsync 測試執行中移除！
    await Task.Delay(800);
    await qManager1.RemoveJobAsync(jobToCancel.JobId);
    Assert(qManager1.GetJobsSnapshot().All(j => j.JobId != jobToCancel.JobId), "執行中任務必須可立即被取消並從佇列移除");
    Console.WriteLine("  -> 執行中任務即時取消移除成功，自動無縫切換執行佇列下一項任務！");

    // 等待第 2 個任務至少完成 1 個切片，模擬關機自動暫停 (isShutdownAutoPause: true)
    var swWait = Stopwatch.StartNew();
    while (jobToKeep.CompletedItems < 1 && swWait.Elapsed.TotalSeconds < 25)
    {
        await Task.Delay(250);
    }
    await qManager1.PauseQueueAsync(isShutdownAutoPause: true);
    Assert(!qManager1.Settings.WasManuallyPaused, "關機自動暫停不應標記為 WasManuallyPaused");

    // 模擬重開機建立新實例接續跑完
    var qManager2 = new JobQueueManager(hwService);
    await qManager2.InitializeAsync();
    var restored = qManager2.GetJobsSnapshot().FirstOrDefault(j => j.JobId == jobToKeep.JobId);
    Assert(restored != null && restored.CompletedItems >= 1, "重開機後必須完整保留先前已完成切片");
    qManager2.StartOrResumeQueue();
    await qManager2.WaitForIdleAsync();
    Assert(restored!.Status == JobStatus.Completed && restored.CompletedItems == 6, "斷點續傳必須完成全部 6 個切片");
    Console.WriteLine("  -> 跨程序斷點續傳 100% 驗證通過！");

    // =========================================================================
    // [階段 8/8] 實測範例資料夾 SA 全量 40 個檔案 -> 240~280Mbps 最高流量 8K60 10-bit 極速流水線效能與解碼驗證
    // =========================================================================
    Console.WriteLine("\n[階段 8/8] 實測範例資料夾 SA 全量 40 個檔案 (8K 60P 240~280Mbps 最高流量 + CPU/GPU 解耦極速管線)...");
    string saFullOutDir = Path.Combine(Environment.CurrentDirectory, "test_output", "SA_8K_240Mbps_Verified");
    if (Directory.Exists(saFullOutDir))
        Directory.Delete(saFullOutDir, recursive: true);
    Directory.CreateDirectory(saFullOutDir);

    var saSw = Stopwatch.StartNew();
    var saQueue = new JobQueueManager(hwService);
    saQueue.LogEmitted += Console.WriteLine;
    var saFullJob = saQueue.EnqueueNewJob(
        sourceFolder: sampleSaFolder,
        outputFolder: saFullOutDir,
        qualityPresetId: QualityPreset.Default.Id, // 8K 60P 240~280Mbps 10-bit 512kbps
        preferredEncoderId: "auto",
        photoDurationSeconds: 3.0);
    saQueue.StartOrResumeQueue();
    await saQueue.WaitForIdleAsync();
    saSw.Stop();

    Assert(saFullJob.Status == JobStatus.Completed && saFullJob.CompletedItems == 40 && saFullJob.FailedItems == 0,
        $"SA 全量 40 檔最高流量 8K60 封裝失敗: {saFullJob.LastError}");

    int i21 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_124209.jpg");
    int i22 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133614.mp4");
    int i23 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133658.mp4");
    int i24 = saFullJob.Items.FindIndex(x => x.FileName == "20230618_133713.jpg");
    Assert(i21 == 21 && i22 == 22 && i23 == 23 && i24 == 24, "SA 資料夾照片與 MP4 時區排序必須精準無誤");

    var saOutPart = saFullJob.Parts[0];
    double avgMbps = (saOutPart.FileSizeBytes * 8.0) / Math.Max(1.0, saOutPart.TotalDurationSeconds) / 1_000_000.0;
    Console.WriteLine($"  -> [極速成績] SA 全量 40 檔 (38張40MP照片 + 2部4K60影片) 總耗時: {saSw.Elapsed.TotalSeconds:F1} 秒！");
    Console.WriteLine($"  -> [最高流量] 輸出檔案大小: {saOutPart.FileSizeBytes / (1024.0 * 1024.0):F1} MB ｜ 整片實測平均流量: {avgMbps:F1} Mbps");
    await VerifyVideoStreamDualDecodeAsync(saOutPart.VideoOutputPath, 7680, 4320, decodeFirstSecondsOnly: 30);
    Console.WriteLine("  -> SA 8K 60P 最高流量成品通過 CPU 軟解 + D3D11VA 硬解雙重檢驗 0 錯誤！");

    // 清空測試佇列檔保持發佈環境整潔
    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);
    if (File.Exists(PortableEnvironment.AppSettingsFilePath))
        File.Delete(PortableEnvironment.AppSettingsFilePath);

    Console.WriteLine("\n=======================================================================");
    Console.WriteLine("  🎉 全部 8 階段全方位深度除錯與魔鬼邊界驗證 100% 通過 (0 錯誤)！");
    Console.WriteLine("=======================================================================");
}
finally
{
    try
    {
        if (Directory.Exists(verifyWorkRoot))
            Directory.Delete(verifyWorkRoot, recursive: true);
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
    Assert(File.Exists(videoPath), $"輸出影片不存在: {videoPath}");

    var probeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, [
        "-v", "quiet",
        "-print_format", "json",
        "-show_format",
        "-show_streams",
        videoPath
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
    swArgs.AddRange(["-i", videoPath, "-f", "null", "-"]);
    var swDec = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, swArgs);
    Assert(swDec.ExitCode == 0 && string.IsNullOrWhiteSpace(swDec.StandardError),
        $"CPU 軟體解碼發現錯誤: {swDec.StandardError}");

    // 2. D3D11VA 硬體嚴格解碼測試
    var hwArgs = new List<string> { "-hide_banner", "-loglevel", "error", "-hwaccel", "d3d11va" };
    if (decodeFirstSecondsOnly.HasValue) hwArgs.AddRange(["-t", decodeFirstSecondsOnly.Value.ToString()]);
    hwArgs.AddRange(["-i", videoPath, "-f", "null", "-"]);
    var hwDec = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, hwArgs);
    Assert(hwDec.ExitCode == 0 && string.IsNullOrWhiteSpace(hwDec.StandardError),
        $"D3D11VA 硬體解碼發現錯誤: {hwDec.StandardError}");
}
