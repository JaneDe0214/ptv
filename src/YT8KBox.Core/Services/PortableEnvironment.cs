using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public readonly record struct VolumeSpaceInfo(
    bool IsValid,
    long AvailableFreeBytes,
    string DriveFormat,
    bool IsFat32,
    string VolumeRoot);

/// <summary>
/// 純淨免安裝可攜環境管理：負責隨附解碼器定位、長路徑 (\\?\) 與特殊檔名安全轉換、磁碟容量探測，以及免管理員權限可攜資料目錄配置。
/// </summary>
public static class PortableEnvironment
{
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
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
    public static string AppSettingsFilePath => Path.Combine(DataDirectory, "app_settings.json");
    public static string HardwareCacheFilePath => Path.Combine(DataDirectory, "hardware_probe_cache.json");

    public static string FfmpegPath => LazyFfmpegPath.Value;
    public static string FfprobePath => LazyFfprobePath.Value;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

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
        // 優先使用應用程式旁的目錄（完全綠色可攜，整包放隨身碟帶走時連佇列進度一起帶走）
        string portableCandidate = Path.Combine(AppBaseDirectory, subFolderName);
        if (TryEnsureWritableDirectory(portableCandidate))
        {
            return portableCandidate;
        }

        // 若放在唯讀目錄或受保護路徑，無縫切換至標準使用者 LocalAppData（免管理員權限）
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string fallback = Path.Combine(localAppData, "YT8KBox", subFolderName);
        Directory.CreateDirectory(fallback);
        return fallback;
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
            string relocated = TryRelocatePortablePath(job.WorkCacheDirectoryPath, isDirectory: true);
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
    /// 若外接硬碟或隨身碟跨電腦/重開機後磁碟機代號變更（例如 E:\ 變成 F:\），自動偵測並重定位對應存在的路徑
    /// </summary>
    public static string TryRelocatePortablePath(string storedPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(storedPath))
            return storedPath;

        string clean = StripExtendedPrefix(storedPath.Trim().Trim('"'));
        bool existsNow = isDirectory
            ? Directory.Exists(ToExtendedSyntaxPath(clean))
            : File.Exists(ToExtendedSyntaxPath(clean));
        if (existsNow)
            return clean;

        if (clean.Length >= 3 && char.IsLetter(clean[0]) && clean[1] == ':' &&
            (clean[2] == Path.DirectorySeparatorChar || clean[2] == Path.AltDirectorySeparatorChar))
        {
            string relativeTail = clean[3..];
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady)
                        continue;

                    string candidate = Path.Combine(drive.RootDirectory.FullName, relativeTail);
                    bool found = isDirectory
                        ? Directory.Exists(ToExtendedSyntaxPath(candidate))
                        : File.Exists(ToExtendedSyntaxPath(candidate));
                    if (found)
                        return candidate;
                }
            }
            catch
            {
                // 忽略磁碟列舉例外
            }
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
    /// 原子化寫入文字檔（UTF-8 without BOM），使用短檔名暫存檔避免長檔名超過 NTFS 255 字元限制，並內建防毒鎖定重試機制
    /// </summary>
    public static void AtomicWriteAllText(string targetPath, string content)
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
            File.WriteAllText(tempPath, content, Utf8NoBom);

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

        string s = path.Trim().Trim('"').Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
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
    /// 轉換為 Win32 長路徑語法 (\\?\C:\... 或 \\?\UNC\Server\Share\...)，突破 260 MAX_PATH 限制（尤其針對未內嵌 longPathAware 之外部處理程序）
    /// </summary>
    public static string ToExtendedSyntaxPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            return path;

        string full = Path.GetFullPath(StripExtendedPrefix(path));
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
    /// 安全正規化目錄路徑：去除前後空白與雙引號，磁碟機根目錄（如 D:\）保留尾端斜線，一般資料夾與 UNC 路徑去除尾端斜線
    /// </summary>
    public static string NormalizeDirectoryPath(string path)
    {
        string cleaned = StripExtendedPrefix(path);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new ArgumentException("目錄路徑不可為空白。", nameof(path));

        // 修正輸入 "D:" 無斜線時被當作工作目錄相對路徑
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
    /// 淨化 Windows 安全檔名：過濾非法字元、尾端句點/空白、開頭連字號、Windows 保留裝置名稱 (CON/NUL/AUX/COM1..)，並依字素叢集安全截斷長度
    /// </summary>
    public static string SanitizeSafeFileName(string? rawName, int maxTextElements = 140)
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

        string cleaned = sb.ToString().Trim().TrimEnd('.', ' ').TrimStart('-').Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return "YT8KBox_Archive";

        // 依 Unicode 字素叢集 (Grapheme Cluster) 安全截斷，絕不切斷 Emoji Surrogate Pair
        var si = new StringInfo(cleaned);
        if (si.LengthInTextElements > maxTextElements)
        {
            cleaned = si.SubstringByTextElements(0, maxTextElements).TrimEnd('.', ' ').Trim();
        }

        int dotIdx = cleaned.IndexOf('.');
        string stemBeforeFirstDot = dotIdx >= 0 ? cleaned[..dotIdx].Trim() : cleaned;
        if (WindowsReservedDeviceNames.Contains(stemBeforeFirstDot))
        {
            cleaned = "_" + cleaned;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "YT8KBox_Archive" : cleaned;
    }

    /// <summary>
    /// 查詢指定資料夾所在磁碟分割區的可用剩餘空間與檔案系統格式（支援本機磁碟、外接硬碟、掛載點與 UNC 網路磁碟）
    /// </summary>
    public static VolumeSpaceInfo GetVolumeSpaceInfo(string targetFolderPath)
    {
        try
        {
            string norm = NormalizeDirectoryPath(targetFolderPath);
            string? root = Path.GetPathRoot(norm);

            // 嘗試找到目前已存在的最深上層目錄，支援掛載點與尚未建立之輸出子資料夾
            string existingDir = norm;
            while (!string.IsNullOrEmpty(existingDir) && !Directory.Exists(ToExtendedSyntaxPath(existingDir)))
            {
                string? parent = Path.GetDirectoryName(existingDir);
                if (string.IsNullOrEmpty(parent) || parent == existingDir)
                    break;
                existingDir = parent;
            }

            string driveFormat = string.Empty;
            long freeBytes = -1;

            if (!string.IsNullOrEmpty(root) && !norm.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        driveFormat = di.DriveFormat ?? string.Empty;
                        freeBytes = di.AvailableFreeSpace;
                    }
                }
                catch
                {
                    // 交由 GetDiskFreeSpaceExW 備援
                }
            }

            if (!string.IsNullOrEmpty(existingDir) && Directory.Exists(ToExtendedSyntaxPath(existingDir)))
            {
                if (GetDiskFreeSpaceExW(ToExtendedSyntaxPath(existingDir), out ulong availToCaller, out _, out _))
                {
                    freeBytes = availToCaller > long.MaxValue ? long.MaxValue : (long)availToCaller;
                }
            }

            if (freeBytes >= 0)
            {
                bool isFat32 = driveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) ||
                               driveFormat.Equals("FAT", StringComparison.OrdinalIgnoreCase);
                return new VolumeSpaceInfo(true, freeBytes, driveFormat, isFat32, root ?? existingDir);
            }
        }
        catch
        {
            // Ignore
        }

        return new VolumeSpaceInfo(false, -1, string.Empty, false, string.Empty);
    }
}
