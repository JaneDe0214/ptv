using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed class LowDiskAutoPauseException(string message) : Exception(message);
public sealed class PauseAfterPartCompletedException(string message) : Exception(message);

public readonly record struct VolumeSpaceInfo(
    bool IsValid,
    long AvailableFreeBytes,
    string DriveFormat,
    bool IsFat32,
    string VolumeRoot,
    uint VolumeSerialNumber);

/// <summary>
/// 純淨免安裝可攜環境管理：負責隨附解碼器定位、長路徑 (\\?\) 與特殊檔名安全轉換、磁碟容量與磁碟硬體序號探測，以及免管理員權限可攜資料目錄配置。
/// </summary>
public static class PortableEnvironment
{
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    public static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    public static string AppBaseDirectory => AppContext.BaseDirectory;

    private static readonly Lazy<string> LazyDataDir = new(
        () => ResolveWritableDirectory("data"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> LazyWorkCacheDir = new(
        () => ResolveWritableDirectory("work_cache"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> LazyFfmpegPath = new(
        () => LocateToolExecutable("ffmpeg.exe"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> LazyFfprobePath = new(
        () => LocateToolExecutable("ffprobe.exe"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static string DataDirectory => LazyDataDir.Value;
    public static string WorkCacheDirectory => LazyWorkCacheDir.Value;

    public static string QueueStateFilePath => Path.Combine(DataDirectory, "queue_state.json");
    public static string QueueStateBackupFilePath => Path.Combine(DataDirectory, "queue_state.json.bak");
    public static string AppSettingsFilePath => Path.Combine(DataDirectory, "app_settings.json");
    public static string HardwareCacheFilePath => Path.Combine(DataDirectory, "hardware_probe_cache.json");
    public static string YouTubeAuthFilePath => Path.Combine(DataDirectory, "youtube_auth.dat");
    public static string GeocodeCacheFilePath => Path.Combine(DataDirectory, "geocode_cache.json");

    /// <summary>
    /// 解析高速暫存畫布工作目錄（用於即時刪除之 8K Raw YUV / BMP 暫存幀）：
    /// 當輸出目錄位於外接隨身硬碟或網路磁碟，且本機系統暫存磁碟為固定磁碟並保有 >= 6 GB 可用空間時，
    /// 優先使用本機高速 SSD 暫存以消除外接磁碟 I/O 瓶頸；否則安全回退至 jobSegmentDir。
    /// </summary>
    public static string ResolveFastScratchDirectory(string jobId, string fallbackJobSegmentDir)
    {
        try
        {
            string localTemp = Path.GetTempPath();
            if (!string.IsNullOrWhiteSpace(localTemp))
            {
                string? tempRoot = Path.GetPathRoot(localTemp);
                if (!string.IsNullOrEmpty(tempRoot))
                {
                    var tempDrive = new DriveInfo(tempRoot);
                    if (tempDrive.DriveType == DriveType.Fixed && tempDrive.IsReady)
                    {
                        var tempSpace = GetVolumeSpaceInfo(localTemp);
                        if (tempSpace.IsValid && tempSpace.AvailableFreeBytes >= 6L * 1024L * 1024L * 1024L)
                        {
                            string scratchDir = Path.Combine(localTemp, "YT8KBox_Scratch", jobId);
                            if (TryEnsureWritableDirectory(scratchDir))
                            {
                                return scratchDir;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // 回退至任務切片目錄
        }

        return fallbackJobSegmentDir;
    }

    public static void TryDeleteScratchDirectory(string jobId)
    {
        try
        {
            string scratchDir = Path.Combine(Path.GetTempPath(), "YT8KBox_Scratch", jobId);
            string extScratch = ToExtendedSyntaxPath(scratchDir);
            if (Directory.Exists(extScratch))
            {
                Directory.Delete(extScratch, recursive: true);
            }
        }
        catch
        {
            // Ignore
        }
    }

    public static string FfmpegPath => LazyFfmpegPath.Value;
    public static string FfprobePath => LazyFfprobePath.Value;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    /// <summary>
    /// 查詢系統即時總實體記憶體、可用實體記憶體、總 Commit 上限與可用 Commit 餘裕（Bytes）。
    /// Windows 在分頁檔較小時，可用 Commit 可能遠低於可用實體記憶體，必須兩者同步把關以徹底杜絕 OOM 與 Swap 抖動！
    /// </summary>
    public static (long TotalPhysicalBytes, long AvailablePhysicalBytes, long TotalCommitBytes, long AvailableCommitBytes) GetDetailedSystemMemoryStatusBytes()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                long totalPhys = status.ullTotalPhys > long.MaxValue ? long.MaxValue : (long)status.ullTotalPhys;
                long availPhys = status.ullAvailPhys > long.MaxValue ? long.MaxValue : (long)status.ullAvailPhys;
                long totalCommit = status.ullTotalPageFile > long.MaxValue ? long.MaxValue : (long)status.ullTotalPageFile;
                long availCommit = status.ullAvailPageFile > long.MaxValue ? long.MaxValue : (long)status.ullAvailPageFile;
                return (totalPhys, availPhys, totalCommit, availCommit);
            }
        }
        catch
        {
            // Ignore
        }

        long gcTotal = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long fallbackTotal = gcTotal > 0 ? gcTotal : 0L;
        long fallbackAvail = fallbackTotal / 2;
        return (fallbackTotal, fallbackAvail, fallbackTotal, fallbackAvail);
    }

    /// <summary>
    /// 查詢系統即時總實體記憶體與目前「安全可配置記憶體」（取可用實體記憶體與可用 Commit 餘裕之最小值，防 OOM 與 Swap）。
    /// </summary>
    public static (long TotalPhysicalBytes, long AvailablePhysicalBytes) GetSystemMemoryStatusBytes()
    {
        var (totalPhys, availPhys, _, availCommit) = GetDetailedSystemMemoryStatusBytes();
        long safeAvail = (availPhys > 0 && availCommit > 0)
            ? Math.Min(availPhys, availCommit)
            : Math.Max(availPhys, availCommit);
        return (totalPhys, safeAvail);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        [Out] StringBuilder lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        [Out] StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        [Out] StringBuilder lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    public static bool ValidateBundledTools(out string errorMessage)
    {
        bool hasFfmpeg = File.Exists(FfmpegPath);
        bool hasFfprobe = File.Exists(FfprobePath);
        if (hasFfmpeg && hasFfprobe)
        {
            errorMessage = string.Empty;
            return true;
        }

        string missing = (!hasFfmpeg && !hasFfprobe)
            ? "ffmpeg.exe 與 ffprobe.exe"
            : (!hasFfmpeg ? "ffmpeg.exe" : "ffprobe.exe");

        errorMessage = $"找不到隨附的影音編解碼引擎（缺少 {missing}）。\n請確認「tools」資料夾與 YT8KBox.exe 保持在同一個目錄內，切勿單獨將 YT8KBox.exe 拖出資料夾外執行。";
        return false;
    }

    private static string ResolveWritableDirectory(string subFolderName)
    {
        // 1. 優先使用應用程式旁的目錄（完全綠色可攜，整包放隨身碟帶走時連佇列進度一起帶走）
        string portableCandidate = Path.Combine(AppBaseDirectory, subFolderName);
        if (TryEnsureWritableDirectory(portableCandidate))
        {
            return portableCandidate;
        }

        // 2. 若放在唯讀目錄或受保護路徑，無縫切換至標準使用者 LocalAppData（免管理員權限）
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string fallback = Path.Combine(localAppData, "YT8KBox", subFolderName);
            if (TryEnsureWritableDirectory(fallback))
            {
                return fallback;
            }
        }

        // 3. 極端受限環境下回退至系統暫存目錄
        string tempFallback = Path.Combine(Path.GetTempPath(), "YT8KBox", subFolderName);
        Directory.CreateDirectory(ToExtendedSyntaxPath(tempFallback));
        return tempFallback;
    }

    public static bool TryEnsureWritableDirectory(string dirPath)
    {
        try
        {
            string extDir = ToExtendedSyntaxPath(dirPath);
            Directory.CreateDirectory(extDir);
            string probeFile = Path.Combine(extDir, $".wp_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok", Utf8NoBom);
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 優先在「輸出資料夾所在磁碟機」建立任務切片快取目錄（.yt8kbox_cache），避免將 250GB 8K 切片塞爆 C 槽系統碟；
    /// 若輸出目錄為唯讀或網路異常，自動無縫回退至預設 WorkCacheDirectory。
    /// </summary>
    public static string ResolveJobSegmentCacheDirectory(BoxJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.WorkCacheDirectoryPath))
        {
            // WorkCacheDirectoryPath 內部包含唯一 128-bit JobId，無序號時亦可安全跨磁碟匹配該唯一目錄
            string relocated = TryRelocatePortablePath(
                job.WorkCacheDirectoryPath,
                isDirectory: true,
                expectedVolumeSerial: job.OutputVolumeSerialNumber,
                requireExactUniqueToken: job.JobId);

            if (TryEnsureWritableDirectory(relocated))
            {
                job.WorkCacheDirectoryPath = NormalizeDirectoryPath(relocated);
                return job.WorkCacheDirectoryPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(job.OutputFolderPath))
        {
            try
            {
                string normOut = NormalizeDirectoryPath(job.OutputFolderPath);
                string candidateOnOutputDrive = Path.Combine(normOut, ".yt8kbox_cache", job.JobId, "segments");
                if (TryEnsureWritableDirectory(candidateOnOutputDrive))
                {
                    job.WorkCacheDirectoryPath = candidateOnOutputDrive;
                    return candidateOnOutputDrive;
                }
            }
            catch
            {
                // 回退至預設快取目錄
            }
        }

        string fallback = Path.Combine(WorkCacheDirectory, job.JobId, "segments");
        Directory.CreateDirectory(ToExtendedSyntaxPath(fallback));
        job.WorkCacheDirectoryPath = fallback;
        return fallback;
    }

    /// <summary>
    /// 嘗試讀取指定路徑所在磁碟分割區的 32-bit 檔案系統序號 (VolumeSerialNumber)，
    /// 用於外接硬碟跨電腦變更磁碟代號時進行 100% 精準身分比對，杜絕誤綁 C:\ 系統碟同名資料夾！
    /// </summary>
    public static bool TryGetVolumeSerialNumber(string path, out uint serialNumber)
    {
        serialNumber = 0;
        var info = GetVolumeSpaceInfo(path);
        if (info.IsValid && info.VolumeSerialNumber != 0)
        {
            serialNumber = info.VolumeSerialNumber;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 若外接硬碟或隨身碟跨電腦/重開機後磁碟機代號變更（例如 E:\ 變成 F:\），
    /// 依據磁碟分割區序號 (expectedVolumeSerial) 或唯一任務識別碼安全重定位，嚴禁盲目重定位根目錄或無驗證同名資料夾！
    /// </summary>
    public static string TryRelocatePortablePath(
        string storedPath,
        bool isDirectory,
        uint? expectedVolumeSerial = null,
        string? requireExactUniqueToken = null)
    {
        if (string.IsNullOrWhiteSpace(storedPath))
            return storedPath;

        string clean = StripExtendedPrefix(storedPath);
        bool existsNow = isDirectory
            ? Directory.Exists(ToExtendedSyntaxPath(clean))
            : File.Exists(ToExtendedSyntaxPath(clean));

        if (existsNow)
        {
            if (!expectedVolumeSerial.HasValue || expectedVolumeSerial.Value == 0)
                return clean;

            if (TryGetVolumeSerialNumber(clean, out uint curSerial) && curSerial == expectedVolumeSerial.Value)
                return clean;
        }

        if (clean.Length < 3 || !char.IsLetter(clean[0]) || clean[1] != ':' ||
            (clean[2] != Path.DirectorySeparatorChar && clean[2] != Path.AltDirectorySeparatorChar))
        {
            return clean;
        }

        // 關鍵防護 1：若傳入純磁碟根目錄（如 E:\），relativeTail 為空，若無 VolumeSerialNumber 驗證，嚴禁跨碟匹配 C:\！
        string relativeTail = clean[3..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool isDriveRootOnly = string.IsNullOrWhiteSpace(relativeTail);

        bool hasStrongIdentity = (expectedVolumeSerial.HasValue && expectedVolumeSerial.Value != 0) ||
                                 (!string.IsNullOrWhiteSpace(requireExactUniqueToken) &&
                                  relativeTail.Contains(requireExactUniqueToken, StringComparison.OrdinalIgnoreCase));

        // 關鍵防護 2：若既無磁碟硬體序號、亦無唯一 GUID Token，或為空尾巴根目錄且無序號，絕不盲目抓取其他磁碟同名資料夾！
        if (!hasStrongIdentity || (isDriveRootOnly && (!expectedVolumeSerial.HasValue || expectedVolumeSerial.Value == 0)))
        {
            return clean;
        }

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
              try
              {
                // 僅檢查本機固定硬碟與外接隨身碟，跳過光碟機與可能斷線阻塞 30 秒的網路磁碟機
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                if (!drive.IsReady)
                    continue;

                if (expectedVolumeSerial.HasValue && expectedVolumeSerial.Value != 0)
                {
                    if (!TryGetVolumeSerialNumber(drive.RootDirectory.FullName, out uint driveSerial) ||
                        driveSerial != expectedVolumeSerial.Value)
                    {
                        continue;
                    }
                }

                string candidate = isDriveRootOnly
                    ? drive.RootDirectory.FullName
                    : Path.Combine(drive.RootDirectory.FullName, relativeTail);

                bool found = isDirectory
                    ? Directory.Exists(ToExtendedSyntaxPath(candidate))
                    : File.Exists(ToExtendedSyntaxPath(candidate));
                if (found)
                {
                    return candidate;
                }
              }
              catch
              {
                  // 單一異常磁碟（脫機讀卡機、BitLocker 鎖定）不中斷其餘磁碟比對
              }
            }
        }
        catch
        {
            // 忽略磁碟列舉例外
        }

        return clean;
    }

    private static string LocateToolExecutable(string exeName)
    {
        // 1. 優先尋找應用程式隨附的 tools 目錄（標準綠色發佈結構）
        string bundled = Path.Combine(AppBaseDirectory, "tools", exeName);
        if (File.Exists(bundled))
            return bundled;

        string sameDir = Path.Combine(AppBaseDirectory, exeName);
        if (File.Exists(sameDir))
            return sameDir;

        // 2. 往上層搜尋專案根目錄下的 tools 或 dist/YT8KBox/tools（支援開發/驗證環境）
        DirectoryInfo? current = new DirectoryInfo(AppBaseDirectory);
        for (int depth = 0; depth < 6 && current != null; depth++, current = current.Parent)
        {
            string candidate1 = Path.Combine(current.FullName, "tools", exeName);
            if (File.Exists(candidate1))
                return candidate1;

            string candidate2 = Path.Combine(current.FullName, "dist", "YT8KBox", "tools", exeName);
            if (File.Exists(candidate2))
                return candidate2;
        }

        // 3. 尋找系統 PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // 忽略無效路徑字元
                }
            }
        }

        // 4. 搜尋 WinGet 常見安裝位置備援
        string wingetPackages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPackages))
        {
            try
            {
                string? found = Directory.EnumerateFiles(wingetPackages, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(found))
                    return found;
            }
            catch
            {
                // 忽略權限例外
            }
        }

        return bundled;
    }

    /// <summary>
    /// 原子化寫入文字檔（預設 UTF-8 without BOM；CSV 供 Excel 直接開啟時可指定 includeUtf8Bom=true），
    /// 使用短檔名暫存檔避免長檔名超過 NTFS 255 字元限制，並內建防毒鎖定重試機制；
    /// 當 flushToDisk=true 時強制呼叫 Flush(flushToDisk: true) 落盤，防止突然斷電時 NTFS 延遲寫入造成設定或佇列檔案歸零！
    /// </summary>
    public static void AtomicWriteAllText(string targetPath, string content, bool flushToDisk = false, string? backupTargetPath = null, bool includeUtf8Bom = false)
    {
        string extTarget = ToExtendedSyntaxPath(targetPath);
        string? dir = Path.GetDirectoryName(extTarget);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = string.IsNullOrEmpty(dir)
            ? $".tmp_{Guid.NewGuid():N}.tmp"
            : Path.Combine(dir, $".tmp_{Guid.NewGuid():N}.tmp");

        try
        {
            byte[] utf8Bytes = includeUtf8Bom
                ? [.. Utf8WithBom.GetPreamble(), .. Utf8NoBom.GetBytes(content)]
                : Utf8NoBom.GetBytes(content);
            int fsBufSize = utf8Bytes.Length >= 4 * 1024 * 1024 ? (1024 * 1024) : 65536;
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: fsBufSize, FileOptions.None))
            {
                fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                if (flushToDisk)
                {
                    fs.Flush(flushToDisk: true);
                }
            }

            if (!string.IsNullOrWhiteSpace(backupTargetPath) && File.Exists(extTarget))
            {
                try
                {
                    string extBackup = ToExtendedSyntaxPath(backupTargetPath);
                    File.Copy(extTarget, extBackup, overwrite: true);
                }
                catch
                {
                    // 備份失敗不阻斷主檔案原子替換
                }
            }

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, extTarget, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                {
                    Thread.Sleep(15 * (attempt + 1));
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public static string StripExtendedPrefix(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        bool wasExtended = path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase);
        string s = wasExtended ? path : path.TrimStart().Trim('"');
        s = s.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

        // 保留 Windows Volume GUID 路徑（如 \\?\Volume{...}\）不被截斷為相對字串
        if (s.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return s;
        }
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + s[8..];
        }
        if (s.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            return s[4..];
        }
        return s;
    }

    /// <summary>
    /// 轉換為已正規化之 Win32 長路徑語法 (\\?\C:\... 或 \\?\UNC\Server\Share\...)，突破 260 MAX_PATH 限制
    /// </summary>
    public static string ToExtendedSyntaxPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        string stripped = StripExtendedPrefix(path);
        if (stripped.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return stripped;

        if (stripped.Length == 2 && char.IsLetter(stripped[0]) && stripped[1] == ':')
        {
            stripped += Path.DirectorySeparatorChar;
        }

        string full = Path.GetFullPath(stripped);
        if (full.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\?\UNC\" + full[2..];
        }
        return @"\\?\" + full;
    }

    /// <summary>
    /// 轉換為 FFmpeg / FFprobe 專用 file: 長路徑 URL（同時解決 >260 字元深層中文路徑失敗，以及 '-' 連字號開頭檔名被誤判為命令列參數問題）
    /// </summary>
    public static string ToFfmpegFileUrl(string path) =>
        "file:" + ToExtendedSyntaxPath(path);

    public static FileStream OpenExtendedFileStream(string path, FileMode mode, FileAccess access, FileShare share) =>
        new(ToExtendedSyntaxPath(path), mode, access, share, bufferSize: 65536, useAsync: false);

    /// <summary>
    /// 安全正規化目錄路徑：去除前後引號，磁碟機根目錄（如 D:\）保留尾端斜線，一般資料夾與 UNC 路徑去除尾端斜線
    /// </summary>
    public static string NormalizeDirectoryPath(string path)
    {
        string cleaned = StripExtendedPrefix(path);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new ArgumentException("目錄路徑不可為空白。", nameof(path));

        if (cleaned.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return cleaned;

        if (cleaned.Length == 2 && char.IsLetter(cleaned[0]) && cleaned[1] == ':')
        {
            cleaned += Path.DirectorySeparatorChar;
        }

        string full = Path.GetFullPath(cleaned);
        string? root = Path.GetPathRoot(full);
        bool isDriveRoot = !string.IsNullOrEmpty(root) &&
                           !full.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
        if (isDriveRoot)
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// 從資料夾路徑擷取友善顯示名稱（支援一般資料夾、D:\ 磁碟根目錄 -> Disk_D，以及 \\NAS\Photos -> NAS_Photos）
    /// </summary>
    public static string ExtractFolderDisplayTitle(string path)
    {
        string norm = NormalizeDirectoryPath(path);
        if (norm.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = norm.TrimStart('\\').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 2)
                return parts[^1];
            if (parts.Length == 2)
                return $"{parts[0]}_{parts[1]}";
            if (parts.Length == 1)
                return parts[0];
            return "Network_Share";
        }

        string name = Path.GetFileName(norm);
        if (!string.IsNullOrWhiteSpace(name))
            return name;

        string driveLetter = norm.TrimEnd(':', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrWhiteSpace(driveLetter) ? "YT8KBox" : $"Disk_{driveLetter}";
    }

    /// <summary>
    /// 淨化 Windows 安全檔名：過濾非法字元、尾端句點/空白、開頭連字號、Windows 保留裝置名稱 (CON/NUL/AUX/CLOCK$/COM1..)，
    /// 並同時控制字素叢集數與 UTF-16 長度（<= 160 WCHAR），確保複合 Emoji 加上後綴亦絕不超過 NTFS 255 WCHAR 上限！
    /// </summary>
    public static string SanitizeSafeFileName(string? rawName, int maxTextElements = 110)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "YT8KBox_Archive";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length);
        for (int i = 0; i < rawName.Length; i++)
        {
            char c = rawName[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < rawName.Length && char.IsLowSurrogate(rawName[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(rawName[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c) || char.IsControl(c) || invalid.Contains(c))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        string cleaned = sb.ToString().TrimStart('-', '.', ' ').TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "YT8KBox_Archive";

        // 依 Unicode 字素叢集 (Grapheme Cluster) 安全截斷，同時確保 UTF-16 WCHAR 長度 <= 160
        var si = new StringInfo(cleaned);
        int keepElements = Math.Min(si.LengthInTextElements, maxTextElements);
        while (keepElements > 0)
        {
            string sub = si.SubstringByTextElements(0, keepElements);
            if (sub.Length <= 160)
            {
                cleaned = sub;
                break;
            }
            keepElements--;
        }

        if (cleaned.Length > 160)
        {
            int cut = 160;
            if (char.IsHighSurrogate(cleaned[cut - 1])) cut--;
            cleaned = cleaned[..cut];
        }

        cleaned = cleaned.TrimStart('-', '.', ' ').TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "YT8KBox_Archive";

        int dotIdx = cleaned.IndexOf('.');
        string stemBeforeFirstDot = dotIdx >= 0 ? cleaned[..dotIdx].Trim() : cleaned;
        if (WindowsReservedDeviceNames.Contains(stemBeforeFirstDot))
        {
            cleaned = "_" + cleaned;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "YT8KBox_Archive" : cleaned;
    }

    /// <summary>
    /// 查詢指定資料夾所在磁碟分割區的可用剩餘空間、檔案系統格式與硬體序號（支援本機磁碟、NTFS 資料夾掛載點與 UNC 網路磁碟）
    /// </summary>
    public static VolumeSpaceInfo GetVolumeSpaceInfo(string targetFolderPath)
    {
        try
        {
            string norm = NormalizeDirectoryPath(targetFolderPath);
            string? root = Path.GetPathRoot(norm);

            // 找到目前已存在的最深上層目錄，支援掛載點與尚未建立之輸出子資料夾
            string existingDir = norm;
            while (!string.IsNullOrEmpty(existingDir) && !Directory.Exists(ToExtendedSyntaxPath(existingDir)))
            {
                string? parent = Path.GetDirectoryName(existingDir);
                if (string.IsNullOrEmpty(parent) || parent == existingDir)
                    break;
                existingDir = parent;
            }

            if (string.IsNullOrEmpty(existingDir) || !Directory.Exists(ToExtendedSyntaxPath(existingDir)))
            {
                existingDir = root ?? string.Empty;
            }

            string driveFormat = string.Empty;
            string resolvedVolRoot = root ?? existingDir;
            uint volumeSerial = 0;
            long freeBytes = -1;

            if (!string.IsNullOrEmpty(existingDir) && Directory.Exists(ToExtendedSyntaxPath(existingDir)))
            {
                string extDirWithSlash = EnsureTrailingSlash(ToExtendedSyntaxPath(existingDir));

                // 1. 取得可用剩餘位元組（補齊尾端反斜線以符合 Win32 UNC GetDiskFreeSpaceExW 規範）
                if (GetDiskFreeSpaceExW(extDirWithSlash, out ulong availToCaller, out _, out _))
                {
                    freeBytes = availToCaller > long.MaxValue ? long.MaxValue : (long)availToCaller;
                }

                // 2. 透過 GetVolumePathNameW + GetVolumeInformationW 取得真實掛載點之檔案系統格式與 VolumeSerialNumber（動態緩衝區支援 >512 字元超長路徑）
                var volPathSb = new StringBuilder(Math.Max(512, extDirWithSlash.Length + 32));
                string volumeRootForInfo = extDirWithSlash;
                if (GetVolumePathNameW(extDirWithSlash, volPathSb, (uint)volPathSb.Capacity) && volPathSb.Length > 0)
                {
                    volumeRootForInfo = EnsureTrailingSlash(volPathSb.ToString());
                    resolvedVolRoot = StripExtendedPrefix(volumeRootForInfo);
                }

                var fsNameSb = new StringBuilder(64);
                if (GetVolumeInformationW(
                    volumeRootForInfo,
                    null,
                    0,
                    out uint serial,
                    out _,
                    out _,
                    fsNameSb,
                    (uint)fsNameSb.Capacity))
                {
                    volumeSerial = serial;
                    if (fsNameSb.Length > 0)
                    {
                        driveFormat = fsNameSb.ToString();
                    }
                }
            }

            if ((freeBytes < 0 || string.IsNullOrEmpty(driveFormat)) &&
                !string.IsNullOrEmpty(root) &&
                !norm.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        if (string.IsNullOrEmpty(driveFormat))
                            driveFormat = di.DriveFormat ?? string.Empty;
                        if (freeBytes < 0)
                            freeBytes = di.AvailableFreeSpace;
                    }
                }
                catch
                {
                    // Ignore
                }
            }

            if (freeBytes >= 0)
            {
                bool isFat32 = driveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) ||
                               driveFormat.Equals("FAT", StringComparison.OrdinalIgnoreCase);
                return new VolumeSpaceInfo(true, freeBytes, driveFormat, isFat32, resolvedVolRoot, volumeSerial);
            }
        }
        catch
        {
            // Ignore
        }

        return new VolumeSpaceInfo(false, -1, string.Empty, false, string.Empty, 0);
    }

    private static string EnsureTrailingSlash(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
