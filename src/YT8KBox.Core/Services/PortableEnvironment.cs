using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace YT8KBox.Core.Services;

/// <summary>
/// 免安裝可攜環境管理：負責隨附解碼器定位、自動移除 Windows 網路下載封鎖標記 (Zone.Identifier)、
/// 免管理員權限資料目錄配置，以及使用者層級開機自動接續設定。
/// </summary>
public static partial class PortableEnvironment
{
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "YT8KBox_AutoResume";

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string lpFileName);

    public static string AppBaseDirectory => AppContext.BaseDirectory;

    private static string? _resolvedDataDir;
    public static string DataDirectory => _resolvedDataDir ??= ResolveWritableDirectory("data");

    private static string? _resolvedCacheDir;
    public static string WorkCacheDirectory => _resolvedCacheDir ??= ResolveWritableDirectory("work_cache");

    public static string QueueStateFilePath => Path.Combine(DataDirectory, "queue_state.json");
    public static string AppSettingsFilePath => Path.Combine(DataDirectory, "app_settings.json");
    public static string HardwareCacheFilePath => Path.Combine(DataDirectory, "hardware_probe_cache.json");

    private static string? _ffmpegPath;
    private static string? _ffprobePath;

    public static string FfmpegPath => _ffmpegPath ??= LocateToolExecutable("ffmpeg.exe");
    public static string FfprobePath => _ffprobePath ??= LocateToolExecutable("ffprobe.exe");

    /// <summary>
    /// 啟動時自動清除應用程式與隨附工具目錄中所有執行檔/DLL 的 Zone.Identifier (Mark-of-the-Web)，
    /// 防止使用者從網路或外接碟複製後遭 Windows 彈出安全性警告或封鎖子程序，全程不需系統管理員權限。
    /// </summary>
    public static int UnblockBundledBinaries()
    {
        int unblockedCount = 0;
        try
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AppBaseDirectory,
                Path.Combine(AppBaseDirectory, "tools")
            };

            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                    continue;

                foreach (string file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file);
                    if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            if (DeleteFileW(file + ":Zone.Identifier"))
                            {
                                unblockedCount++;
                            }
                        }
                        catch
                        {
                            // 忽略唯讀媒體或不存在 ADS 的狀況
                        }
                    }
                }
            }
        }
        catch
        {
            // 安全靜默處理，絕不阻斷主程式啟動
        }

        return unblockedCount;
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

    private static bool TryEnsureWritableDirectory(string dirPath)
    {
        try
        {
            Directory.CreateDirectory(dirPath);
            string probeFile = Path.Combine(dirPath, $".write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok", Utf8NoBom);
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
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
                    string candidate = Path.Combine(dir.Trim(), exeName);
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
    /// 原子化寫入文字檔（UTF-8 without BOM），內建 Windows Defender / 檔案鎖定短暫重試機制，防止斷電或鎖定造成狀態寫入失敗
    /// </summary>
    public static void AtomicWriteAllText(string targetPath, string content)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, targetPath, overwrite: true);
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

    /// <summary>
    /// 安全正規化目錄路徑：一般資料夾去除尾端斜線，但磁碟機根目錄（如 D:\）保留根斜線避免變為相對路徑
    /// </summary>
    public static string NormalizeDirectoryPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// 從資料夾路徑擷取友善顯示名稱（若為 D:\ 磁碟根目錄則回傳 Disk_D）
    /// </summary>
    public static string ExtractFolderDisplayTitle(string path)
    {
        string norm = NormalizeDirectoryPath(path);
        string name = Path.GetFileName(norm);
        if (!string.IsNullOrWhiteSpace(name))
            return name;

        string driveLetter = norm.TrimEnd(':', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrWhiteSpace(driveLetter) ? "YT8KBox" : $"Disk_{driveLetter}";
    }

    public static bool IsAutoStartOnBootEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            string? val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutoStartOnBoot(bool enable, string executablePath)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (key == null)
                return false;

            if (enable && File.Exists(executablePath))
            {
                key.SetValue(RunValueName, $"\"{executablePath}\" --autoresume");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
