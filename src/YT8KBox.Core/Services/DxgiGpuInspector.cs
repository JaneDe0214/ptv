using System.Runtime.InteropServices;
using Microsoft.Win32;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed record DxgiGpuAdapterInfo(
    int AdapterIndex,
    string Description,
    uint VendorId,
    uint DeviceId,
    GpuVendor Vendor,
    long DedicatedVideoMemoryBytes,
    long SharedSystemMemoryBytes,
    bool IsSoftware);

/// <summary>
/// 零 WMI 依賴之極速 Win32 DXGI 1.1 與登錄檔硬體資訊探測器：
/// 1. 透過原生 dxgi.dll EnumAdapters1 於 1~3ms 內精準列舉所有真實硬體 GPU、DXGI Adapter Index 與真實 64-bit VRAM 容量（修正 WMI 32-bit 4GB 溢位）。
/// 2. 自動過濾 Microsoft Basic Render Driver 與虛擬軟體顯示卡，解決多 GPU 桌機/筆電（如 Intel 255H/14700K + NVIDIA RTX）跨卡綁定問題。
/// 3. 透過系統登錄檔極速讀取 CPU 名稱與顯示卡驅動程式版本，即使目標電腦 WMI 服務 (Winmgmt) 停用或損毀仍可 100% 正常運作。
/// </summary>
public static class DxgiGpuInspector
{
    private static readonly Guid IidIDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr pFactory, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr pAdapter, out DxgiAdapterDesc1 pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr pUnk);

    public static string ReadCpuNameFast()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                writable: false);
            string? val = key?.GetValue("ProcessorNameString")?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(val))
            {
                return CollapseWhitespace(val);
            }
        }
        catch
        {
            // 受限環境忽略
        }

        return "Windows x64 Processor";
    }

    public static long GetTotalPhysicalMemoryBytes()
    {
        try
        {
            long mem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (mem > 0)
                return mem;
        }
        catch
        {
            // Ignore
        }

        return 16L * 1024 * 1024 * 1024;
    }

    public static List<DxgiGpuAdapterInfo> EnumerateHardwareAdapters()
    {
        var list = new List<DxgiGpuAdapterInfo>();
        var seenLuids = new HashSet<(uint Low, int High)>();
        IntPtr pFactory = IntPtr.Zero;

        try
        {
            Guid iid = IidIDXGIFactory1;
            int hr = CreateDXGIFactory1(ref iid, out pFactory);
            if (hr < 0 || pFactory == IntPtr.Zero)
                return list;

            // IDXGIFactory1 vtable:
            // 0 QueryInterface, 1 AddRef, 2 Release, 3..6 IDXGIObject,
            // 7 EnumAdapters, 8 MakeWindowAssociation, 9 GetWindowAssociation, 10 CreateSwapChain, 11 CreateSoftwareAdapter,
            // 12 EnumAdapters1
            IntPtr factoryVtbl = Marshal.ReadIntPtr(pFactory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size));

            for (uint idx = 0; idx < 32; idx++)
            {
                IntPtr pAdapter = IntPtr.Zero;
                int enumHr = enumAdapters1(pFactory, idx, out pAdapter);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || pAdapter == IntPtr.Zero)
                    break;

                try
                {
                    // IDXGIAdapter1 vtable:
                    // 0..2 IUnknown, 3..6 IDXGIObject, 7 EnumOutputs, 8 GetDesc, 9 CheckInterfaceSupport, 10 GetDesc1
                    IntPtr adapterVtbl = Marshal.ReadIntPtr(pAdapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                        Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size));

                    if (getDesc1(pAdapter, out DxgiAdapterDesc1 desc) >= 0)
                    {
                        // 依實體 AdapterLuid 去重複（防止間接虛擬顯示驅動如 MuMuPlayer / Parsec / DisplayLink 將同一張實體 GPU 重複列舉兩次）
                        var luidKey = (desc.AdapterLuid.LowPart, desc.AdapterLuid.HighPart);
                        if ((luidKey.LowPart != 0 || luidKey.HighPart != 0) && !seenLuids.Add(luidKey))
                        {
                            continue;
                        }

                        string name = (desc.Description ?? string.Empty).Trim();
                        bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0 ||
                                          desc.VendorId == 0x1414 || // Microsoft Basic Render Driver
                                          desc.VendorId == 0 ||
                                          name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) ||
                                          name.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase);

                        GpuVendor vendor = MapPciVendorId(desc.VendorId, name);
                        long dedicatedVram = (long)Math.Min((ulong)long.MaxValue, (ulong)desc.DedicatedVideoMemory);
                        long sharedSysMem = (long)Math.Min((ulong)long.MaxValue, (ulong)desc.SharedSystemMemory);

                        list.Add(new DxgiGpuAdapterInfo(
                            AdapterIndex: (int)idx,
                            Description: string.IsNullOrWhiteSpace(name) ? $"GPU Adapter {idx}" : name,
                            VendorId: desc.VendorId,
                            DeviceId: desc.DeviceId,
                            Vendor: vendor,
                            DedicatedVideoMemoryBytes: dedicatedVram,
                            SharedSystemMemoryBytes: sharedSysMem,
                            IsSoftware: isSoftware));
                    }
                }
                finally
                {
                    ReleaseCom(pAdapter);
                }
            }
        }
        catch
        {
            // 若於極端精簡或無頭環境載入 dxgi.dll 失敗，回傳空清單交由保底流程探測
        }
        finally
        {
            if (pFactory != IntPtr.Zero)
            {
                ReleaseCom(pFactory);
            }
        }

        return list;
    }

    /// <summary>
    /// 透過系統顯示卡類別登錄檔極速讀取已安裝 GPU 的驅動程式版本指紋（無需啟動 WMI 服務，耗時 < 1ms）
    /// </summary>
    public static List<string> ReadDisplayDriverVersionsFast()
    {
        var versions = new List<string>();
        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}",
                writable: false);
            if (classKey == null)
                return versions;

            foreach (string subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsAsciiDigit))
                    continue;

                try
                {
                    using RegistryKey? devKey = classKey.OpenSubKey(subName, writable: false);
                    string? desc = devKey?.GetValue("DriverDesc")?.ToString()?.Trim();
                    string? ver = devKey?.GetValue("DriverVersion")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(ver))
                    {
                        string entry = string.IsNullOrWhiteSpace(desc) ? ver : $"{desc}={ver}";
                        if (!versions.Contains(entry, StringComparer.OrdinalIgnoreCase))
                        {
                            versions.Add(entry);
                        }
                    }
                }
                catch
                {
                    // 單一機碼無權限時略過
                }
            }
        }
        catch
        {
            // Ignore
        }

        return versions;
    }

    private static GpuVendor MapPciVendorId(uint vendorId, string description) => vendorId switch
    {
        0x8086 => GpuVendor.Intel,
        0x10DE => GpuVendor.Nvidia,
        0x1002 or 0x1022 => GpuVendor.Amd,
        0x5143 or 0x4D4F or 0x17CB => GpuVendor.Qualcomm,
        _ => InferVendorFromName(description)
    };

    private static GpuVendor InferVendorFromName(string name)
    {
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return GpuVendor.Intel;
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return GpuVendor.Nvidia;
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return GpuVendor.Amd;
        if (name.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) || name.Contains("Adreno", StringComparison.OrdinalIgnoreCase)) return GpuVendor.Qualcomm;
        return GpuVendor.MicrosoftDirectX;
    }

    private static void ReleaseCom(IntPtr pUnk)
    {
        if (pUnk == IntPtr.Zero) return;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(pUnk);
            var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(
                Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
            release(pUnk);
        }
        catch
        {
            // Ignore
        }
    }

    private static string CollapseWhitespace(string input)
    {
        Span<char> buf = input.Length <= 256 ? stackalloc char[input.Length] : new char[input.Length];
        int w = 0;
        bool prevSpace = false;
        foreach (char c in input)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && w > 0)
                {
                    buf[w++] = ' ';
                    prevSpace = true;
                }
            }
            else
            {
                buf[w++] = c;
                prevSpace = false;
            }
        }
        if (w > 0 && buf[w - 1] == ' ') w--;
        return new string(buf[..w]);
    }
}
