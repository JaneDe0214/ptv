using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using YT8KBox.App.Services;
using YT8KBox.App.ViewModels;
using YT8KBox.Core.Services;

namespace YT8KBox.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly bool _launchedFromAutoResume;
    private bool _allowDirectClose;
    private bool _isClosingInProgress;

    public MainWindow() : this(false)
    {
    }

    public MainWindow(bool launchedFromAutoResume)
    {
        _launchedFromAutoResume = launchedFromAutoResume;
        InitializeComponent();
        ClampWindowSizeToWorkArea();
        DataContext = _vm;
        SourceInitialized += (_, _) => ThemeManager.SyncWindowNativeTitleBar(this, ThemeManager.IsEffectiveDark);
        Loaded += MainWindow_Loaded;
    }

    /// <summary>
    /// 自動適配 1080p 筆電高 DPI 縮放（如 150% 下可用高度僅 ~672 DIPs），避免視窗底部超出工作列
    /// </summary>
    private void ClampWindowSizeToWorkArea()
    {
        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Width > 400 && workArea.Height > 300)
        {
            double maxSafeW = Math.Max(MinWidth, workArea.Width - 24);
            double maxSafeH = Math.Max(MinHeight, workArea.Height - 24);
            if (Width > maxSafeW) Width = maxSafeW;
            if (Height > maxSafeH) Height = maxSafeH;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _vm.InitializeAsync(_launchedFromAutoResume);
    }

    private async void BtnReprobeHardware_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RefreshHardwareCapabilitiesAsync(forceReprobe: true);
    }

    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "選擇包含照片與影片的根目錄資料夾（支援多選批次排入佇列）",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FolderNames.Length > 0)
        {
            HandleIncomingFolders(dialog.FolderNames);
        }
    }

    private void BtnBrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "選擇 8K 影片箱與 YouTube 說明導航檔的輸出資料夾",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _vm.OutputFolderPath = dialog.FolderName;
        }
    }

    private void BtnAddAndStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.AddJobFromInputs(startImmediately: true, out string err))
        {
            MessageBox.Show(this, err, "設定檢查提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnEnqueueOnly_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.AddJobFromInputs(startImmediately: false, out string err))
        {
            MessageBox.Show(this, err, "設定檢查提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnStartQueue_Click(object sender, RoutedEventArgs e)
    {
        _vm.StartOrResumeQueue();
    }

    private async void BtnPauseQueue_Click(object sender, RoutedEventArgs e)
    {
        await _vm.PauseQueueAsync();
    }

    private void BtnMoveUp_Click(object sender, RoutedEventArgs e) => _vm.MoveSelectedJobUp();
    private void BtnMoveDown_Click(object sender, RoutedEventArgs e) => _vm.MoveSelectedJobDown();
    private void BtnRetryJob_Click(object sender, RoutedEventArgs e) => _vm.RetrySelectedJob();

    private async void BtnRemoveJob_Click(object sender, RoutedEventArgs e)
    {
        var row = _vm.SelectedJobRow;
        if (row == null) return;

        if (row.IsActivelyRunning)
        {
            var confirm = MessageBox.Show(
                this,
                $"任務「{row.Title}」目前正在處理中，確定要取消並從佇列移除嗎？",
                "確認移除執行中任務",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        await _vm.RemoveSelectedJobAsync();
    }

    private void BtnCopyDescription_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPart == null || string.IsNullOrWhiteSpace(_vm.SelectedPart.YouTubeDescription))
        {
            MessageBox.Show(this, "請先選取已產出時間導航說明的 Part！", "複製提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TrySetClipboardTextWithRetry(_vm.SelectedPart.YouTubeDescription, out string? clipErr))
        {
            MessageBox.Show(
                this,
                $"系統剪貼簿目前正被其他程式佔用，請稍後再試一次。\n詳細資訊：{clipErr}",
                "剪貼簿忙碌提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        MessageBox.Show(
            this,
            $"已複製 Part {_vm.SelectedPart.PartNumber} 的 YouTube 時間導航說明文字（共 {_vm.SelectedPart.DescriptionCharCount} 字，嚴格符合 5,000 字上限）！\n可直接貼入 YouTube Studio 影片說明欄。",
            "複製成功",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private static bool TrySetClipboardTextWithRetry(string text, out string? errorMessage)
    {
        errorMessage = null;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return true;
            }
            catch (COMException ex)
            {
                errorMessage = ex.Message;
                Thread.Sleep(25);
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                break;
            }
        }
        return false;
    }

    private void BtnOpenOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryOpenSelectedOutputFolder(out string err))
        {
            MessageBox.Show(this, err, "開啟資料夾提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnPlayVideo_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryPlaySelectedPartVideo(out string err))
        {
            MessageBox.Show(this, err, "播放影片提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void TxtSystemLog_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSystemLog.ScrollToEnd();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        var folders = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (folders.Count == 0)
        {
            string? parentDir = Path.GetDirectoryName(PortableEnvironment.StripExtendedPrefix(paths[0]));
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(PortableEnvironment.ToExtendedSyntaxPath(parentDir)))
            {
                folders.Add(parentDir);
            }
        }

        if (folders.Count > 0)
        {
            HandleIncomingFolders(folders);
        }
    }

    private void HandleIncomingFolders(IReadOnlyList<string> folders)
    {
        if (folders.Count == 0)
            return;

        _vm.SourceFolderPath = folders[0];

        if (folders.Count == 1)
            return;

        // 當使用者一次框選或拖放多個資料夾時，按 1..N 完整順序全部排入多工作佇列！
        int enqueued = 0;
        string lastError = string.Empty;
        foreach (string folder in folders)
        {
            if (_vm.AddSpecificFolderJob(folder, startImmediately: false, out string err))
            {
                enqueued++;
            }
            else
            {
                lastError = err;
            }
        }

        if (enqueued > 0)
        {
            MessageBox.Show(
                this,
                $"已依序將全部 {enqueued} 個資料夾加入排程佇列！\n點擊右側「▶ 開始 / 繼續」即可批次處理。",
                "多資料夾批次排入完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        else if (!string.IsNullOrEmpty(lastError))
        {
            MessageBox.Show(this, lastError, "批次排入提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void FlushStateForSystemSessionEnding()
    {
        _vm.SaveImmediateStateOnSessionEnding();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowDirectClose)
            return;

        // 一律先攔截關閉並防重入，確保非同步檢查點寫入 100% 完成後才安全關閉視窗
        e.Cancel = true;
        if (_isClosingInProgress)
            return;

        _isClosingInProgress = true;
        if (_vm.IsQueueRunning)
        {
            Title = "正在安全儲存目前工作檢查點以便下次開機接續，請稍候...";
        }

        try
        {
            await _vm.ShutdownGracefullyAsync();
        }
        catch
        {
            // Ignore shutdown save errors to never trap user window
        }

        _allowDirectClose = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
