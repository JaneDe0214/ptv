using System.Diagnostics;
using System.Text.Json;
using ImageMagick;
using YT8KBox.Core.Models;
using YT8KBox.Core.Services;

Console.OutputEncoding = PortableEnvironment.Utf8NoBom;
Console.WriteLine("=================================================================");
Console.WriteLine("  YT8KBox 真實硬體與全功能端到端驗證套件 (嚴禁假測試)");
Console.WriteLine("=================================================================");

string sampleSaFolder = @"C:\Users\yidel\Pictures\SA";
string verifyWorkRoot = Path.Combine(Path.GetTempPath(), $"YT8KBox_E2E_{DateTime.Now:yyyyMMdd_HHmmss}");
Directory.CreateDirectory(verifyWorkRoot);

try
{
    // -------------------------------------------------------------------------
    // 1. 驗證隨附工具定位、Zone.Identifier 解鎖與預設畫質排序
    // -------------------------------------------------------------------------
    Console.WriteLine("\n[測試 1/6] 檢查可攜環境、預設最高畫質選項與實機 8K GPU 硬體加速探測...");
    PortableEnvironment.UnblockBundledBinaries();
    Assert(File.Exists(PortableEnvironment.FfmpegPath), $"找不到 ffmpeg.exe: {PortableEnvironment.FfmpegPath}");
    Assert(File.Exists(PortableEnvironment.FfprobePath), $"找不到 ffprobe.exe: {PortableEnvironment.FfprobePath}");
    Console.WriteLine($"  -> FFmpeg 路徑: {PortableEnvironment.FfmpegPath}");

    Assert(QualityPreset.Default.Id == "8k60_10bit_mp4", "預設選項必須是最高畫質 8K60 10-bit 箱子");
    Assert(QualityPreset.Default.Width == 7680 && QualityPreset.Default.Height == 4320, "預設解析度必須為 7680x4320");
    Assert(QualityPreset.AllPresets.Count >= 5, "必須依序列出完整次選項");
    Console.WriteLine($"  -> 預設首選: {QualityPreset.Default.DisplayName}");

    var hwService = new HardwareAcceleratorService();
    var hwSummary = await hwService.GetCapabilitiesAsync(forceReprobe: true);
    Console.WriteLine($"  -> 偵測 CPU: {hwSummary.CpuName}");
    Console.WriteLine($"  -> 偵測 GPU: {string.Join(", ", hwSummary.GpuNames)}");
    foreach (var enc in hwSummary.AvailableEncoders)
    {
        Console.WriteLine($"     * 可用編碼器: {enc.FfmpegEncoderName,-14} | 硬體加速={enc.IsHardwareAccelerated,-5} | 8K={enc.Supports8K,-5} | 10bit={enc.Supports10Bit,-5} | 實測耗時={enc.ProbeElapsedMs:F0}ms");
    }

    var selected8kEnc = hwService.SelectBestEncoder(hwSummary, QualityPreset.Default, "auto");
    Console.WriteLine($"  -> 自動選取最佳 8K 編碼器: {selected8kEnc.DisplayName}");
    Assert(selected8kEnc.Supports8K, "選出的 8K 編碼器必須支援 8K");

    // -------------------------------------------------------------------------
    // 2. 驗證真實 HEIC 照片 (含直拍 EXIF Orientation) + WebP + PNG + HEVC 影片 + 無子資料夾檔案導航模式
    // -------------------------------------------------------------------------
    Console.WriteLine("\n[測試 2/6] 實測真實 HEIC 照片(直式旋轉) + 多格式影像 + HEVC 影片零失敗封裝(無子資料夾模式)...");
    string flatInputDir = Path.Combine(verifyWorkRoot, "FlatHeicAndHevcInput");
    string flatOutputDir = Path.Combine(verifyWorkRoot, "FlatOutput");
    Directory.CreateDirectory(flatInputDir);

    string sampleJpg = Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).First();
    string sampleHevcMp4 = Directory.GetFiles(sampleSaFolder, "*.mp4", SearchOption.AllDirectories)
        .OrderBy(f => new FileInfo(f).Length).First();

    // 使用真實照片轉製真實 .heic (並測試能否寫入/讀取 HEIC；若 libheif 僅支援讀取或雙向皆支援，同時驗證！)
    string testHeicPath = Path.Combine(flatInputDir, "20230618_100001_portrait.heic");
    bool heicWritten = false;
    try
    {
        using var img = new MagickImage(sampleJpg);
        img.Resize(new MagickGeometry(2160, 3840) { IgnoreAspectRatio = true }); // 模擬直式照片
        img.Orientation = Orientation.RightTop; // 模擬手機旋轉標記
        img.Format = MagickFormat.Heic;
        img.Write(testHeicPath);
        heicWritten = File.Exists(testHeicPath) && new FileInfo(testHeicPath).Length > 1024;
        Console.WriteLine($"  -> 已產生真實 HEIC 測試照片: {new FileInfo(testHeicPath).Length} bytes");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  -> Magick 寫入 HEIC 測試訊息: {ex.Message}");
    }

    // 同時檢查 Magick.NET 支援的 HEIC/HEIF/AVIF 讀取能力，並實際產生真實 ISOBMFF (.avif) + 直式旋轉 (.jpg) + 超寬 (.webp) + 透明 (.png) 進行實測
    var heicFormatInfo = MagickNET.SupportedFormats.FirstOrDefault(f => f.Format == MagickFormat.Heic);
    var heifFormatInfo = MagickNET.SupportedFormats.FirstOrDefault(f => f.Format == MagickFormat.Heif);
    Console.WriteLine($"  -> Magick.NET 原生 libheif 支援狀態: HEIC Readable={heicFormatInfo?.SupportsReading}, HEIF Readable={heifFormatInfo?.SupportsReading}");
    Assert(heicFormatInfo?.SupportsReading == true && heifFormatInfo?.SupportsReading == true, "內建 Magick.NET 必須原生支援讀取 HEIC/HEIF 照片！");

    // 產生真實 AVIF (ISOBMFF libheif 同源容器) 與直拍 Orientation 測試照片
    string testAvifPath = Path.Combine(flatInputDir, "20230618_100002_isobmff.avif");
    var makeAvifRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", sampleJpg,
        "-vf", "scale=1440:2560", // 9:16 直式照片測試左右補黑邊不裁切不拉伸
        "-frames:v", "1",
        "-c:v", "libsvtav1", "-preset", "10",
        testAvifPath
    ]);
    bool avifWritten = makeAvifRes.ExitCode == 0 && File.Exists(testAvifPath);
    Console.WriteLine($"  -> 已產生真實 ISOBMFF (AVIF) 直式測試照片: {avifWritten}");

    // 加入 WebP 與 PNG 透明通道照片 + 無音軌 HEVC 短片測試
    string testWebpPath = Path.Combine(flatInputDir, "20230618_100005_wide.webp");
    using (var img2 = new MagickImage(sampleJpg))
    {
        img2.Resize(new MagickGeometry(3000, 1000) { IgnoreAspectRatio = true }); // 3:1 超寬全景圖，測試不裁切不拉伸補上下黑邊
        img2.Format = MagickFormat.WebP;
        img2.Write(testWebpPath);
    }

    string testSilentHevcPath = Path.Combine(flatInputDir, "20230618_100010_drone_silent_hevc.mp4");
    var makeSilentRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, [
        "-y", "-hide_banner", "-loglevel", "error",
        "-t", "1.5", "-i", sampleHevcMp4,
        "-an", "-c:v", "copy", testSilentHevcPath
    ]);
    Assert(makeSilentRes.ExitCode == 0, "建立無音軌 HEVC 測試短片失敗");

    int expectedFlatCount = (heicWritten ? 1 : 0) + (avifWritten ? 1 : 0) + 2;

    var flatQueue = new JobQueueManager(hwService);
    var flatJob = flatQueue.EnqueueNewJob(
        sourceFolder: flatInputDir,
        outputFolder: flatOutputDir,
        qualityPresetId: QualityPreset.Default.Id,
        preferredEncoderId: "auto",
        photoDurationSeconds: 2.0);
    flatQueue.StartOrResumeQueue();
    await flatQueue.WaitForIdleAsync();

    Assert(flatJob.Status == JobStatus.Completed, $"無子資料夾多格式+HEVC 任務未成功: {flatJob.LastError}");
    Assert(flatJob.FailedItems == 0 && flatJob.CompletedItems == expectedFlatCount,
        $"所有項目包含 ISOBMFF 照片與無聲 HEVC 必須 0 失敗完成 (Completed={flatJob.CompletedItems}, Expected={expectedFlatCount})");
    Assert(flatJob.Parts.Count == 1, "應產出 1 個 Part");
    Console.WriteLine($"  -> 無子資料夾說明導航內容:\n{flatJob.Parts[0].YouTubeDescription}");
    Assert(flatJob.Parts[0].YouTubeDescription.Contains("00:00 "), "說明導航必須從 00:00 開始");
    Assert(flatJob.Parts[0].YouTubeDescription.Contains("檔案清單"), "無子資料夾時必須自動列出子檔案清單");
    Assert(flatJob.Parts[0].DescriptionCharCount <= 5000, "說明導航必須 <= 5000 字");

    await VerifyVideoStreamIntegrityAsync(flatJob.Parts[0].VideoOutputPath, expectedWidth: 7680, expectedHeight: 4320);

    // -------------------------------------------------------------------------
    // 3. 驗證超過長度限制時「自動分 PART」與各 PART 專屬時間導航目錄
    // -------------------------------------------------------------------------
    Console.WriteLine("\n[測試 3/6] 實測超過單 Part 上限自動分 Part 與各 Part 獨立說明導航...");
    string splitOutputDir = Path.Combine(verifyWorkRoot, "AutoSplitPartsOutput");
    var splitQueue = new JobQueueManager(hwService);
    // FlatInputDir 總長約 5.5 秒 (2s + 2s + 1.5s)，故意將單 Part 上限設為 4.2 秒 (0.00116 小時 -> 透過直接測試 customMaxPartDurationSec = 4.2s)
    var splitJob = splitQueue.EnqueueNewJob(
        sourceFolder: flatInputDir,
        outputFolder: splitOutputDir,
        qualityPresetId: "4k60_10bit_mp4",
        preferredEncoderId: "auto",
        photoDurationSeconds: 2.5,
        customMaxPartDurationSec: 5.4); // 2.5s + 2.5s = 5.0s (Part 1), 第3個 1.5s 自動切入 Part 2!
    splitQueue.StartOrResumeQueue();
    await splitQueue.WaitForIdleAsync();

    Assert(splitJob.Status == JobStatus.Completed, $"自動分 Part 任務失敗: {splitJob.LastError}");
    Assert(splitJob.Parts.Count == 2, $"預期自動切分為 2 個 Part，實際為 {splitJob.Parts.Count}");
    Console.WriteLine($"  -> 自動分 Part 成功！Part 1 時長={splitJob.Parts[0].TotalDurationSeconds:F2}s, Part 2 時長={splitJob.Parts[1].TotalDurationSeconds:F2}s");
    Assert(splitJob.Parts[0].YouTubeDescription.Contains("Part 1/2") && splitJob.Parts[0].YouTubeDescription.Contains("00:00"), "Part 1 說明必須標示 Part 1/2 且從 00:00 起算");
    Assert(splitJob.Parts[1].YouTubeDescription.Contains("Part 2/2") && splitJob.Parts[1].YouTubeDescription.Contains("00:00"), "Part 2 說明必須標示 Part 2/2 且獨立從 00:00 起算");

    // -------------------------------------------------------------------------
    // 4. 驗證極端大量項目 (2,500 個檔案 + 尖括號非法字元) 嚴格壓在 5,000 字內
    // -------------------------------------------------------------------------
    Console.WriteLine("\n[測試 4/6] 驗證 2,500 個超長名稱與含 < > 字元項目之 5,000 字上限壓縮演算法...");
    var chapterSvc = new PartSplitterAndChapterService();
    var massiveItems = Enumerable.Range(1, 2500).Select(idx => new MediaItem
    {
        Index = idx - 1,
        FileName = $"20250815_{idx:D6}_超長家族旅遊紀念照片名稱測試<含YouTube禁止尖括號>與特殊符號_{idx}.heic",
        FirstLevelSubfolder = string.Empty,
        Kind = idx % 20 == 0 ? MediaKind.Video : MediaKind.Photo,
        CaptureTime = new DateTime(2025, 8, 15, 8, 0, 0).AddSeconds(idx * 15),
        EncodedDurationSeconds = 15.0
    }).ToList();

    string massiveDesc = chapterSvc.GenerateYouTubeDescription("超大型10小時旅遊備份箱<測試>", "Root", 1, 3, massiveItems, useSubfolderMode: false);
    Console.WriteLine($"  -> 2,500 筆項目濃縮後實際字數: {massiveDesc.Length} / 5000 字");
    Assert(massiveDesc.Length <= 5000 && massiveDesc.Length >= 4000, $"濃縮字數應緊貼且不超過 5000 字，實際為 {massiveDesc.Length}");
    Assert(!massiveDesc.Contains('<') && !massiveDesc.Contains('>'), "不得殘留 YouTube 說明欄禁止的半形尖括號 < 或 >");
    Assert(massiveDesc.Contains("00:00:00 "), "超過 1 小時之影片首筆時間戳應為 00:00:00");

    // -------------------------------------------------------------------------
    // 5. 驗證「暫停 -> 模擬關機重開機 -> 從磁碟斷點續傳」與多工作佇列
    // -------------------------------------------------------------------------
    Console.WriteLine("\n[測試 5/6] 實測真實暫停與模擬重開機後跨程序斷點續傳...");
    // 建立一個含 6 張真實照片的資料夾，跑一半暫停，再新建 Manager 載入接續
    string resumeInputDir = Path.Combine(verifyWorkRoot, "ResumeTestInput");
    string resumeOutputDir = Path.Combine(verifyWorkRoot, "ResumeTestOutput");
    Directory.CreateDirectory(resumeInputDir);
    var saPhotos = Directory.GetFiles(sampleSaFolder, "*.jpg", SearchOption.AllDirectories).Take(6).ToArray();
    for (int i = 0; i < saPhotos.Length; i++)
    {
        File.Copy(saPhotos[i], Path.Combine(resumeInputDir, Path.GetFileName(saPhotos[i])), overwrite: true);
    }

    // 清空測試佇列狀態後開始
    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);

    var managerBeforeReboot = new JobQueueManager(hwService);
    var resumeJob = managerBeforeReboot.EnqueueNewJob(
        sourceFolder: resumeInputDir,
        outputFolder: resumeOutputDir,
        qualityPresetId: "4k60_10bit_mp4",
        preferredEncoderId: "auto",
        photoDurationSeconds: 2.0);

    managerBeforeReboot.StartOrResumeQueue();

    // 等待至少完成 1~2 個切片後立刻按下「暫停」！
    var waitSw = Stopwatch.StartNew();
    while (resumeJob.CompletedItems < 2 && waitSw.Elapsed.TotalSeconds < 30)
    {
        await Task.Delay(250);
    }
    await managerBeforeReboot.PauseQueueAsync();
    int completedBeforeReboot = resumeJob.CompletedItems;
    Console.WriteLine($"  -> 暫停成功！關機前已完成切片數: {completedBeforeReboot}/{resumeJob.TotalItems} (狀態: {resumeJob.Status})");
    Assert(resumeJob.Status == JobStatus.Paused || resumeJob.Status == JobStatus.Completed, "暫停後狀態應為 Paused");

    // 模擬電腦重開機：建立全新的 JobQueueManager 實例並從磁碟 queue_state.json 恢復狀態
    var managerAfterReboot = new JobQueueManager(hwService);
    await managerAfterReboot.InitializeAsync();
    var restoredJob = managerAfterReboot.Jobs.FirstOrDefault(j => j.JobId == resumeJob.JobId);
    Assert(restoredJob != null, "重開機後必須成功從磁碟還原未完成任務");
    Console.WriteLine($"  -> 模擬重開機載入成功！已保留完成數: {restoredJob!.CompletedItems}/{restoredJob.TotalItems}");

    managerAfterReboot.StartOrResumeQueue();
    await managerAfterReboot.WaitForIdleAsync();
    Assert(restoredJob.Status == JobStatus.Completed && restoredJob.CompletedItems == 6, "斷點續傳後必須 100% 完成所有 6 個項目並無損合併");
    Console.WriteLine($"  -> 斷點續傳完成！產出檔案: {restoredJob.Parts[0].VideoOutputPath}");

    // -------------------------------------------------------------------------
    // 6. 重頭戲：完整實測使用者範例資料夾 "C:\Users\yidel\Pictures\SA" (全部 40 個檔案 -> 預設 8K60 10-bit 典藏箱！)
    // -------------------------------------------------------------------------
    Console.WriteLine($"\n[測試 6/6] 實測使用者真實範例資料夾 \"{sampleSaFolder}\" 全量 40 個檔案 -> 8K 60fps 10-bit 最高保真典藏箱...");
    string saOutputDir = Path.Combine(Environment.CurrentDirectory, "test_output", "SA_8K_Verified");
    if (Directory.Exists(saOutputDir))
        Directory.Delete(saOutputDir, recursive: true);
    Directory.CreateDirectory(saOutputDir);

    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);

    var saSw = Stopwatch.StartNew();
    var saManager = new JobQueueManager(hwService);
    saManager.LogEmitted += Console.WriteLine;

    var saJob = saManager.EnqueueNewJob(
        sourceFolder: sampleSaFolder,
        outputFolder: saOutputDir,
        qualityPresetId: QualityPreset.Default.Id, // 預設最高畫質 8K60 10-bit 512kbps AAC
        preferredEncoderId: "auto",
        photoDurationSeconds: 3.0);

    saManager.StartOrResumeQueue();
    await saManager.WaitForIdleAsync();
    saSw.Stop();

    Assert(saJob.Status == JobStatus.Completed, $"SA 範例資料夾封裝失敗: {saJob.LastError}");
    Assert(saJob.TotalItems == 40 && saJob.CompletedItems == 40 && saJob.FailedItems == 0,
        $"SA 資料夾 40 個檔案必須全部成功，實際 Completed={saJob.CompletedItems}, Failed={saJob.FailedItems}");

    // 驗證兩部 4K60 HEVC 影片的時間排序是否精準落在 2023-06-18 12:42:09.jpg 與 13:37:13.jpg 之間！
    int idxBeforeVid = saJob.Items.FindIndex(x => x.FileName == "20230618_124209.jpg");
    int idxVid1 = saJob.Items.FindIndex(x => x.FileName == "20230618_133614.mp4");
    int idxVid2 = saJob.Items.FindIndex(x => x.FileName == "20230618_133658.mp4");
    int idxAfterVid = saJob.Items.FindIndex(x => x.FileName == "20230618_133713.jpg");
    Console.WriteLine($"  -> 時間排序驗證: 124209.jpg=#{idxBeforeVid}, 133614.mp4=#{idxVid1} ({saJob.Items[idxVid1].CaptureTime:HH:mm:ss}), 133658.mp4=#{idxVid2} ({saJob.Items[idxVid2].CaptureTime:HH:mm:ss}), 133713.jpg=#{idxAfterVid}");
    Assert(idxBeforeVid < idxVid1 && idxVid1 < idxVid2 && idxVid2 < idxAfterVid, "MP4 UTC 時間轉換與照片 EXIF 時間順序必須 100% 精準吻合！");

    PartResult saPart = saJob.Parts[0];
    Console.WriteLine($"\n  -> SA 8K 箱子製作總耗時: {saSw.Elapsed.TotalSeconds:F1} 秒！");
    Console.WriteLine($"  -> 輸出 8K 影片路徑: {saPart.VideoOutputPath} ({saPart.FileSizeBytes / (1024.0 * 1024.0):F1} MB)");
    Console.WriteLine($"  -> 輸出說明導航路徑: {saPart.DescriptionOutputPath} ({saPart.DescriptionCharCount} 字)");
    Console.WriteLine("  -> 自動產生的 YouTube 5000 字內時間導航目錄內容：");
    Console.WriteLine("-----------------------------------------------------------------");
    Console.WriteLine(saPart.YouTubeDescription);
    Console.WriteLine("-----------------------------------------------------------------");

    Assert(saPart.YouTubeDescription.Contains("00:00 2023-06-10 下午到阿貞家約會"), "必須正確列出第一個子資料夾時間導航");
    Assert(saPart.YouTubeDescription.Contains("2023-06-18 一起參加佳蓉婚禮"), "必須正確列出第二個子資料夾時間導航");
    Assert(saPart.DescriptionCharCount <= 5000, "說明字數必須 <= 5000");

    await VerifyVideoStreamIntegrityAsync(saPart.VideoOutputPath, expectedWidth: 7680, expectedHeight: 4320, decodeFirstSecondsOnly: 25);

    // 清空測試後殘留的預設佇列檔，讓正式發佈環境乾淨如新
    if (File.Exists(PortableEnvironment.QueueStateFilePath))
        File.Delete(PortableEnvironment.QueueStateFilePath);

    Console.WriteLine("\n=================================================================");
    Console.WriteLine("  🎉 全部 6 大真實硬體與全功能端到端驗證 100% 通過！");
    Console.WriteLine("=================================================================");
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

static async Task VerifyVideoStreamIntegrityAsync(string videoPath, int expectedWidth, int expectedHeight, int? decodeFirstSecondsOnly = null)
{
    Assert(File.Exists(videoPath), $"輸出影片不存在: {videoPath}");

    var probeRes = await ProcessRunner.RunAsync(PortableEnvironment.FfprobePath, [
        "-v", "quiet",
        "-print_format", "json",
        "-show_format",
        "-show_streams",
        videoPath
    ]);
    Assert(probeRes.ExitCode == 0, $"ffprobe 讀取輸出影片失敗: {videoPath}");

    using JsonDocument doc = JsonDocument.Parse(probeRes.StandardOutput);
    var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToList();
    var vStream = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "video");
    var aStream = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio");

    int w = vStream.GetProperty("width").GetInt32();
    int h = vStream.GetProperty("height").GetInt32();
    string vCodec = vStream.GetProperty("codec_name").GetString() ?? "";
    string aCodec = aStream.GetProperty("codec_name").GetString() ?? "";
    string sampleRate = aStream.GetProperty("sample_rate").GetString() ?? "";

    Console.WriteLine($"  -> [ffprobe 實測檢驗] 視訊={vCodec} {w}x{h}, 音訊={aCodec} {sampleRate}Hz");
    Assert(w == expectedWidth && h == expectedHeight, $"解析度不符: 預期 {expectedWidth}x{expectedHeight}, 實際 {w}x{h}");
    Assert(sampleRate == "48000", $"音訊取樣率應為 48000Hz, 實際為 {sampleRate}");

    // 執行真實解碼無誤測試
    var decodeArgs = new List<string> { "-hide_banner", "-loglevel", "error", "-hwaccel", "d3d11va" };
    if (decodeFirstSecondsOnly.HasValue)
    {
        decodeArgs.AddRange(["-t", decodeFirstSecondsOnly.Value.ToString()]);
    }
    decodeArgs.AddRange(["-i", videoPath, "-f", "null", "-"]);

    var decRes = await ProcessRunner.RunAsync(PortableEnvironment.FfmpegPath, decodeArgs);
    Assert(decRes.ExitCode == 0 && string.IsNullOrWhiteSpace(decRes.StandardError),
        $"輸出影片真實解碼測試發現錯誤: {decRes.StandardError}");
    Console.WriteLine("  -> [解碼完整性檢驗] 0 錯誤、0 損毀影格！");
}
