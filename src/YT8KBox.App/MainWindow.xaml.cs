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
    /// 自動適配 1080p 筆電高 DPI 縮放（如 150% / 175% 下可用高度僅 ~590~672 DIPs），
    /// 必要時動態下調 MinWidth/MinHeight（最低 800x520），徹底避免視窗底部超出工作列
    /// </summary>
    private void ClampWindowSizeToWorkArea()
    {
        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Width > 400 && workArea.Height > 300)
        {
            double availW = Math.Max(800, workArea.Width - 24);
            double availH = Math.Max(520, workArea.Height - 24);

            if (MinWidth > availW)
                MinWidth = availW;
            if (MinHeight > availH)
                MinHeight = availH;

            double maxSafeW = Math.Max(MinWidth, availW);
            double maxSafeH = Math.Max(MinHeight, availH);
            if (Width > maxSafeW) Width = maxSafeW;
            if (Height > maxSafeH) Height = maxSafeH;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.InitializeAsync(_launchedFromAutoResume);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"初始化系統環境時發生異常：{ex.Message}", "啟動提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnReprobeHardware_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.RefreshHardwareCapabilitiesAsync(forceReprobe: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"重新檢測硬體時發生異常：{ex.Message}", "硬體檢測提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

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
        if (_isClosingInProgress)
            return;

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

    private async void BtnAddAndStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            var (ok, err) = await _vm.AddJobFromInputsAsync(startImmediately: true);
            if (!ok && !string.IsNullOrEmpty(err))
            {
                MessageBox.Show(this, err, "設定檢查提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"啟動任務失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnEnqueueOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            var (ok, err) = await _vm.AddJobFromInputsAsync(startImmediately: false);
            if (!ok && !string.IsNullOrEmpty(err))
            {
                MessageBox.Show(this, err, "設定檢查提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"加入排程失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnStartQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            await _vm.StartOrResumeQueueAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"開始佇列失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnPauseQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            await _vm.PauseQueueAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"暫停佇列失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnFlushSegmentsToPart_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            var (ok, msg) = await _vm.FlushSelectedJobSegmentsAsPartNowAsync();
            MessageBox.Show(this, msg, ok ? "提前封裝完成並已釋放暫存" : "提前封裝提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"提前封裝已轉切片失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnDeleteLocalPartVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var part = _vm.SelectedPart;
        if (part == null)
            return;

        string sizeStr = part.FileSizeBytes >= 1_000_000_000L
            ? $"{part.FileSizeBytes / 1_000_000_000.0:F2} GB"
            : $"{part.FileSizeBytes / 1_000_000.0:F1} MB";
        string uploadNote = part.YouTubeUploadStatus == Core.Models.YouTubeUploadStatus.Completed
            ? $"✅ 本卷已透過 YouTube API 上傳完成 ({part.YouTubeVideoUrl})。"
            : "⚠️ 請務必確認您已手動將此 Part 影片上傳至雲端或備份完成！";

        var confirm = MessageBox.Show(
            this,
            $"確定要刪除本機 {part.DisplayLabel} 的主影片檔以立即釋放約 {sizeStr} 硬碟空間嗎？\n\n" +
            $"目標檔案：{part.VideoOutputPath}\n" +
            $"{uploadNote}\n\n" +
            "· 系統只會刪除佔空間的主影片檔，並完整保留 .srt 字幕、YouTube 說明導航與完整時間軸清單。\n" +
            "· 本卷進度將永久鎖定，之後點擊「▶ 開始 / 繼續」會直接從下一卷接續製作，絕不重做本卷！",
            "確認釋放單卷本機影片空間",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            var (ok, msg) = await _vm.DeleteSelectedPartLocalVideoAsync();
            MessageBox.Show(this, msg, ok ? "已釋放空間並鎖定進度" : "釋放空間提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"釋放空間失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnRebuildSelectedPart_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var part = _vm.SelectedPart;
        if (part == null)
            return;

        string sizeStr = part.FileSizeBytes >= 1_000_000_000L
            ? $"{part.FileSizeBytes / 1_000_000_000.0:F2} GB"
            : $"{part.FileSizeBytes / 1_000_000.0:F1} MB";

        var confirm = MessageBox.Show(
            this,
            $"確定要單獨重做 {part.DisplayLabel} 嗎？\n\n" +
            $"· 涵蓋項目：共 {part.ItemCount} 個媒體項目（索引 {part.FirstItemIndex} ～ {part.LastItemIndex}）\n" +
            $"· 預估輸出容量：約 {sizeStr}\n" +
            $"· 輸出檔案：{part.VideoOutputPath}\n\n" +
            "· 系統只會從原始來源資料夾重新轉碼並封裝這 1 卷，完全不影響其他已完成的 Part 與主佇列進度。\n" +
            "· 重做期間支援隨時暫停與斷點續傳，完成後將自動刪除重做暫存並停住供您重新上傳。",
            "確認單獨重做指定分卷",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            var (ok, msg) = await _vm.RebuildSelectedPartAsync();
            MessageBox.Show(this, msg, ok ? "已啟動單卷重做" : "單卷重做提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"啟動單卷重做失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnMoveUp_Click(object sender, RoutedEventArgs e) => _vm.MoveSelectedJobUp();
    private void BtnMoveDown_Click(object sender, RoutedEventArgs e) => _vm.MoveSelectedJobDown();

    private async void BtnRetryJob_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var row = _vm.SelectedJobRow;
        if (row == null)
            return;

        string targetJobId = row.JobId;
        try
        {
            await _vm.RetryJobByIdAsync(targetJobId);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"重試任務失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnRemoveJob_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var row = _vm.SelectedJobRow;
        if (row == null)
            return;

        // 在開啟模態 MessageBox 前先鎖定目標 JobId 與標題，防止對話框開啟期間背景刷新改變 SelectedJobRow 造成誤刪其他任務！
        string targetJobId = row.JobId;
        string targetTitle = row.Title;

        if (row.IsActivelyRunning)
        {
            var confirm = MessageBox.Show(
                this,
                $"任務「{targetTitle}」目前正在處理中，確定要取消並從佇列移除嗎？",
                "確認移除執行中任務",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        try
        {
            await _vm.RemoveJobByIdAsync(targetJobId);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"移除任務失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnCopyDescription_Click(object sender, RoutedEventArgs e)
    {
        var part = _vm.SelectedPart;
        if (part == null || string.IsNullOrWhiteSpace(part.YouTubeDescription))
        {
            MessageBox.Show(this, "請先選取已產出時間導航說明的 Part！", "複製提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TrySetClipboardTextWithRetry(part.YouTubeDescription, out string? clipErr))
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
            $"已複製 Part {part.PartNumber} 的 YouTube 時間導航說明文字（共 {part.DescriptionCharCount} 字，嚴格符合 5,000 字上限）！\n可直接貼入 YouTube Studio 影片說明欄。",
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

    private void BtnOpenSrt_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryOpenSelectedSrtFile(out string err))
        {
            MessageBox.Show(this, err, "開啟 SRT 字幕提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void BtnUpgradePartSrt_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var part = _vm.SelectedPart;
        if (part == null)
        {
            MessageBox.Show(this, "請先選取要升級完整 SRT 字幕的分卷 Part！", "升級 SRT 提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var (ok, msg) = await _vm.UpgradeSelectedPartSrtAsync();
            MessageBox.Show(this, msg, ok ? "SRT 詳細資訊升級完成" : "升級 SRT 提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"升級詳細 SRT 失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnOpenCsv_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryOpenSelectedCsvManifest(out string err))
        {
            MessageBox.Show(this, err, "開啟完整時間軸清單提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnImportYouTubeSecret_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var dlg = new OpenFileDialog
        {
            Title = "選擇 Google Cloud Console 下載的桌面應用程式 OAuth 金鑰檔 (client_secret_*.json)",
            Filter = "Google OAuth JSON (*.json)|*.json|所有檔案 (*.*)|*.*",
            Multiselect = false
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            var (ok, msg) = _vm.ImportYouTubeClientSecret(dlg.FileName);
            MessageBox.Show(this, msg, ok ? "匯入 OAuth 金鑰成功" : "匯入失敗", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private async void BtnYouTubeSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            var (ok, msg) = await _vm.AuthenticateYouTubeAsync();
            MessageBox.Show(this, msg, ok ? "YouTube 帳號綁定成功" : "YouTube 授權提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"YouTube 授權過程發生例外：{ex.Message}", "授權錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnYouTubeSignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var confirm = MessageBox.Show(
            this,
            "確定要登出目前綁定的 YouTube 帳號嗎？（將清除已加密的登入權杖，但保留 OAuth 用戶端金鑰方便日後重登）",
            "確認登出 YouTube",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
        {
            _vm.SignOutYouTube();
        }
    }

    private void BtnYouTubeGuide_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this, MainViewModel.GetYouTubeSetupGuideText(), "YouTube Data API v3 免費設定教學", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnUploadSelectedPart_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var (ok, msg) = _vm.EnqueueSelectedPartUpload();
        if (!ok)
        {
            MessageBox.Show(this, msg, "YouTube 上傳提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnUploadAllParts_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        var (cnt, msg) = _vm.EnqueueSelectedJobAllPartsUpload();
        MessageBox.Show(this, msg, cnt > 0 ? "已加入極速上傳排程" : "YouTube 上傳提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void BtnPauseYouTubeUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingInProgress)
            return;

        try
        {
            await _vm.PauseYouTubeUploadsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"暫停上傳失敗：{ex.Message}", "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnOpenYouTubeUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryOpenSelectedYouTubeUrl(out string err))
        {
            MessageBox.Show(this, err, "開啟影片連結提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void TxtSystemLog_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSystemLog.ScrollToEnd();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (_isClosingInProgress)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isClosingInProgress)
            return;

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
        if (folders.Count == 0 || _isClosingInProgress)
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

        // 一律先攔截關閉並立即鎖定互動 (IsEnabled = false)，確保非同步檢查點寫入 100% 完成後才安全關閉視窗
        e.Cancel = true;
        if (_isClosingInProgress)
            return;

        _isClosingInProgress = true;
        IsEnabled = false;
        _vm.MarkClosing();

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
