using System.Runtime.InteropServices;

namespace YT8KBox.Core.Services;

/// <summary>
/// Windows 電源與現代待命防護守衛：
/// 在長時間 8K 硬體編碼與封裝期間，透過 Win32 Power Request 阻止系統進入 S3 睡眠或 Windows 11 Modern Standby (S0ix，如 Core Ultra 255H 筆電)，
/// 同時不鎖定 PowerRequestDisplayRequired，允許使用者螢幕正常關閉省電防烙印。
/// 當佇列暫停、完成或程式關閉時自動釋放控制代碼，恢復系統正常睡眠策略。
/// </summary>
public sealed class SystemSleepGuard : IDisposable
{
    private const int PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x00000001;

    private enum PowerRequestType
    {
        PowerRequestDisplayRequired = 0,
        PowerRequestSystemRequired = 1,
        PowerRequestAwayModeRequired = 2,
        PowerRequestExecutionRequired = 3
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr powerRequestHandle, PowerRequestType requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr powerRequestHandle, PowerRequestType requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private IntPtr _requestHandle = IntPtr.Zero;
    private bool _systemSet;
    private bool _executionSet;
    private int _disposed;

    private SystemSleepGuard(string reason)
    {
        try
        {
            var ctx = new ReasonContext
            {
                Version = PowerRequestContextVersion,
                Flags = PowerRequestContextSimpleString,
                SimpleReasonString = reason
            };

            IntPtr handle = PowerCreateRequest(ref ctx);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                _requestHandle = handle;
                _systemSet = PowerSetRequest(_requestHandle, PowerRequestType.PowerRequestSystemRequired);
                _executionSet = PowerSetRequest(_requestHandle, PowerRequestType.PowerRequestExecutionRequired);
            }
        }
        catch
        {
            // 受限環境不影響主流程運作
        }
    }

    public static SystemSleepGuard Acquire(string reason = "YT8KBox 正在執行 8K 影音典藏箱轉碼與無損封裝作業") =>
        new(reason);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_requestHandle != IntPtr.Zero && _requestHandle != new IntPtr(-1))
        {
            try
            {
                if (_executionSet)
                    PowerClearRequest(_requestHandle, PowerRequestType.PowerRequestExecutionRequired);
                if (_systemSet)
                    PowerClearRequest(_requestHandle, PowerRequestType.PowerRequestSystemRequired);
            }
            catch
            {
                // Ignore
            }
            finally
            {
                try { CloseHandle(_requestHandle); } catch { }
                _requestHandle = IntPtr.Zero;
            }
        }
    }
}
