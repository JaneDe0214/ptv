using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using YT8KBox.App.ViewModels;

namespace YT8KBox.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly bool _launchedFromAutoResume;
    private bool _allowDirectClose;

    public MainWindow() : this(false)
    {
    }

    public MainWindow(bool launchedFromAutoResume)
    {
        _launchedFromAutoResume = launchedFromAutoResume;
        InitializeComponent();
        DataContext = _vm;
        Loaded += MainWindow_Loaded;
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
            _vm.SourceFolderPath = dialog.FolderNames[0];

            // 若使用者一次框選了多個相簿資料夾，第 2 個以後自動幫使用者排入多工作佇列！
            if (dialog.FolderNames.Length > 1)
            {
                for (int i = 1; i < dialog.FolderNames.Length; i++)
                {
                    string prev = _vm.SourceFolderPath;
                    _vm.SourceFolderPath = dialog.FolderNames[i];
                    _vm.AddJobFromInputs(startImmediately: false, out _);
                    _vm.SourceFolderPath = prev;
                }

                MessageBox.Show(
                    this,
                    $"已選擇 {dialog.FolderNames.Length} 個資料夾！其餘 {dialog.FolderNames.Length - 1} 個資料夾已預先加入排隊佇列，確認第一個資料夾設定後點擊開始即可依序處理。",
                    "多資料夾批次排入",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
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

    private void BtnRemoveJob_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedJobRow == null) return;
        _vm.RemoveSelectedJob();
    }

    private void BtnCopyDescription_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPart == null || string.IsNullOrWhiteSpace(_vm.SelectedPart.YouTubeDescription))
        {
            MessageBox.Show(this, "請先選取已產出時間導航說明的 Part！", "複製提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Clipboard.SetText(_vm.SelectedPart.YouTubeDescription);
        MessageBox.Show(
            this,
            $"已複製 Part {_vm.SelectedPart.PartNumber} 的 YouTube 時間導航說明文字（共 {_vm.SelectedPart.DescriptionCharCount} 字，嚴格符合 5,000 字上限）！\n可直接貼入 YouTube Studio 影片說明欄。",
            "複製成功",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void BtnOpenOutput_Click(object sender, RoutedEventArgs e) => _vm.OpenSelectedOutputFolder();
    private void BtnPlayVideo_Click(object sender, RoutedEventArgs e) => _vm.PlaySelectedPartVideo();

    private void TxtSystemLog_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSystemLog.ScrollToEnd();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        var folders = paths.Where(Directory.Exists).ToList();
        if (folders.Count == 0)
        {
            // 若拖入的是某個照片/影片檔案，自動取其所在資料夾
            string? parentDir = Path.GetDirectoryName(paths[0]);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                folders.Add(parentDir);
            }
        }

        if (folders.Count > 0)
        {
            _vm.SourceFolderPath = folders[0];
            for (int i = 1; i < folders.Count; i++)
            {
                string first = _vm.SourceFolderPath;
                _vm.SourceFolderPath = folders[i];
                _vm.AddJobFromInputs(startImmediately: false, out _);
                _vm.SourceFolderPath = first;
            }
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowDirectClose)
            return;

        if (_vm.IsQueueRunning)
        {
            e.Cancel = true;
            Title = "正在安全儲存目前工作檢查點以便下次開機接續，請稍候...";
            await _vm.ShutdownGracefullyAsync();
            _allowDirectClose = true;
            Close();
        }
        else
        {
            await _vm.ShutdownGracefullyAsync();
        }
    }
}
