using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace YT8KBox.Core.Services;

/// <summary>
/// 受控安全包裝之 Win32 VirtualAlloc 控點（取代直接於 MemoryManager&lt;T&gt; 撰寫 Finalizer，徹底消除 CA2015 風險並確保 100% 不洩漏原生分頁）
/// </summary>
internal sealed class SafeVirtualAllocHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    private SafeVirtualAllocHandle() : base(ownsHandle: true) { }

    public static SafeVirtualAllocHandle? TryAllocate(int byteLength)
    {
        if (byteLength <= 0)
            return null;

        IntPtr ptr = VirtualAlloc(IntPtr.Zero, (nuint)byteLength, MemCommit | MemReserve, PageReadWrite);
        if (ptr == IntPtr.Zero)
            return null;

        var h = new SafeVirtualAllocHandle();
        h.SetHandle(ptr);
        return h;
    }

    public IntPtr RawPointer => IsInvalid || IsClosed ? IntPtr.Zero : handle;

    protected override bool ReleaseHandle()
    {
        return VirtualFree(handle, 0, MemRelease);
    }
}

/// <summary>
/// 直接向 Windows 核心配置與歸還之非受控實體分頁區塊（Win32 VirtualAlloc / VirtualFree）：
/// 1. 完全繞過 .NET Managed LOH（大型物件堆積），徹底消除數十 GB 切片造成之 LOH 碎片化、GC 停頓與釋放後不歸還 Windows Commit Charge（99 GB Private Bytes 膨脹）問題！
/// 2. 釋放時立即呼叫 VirtualFree(MEM_RELEASE)，於微秒級 100% 即刻歸還實體記憶體與 OS Commit Charge 給作業系統。
/// </summary>
internal sealed unsafe class NativeVirtualMemoryBlock : MemoryManager<byte>
{
    private SafeVirtualAllocHandle? _handle;

    public int Capacity { get; }
    public long CommittedBytes { get; }

    private NativeVirtualMemoryBlock(SafeVirtualAllocHandle handle, int capacity)
    {
        _handle = handle;
        Capacity = capacity;
        CommittedBytes = (capacity + 4095L) & ~4095L;
    }

    public static NativeVirtualMemoryBlock? TryAllocate(int byteLength)
    {
        SafeVirtualAllocHandle? h = SafeVirtualAllocHandle.TryAllocate(byteLength);
        return h != null ? new NativeVirtualMemoryBlock(h, byteLength) : null;
    }

    public override Span<byte> GetSpan()
    {
        SafeVirtualAllocHandle? h = Volatile.Read(ref _handle);
        IntPtr p = h?.RawPointer ?? IntPtr.Zero;
        if (p == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeVirtualMemoryBlock));
        return new Span<byte>((void*)p, Capacity);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        SafeVirtualAllocHandle? h = Volatile.Read(ref _handle);
        IntPtr p = h?.RawPointer ?? IntPtr.Zero;
        if (p == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeVirtualMemoryBlock));
        if ((uint)elementIndex > (uint)Capacity)
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        return new MemoryHandle((byte*)p + elementIndex);
    }

    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
        SafeVirtualAllocHandle? h = Interlocked.Exchange(ref _handle, null);
        h?.Dispose();
    }
}

/// <summary>
/// 順序寫入原生 VirtualAlloc 分塊之零配置二進位寫入器（供純 C# fMP4 封裝直接寫入原生記憶體，完全繞過 Managed LOH）
/// </summary>
public sealed class NativeRamBlobWriter
{
    private readonly NativeVirtualMemoryBlock[] _blocks;
    private readonly int _blockSize;
    private readonly long _totalLength;
    private long _position;

    public long Position => _position;

    internal NativeRamBlobWriter(NativeVirtualMemoryBlock[] blocks, int blockSize, long totalLength)
    {
        _blocks = blocks;
        _blockSize = blockSize;
        _totalLength = totalLength;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        if (_position + data.Length > _totalLength)
            throw new InvalidOperationException("NativeRamBlobWriter 寫入超出預先配置總長度。");

        int offset = 0;
        while (offset < data.Length)
        {
            int blockIdx = (int)(_position / _blockSize);
            int blockOff = (int)(_position % _blockSize);
            NativeVirtualMemoryBlock blk = _blocks[blockIdx];
            int chunk = Math.Min(blk.Capacity - blockOff, data.Length - offset);
            data.Slice(offset, chunk).CopyTo(blk.GetSpan().Slice(blockOff, chunk));
            GC.KeepAlive(blk);
            offset += chunk;
            _position += chunk;
        }
    }

    public bool CopyFromBlob(ChunkedRamBlob source, long sourceOffset, long count)
    {
        if (count <= 0)
            return true;
        if (_position + count > _totalLength || sourceOffset < 0 || sourceOffset + count > source.Length)
            return false;

        long remaining = count;
        long srcCursor = sourceOffset;
        while (remaining > 0)
        {
            int blockIdx = (int)(_position / _blockSize);
            int blockOff = (int)(_position % _blockSize);
            NativeVirtualMemoryBlock blk = _blocks[blockIdx];
            int chunk = (int)Math.Min(blk.Capacity - blockOff, remaining);
            int got = source.ReadAt(srcCursor, blk.GetSpan().Slice(blockOff, chunk));
            GC.KeepAlive(blk);
            if (got != chunk)
                return false;
            srcCursor += chunk;
            _position += chunk;
            remaining -= chunk;
        }
        return true;
    }
}

/// <summary>
/// 具原子參考計數安全保護之大記憶體切片租約；呼叫端透過 using 持有期間確保底層 VirtualAlloc 記憶體不被並行回收，結束即安全歸還參考。
/// </summary>
public sealed class RamBlobLease : IDisposable
{
    private ChunkedRamBlob? _blob;

    public ChunkedRamBlob Blob => _blob ?? throw new ObjectDisposedException(nameof(RamBlobLease));

    internal RamBlobLease(ChunkedRamBlob blob)
    {
        _blob = blob;
    }

    public void Dispose()
    {
        ChunkedRamBlob? b = Interlocked.Exchange(ref _blob, null);
        b?.ReleaseRef();
    }
}

/// <summary>
/// 突破 .NET 單一 byte[] 2 GiB 上限且完全脫離 .NET GC LOH 的原生分塊記憶體二進位物件：
/// 1. 每個區塊預設 4 MiB（以 Win32 VirtualAlloc 配置），可輕鬆於記憶體中容納 5~40+ GB 單一 8K 影片切片並支援 O(1) 隨機位移讀取與零複製 HTTP Range 串流。
/// 2. 內建原子參考計數 (TryAddRef / ReleaseRef)，當所有擁有者與 HTTP 讀取端釋放完成，即刻執行 VirtualFree(MEM_RELEASE) 100% 歸還 Windows 實體記憶體與 Commit Charge！
/// </summary>
public sealed class ChunkedRamBlob
{
    public const int DefaultBlockSize = 4 * 1024 * 1024; // 4 MiB

    private readonly NativeVirtualMemoryBlock[] _blocks;
    private readonly int _blockSize;
    private int _accountingReleased;
    private int _refCount = 1;

    public long Length { get; }
    public long AllocatedBytes { get; }
    public long CreatedSequence { get; }

    internal bool TryMarkAccountingReleased() => Interlocked.Exchange(ref _accountingReleased, 1) == 0;

    internal bool TryAddRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refCount);
            if (cur <= 0)
                return false;
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                return true;
        }
    }

    internal void ReleaseRef()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            foreach (NativeVirtualMemoryBlock blk in _blocks)
            {
                ((IDisposable)blk).Dispose();
            }
        }
    }

    internal ChunkedRamBlob(NativeVirtualMemoryBlock[] blocks, int blockSize, long length, long allocatedBytes, long createdSequence)
    {
        _blocks = blocks;
        _blockSize = blockSize;
        Length = length;
        AllocatedBytes = allocatedBytes;
        CreatedSequence = createdSequence;
    }

    internal static ChunkedRamBlob FromSingleNativeBlock(NativeVirtualMemoryBlock block, long length, long createdSequence = 0) =>
        new([block], Math.Max(1, (int)Math.Min(int.MaxValue, Math.Max(length, block.Capacity))), length, block.CommittedBytes, createdSequence);

    /// <summary>
    /// 精準隨機讀取任意位移區間（供純 C# ISO-BMFF / fMP4 時長解析與批次片段切分零配置呼叫）
    /// </summary>
    public int ReadAt(long position, Span<byte> destination)
    {
        if (position < 0 || position >= Length || destination.IsEmpty)
            return 0;

        int toRead = (int)Math.Min(destination.Length, Length - position);
        int copied = 0;
        long cursor = position;

        while (copied < toRead)
        {
            int blockIdx = (int)(cursor / _blockSize);
            int blockOff = (int)(cursor % _blockSize);
            NativeVirtualMemoryBlock blk = _blocks[blockIdx];
            int avail = Math.Min(blk.Capacity - blockOff, toRead - copied);
            if (avail <= 0)
                break;

            blk.GetSpan().Slice(blockOff, avail).CopyTo(destination.Slice(copied, avail));
            GC.KeepAlive(blk);
            copied += avail;
            cursor += avail;
        }

        return copied;
    }

    /// <summary>
    /// 零中介複製直接將指定位元組範圍串流輸出至網路或磁碟串流（供本機 HTTP 206 Range 伺服器與順序落盤共用）
    /// </summary>
    public async Task WriteRangeToStreamAsync(Stream target, long startOffset, long count, CancellationToken ct)
    {
        if (count <= 0 || startOffset < 0 || startOffset >= Length)
            return;

        long remaining = Math.Min(count, Length - startOffset);
        long cursor = startOffset;
        const int MaxWriteSlice = 512 * 1024; // 512 KiB 網路切片兼顧高吞吐與低延遲

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int blockIdx = (int)(cursor / _blockSize);
            int blockOff = (int)(cursor % _blockSize);
            NativeVirtualMemoryBlock blk = _blocks[blockIdx];
            int chunk = (int)Math.Min(Math.Min(blk.Capacity - blockOff, remaining), MaxWriteSlice);
            if (chunk <= 0)
                break;

            await target.WriteAsync(blk.Memory.Slice(blockOff, chunk), ct).ConfigureAwait(false);
            cursor += chunk;
            remaining -= chunk;
        }
    }

    /// <summary>
    /// 以順序緩衝區將本原生記憶體切片高速一次寫出至指定檔案（供滿載溢流與暫停安全落盤使用）
    /// </summary>
    public async Task WriteToFileAsync(string destPath, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(dir));

        using var fs = PortableEnvironment.OpenExtendedFileStream(
            destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        long remaining = Length;
        for (int i = 0; i < _blocks.Length && remaining > 0; i++)
        {
            ct.ThrowIfCancellationRequested();
            int toWrite = (int)Math.Min(_blocks[i].Capacity, remaining);
            await fs.WriteAsync(_blocks[i].Memory.Slice(0, toWrite), ct).ConfigureAwait(false);
            remaining -= toWrite;
        }
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// 大記憶體零 SSD 寫入切片暫存池 ＋ 內嵌超高速本機 Loopback HTTP/1.1 Range 媒體伺服器：
/// 1. 讓 FFmpeg 編碼輸出（照片、影片、錄音與共用靜音模板）透過 pipe:1 (-movflags +frag_keyframe+delay_moov+default_base_moof)
///    直接寫入受控分塊 RAM 緩衝池（全程 0 Bytes SSD 中繼寫入！）。
/// 2. 動態追蹤系統可用實體記憶體與 Windows Commit Charge (GlobalMemoryStatusEx)，嚴格保留系統與 GPU 餘裕（如 128 GB 主機啟用最高 72 GiB、保留 ≥18 GiB 防 Windows Swap 寫入 pagefile.sys 或 Commit 耗盡）。
/// 3. 內嵌純 .NET 本機 127.0.0.1 HTTP/1.1 Range 伺服器（具隨機會話權杖保護），支援 FFmpeg concat 無損直接由記憶體合併落地為最終 Part 影片（達成 1.0× 寫入零 SSD 中繼檔！）。
/// 4. 單一大型影片若於編碼中途觸頂記憶體水位，可即時無縫順序溢流寫出至磁碟暫存檔，絕不中斷編碼或引發 OOM。
/// </summary>
public sealed class RamSegmentStore : IDisposable
{
    private readonly ConcurrentDictionary<string, ChunkedRamBlob> _segments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ChunkedRamBlob> _transients = new(StringComparer.OrdinalIgnoreCase);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _serverCts = new();
    private readonly Task _acceptLoopTask;
    private readonly string _sessionToken;

    private long _usedBytes;
    private long _totalSavedSsdWriteBytes;
    private long _totalSpilledToDiskBytes;
    private long _sequenceCounter;
    private long _lastSysMemCheckTick;
    private long _cachedAvailPhysicalBytes;
    private int _spillOccurredSinceLastDrain;
    private int _disposed;

    public int Port { get; }
    public long TotalSystemMemoryBytes { get; }
    public long MaxBudgetBytes { get; }
    public long HighWatermarkBytes { get; }
    public long MinSystemAvailableHeadroomBytes { get; }
    public long UsedBytes => Math.Max(0L, Interlocked.Read(ref _usedBytes));
    public long TotalSavedSsdWriteBytes => Interlocked.Read(ref _totalSavedSsdWriteBytes);
    public long TotalSpilledToDiskBytes => Interlocked.Read(ref _totalSpilledToDiskBytes);
    public int SegmentCount => _segments.Count;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public bool HasRecentSpillPressure => Volatile.Read(ref _spillOccurredSinceLastDrain) != 0;

    /// <summary>
    /// 檢查 RAM 暫存池是否已達自動直出成卷或順序落盤水位（僅於池內確實常駐切片時才為 true，避免空池誤觸發等待）：
    /// 1. 已達 80% 預算水位；
    /// 2. 剛發生過大型影片中途溢流落盤（代表剩餘 RAM 已不足容納下一部大影片，須立即釋放既有 RAM 常駐切片騰出完整空間！）；
    /// 3. 系統可用實體記憶體或 Windows Commit Charge 逼近防 Swap 保護線。
    /// </summary>
    public bool IsHighWatermarkReached
    {
        get
        {
            if (IsDisposed || _segments.IsEmpty)
                return false;
            if (UsedBytes >= HighWatermarkBytes)
                return true;
            if (Volatile.Read(ref _spillOccurredSinceLastDrain) != 0)
                return true;

            long avail = GetCachedEffectiveAvailableBytes();
            return avail > 0 && avail < MinSystemAvailableHeadroomBytes + (4L * 1024L * 1024L * 1024L);
        }
    }

    public void ClearSpillPressureFlag() => Interlocked.Exchange(ref _spillOccurredSinceLastDrain, 0);

    public void InvalidateSystemMemoryCache() => Volatile.Write(ref _lastSysMemCheckTick, 0);

    /// <summary>
    /// 檢查目前是否仍有足夠實體記憶體與 Windows Commit 餘裕可接納新的直入記憶體轉碼輸出
    /// </summary>
    public bool HasHeadroomForNewWork(long minRequiredBytes = 64L * 1024L * 1024L)
    {
        if (IsDisposed)
            return false;
        long effectiveRequired = Math.Min(minRequiredBytes, Math.Max(1L * 1024L * 1024L, MaxBudgetBytes / 8));
        if (UsedBytes + effectiveRequired > MaxBudgetBytes)
            return false;

        long avail = GetCachedEffectiveAvailableBytes();
        return avail <= 0 || avail >= MinSystemAvailableHeadroomBytes + effectiveRequired;
    }

    private RamSegmentStore(long totalSystemRamBytes, long maxBudgetBytes, long minHeadroomBytes)
    {
        TotalSystemMemoryBytes = totalSystemRamBytes;
        MaxBudgetBytes = maxBudgetBytes;
        // 預留 20% 飛行緩衝跑道（128GB 主機 72 GiB 上限 -> 57.6 GiB 觸發直出或順序落盤，留 14.4 GiB 給並行 GPU 影片絕不中途溢流！）
        HighWatermarkBytes = Math.Max(1L * 1024L * 1024L, (long)(maxBudgetBytes * 0.80));
        MinSystemAvailableHeadroomBytes = minHeadroomBytes;

        byte[] tok = RandomNumberGenerator.GetBytes(16);
        _sessionToken = Convert.ToHexString(tok).ToLowerInvariant();

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(backlog: 128);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoopTask = Task.Run(AcceptLoopAsync);

        var (_, availNow) = PortableEnvironment.GetSystemMemoryStatusBytes();
        Volatile.Write(ref _cachedAvailPhysicalBytes, availNow);
        Volatile.Write(ref _lastSysMemCheckTick, Environment.TickCount64);
    }

    /// <summary>
    /// 依系統實體總記憶體與即時可用實體／Commit 記憶體自動建立最佳化的零中繼寫入大記憶體切片暫存池：
    /// - >= 112 GiB（如 128 GB 主機）：上限 72 GiB（水位 57.6 GiB），永久保留 ≥18 GiB 實體與 Commit 餘裕防 Swap / OOM
    /// - >= 88 GiB（如 96 GB 主機）：上限 52 GiB，保留 ≥14 GiB
    /// - >= 56 GiB（如 64 GB 主機）：上限 30 GiB，保留 ≥12 GiB
    /// - >= 28 GiB（如 32 GB 主機）：上限 12 GiB，保留 ≥8 GiB
    /// - < 28 GiB：停用以確保低記憶體機型零 OOM / 零 pagefile 抖動
    /// </summary>
    public static RamSegmentStore? CreateAdaptive(long totalRamBytes)
    {
        var (sysTotal, sysSafeAvail) = PortableEnvironment.GetSystemMemoryStatusBytes();
        long effectiveTotal = Math.Max(totalRamBytes, sysTotal);
        long effectiveAvail = sysSafeAvail > 0 ? sysSafeAvail : effectiveTotal / 2;

        (long tierBudget, long minHeadroom) = effectiveTotal switch
        {
            >= 112L * 1024L * 1024L * 1024L => (72L * 1024L * 1024L * 1024L, 18L * 1024L * 1024L * 1024L),
            >= 88L * 1024L * 1024L * 1024L => (52L * 1024L * 1024L * 1024L, 14L * 1024L * 1024L * 1024L),
            >= 56L * 1024L * 1024L * 1024L => (30L * 1024L * 1024L * 1024L, 12L * 1024L * 1024L * 1024L),
            >= 28L * 1024L * 1024L * 1024L => (12L * 1024L * 1024L * 1024L, 8L * 1024L * 1024L * 1024L),
            _ => (0L, 0L)
        };

        if (tierBudget <= 0)
            return null;

        long safeStartCap = Math.Max(0L, effectiveAvail - minHeadroom);
        long finalBudget = Math.Min(tierBudget, safeStartCap);
        if (finalBudget < 2L * 1024L * 1024L * 1024L)
            return null;

        try
        {
            return new RamSegmentStore(effectiveTotal, finalBudget, minHeadroom);
        }
        catch
        {
            // 若受限環境禁止本機 Loopback Socket，平順退回傳統磁碟快取
            return null;
        }
    }

    /// <summary>
    /// 建立指定容量上限的實例（供自動化整合測試驗證滿水位自動直出與溢流落盤保護）
    /// </summary>
    public static RamSegmentStore? CreateWithCustomBudget(long maxBudgetBytes, long minHeadroomBytes = 2L * 1024L * 1024L * 1024L)
    {
        if (maxBudgetBytes < 4L * 1024L * 1024L)
            return null;

        var (sysTotal, _) = PortableEnvironment.GetSystemMemoryStatusBytes();
        try
        {
            return new RamSegmentStore(sysTotal > 0 ? sysTotal : maxBudgetBytes * 2, maxBudgetBytes, minHeadroomBytes);
        }
        catch
        {
            return null;
        }
    }

    public string BuildSegmentHttpUrl(string segmentFileName) =>
        $"http://127.0.0.1:{Port}/r/{_sessionToken}/seg/{Uri.EscapeDataString(segmentFileName)}";

    public string BuildTransientHttpUrl(string transientKey) =>
        $"http://127.0.0.1:{Port}/r/{_sessionToken}/tmp/{Uri.EscapeDataString(transientKey)}";

    public bool ContainsSegment(string segmentFileName) =>
        !IsDisposed && _segments.ContainsKey(segmentFileName);

    public bool TryLeaseSegment(string segmentFileName, out RamBlobLease? lease)
    {
        lease = null;
        if (IsDisposed)
            return false;

        if (_segments.TryGetValue(segmentFileName, out ChunkedRamBlob? blob) && blob.TryAddRef())
        {
            lease = new RamBlobLease(blob);
            return true;
        }
        return false;
    }

    public bool TryLeaseTransient(string transientKey, out RamBlobLease? lease)
    {
        lease = null;
        if (IsDisposed)
            return false;

        if (_transients.TryGetValue(transientKey, out ChunkedRamBlob? blob) && blob.TryAddRef())
        {
            lease = new RamBlobLease(blob);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 直接配置精準長度的原生 Win32 VirtualAlloc 分塊並以零 LOH 配置寫入器填入位元組（供純 C# PureFmp4Muxer 零子程序音畫封裝使用）。
    /// 若空間不足或寫入過程發生例外，自動完整 VirtualFree 並歸還配額。
    /// </summary>
    public ChunkedRamBlob? TryCreateBlobDirect(long exactTotalBytes, Func<NativeRamBlobWriter, bool> writerCallback)
    {
        if (IsDisposed || exactTotalBytes <= 0)
            return null;

        int fullBlocks = (int)(exactTotalBytes / ChunkedRamBlob.DefaultBlockSize);
        int tailBytes = (int)(exactTotalBytes % ChunkedRamBlob.DefaultBlockSize);
        int blockCount = fullBlocks + (tailBytes > 0 ? 1 : 0);
        if (blockCount <= 0)
            return null;

        long totalCommitted = (long)fullBlocks * ((ChunkedRamBlob.DefaultBlockSize + 4095L) & ~4095L) +
                              (tailBytes > 0 ? ((tailBytes + 4095L) & ~4095L) : 0L);

        if (!TryReserveBytes(totalCommitted))
            return null;

        var blocks = new NativeVirtualMemoryBlock[blockCount];
        long actualCommitted = 0L;
        int allocatedCount = 0;

        void FreeAllocated()
        {
            for (int i = 0; i < allocatedCount; i++)
            {
                ((IDisposable)blocks[i]).Dispose();
            }
            ReleaseReservedBytes(totalCommitted);
            InvalidateSystemMemoryCache();
        }

        try
        {
            for (int i = 0; i < blockCount; i++)
            {
                int sz = (i < fullBlocks) ? ChunkedRamBlob.DefaultBlockSize : tailBytes;
                NativeVirtualMemoryBlock? blk = NativeVirtualMemoryBlock.TryAllocate(sz);
                if (blk == null)
                {
                    FreeAllocated();
                    return null;
                }
                blocks[i] = blk;
                actualCommitted += blk.CommittedBytes;
                allocatedCount++;
            }

            int blockSize = blockCount == 1
                ? (int)exactTotalBytes
                : ChunkedRamBlob.DefaultBlockSize;

            var writer = new NativeRamBlobWriter(blocks, blockSize, exactTotalBytes);
            if (!writerCallback(writer) || writer.Position != exactTotalBytes)
            {
                FreeAllocated();
                return null;
            }

            long seq = Interlocked.Increment(ref _sequenceCounter);
            return new ChunkedRamBlob(blocks, blockSize, exactTotalBytes, actualCommitted, seq);
        }
        catch
        {
            FreeAllocated();
            return null;
        }
    }

    public bool TryGetSegmentUrl(string segmentFileName, out string? url)
    {
        if (!IsDisposed && _segments.ContainsKey(segmentFileName))
        {
            url = BuildSegmentHttpUrl(segmentFileName);
            return true;
        }
        url = null;
        return false;
    }

    public bool TryGetTransientUrl(string transientKey, out string? url)
    {
        if (!IsDisposed && _transients.ContainsKey(transientKey))
        {
            url = BuildTransientHttpUrl(transientKey);
            return true;
        }
        url = null;
        return false;
    }

    private void ReleaseOwnedBlob(ChunkedRamBlob? blob)
    {
        if (blob != null && blob.TryMarkAccountingReleased())
        {
            Interlocked.Add(ref _usedBytes, -blob.AllocatedBytes);
            blob.ReleaseRef();
            InvalidateSystemMemoryCache();
        }
    }

    /// <summary>
    /// 儲存已完成編碼的切片於大記憶體暫存池（已由建置器計入 UsedBytes 的 blob 請傳入 alreadyReserved=true）
    /// </summary>
    public string PutSegment(string segmentFileName, ChunkedRamBlob blob, bool alreadyReserved = true)
    {
        if (!alreadyReserved)
        {
            Interlocked.Add(ref _usedBytes, blob.AllocatedBytes);
        }

        if (IsDisposed)
        {
            ReleaseOwnedBlob(blob);
            throw new ObjectDisposedException(nameof(RamSegmentStore));
        }

        _segments.AddOrUpdate(segmentFileName, blob, (_, old) =>
        {
            ReleaseOwnedBlob(old);
            return blob;
        });

        if (IsDisposed)
        {
            RemoveSegment(segmentFileName);
            throw new ObjectDisposedException(nameof(RamSegmentStore));
        }

        Interlocked.Add(ref _totalSavedSsdWriteBytes, blob.Length);
        return BuildSegmentHttpUrl(segmentFileName);
    }

    /// <summary>
    /// 儲存暫態中繼資料（例如照片 Micro-GOP 種子、共用靜音模板、標準化錄音軌），用完即從記憶體移除並 VirtualFree，0 Bytes 寫入 SSD！
    /// </summary>
    public string PutTransient(string transientKey, ChunkedRamBlob blob, bool alreadyReserved = true)
    {
        if (!alreadyReserved)
        {
            Interlocked.Add(ref _usedBytes, blob.AllocatedBytes);
        }

        if (IsDisposed)
        {
            ReleaseOwnedBlob(blob);
            throw new ObjectDisposedException(nameof(RamSegmentStore));
        }

        _transients.AddOrUpdate(transientKey, blob, (_, old) =>
        {
            ReleaseOwnedBlob(old);
            return blob;
        });

        if (IsDisposed)
        {
            RemoveTransient(transientKey);
            throw new ObjectDisposedException(nameof(RamSegmentStore));
        }

        Interlocked.Add(ref _totalSavedSsdWriteBytes, blob.Length);
        return BuildTransientHttpUrl(transientKey);
    }

    public long RemoveSegment(string segmentFileName)
    {
        if (_segments.TryRemove(segmentFileName, out ChunkedRamBlob? removed))
        {
            long len = removed.Length;
            ReleaseOwnedBlob(removed);
            return len;
        }
        return 0L;
    }

    public long RemoveTransient(string transientKey)
    {
        if (_transients.TryRemove(transientKey, out ChunkedRamBlob? removed))
        {
            long len = removed.Length;
            ReleaseOwnedBlob(removed);
            return len;
        }
        return 0L;
    }

    /// <summary>
    /// 安全歸還尚未登錄至 _segments/_transients 的暫時分塊記憶體物件（具冪等保護並立即呼叫 VirtualFree）
    /// </summary>
    public void ReleaseUnregisteredBlob(ChunkedRamBlob? blob) => ReleaseOwnedBlob(blob);

    public void RecordSpilledBytes(long bytes, bool markSpillPressure = true)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _totalSpilledToDiskBytes, bytes);
            if (markSpillPressure)
            {
                Interlocked.Exchange(ref _spillOccurredSinceLastDrain, 1);
            }
        }
    }

    /// <summary>
    /// 取得目前常駐於 RAM 的所有切片名稱（依建立先後順序排序，供滿載順序落盤或暫停保護逐筆安全租約落盤使用）
    /// </summary>
    public List<string> GetOrderedSegmentNamesSnapshot() =>
        _segments
            .Select(kv => (Name: kv.Key, Seq: kv.Value.CreatedSequence))
            .OrderBy(x => x.Seq)
            .Select(x => x.Name)
            .ToList();

    /// <summary>
    /// 由於所有切片皆已改用 Win32 VirtualFree 瞬間歸還作業系統，此處僅刷新系統可用記憶體快取（不再觸發會卡頓的阻塞式 LOH GC）
    /// </summary>
    public void NotifyBulkMemoryFreed(bool aggressive = false)
    {
        InvalidateSystemMemoryCache();
        if (aggressive)
        {
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        }
    }

    /// <summary>
    /// 將單一 FFmpeg 二進位串流 (pipe:1) 直接收入原生 VirtualAlloc 分塊 RAM；若中途記憶體逼近防 Swap 上限，
    /// 立即無縫順序落盤至 spillDiskPath 並即刻呼叫 VirtualFree 歸還所有已配置 RAM，確保長影片編碼絕不中斷、不洩漏、不 OOM！
    /// </summary>
    public async Task<(ChunkedRamBlob? RamBlob, string? SpilledDiskPath, long TotalBytes)> CaptureStreamToRamOrSpillAsync(
        Stream sourceStream,
        string? spillDiskPath,
        CancellationToken ct,
        bool allowSpillToDisk = true)
    {
        var blocks = new List<NativeVirtualMemoryBlock>();
        NativeVirtualMemoryBlock? activeBlock = null;
        long reservedBytes = 0L;
        long totalBytes = 0L;
        FileStream? spillFs = null;
        byte[]? spillCopyBuf = null;
        bool spilled = false;

        void FreeAllNativeBlocks()
        {
            if (activeBlock != null)
            {
                ((IDisposable)activeBlock).Dispose();
                activeBlock = null;
            }
            foreach (NativeVirtualMemoryBlock b in blocks)
            {
                ((IDisposable)b).Dispose();
            }
            blocks.Clear();
            if (reservedBytes > 0)
            {
                ReleaseReservedBytes(reservedBytes);
                reservedBytes = 0;
            }
            InvalidateSystemMemoryCache();
        }

        FileStream OpenSpillFileEnsureDir(string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(dir));
            return PortableEnvironment.OpenExtendedFileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        try
        {
            int activeFilled = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (spilled)
                {
                    spillCopyBuf ??= ArrayPool<byte>.Shared.Rent(1024 * 1024);
                    int r = await sourceStream.ReadAsync(spillCopyBuf.AsMemory(0, spillCopyBuf.Length), ct).ConfigureAwait(false);
                    if (r <= 0)
                        break;
                    await spillFs!.WriteAsync(spillCopyBuf.AsMemory(0, r), ct).ConfigureAwait(false);
                    totalBytes += r;
                    continue;
                }

                if (activeBlock == null)
                {
                    // 首塊先嘗試 256 KiB 小緩衝（避免小型照片種子/靜音檔白配置 4 MiB），超過首塊後一律改用 4 MiB 標準區塊！
                    int nextAllocSize = blocks.Count == 0 ? 256 * 1024 : ChunkedRamBlob.DefaultBlockSize;
                    long nextCommitted = (nextAllocSize + 4095L) & ~4095L;
                    if (TryReserveBytes(nextCommitted))
                    {
                        activeBlock = NativeVirtualMemoryBlock.TryAllocate(nextAllocSize);
                        if (activeBlock != null)
                        {
                            reservedBytes += activeBlock.CommittedBytes;
                            activeFilled = 0;
                        }
                        else
                        {
                            ReleaseReservedBytes(nextCommitted);
                        }
                    }

                    if (activeBlock == null)
                    {
                        if (!allowSpillToDisk || string.IsNullOrWhiteSpace(spillDiskPath))
                        {
                            throw new InsufficientMemoryException("大記憶體切片暫存池已達上限或系統可用 Commit 不足。");
                        }

                        // 即時無縫溢流落盤：將目前已緩衝區塊一次順序寫入 spillDiskPath 並即刻 VirtualFree 釋放 RAM！
                        spillFs = OpenSpillFileEnsureDir(spillDiskPath);
                        foreach (NativeVirtualMemoryBlock blk in blocks)
                        {
                            await spillFs.WriteAsync(blk.Memory.Slice(0, blk.Capacity), ct).ConfigureAwait(false);
                        }
                        FreeAllNativeBlocks();
                        spilled = true;
                        continue;
                    }
                }

                int read = await sourceStream.ReadAsync(
                    activeBlock.Memory.Slice(activeFilled, activeBlock.Capacity - activeFilled), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                activeFilled += read;
                totalBytes += read;

                if (activeFilled == activeBlock.Capacity)
                {
                    if (blocks.Count == 0 && activeBlock.Capacity < ChunkedRamBlob.DefaultBlockSize)
                    {
                        // 首塊 256 KiB 滿載 -> 升級為標準 4 MiB 首塊，確保所有區塊大小一致以便 O(1) 隨機位移索引！
                        long promoteCommitted = (ChunkedRamBlob.DefaultBlockSize + 4095L) & ~4095L;
                        if (TryReserveBytes(promoteCommitted))
                        {
                            NativeVirtualMemoryBlock? promoted = NativeVirtualMemoryBlock.TryAllocate(ChunkedRamBlob.DefaultBlockSize);
                            if (promoted != null)
                            {
                                activeBlock.GetSpan().Slice(0, activeFilled).CopyTo(promoted.GetSpan());
                                long oldCommitted = activeBlock.CommittedBytes;
                                ((IDisposable)activeBlock).Dispose();
                                ReleaseReservedBytes(oldCommitted);
                                reservedBytes = reservedBytes - oldCommitted + promoted.CommittedBytes;
                                activeBlock = promoted;
                                continue;
                            }
                            ReleaseReservedBytes(promoteCommitted);
                        }

                        // 升級失敗時直接溢流落盤並立即 VirtualFree
                        if (!allowSpillToDisk || string.IsNullOrWhiteSpace(spillDiskPath))
                            throw new InsufficientMemoryException("大記憶體切片暫存池已滿。");

                        spillFs = OpenSpillFileEnsureDir(spillDiskPath);
                        await spillFs.WriteAsync(activeBlock.Memory.Slice(0, activeFilled), ct).ConfigureAwait(false);
                        FreeAllNativeBlocks();
                        activeFilled = 0;
                        spilled = true;
                    }
                    else
                    {
                        blocks.Add(activeBlock);
                        activeBlock = null;
                        activeFilled = 0;
                    }
                }
            }

            if (spilled)
            {
                await spillFs!.FlushAsync(ct).ConfigureAwait(false);
                spillFs.Dispose();
                spillFs = null;
                RecordSpilledBytes(totalBytes);
                return (null, spillDiskPath, totalBytes);
            }

            if (activeBlock != null && activeFilled > 0)
            {
                // 若尾塊空間利用率低於 75%（且至少可省下 64 KiB），改配精準大小並立即 VirtualFree 原大塊以極致節省記憶體！
                long trimmedCommitted = (activeFilled + 4095L) & ~4095L;
                if (activeFilled < (activeBlock.Capacity * 3) / 4 &&
                    activeBlock.CommittedBytes - trimmedCommitted >= 64 * 1024)
                {
                    NativeVirtualMemoryBlock? trimmed = NativeVirtualMemoryBlock.TryAllocate(activeFilled);
                    if (trimmed != null)
                    {
                        activeBlock.GetSpan().Slice(0, activeFilled).CopyTo(trimmed.GetSpan());
                        long diff = activeBlock.CommittedBytes - trimmed.CommittedBytes;
                        ((IDisposable)activeBlock).Dispose();
                        if (diff > 0)
                        {
                            ReleaseReservedBytes(diff);
                            reservedBytes -= diff;
                        }
                        blocks.Add(trimmed);
                    }
                    else
                    {
                        blocks.Add(activeBlock);
                    }
                }
                else
                {
                    blocks.Add(activeBlock);
                }
                activeBlock = null;
            }
            else if (activeBlock != null && activeFilled == 0)
            {
                long oldCommitted = activeBlock.CommittedBytes;
                ((IDisposable)activeBlock).Dispose();
                ReleaseReservedBytes(oldCommitted);
                reservedBytes -= oldCommitted;
                activeBlock = null;
            }

            int blockSize = blocks.Count <= 1
                ? Math.Max(1, (int)Math.Min(int.MaxValue, totalBytes))
                : ChunkedRamBlob.DefaultBlockSize;

            long seq = Interlocked.Increment(ref _sequenceCounter);
            var blob = new ChunkedRamBlob([.. blocks], blockSize, totalBytes, reservedBytes, seq);
            blocks.Clear();
            reservedBytes = 0; // 所有權已轉交給 blob
            return (blob, null, totalBytes);
        }
        catch
        {
            FreeAllNativeBlocks();
            if (spillFs != null)
            {
                try { spillFs.Dispose(); } catch { }
            }
            if (spilled && !string.IsNullOrEmpty(spillDiskPath))
            {
                SegmentTranscoderService.SafeDeleteFile(spillDiskPath);
            }
            throw;
        }
        finally
        {
            if (spillCopyBuf != null)
            {
                ArrayPool<byte>.Shared.Return(spillCopyBuf);
            }
            if (spillFs != null)
            {
                try { spillFs.Dispose(); } catch { }
            }
        }
    }

    public bool TryReserveBytes(long bytes)
    {
        if (IsDisposed || bytes <= 0)
            return false;

        long avail = GetCachedEffectiveAvailableBytes();
        if (avail > 0 && avail < MinSystemAvailableHeadroomBytes + bytes)
            return false;

        while (true)
        {
            long cur = Interlocked.Read(ref _usedBytes);
            long next = cur + bytes;
            if (next > MaxBudgetBytes)
                return false;

            if (Interlocked.CompareExchange(ref _usedBytes, next, cur) == cur)
                return true;
        }
    }

    public void ReleaseReservedBytes(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _usedBytes, -bytes);
        }
    }

    private long GetCachedEffectiveAvailableBytes()
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastSysMemCheckTick);
        if (now - prev >= 100)
        {
            var (_, safeAvail) = PortableEnvironment.GetSystemMemoryStatusBytes();
            Volatile.Write(ref _cachedAvailPhysicalBytes, safeAvail);
            Volatile.Write(ref _lastSysMemCheckTick, now);
            return safeAvail;
        }
        return Volatile.Read(ref _cachedAvailPhysicalBytes);
    }

    #region 內嵌超高速本機 Loopback HTTP/1.1 Range 媒體伺服器

    private async Task AcceptLoopAsync()
    {
        CancellationToken ct = _serverCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.SendBufferSize = 512 * 1024;
                using NetworkStream ns = client.GetStream();
                byte[] headerBuf = ArrayPool<byte>.Shared.Rent(16384);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int total = 0;
                        int headerEnd = -1;

                        while (total < headerBuf.Length)
                        {
                            int r = await ns.ReadAsync(headerBuf.AsMemory(total, headerBuf.Length - total), ct).ConfigureAwait(false);
                            if (r <= 0)
                                return;
                            total += r;

                            headerEnd = FindHeaderTerminator(headerBuf.AsSpan(0, total));
                            if (headerEnd >= 0)
                                break;
                        }

                        if (headerEnd < 0)
                            return;

                        string reqText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                        string[] lines = reqText.Split("\r\n", StringSplitOptions.None);
                        if (lines.Length == 0)
                            return;

                        string[] reqLine = lines[0].Split(' ');
                        if (reqLine.Length < 2)
                            return;

                        string method = reqLine[0];
                        string rawTarget = reqLine[1];
                        int qIdx = rawTarget.IndexOf('?');
                        string rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

                        bool closeRequested = false;
                        string? rangeHeader = null;
                        for (int i = 1; i < lines.Length; i++)
                        {
                            string line = lines[i];
                            if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                            {
                                rangeHeader = line[6..].Trim();
                            }
                            else if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) &&
                                     line.Contains("close", StringComparison.OrdinalIgnoreCase))
                            {
                                closeRequested = true;
                            }
                        }

                        if (!TryResolveBlobLease(rawPath, out RamBlobLease? lease) || lease == null)
                        {
                            byte[] nf = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                            await ns.WriteAsync(nf, ct).ConfigureAwait(false);
                            return;
                        }

                        using (lease)
                        {
                            ChunkedRamBlob blob = lease.Blob;
                            long fileLen = blob.Length;
                            long start = 0;
                            long end = fileLen > 0 ? fileLen - 1 : 0;
                            bool isRange = false;
                            bool invalidRange = false;

                            if (!string.IsNullOrEmpty(rangeHeader) &&
                                rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                string spec = rangeHeader[6..].Trim();
                                int comma = spec.IndexOf(',');
                                if (comma >= 0) spec = spec[..comma].Trim();
                                int dash = spec.IndexOf('-');
                                if (dash >= 0)
                                {
                                    string sPart = spec[..dash].Trim();
                                    string ePart = spec[(dash + 1)..].Trim();
                                    isRange = true;

                                    if (string.IsNullOrEmpty(sPart))
                                    {
                                        // bytes=-N (tail N bytes)
                                        if (long.TryParse(ePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) && suffix > 0)
                                        {
                                            start = Math.Max(0, fileLen - suffix);
                                            end = Math.Max(0, fileLen - 1);
                                        }
                                        else
                                        {
                                            invalidRange = true;
                                        }
                                    }
                                    else if (long.TryParse(sPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedStart))
                                    {
                                        start = parsedStart;
                                        if (string.IsNullOrEmpty(ePart))
                                        {
                                            end = Math.Max(0, fileLen - 1);
                                        }
                                        else if (long.TryParse(ePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedEnd))
                                        {
                                            end = Math.Min(fileLen - 1, parsedEnd);
                                        }
                                        else
                                        {
                                            invalidRange = true;
                                        }
                                    }
                                    else
                                    {
                                        invalidRange = true;
                                    }

                                    if (start < 0 || start >= fileLen || end < start)
                                    {
                                        invalidRange = true;
                                    }
                                }
                            }

                            if (invalidRange)
                            {
                                string errHdr = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{fileLen}\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(errHdr), ct).ConfigureAwait(false);
                                if (closeRequested) return;
                                continue;
                            }

                            long contentLen = fileLen == 0 ? 0 : (end - start + 1);
                            string connHdr = closeRequested ? "close" : "keep-alive";
                            string respHdr = isRange
                                ? $"HTTP/1.1 206 Partial Content\r\nContent-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{fileLen}\r\nContent-Length: {contentLen}\r\nConnection: {connHdr}\r\n\r\n"
                                : $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\nContent-Length: {contentLen}\r\nConnection: {connHdr}\r\n\r\n";

                            await ns.WriteAsync(Encoding.ASCII.GetBytes(respHdr), ct).ConfigureAwait(false);

                            if (!method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) && contentLen > 0)
                            {
                                await blob.WriteRangeToStreamAsync(ns, start, contentLen, ct).ConfigureAwait(false);
                            }

                            if (closeRequested)
                                return;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(headerBuf);
                }
            }
            catch
            {
                // FFmpeg 於 Seek/Range 切換時主動關閉連線為正常行為，靜默收尾
            }
        }
    }

    private bool TryResolveBlobLease(string rawPath, out RamBlobLease? lease)
    {
        lease = null;
        string prefix = $"/r/{_sessionToken}/";
        if (!rawPath.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string rest = rawPath[prefix.Length..];
        ChunkedRamBlob? candidate = null;
        if (rest.StartsWith("seg/", StringComparison.Ordinal))
        {
            string key = Uri.UnescapeDataString(rest[4..]);
            _segments.TryGetValue(key, out candidate);
        }
        else if (rest.StartsWith("tmp/", StringComparison.Ordinal))
        {
            string key = Uri.UnescapeDataString(rest[4..]);
            _transients.TryGetValue(key, out candidate);
        }

        if (candidate != null && candidate.TryAddRef())
        {
            lease = new RamBlobLease(candidate);
            return true;
        }
        return false;
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == (byte)'\r' && span[i + 1] == (byte)'\n' &&
                span[i + 2] == (byte)'\r' && span[i + 3] == (byte)'\n')
            {
                return i;
            }
        }
        return -1;
    }

    #endregion

    #region 純 C# 零子程序 ISO-BMFF / fMP4 片段切分與精準時長解析

    /// <summary>
    /// 將熱啟動 GPU 批次輸出的單一 fMP4 (delay_moov + default_base_moof) 直接於原生 VirtualAlloc 記憶體中零 LOH 配置切分為 N 個獨立照片 Micro-GOP 單元：
    /// 每個單元保留 [ftyp][moov] 標頭並將各個 [moof] 內的 mfhd.sequence_number 重設為 1、tfdt.baseMediaDecodeTime 歸零，
    /// 並嚴格核對單元總數與每個單元的 trun 影格數 == expectedUnitFrames，不符時回傳 null 由呼叫端安全退回單張處理。
    /// </summary>
    public List<ChunkedRamBlob>? TrySplitBatchFmp4Units(
        ChunkedRamBlob batchBlob,
        int expectedUnitCount,
        int expectedUnitFrames)
    {
        if (expectedUnitCount <= 0 || expectedUnitFrames <= 0 || batchBlob.Length < 32)
            return null;

        long totalLen = batchBlob.Length;
        long initHeaderLen = -1;
        long pendingMoofStart = -1;
        long pendingMoofLen = 0;
        var units = new List<ChunkedRamBlob>(expectedUnitCount);
        Span<byte> hdr = stackalloc byte[16];

        long pos = 0;
        while (pos + 8 <= totalLen)
        {
            if (batchBlob.ReadAt(pos, hdr[..8]) < 8)
                break;
            if (!DecodeBoxBounds(batchBlob.ReadAt, pos, totalLen, hdr, out long boxSize, out int headerLen, out uint boxType))
                break;

            // 'moov' = 0x6D6F6F76
            if (boxType == 0x6D6F6F76u)
            {
                initHeaderLen = pos + boxSize;
            }
            // 'moof' = 0x6D6F6F66
            else if (boxType == 0x6D6F6F66u)
            {
                pendingMoofStart = pos;
                pendingMoofLen = boxSize;
            }
            // 'mdat' = 0x6D646174
            else if (boxType == 0x6D646174u && pendingMoofStart >= 0 && initHeaderLen > 0)
            {
                long unitLenLong = initHeaderLen + pendingMoofLen + boxSize;
                if (unitLenLong <= 0 || unitLenLong > int.MaxValue)
                {
                    ReleaseUnitList(units);
                    return null;
                }

                int unitLen = (int)unitLenLong;
                long unitCommitted = (unitLen + 4095L) & ~4095L;
                if (!TryReserveBytes(unitCommitted))
                {
                    ReleaseUnitList(units);
                    return null;
                }

                NativeVirtualMemoryBlock? unitBlock = NativeVirtualMemoryBlock.TryAllocate(unitLen);
                if (unitBlock == null)
                {
                    ReleaseReservedBytes(unitCommitted);
                    ReleaseUnitList(units);
                    return null;
                }

                Span<byte> unitSpan = unitBlock.GetSpan();
                int initInt = (int)initHeaderLen;
                int moofInt = (int)pendingMoofLen;
                int mdatInt = (int)boxSize;
                if (batchBlob.ReadAt(0, unitSpan[..initInt]) != initInt ||
                    batchBlob.ReadAt(pendingMoofStart, unitSpan.Slice(initInt, moofInt)) != moofInt ||
                    batchBlob.ReadAt(pos, unitSpan.Slice(initInt + moofInt, mdatInt)) != mdatInt ||
                    !PatchMoofZeroAndVerifySampleCount(unitSpan, initInt, moofInt, expectedUnitFrames))
                {
                    ((IDisposable)unitBlock).Dispose();
                    ReleaseReservedBytes(unitCommitted);
                    ReleaseUnitList(units);
                    return null;
                }

                long seq = Interlocked.Increment(ref _sequenceCounter);
                units.Add(ChunkedRamBlob.FromSingleNativeBlock(unitBlock, unitLen, seq));
                pendingMoofStart = -1;
                pendingMoofLen = 0;
            }

            pos += boxSize;
        }

        if (units.Count != expectedUnitCount)
        {
            ReleaseUnitList(units);
            return null;
        }

        return units;
    }

    private void ReleaseUnitList(List<ChunkedRamBlob> units)
    {
        foreach (ChunkedRamBlob u in units)
        {
            ReleaseUnregisteredBlob(u);
        }
        units.Clear();
    }

    private static bool PatchMoofZeroAndVerifySampleCount(Span<byte> buf, int moofOffset, int moofLen, int expectedFrames)
    {
        int p = moofOffset + 8;
        int end = moofOffset + moofLen;
        int totalTrunSamples = 0;
        bool foundTrun = false;

        while (p + 8 <= end)
        {
            if (!TryReadBoxHeader(buf, p, end, out long boxSizeLong, out int hdrLen, out uint boxType))
                break;

            int boxSize = (int)boxSizeLong;
            if (boxSize < hdrLen || p + boxSize > end)
                break;

            // 'mfhd' = 0x6D666864
            if (boxType == 0x6D666864u && boxSize >= hdrLen + 8)
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(p + hdrLen + 4, 4), 1u);
            }
            // 'traf' = 0x74726166
            else if (boxType == 0x74726166u)
            {
                int tp = p + hdrLen;
                int tEnd = p + boxSize;
                while (tp + 8 <= tEnd)
                {
                    if (!TryReadBoxHeader(buf, tp, tEnd, out long tSizeLong, out int tHdrLen, out uint tType))
                        break;

                    int tSize = (int)tSizeLong;
                    if (tSize < tHdrLen || tp + tSize > tEnd)
                        break;

                    // 'tfdt' = 0x74666474
                    if (tType == 0x74666474u && tSize >= tHdrLen + 8)
                    {
                        byte ver = buf[tp + tHdrLen];
                        if (ver == 1 && tSize >= tHdrLen + 12)
                        {
                            buf.Slice(tp + tHdrLen + 4, 8).Clear();
                        }
                        else
                        {
                            buf.Slice(tp + tHdrLen + 4, 4).Clear();
                        }
                    }
                    // 'trun' = 0x7472756E
                    else if (tType == 0x7472756Eu && tSize >= tHdrLen + 8)
                    {
                        uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(tp + tHdrLen + 4, 4));
                        totalTrunSamples += (int)sampleCount;
                        foundTrun = true;
                    }

                    tp += tSize;
                }
            }

            p += boxSize;
        }

        return foundTrun && totalTrunSamples == expectedFrames;
    }

    private static bool TryReadBoxHeader(ReadOnlySpan<byte> buf, int offset, int limit, out long boxSize, out int headerLen, out uint boxType)
    {
        boxSize = 0;
        headerLen = 8;
        boxType = 0;
        if (offset + 8 > limit)
            return false;

        uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(offset, 4));
        boxType = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(offset + 4, 4));
        if (sz32 == 1)
        {
            if (offset + 16 > limit) return false;
            ulong sz64 = BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(offset + 8, 8));
            if (sz64 < 16 || sz64 > (ulong)(limit - offset)) return false;
            boxSize = (long)sz64;
            headerLen = 16;
            return true;
        }
        if (sz32 == 0)
        {
            boxSize = limit - offset;
            return true;
        }
        if (sz32 < 8 || offset + sz32 > limit)
            return false;
        boxSize = sz32;
        return true;
    }

    /// <summary>
    /// 純 C# 零子程序 ISO-BMFF (.mp4 / .mov / fragmented fMP4) 最大時長解析器：
    /// 同時支援標準 moov(mvhd/mdhd) 與串流分段 fMP4(moov + moof/traf/tfhd/trun)，可直接對 RAM 切片或磁碟檔於 <0.1ms 完成精準計算！
    /// </summary>
    public static bool TryReadIsoBmffMaxDurationSeconds(ChunkedRamBlob blob, out double maxDurationSeconds) =>
        TryReadIsoBmffDurationCore(blob.Length, blob.ReadAt, out maxDurationSeconds, out _, out _);

    public static bool TryReadIsoBmffMaxDurationSeconds(Stream seekableStream, out double maxDurationSeconds) =>
        TryReadIsoBmffDurations(seekableStream, out maxDurationSeconds, out _, out _);

    /// <summary>
    /// 同時解析 ISO-BMFF (.mp4 / .mov / fMP4) 的最大串流時長、視訊軌精準時長與是否為分段 fMP4 (含 moof)：
    /// 供 concat 合併於遇到串流分段 fMP4 時精準寫入 duration 指令，徹底消除 AAC 1024-sample 尾差導致的影格率漂移與 DTS 異常！
    /// </summary>
    public static bool TryReadIsoBmffDurations(
        ChunkedRamBlob blob,
        out double maxDurationSeconds,
        out double videoDurationSeconds,
        out bool isFragmented) =>
        TryReadIsoBmffDurationCore(blob.Length, blob.ReadAt, out maxDurationSeconds, out videoDurationSeconds, out isFragmented);

    public static bool TryReadIsoBmffDurations(
        Stream seekableStream,
        out double maxDurationSeconds,
        out double videoDurationSeconds,
        out bool isFragmented)
    {
        return TryReadIsoBmffDurationCore(
            seekableStream.Length,
            (pos, span) =>
            {
                seekableStream.Position = pos;
                int total = 0;
                while (total < span.Length)
                {
                    int r = seekableStream.Read(span[total..]);
                    if (r <= 0) break;
                    total += r;
                }
                return total;
            },
            out maxDurationSeconds,
            out videoDurationSeconds,
            out isFragmented);
    }

    private delegate int RandomAccessReader(long position, Span<byte> destination);

    private static bool TryReadIsoBmffDurationCore(
        long totalLen,
        RandomAccessReader readAt,
        out double maxDurationSeconds,
        out double videoDurationSeconds,
        out bool isFragmented)
    {
        maxDurationSeconds = 0;
        videoDurationSeconds = 0;
        isFragmented = false;
        if (totalLen < 16)
            return false;

        try
        {
            Span<byte> hdr = stackalloc byte[16];
            double staticMaxDur = 0;
            double staticVideoDur = 0;
            bool foundStatic = false;
            var trackTimescales = new Dictionary<uint, uint>();
            var videoTrackIds = new HashSet<uint>();
            var trexDefaultDurations = new Dictionary<uint, uint>();
            var trackFragmentTicks = new Dictionary<uint, ulong>();
            bool sawMoof = false;

            long pos = 0;
            while (pos + 8 <= totalLen)
            {
                if (readAt(pos, hdr[..8]) < 8)
                    break;

                uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
                uint boxType = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..8]);
                long boxSize;
                int headerLen = 8;

                if (size32 == 1)
                {
                    if (pos + 16 > totalLen || readAt(pos + 8, hdr[8..16]) < 8)
                        break;
                    ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
                    if (size64 < 16 || size64 > (ulong)(totalLen - pos))
                        break;
                    boxSize = (long)size64;
                    headerLen = 16;
                }
                else if (size32 == 0)
                {
                    // moof.size=0 代表 FFmpeg 於非尋址 pipe 超過 32 KiB AVIO 緩衝而無法回寫表頭，屬於損毀片段，直接拒收！
                    if (boxType == 0x6D6F6F66u)
                        return false;
                    boxSize = totalLen - pos;
                }
                else
                {
                    if (size32 < 8 || pos + size32 > totalLen)
                        break;
                    boxSize = size32;
                }

                // 'moov' = 0x6D6F6F76
                if (boxType == 0x6D6F6F76u)
                {
                    ParseMoovBox(readAt, pos + headerLen, pos + boxSize, ref staticMaxDur, ref staticVideoDur, ref foundStatic, trackTimescales, videoTrackIds, trexDefaultDurations);
                }
                // 'moof' = 0x6D6F6F66
                else if (boxType == 0x6D6F6F66u)
                {
                    sawMoof = true;
                    ParseMoofBox(readAt, pos + headerLen, pos + boxSize, trexDefaultDurations, trackFragmentTicks);
                }

                pos += boxSize;
            }

            isFragmented = sawMoof;
            double best = foundStatic ? staticMaxDur : 0.0;
            double bestVid = staticVideoDur;

            if (sawMoof)
            {
                foreach (var kv in trackFragmentTicks)
                {
                    if (trackTimescales.TryGetValue(kv.Key, out uint ts) && ts > 0 && kv.Value > 0)
                    {
                        double sec = (double)kv.Value / ts;
                        if (double.IsFinite(sec))
                        {
                            if (sec > best) best = sec;
                            if (videoTrackIds.Contains(kv.Key) && sec > bestVid) bestVid = sec;
                        }
                    }
                }
            }

            videoDurationSeconds = double.IsFinite(bestVid) && bestVid > 0.01 ? bestVid : 0.0;
            if (double.IsFinite(best) && best > 0.01)
            {
                maxDurationSeconds = best;
                return true;
            }
        }
        catch
        {
            // 回退至 ffprobe
        }

        return false;
    }

    private static void ParseMoovBox(
        RandomAccessReader readAt,
        long startPos,
        long endPos,
        ref double staticMaxDur,
        ref double staticVideoDur,
        ref bool foundStatic,
        Dictionary<uint, uint> trackTimescales,
        HashSet<uint> videoTrackIds,
        Dictionary<uint, uint> trexDefaultDurations)
    {
        Span<byte> hdr = stackalloc byte[16];
        Span<byte> payload = stackalloc byte[32];
        long pos = startPos;

        while (pos + 8 <= endPos)
        {
            if (readAt(pos, hdr[..8]) < 8)
                break;
            if (!DecodeBoxBounds(readAt, pos, endPos, hdr, out long boxSize, out int hdrLen, out uint boxType))
                break;

            long pStart = pos + hdrLen;
            long pLen = boxSize - hdrLen;

            // 'mvhd' = 0x6D766864
            if (boxType == 0x6D766864u && pLen >= 20)
            {
                int toRead = (int)Math.Min(32L, pLen);
                if (readAt(pStart, payload[..toRead]) == toRead)
                {
                    TryReadTimescaleDuration(payload[..toRead], out _, out double sec);
                    if (sec > staticMaxDur) { staticMaxDur = sec; foundStatic = true; }
                }
            }
            // 'trak' = 0x7472616B
            else if (boxType == 0x7472616Bu)
            {
                ParseTrakBox(readAt, pStart, pos + boxSize, ref staticMaxDur, ref staticVideoDur, ref foundStatic, trackTimescales, videoTrackIds);
            }
            // 'mvex' = 0x6D766578
            else if (boxType == 0x6D766578u)
            {
                ParseMvexBox(readAt, pStart, pos + boxSize, trexDefaultDurations);
            }

            pos += boxSize;
        }
    }

    private static void ParseTrakBox(
        RandomAccessReader readAt,
        long startPos,
        long endPos,
        ref double staticMaxDur,
        ref double staticVideoDur,
        ref bool foundStatic,
        Dictionary<uint, uint> trackTimescales,
        HashSet<uint> videoTrackIds)
    {
        Span<byte> hdr = stackalloc byte[16];
        Span<byte> payload = stackalloc byte[32];
        uint trackId = 0;
        uint mdhdTimescale = 0;
        double trackStaticDur = 0;
        bool isVideoTrack = false;
        long pos = startPos;

        while (pos + 8 <= endPos)
        {
            if (readAt(pos, hdr[..8]) < 8) break;
            if (!DecodeBoxBounds(readAt, pos, endPos, hdr, out long boxSize, out int hdrLen, out uint boxType)) break;

            long pStart = pos + hdrLen;
            long pLen = boxSize - hdrLen;

            // 'tkhd' = 0x746B6864
            if (boxType == 0x746B6864u && pLen >= 16)
            {
                int toRead = (int)Math.Min(28L, pLen);
                if (readAt(pStart, payload[..toRead]) == toRead)
                {
                    byte ver = payload[0];
                    if (ver == 0 && toRead >= 16)
                        trackId = BinaryPrimitives.ReadUInt32BigEndian(payload[12..16]);
                    else if (ver == 1 && toRead >= 24)
                        trackId = BinaryPrimitives.ReadUInt32BigEndian(payload[20..24]);
                }
            }
            // 'mdia' = 0x6D646961
            else if (boxType == 0x6D646961u)
            {
                long mp = pStart;
                long mEnd = pos + boxSize;
                while (mp + 8 <= mEnd)
                {
                    if (readAt(mp, hdr[..8]) < 8) break;
                    if (!DecodeBoxBounds(readAt, mp, mEnd, hdr, out long mSize, out int mHdr, out uint mType)) break;

                    // 'mdhd' = 0x6D646864
                    if (mType == 0x6D646864u && (mSize - mHdr) >= 20)
                    {
                        int toRead = (int)Math.Min(32L, mSize - mHdr);
                        if (readAt(mp + mHdr, payload[..toRead]) == toRead)
                        {
                            TryReadTimescaleDuration(payload[..toRead], out uint ts, out double sec);
                            if (ts > 0) mdhdTimescale = ts;
                            if (sec > trackStaticDur) trackStaticDur = sec;
                            if (sec > staticMaxDur) { staticMaxDur = sec; foundStatic = true; }
                        }
                    }
                    // 'hdlr' = 0x68646C72：payload[8..12] 為 handler_type ('vide' = 0x76696465)
                    else if (mType == 0x68646C72u && (mSize - mHdr) >= 12)
                    {
                        if (readAt(mp + mHdr, payload[..12]) == 12)
                        {
                            uint handlerType = BinaryPrimitives.ReadUInt32BigEndian(payload[8..12]);
                            if (handlerType == 0x76696465u)
                                isVideoTrack = true;
                        }
                    }
                    mp += mSize;
                }
            }

            pos += boxSize;
        }

        if (trackId > 0)
        {
            if (mdhdTimescale > 0)
                trackTimescales[trackId] = mdhdTimescale;
            if (isVideoTrack)
            {
                videoTrackIds.Add(trackId);
                if (trackStaticDur > staticVideoDur)
                    staticVideoDur = trackStaticDur;
            }
        }
    }

    private static void ParseMvexBox(
        RandomAccessReader readAt,
        long startPos,
        long endPos,
        Dictionary<uint, uint> trexDefaultDurations)
    {
        Span<byte> hdr = stackalloc byte[16];
        Span<byte> payload = stackalloc byte[24];
        long pos = startPos;

        while (pos + 8 <= endPos)
        {
            if (readAt(pos, hdr[..8]) < 8) break;
            if (!DecodeBoxBounds(readAt, pos, endPos, hdr, out long boxSize, out int hdrLen, out uint boxType)) break;

            // 'trex' = 0x74726578
            if (boxType == 0x74726578u && (boxSize - hdrLen) >= 20)
            {
                if (readAt(pos + hdrLen, payload[..20]) == 20)
                {
                    uint tid = BinaryPrimitives.ReadUInt32BigEndian(payload[4..8]);
                    uint defDur = BinaryPrimitives.ReadUInt32BigEndian(payload[12..16]);
                    if (tid > 0 && defDur > 0)
                        trexDefaultDurations[tid] = defDur;
                }
            }

            pos += boxSize;
        }
    }

    private static void ParseMoofBox(
        RandomAccessReader readAt,
        long startPos,
        long endPos,
        Dictionary<uint, uint> trexDefaultDurations,
        Dictionary<uint, ulong> trackFragmentTicks)
    {
        Span<byte> hdr = stackalloc byte[16];
        long pos = startPos;

        while (pos + 8 <= endPos)
        {
            if (readAt(pos, hdr[..8]) < 8) break;
            if (!DecodeBoxBounds(readAt, pos, endPos, hdr, out long boxSize, out int hdrLen, out uint boxType)) break;

            // 'traf' = 0x74726166
            if (boxType == 0x74726166u)
            {
                ParseTrafBox(readAt, pos + hdrLen, pos + boxSize, trexDefaultDurations, trackFragmentTicks);
            }

            pos += boxSize;
        }
    }

    private static void ParseTrafBox(
        RandomAccessReader readAt,
        long startPos,
        long endPos,
        Dictionary<uint, uint> trexDefaultDurations,
        Dictionary<uint, ulong> trackFragmentTicks)
    {
        Span<byte> hdr = stackalloc byte[16];
        Span<byte> tfhdBuf = stackalloc byte[32];
        uint trackId = 0;
        uint tfhdDefaultDur = 0;
        long pos = startPos;

        while (pos + 8 <= endPos)
        {
            if (readAt(pos, hdr[..8]) < 8) break;
            if (!DecodeBoxBounds(readAt, pos, endPos, hdr, out long boxSize, out int hdrLen, out uint boxType)) break;

            long pStart = pos + hdrLen;
            long pLen = boxSize - hdrLen;

            // 'tfhd' = 0x74666864
            if (boxType == 0x74666864u && pLen >= 8)
            {
                int toRead = (int)Math.Min(32L, pLen);
                if (readAt(pStart, tfhdBuf[..toRead]) == toRead)
                {
                    uint flags = ((uint)tfhdBuf[1] << 16) | ((uint)tfhdBuf[2] << 8) | tfhdBuf[3];
                    trackId = BinaryPrimitives.ReadUInt32BigEndian(tfhdBuf[4..8]);
                    int off = 8;
                    if ((flags & 0x000001u) != 0) off += 8;
                    if ((flags & 0x000002u) != 0) off += 4;
                    if ((flags & 0x000008u) != 0 && off + 4 <= toRead)
                    {
                        tfhdDefaultDur = BinaryPrimitives.ReadUInt32BigEndian(tfhdBuf.Slice(off, 4));
                    }
                }
            }
            // 'trun' = 0x7472756E
            else if (boxType == 0x7472756Eu && trackId > 0 && pLen >= 8)
            {
                uint defaultDur = tfhdDefaultDur > 0
                    ? tfhdDefaultDur
                    : (trexDefaultDurations.TryGetValue(trackId, out uint td) ? td : 0u);
                ulong trunTicks = ReadTrunDurationTicks(readAt, pStart, pLen, defaultDur);
                if (trunTicks > 0)
                {
                    trackFragmentTicks.TryGetValue(trackId, out ulong existing);
                    trackFragmentTicks[trackId] = existing + trunTicks;
                }
            }

            pos += boxSize;
        }
    }

    private static ulong ReadTrunDurationTicks(RandomAccessReader readAt, long pStart, long pLen, uint defaultSampleDuration)
    {
        Span<byte> head = stackalloc byte[16];
        int headRead = (int)Math.Min(16L, pLen);
        if (readAt(pStart, head[..headRead]) < 8)
            return 0;

        uint flags = ((uint)head[1] << 16) | ((uint)head[2] << 8) | head[3];
        uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(head[4..8]);
        if (sampleCount == 0)
            return 0;

        bool hasSampleDur = (flags & 0x000100u) != 0;
        if (!hasSampleDur)
        {
            return (ulong)sampleCount * defaultSampleDuration;
        }

        int entryStart = 8;
        if ((flags & 0x000001u) != 0) entryStart += 4; // data_offset
        if ((flags & 0x000004u) != 0) entryStart += 4; // first_sample_flags

        int entryStride = 4; // sample_duration
        if ((flags & 0x000200u) != 0) entryStride += 4; // sample_size
        if ((flags & 0x000400u) != 0) entryStride += 4; // sample_flags
        if ((flags & 0x000800u) != 0) entryStride += 4; // sample_cto

        long entriesBytes = (long)sampleCount * entryStride;
        if (entryStart + entriesBytes > pLen || entriesBytes > 16 * 1024 * 1024)
            return 0;

        byte[] rented = ArrayPool<byte>.Shared.Rent((int)entriesBytes);
        try
        {
            if (readAt(pStart + entryStart, rented.AsSpan(0, (int)entriesBytes)) < (int)entriesBytes)
                return 0;

            ulong sum = 0;
            for (int i = 0; i < (int)sampleCount; i++)
            {
                sum += BinaryPrimitives.ReadUInt32BigEndian(rented.AsSpan(i * entryStride, 4));
            }
            return sum;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool DecodeBoxBounds(
        RandomAccessReader readAt,
        long pos,
        long endPos,
        Span<byte> hdr,
        out long boxSize,
        out int headerLen,
        out uint boxType)
    {
        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
        boxType = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..8]);
        headerLen = 8;
        boxSize = 0;

        if (size32 == 1)
        {
            if (pos + 16 > endPos || readAt(pos + 8, hdr[8..16]) < 8)
                return false;
            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
            if (size64 < 16 || size64 > (ulong)(endPos - pos))
                return false;
            boxSize = (long)size64;
            headerLen = 16;
            return true;
        }
        if (size32 == 0)
        {
            boxSize = endPos - pos;
            return boxSize >= 8;
        }
        if (size32 < 8 || pos + size32 > endPos)
            return false;
        boxSize = size32;
        return true;
    }

    private static void TryReadTimescaleDuration(ReadOnlySpan<byte> payload, out uint timescale, out double seconds)
    {
        timescale = 0;
        seconds = 0;
        byte ver = payload[0];
        if (ver == 0 && payload.Length >= 20)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(payload[12..16]);
            uint dur = BinaryPrimitives.ReadUInt32BigEndian(payload[16..20]);
            if (timescale > 0 && dur > 0 && dur != uint.MaxValue)
            {
                double sec = (double)dur / timescale;
                if (double.IsFinite(sec)) seconds = sec;
            }
        }
        else if (ver == 1 && payload.Length >= 32)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(payload[20..24]);
            ulong dur = BinaryPrimitives.ReadUInt64BigEndian(payload[24..32]);
            if (timescale > 0 && dur > 0 && dur != ulong.MaxValue)
            {
                double sec = (double)dur / timescale;
                if (double.IsFinite(sec)) seconds = sec;
            }
        }
    }

    #endregion

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _serverCts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _acceptLoopTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { _serverCts.Dispose(); } catch { }

        // 逐一安全移除並觸發 VirtualFree(MEM_RELEASE)，於微秒級 100% 即刻歸還實體記憶體與 OS Commit Charge 給 Windows！
        foreach (string key in _segments.Keys.ToArray())
        {
            RemoveSegment(key);
        }
        foreach (string key in _transients.Keys.ToArray())
        {
            RemoveTransient(key);
        }
        Interlocked.Exchange(ref _usedBytes, 0);
        InvalidateSystemMemoryCache();
    }
}
