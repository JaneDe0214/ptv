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
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 單一執行個體保護：防止使用者誤雙擊兩次開啟兩個視窗互搶 queue_state.json 造成進度覆寫！
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\YT8KBox_SingleInstance_Mutex_v1", out _ownsMutex);
            if (!_ownsMutex)
            {
                ActivateExistingInstanceWindow();
                Shutdown(0);
                return;
            }
        }
        catch
        {
            // 若受限環境無法建立命名 Mutex，允許正常啟動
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

        var mainWindow = new MainWindow(IsAutoResumeLaunch);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // 當使用者直接點擊 Windows「重新啟動 / 關機」時，確保檢查點已安全寫入以便下次開機自動接續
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
            }
        }
        base.OnExit(e);
    }

    private static void ActivateExistingInstanceWindow()
    {
        try
        {
            int selfPid = Environment.ProcessId;
            string selfName = Process.GetCurrentProcess().ProcessName;
            foreach (Process p in Process.GetProcessesByName(selfName))
            {
                try
                {
                    if (p.Id != selfPid && p.MainWindowHandle != IntPtr.Zero)
                    {
                        if (IsIconic(p.MainWindowHandle))
                        {
                            ShowWindow(p.MainWindowHandle, SwRestore);
                        }
                        SetForegroundWindow(p.MainWindowHandle);
                        break;
                    }
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Ignore
        }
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
