using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using YT8KBox.App.Services;
using YT8KBox.Core.Services;

namespace YT8KBox.App;

public partial class App : Application
{
    private const int SwRestore = 9;
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;

    public bool IsAutoResumeLaunch { get; private set; }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 單一執行個體保護：
        // 1. 以 initiallyOwned:false + WaitOne(800ms) 並捕獲 AbandonedMutexException，防止前一個實例異常終止時誤鎖死
        // 2. 未取得所有權時立即 Dispose，再等待並喚醒既有主視窗（含彈出對話框）
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: false, @"Local\YT8KBox_SingleInstance_Mutex_v1");
            try
            {
                _ownsMutex = _singleInstanceMutex.WaitOne(TimeSpan.FromMilliseconds(800));
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }

            if (!_ownsMutex)
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                ActivateExistingInstanceWindow();
                Shutdown(0);
                return;
            }
        }
        catch
        {
            // 若受限環境無法建立命名 Mutex，釋放半初始化物件並允許正常啟動
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            _ownsMutex = false;
        }

        // 於建立視窗前先行載入主題（預設自動跟隨 Windows 裝置深淺色主題），達成首幀零閃爍！
        ThemeManager.InitializeEarlyBeforeWindowShow();

        IsAutoResumeLaunch = e.Args.Any(a => a.Equals("--autoresume", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += (_, args) =>
        {
            LogUnhandledException(args.Exception);
            MessageBox.Show(
                $"發生未預期的介面例外狀況：\n{args.Exception.Message}",
                "YT8KBox 系統提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogUnhandledException(args.Exception);
            args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogUnhandledException(ex);
            }
            try
            {
                if (MainWindow is MainWindow mw)
                {
                    mw.FlushStateForSystemSessionEnding();
                }
            }
            catch { }
        };

        var mainWindow = new MainWindow(IsAutoResumeLaunch);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // 當使用者直接點擊 Windows「重新啟動 / 關機」時，確保檢查點已以有界逾時安全寫入，以便下次開機自動接續
        if (MainWindow is MainWindow mw)
        {
            mw.FlushStateForSystemSessionEnding();
        }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.StopWatchingSystemTheme();

        if (_singleInstanceMutex != null)
        {
            try
            {
                if (_ownsMutex)
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
            }
            catch { }
            finally
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                _ownsMutex = false;
            }
        }
        base.OnExit(e);
    }

    private static void ActivateExistingInstanceWindow()
    {
        try
        {
            int selfPid = Environment.ProcessId;
            string selfName;
            int selfSessionId;
            using (Process current = Process.GetCurrentProcess())
            {
                selfName = current.ProcessName;
                selfSessionId = current.SessionId;
            }

            // 若使用者瞬間雙擊兩次，第一個程序可能剛開始建立視窗；最多重試 5 次（400ms）確保成功帶到最前
            for (int attempt = 0; attempt < 5; attempt++)
            {
                bool activated = false;
                Process[] peers = Process.GetProcessesByName(selfName);
                try
                {
                    foreach (Process p in peers)
                    {
                        try
                        {
                            if (p.Id == selfPid || p.SessionId != selfSessionId)
                                continue;

                            // 關鍵修正：Windows 11 中文/日文輸入法會注入可見的 UAC_InputIndicatorOverlayWnd 導致 Process.MainWindowHandle 誤判！
                            // 優先透過 EnumWindows 精準鎖定真正的 WPF 主視窗 (HwndWrapper[YT8KBox...)，再回退 MainWindowHandle。
                            IntPtr hwnd = FindRealMainWindowHandle((uint)p.Id);
                            if (hwnd == IntPtr.Zero)
                            {
                                hwnd = p.MainWindowHandle;
                            }
                            if (hwnd == IntPtr.Zero)
                                continue;

                            IntPtr targetHwnd = GetLastActivePopup(hwnd);
                            if (targetHwnd == IntPtr.Zero)
                                targetHwnd = hwnd;

                            if (IsIconic(hwnd))
                            {
                                ShowWindow(hwnd, SwRestore);
                            }
                            if (targetHwnd != hwnd && IsIconic(targetHwnd))
                            {
                                ShowWindow(targetHwnd, SwRestore);
                            }

                            BringWindowToTop(targetHwnd);
                            SetForegroundWindow(targetHwnd);
                            activated = true;
                            break;
                        }
                        catch
                        {
                            // 單一行程存取失敗（跨 Session 權限或瞬間退出）不影響其他候選
                        }
                    }
                }
                finally
                {
                    foreach (Process p in peers)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }

                if (activated)
                    return;

                Thread.Sleep(80);
            }
        }
        catch
        {
            // Ignore
        }
    }

    private static IntPtr FindRealMainWindowHandle(uint targetPid)
    {
        IntPtr bestVisibleTitled = IntPtr.Zero;
        IntPtr fallbackWpfWindow = IntPtr.Zero;

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != targetPid)
                return true;

            var clsSb = new System.Text.StringBuilder(128);
            GetClassNameW(hwnd, clsSb, clsSb.Capacity);
            string clsName = clsSb.ToString();
            if (!clsName.StartsWith("HwndWrapper[YT8KBox", StringComparison.OrdinalIgnoreCase))
                return true;

            var titleSb = new System.Text.StringBuilder(256);
            GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
            string title = titleSb.ToString();

            if (IsWindowVisible(hwnd) && title.Contains("YT8KBox", StringComparison.OrdinalIgnoreCase))
            {
                bestVisibleTitled = hwnd;
                return false;
            }

            if (fallbackWpfWindow == IntPtr.Zero && !string.IsNullOrWhiteSpace(title))
            {
                fallbackWpfWindow = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        return bestVisibleTitled != IntPtr.Zero ? bestVisibleTitled : fallbackWpfWindow;
    }

    private static void LogUnhandledException(Exception ex)
    {
        try
        {
            string logPath = Path.Combine(PortableEnvironment.DataDirectory, "app_error.log");
            File.AppendAllText(
                PortableEnvironment.ToExtendedSyntaxPath(logPath),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n",
                PortableEnvironment.Utf8NoBom);
        }
        catch
        {
            // 忽略日誌寫入例外
        }
    }
}
