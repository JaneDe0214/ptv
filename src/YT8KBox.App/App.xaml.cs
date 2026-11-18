using System.IO;
using System.Windows;
using YT8KBox.Core.Services;

namespace YT8KBox.App;

public partial class App : Application
{
    public bool IsAutoResumeLaunch { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        IsAutoResumeLaunch = e.Args.Any(a => a.Equals("--autoresume", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += (_, args) =>
        {
            string logPath = Path.Combine(PortableEnvironment.DataDirectory, "app_error.log");
            try
            {
                File.AppendAllText(
                    logPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\n",
                    PortableEnvironment.Utf8NoBom);
            }
            catch
            {
                // 忽略日誌寫入例外
            }

            MessageBox.Show(
                $"發生未預期的介面例外狀況：\n{args.Exception.Message}",
                "YT8KBox 系統提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        // 背景非同步清除隨附工具與 DLL 上的網路下載封鎖標記 (Zone.Identifier)，主視窗零延遲開啟
        _ = Task.Run(PortableEnvironment.UnblockBundledBinaries);

        var mainWindow = new MainWindow(IsAutoResumeLaunch);
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
