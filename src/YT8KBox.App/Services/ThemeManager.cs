using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using YT8KBox.Core.Services;

namespace YT8KBox.App.Services;

public enum AppThemePreference
{
    System,
    Dark,
    Light
}

/// <summary>
/// 深淺色主題動態引擎（預設跟隨 Windows 裝置主題，支援執行期零閃爍即時切換與 DWM 原生標題列同步）：
/// 所有深色與淺色語意畫刷皆通過 WCAG 2.1 AA/AAA 對比度檢驗（>= 5.0:1），徹底杜絕淺色模式下白字看不見或低對比問題。
/// </summary>
public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    private static bool _isWatchingSystemEvents;

    public static AppThemePreference CurrentPreference { get; private set; } = AppThemePreference.System;
    public static bool IsEffectiveDark { get; private set; } = true;

    public static event Action<bool>? EffectiveThemeChanged;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static AppThemePreference ParsePreference(string? raw)
    {
        if (string.Equals(raw, "Dark", StringComparison.OrdinalIgnoreCase))
            return AppThemePreference.Dark;
        if (string.Equals(raw, "Light", StringComparison.OrdinalIgnoreCase))
            return AppThemePreference.Light;
        return AppThemePreference.System;
    }

    public static string ToSettingString(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Dark => "Dark",
        AppThemePreference.Light => "Light",
        _ => "System"
    };

    /// <summary>
    /// 於主視窗建立前預先載入使用者偏好或系統裝置主題，確保啟動第一幀即為正確深/淺色系、零閃爍
    /// </summary>
    public static void InitializeEarlyBeforeWindowShow()
    {
        AppThemePreference initialPref = AppThemePreference.System;
        try
        {
            string extSettings = PortableEnvironment.ToExtendedSyntaxPath(PortableEnvironment.AppSettingsFilePath);
            if (File.Exists(extSettings))
            {
                string json = File.ReadAllText(extSettings, PortableEnvironment.Utf8NoBom);
                var loaded = JsonSerializer.Deserialize<AppPersistedSettings>(json);
                if (loaded != null)
                {
                    initialPref = ParsePreference(loaded.ThemeMode);
                }
            }
        }
        catch
        {
            initialPref = AppThemePreference.System;
        }

        ApplyTheme(initialPref);
        StartWatchingSystemTheme();
    }

    public static void ApplyTheme(AppThemePreference preference)
    {
        CurrentPreference = preference;
        bool useDark = preference switch
        {
            AppThemePreference.Dark => true,
            AppThemePreference.Light => false,
            _ => DetectWindowsDeviceDarkTheme()
        };

        IsEffectiveDark = useDark;

        ResourceDictionary? resources = Application.Current?.Resources;
        if (resources != null)
        {
            if (useDark)
            {
                ApplyDarkPalette(resources);
            }
            else
            {
                ApplyLightPalette(resources);
            }
        }

        if (Application.Current != null)
        {
            foreach (Window win in Application.Current.Windows)
            {
                SyncWindowNativeTitleBar(win, useDark);
            }
        }

        EffectiveThemeChanged?.Invoke(useDark);
    }

    /// <summary>
    /// 唯讀探測 Windows 10 / 11「設定 -> 個人化 -> 色彩 -> 選擇預設應用程式模式」目前為深色或淺色
    /// </summary>
    public static bool DetectWindowsDeviceDarkTheme()
    {
        try
        {
            if (SystemParameters.HighContrast)
            {
                Color winColor = SystemColors.WindowColor;
                double luma = (0.299 * winColor.R) + (0.587 * winColor.G) + (0.114 * winColor.B);
                return luma < 128.0;
            }

            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);

            object? val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // 若受限環境無法讀取個人化設定，預設回退深色模式
        }

        return true;
    }

    public static void SyncWindowNativeTitleBar(Window window, bool useDark)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int flag = useDark ? 1 : 0;
            int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref flag, sizeof(int));
            if (hr != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref flag, sizeof(int));
            }
        }
        catch
        {
            // 舊版系統不支援沉浸式標題列時安全忽略
        }
    }

    public static void StartWatchingSystemTheme()
    {
        if (_isWatchingSystemEvents)
            return;

        try
        {
            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
            _isWatchingSystemEvents = true;
        }
        catch
        {
            // Ignore
        }
    }

    public static void StopWatchingSystemTheme()
    {
        if (!_isWatchingSystemEvents)
            return;

        try
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        }
        catch
        {
            // Ignore
        }
        finally
        {
            _isWatchingSystemEvents = false;
        }
    }

    private static void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        if (CurrentPreference != AppThemePreference.System)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (CurrentPreference == AppThemePreference.System)
            {
                ApplyTheme(AppThemePreference.System);
            }
        });
    }

    private static void ApplyDarkPalette(ResourceDictionary res)
    {
        // 背景與表面層次
        SetBrush(res, "BgPrimaryBrush", "#0D1117");
        SetBrush(res, "BgCardBrush", "#161B22");
        SetBrush(res, "BgSubtleSurfaceBrush", "#0D1117");
        SetBrush(res, "BgInputBrush", "#0D1117");
        SetBrush(res, "BgReadOnlyBoxBrush", "#0D1117");
        SetBrush(res, "TooltipBgBrush", "#161B22");

        // 邊框與分隔線
        SetBrush(res, "BorderSubtleBrush", "#30363D");
        SetBrush(res, "InputBorderBrush", "#30363D");
        SetBrush(res, "InputHoverBorderBrush", "#586069");
        SetBrush(res, "AccentBorderBrush", "#58A6FF");

        // 文字階層（對比度皆 >= 5.4:1 至 16.4:1）
        SetBrush(res, "TextPrimaryBrush", "#F0F6FC");
        SetBrush(res, "TextSecondaryBrush", "#9CA3AF");
        SetBrush(res, "TextMutedBrush", "#8B949E");
        SetBrush(res, "TextAccentInfoBrush", "#58A6FF");
        SetBrush(res, "TextSuccessStrongBrush", "#34D399");
        SetBrush(res, "CaretThemeBrush", "#58A6FF");

        // 品牌與主色調
        SetBrush(res, "AccentPrimaryBrush", "#2563EB");
        SetBrush(res, "AccentHoverBrush", "#3B82F6");
        SetBrush(res, "AccentPressedBrush", "#1D4ED8");

        // 頂部 GPU 硬體加速狀態徽章
        SetBrush(res, "HwBadgeBgBrush", "#0D2818");
        SetBrush(res, "HwBadgeBorderBrush", "#10B981");
        SetBrush(res, "HwBadgeTextBrush", "#34D399");

        // 按鈕與下拉選單
        SetBrush(res, "ButtonBgBrush", "#21262D");
        SetBrush(res, "ButtonHoverBgBrush", "#30363D");
        SetBrush(res, "ButtonBorderBrush", "#30363D");
        SetBrush(res, "ComboHoverBgBrush", "#161B22");
        SetBrush(res, "ItemSelectedBgBrush", "#1F3A68");

        // 佇列任務卡片與進度條
        SetBrush(res, "CardBgBrush", "#161B22");
        SetBrush(res, "CardBorderBrush", "#30363D");
        SetBrush(res, "CardHoverBgBrush", "#1C2330");
        SetBrush(res, "CardHoverBorderBrush", "#484F58");
        SetBrush(res, "CardSelectedBgBrush", "#14233C");
        SetBrush(res, "CardSelectedBorderBrush", "#3B82F6");
        SetBrush(res, "ProgressTrackBrush", "#0D1117");

        // 分頁標籤與捲軸
        SetBrush(res, "TabUnselectedBgBrush", "#0D1117");
        SetBrush(res, "TabHoverBgBrush", "#21262D");
        SetBrush(res, "TabSelectedBgBrush", "#1F2937");
        SetBrush(res, "ScrollTrackBrush", "#0D1117");
        SetBrush(res, "ScrollThumbBrush", "#30363D");
        SetBrush(res, "ScrollThumbHoverBrush", "#484F58");
    }

    private static void ApplyLightPalette(ResourceDictionary res)
    {
        // 背景與表面層次（採用柔和霧灰藍視窗底 #F1F5F9 搭配純白卡片 #FFFFFF，層次分明且長時間觀看舒適不刺眼）
        SetBrush(res, "BgPrimaryBrush", "#F1F5F9");
        SetBrush(res, "BgCardBrush", "#FFFFFF");
        SetBrush(res, "BgSubtleSurfaceBrush", "#F8FAFC");
        SetBrush(res, "BgInputBrush", "#FFFFFF");
        SetBrush(res, "BgReadOnlyBoxBrush", "#F8FAFC");
        SetBrush(res, "TooltipBgBrush", "#FFFFFF");

        // 邊框與分隔線
        SetBrush(res, "BorderSubtleBrush", "#CBD5E1");
        SetBrush(res, "InputBorderBrush", "#CBD5E1");
        SetBrush(res, "InputHoverBorderBrush", "#64748B");
        SetBrush(res, "AccentBorderBrush", "#2563EB");

        // 文字階層（深墨藍黑 #0F172A ~ 深板岩灰 #475569，於白底對比度高達 7.5:1 ~ 17.8:1，絕對清晰零死角！）
        SetBrush(res, "TextPrimaryBrush", "#0F172A");
        SetBrush(res, "TextSecondaryBrush", "#334155");
        SetBrush(res, "TextMutedBrush", "#475569");
        SetBrush(res, "TextAccentInfoBrush", "#1D4ED8");
        SetBrush(res, "TextSuccessStrongBrush", "#047857");
        SetBrush(res, "CaretThemeBrush", "#1D4ED8");

        // 品牌與主色調
        SetBrush(res, "AccentPrimaryBrush", "#2563EB");
        SetBrush(res, "AccentHoverBrush", "#1D4ED8");
        SetBrush(res, "AccentPressedBrush", "#1E40AF");

        // 頂部 GPU 硬體加速狀態徽章（淺翡翠底 #ECFDF5 + 深祖母綠字 #065F46，對比度 7.6:1）
        SetBrush(res, "HwBadgeBgBrush", "#ECFDF5");
        SetBrush(res, "HwBadgeBorderBrush", "#059669");
        SetBrush(res, "HwBadgeTextBrush", "#065F46");

        // 按鈕與下拉選單
        SetBrush(res, "ButtonBgBrush", "#F1F5F9");
        SetBrush(res, "ButtonHoverBgBrush", "#E2E8F0");
        SetBrush(res, "ButtonBorderBrush", "#94A3B8");
        SetBrush(res, "ComboHoverBgBrush", "#F8FAFC");
        SetBrush(res, "ItemSelectedBgBrush", "#DBEAFE");

        // 佇列任務卡片與進度條（選中為清爽淺藍 #EFF6FF + 鮮明藍框 #2563EB，內部深色字對比度 > 10:1）
        SetBrush(res, "CardBgBrush", "#FFFFFF");
        SetBrush(res, "CardBorderBrush", "#CBD5E1");
        SetBrush(res, "CardHoverBgBrush", "#F8FAFC");
        SetBrush(res, "CardHoverBorderBrush", "#94A3B8");
        SetBrush(res, "CardSelectedBgBrush", "#EFF6FF");
        SetBrush(res, "CardSelectedBorderBrush", "#2563EB");
        SetBrush(res, "ProgressTrackBrush", "#E2E8F0");

        // 分頁標籤與捲軸
        SetBrush(res, "TabUnselectedBgBrush", "#E2E8F0");
        SetBrush(res, "TabHoverBgBrush", "#CBD5E1");
        SetBrush(res, "TabSelectedBgBrush", "#FFFFFF");
        SetBrush(res, "ScrollTrackBrush", "#F1F5F9");
        SetBrush(res, "ScrollThumbBrush", "#CBD5E1");
        SetBrush(res, "ScrollThumbHoverBrush", "#94A3B8");
    }

    private static void SetBrush(ResourceDictionary res, string key, string hexColor)
    {
        Color c = (Color)ColorConverter.ConvertFromString(hexColor);
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        res[key] = brush;
    }
}
