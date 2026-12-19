using System.Collections.Concurrent;
using System.Runtime;

namespace YT8KBox.Core.Services;

/// <summary>
/// 專為 8K/4K Raw YUV 影格設計的受控大記憶體緩衝池：
/// 1. 使用 GC.AllocateUninitializedArray 精確配置所需大小（避免 ArrayPool 向上取 2 的冪次浪費 33% 記憶體與零初始化開銷）。
/// 2. 動態依實體記憶體總量與即時可用記憶體設限，讓大記憶體主機（如 32GB/64GB/128GB RAM）全程在 RAM 中完成照片 YUV 渲染與 FFmpeg 管線傳輸，
///    徹底消除每張 8K 照片 99.5 MB 的 SSD 暫存寫入與刪除損耗；低記憶體機型或系統可用記憶體不足時自動平順回退至磁碟暫存，絕不 OOM。
/// </summary>
public sealed class RawFrameMemoryPool : IDisposable
{
    private const long DefaultMinSystemAvailableHeadroomBytes = 4L * 1024L * 1024L * 1024L; // 低／中記憶體主機保留 ≥4 GiB
    private const long LargeHostMinSystemAvailableHeadroomBytes = 8L * 1024L * 1024L * 1024L; // 64GB+ 主機保留 ≥8 GiB 防 Commit 擠壓

    private readonly ConcurrentBag<byte[]> _idleBuffers = [];
    private readonly long _maxTotalBudgetBytes;
    private readonly long _minSystemHeadroomBytes;
    private readonly int _expectedBufferLength;
    private long _allocatedTotalBytes;
    private long _totalRentHits;
    private long _totalDiskFallbacks;
    private int _disposed;

    public long MaxBudgetBytes => _maxTotalBudgetBytes;
    public int BufferLengthBytes => _expectedBufferLength;
    public int MaxBufferCount => _expectedBufferLength > 0 ? (int)(_maxTotalBudgetBytes / _expectedBufferLength) : 0;
    public long TotalMemoryHits => Interlocked.Read(ref _totalRentHits);
    public long TotalDiskFallbacks => Interlocked.Read(ref _totalDiskFallbacks);
    public bool IsEnabled => _maxTotalBudgetBytes >= _expectedBufferLength && _expectedBufferLength > 0 && Volatile.Read(ref _disposed) == 0;

    public RawFrameMemoryPool(int expectedBufferLength, long maxTotalBudgetBytes, long minSystemHeadroomBytes = DefaultMinSystemAvailableHeadroomBytes)
    {
        _expectedBufferLength = Math.Max(0, expectedBufferLength);
        _maxTotalBudgetBytes = Math.Max(0L, maxTotalBudgetBytes);
        _minSystemHeadroomBytes = Math.Max(DefaultMinSystemAvailableHeadroomBytes, minSystemHeadroomBytes);
    }

    /// <summary>
    /// 依據總實體記憶體與即時可用實體／Commit 記憶體建立最適合的 Raw YUV 記憶體緩衝池：
    /// - >= 96 GiB RAM（如 128 GB 主機）：配置最高 6 GiB 緩衝（可同時常駐 64 張 8K 10-bit 影格，避免過度佔用 LOH 與 Windows Commit）
    /// - >= 48 GiB RAM（如 64 GB 主機）：配置最高 4 GiB 緩衝
    /// - >= 24 GiB RAM（如 32 GB 主機）：配置最高 2 GiB 緩衝
    /// - >= 14 GiB RAM（如 16 GB 主機）：配置最高 1 GiB 緩衝
    /// - < 14 GiB RAM：停用大幀常駐，改走高速本機磁碟暫存確保零 OOM
    /// </summary>
    public static RawFrameMemoryPool? CreateAdaptive(int expectedBufferLength, long totalRamBytes)
    {
        if (expectedBufferLength <= 0)
            return null;

        var (sysTotal, sysSafeAvail) = PortableEnvironment.GetSystemMemoryStatusBytes();
        long effectiveTotal = Math.Max(totalRamBytes, sysTotal);
        long effectiveAvail = sysSafeAvail > 0 ? sysSafeAvail : effectiveTotal / 2;

        long targetBudget = effectiveTotal switch
        {
            >= 96L * 1024L * 1024L * 1024L => 6L * 1024L * 1024L * 1024L,
            >= 48L * 1024L * 1024L * 1024L => 4L * 1024L * 1024L * 1024L,
            >= 24L * 1024L * 1024L * 1024L => 2L * 1024L * 1024L * 1024L,
            >= 14L * 1024L * 1024L * 1024L => 1024L * 1024L * 1024L,
            _ => 0L
        };

        if (targetBudget <= 0)
            return null;

        long minHeadroom = effectiveTotal >= 56L * 1024L * 1024L * 1024L
            ? LargeHostMinSystemAvailableHeadroomBytes
            : DefaultMinSystemAvailableHeadroomBytes;

        // 尊重當下即時可用實體與 Commit 記憶體，不超過（可用餘裕）的一半
        long safeAvailCap = Math.Max(0L, (effectiveAvail - minHeadroom) / 2);
        long finalBudget = Math.Min(targetBudget, safeAvailCap);
        if (finalBudget < expectedBufferLength * 2L)
            return null;

        return new RawFrameMemoryPool(expectedBufferLength, finalBudget, minHeadroom);
    }

    public PooledRawYuvBuffer? TryRent(int requiredLength)
    {
        if (Volatile.Read(ref _disposed) != 0 || requiredLength <= 0 || requiredLength != _expectedBufferLength)
        {
            Interlocked.Increment(ref _totalDiskFallbacks);
            return null;
        }

        if (_idleBuffers.TryTake(out byte[]? reused))
        {
            Interlocked.Increment(ref _totalRentHits);
            return new PooledRawYuvBuffer(this, reused, requiredLength);
        }

        // 先檢查預算，再檢查即時系統可用實體記憶體，防止多執行緒同時超配
        while (true)
        {
            long current = Interlocked.Read(ref _allocatedTotalBytes);
            long next = current + requiredLength;
            if (next > _maxTotalBudgetBytes)
            {
                Interlocked.Increment(ref _totalDiskFallbacks);
                return null;
            }

            if (Interlocked.CompareExchange(ref _allocatedTotalBytes, next, current) == current)
                break;
        }

        var (_, availNow) = PortableEnvironment.GetSystemMemoryStatusBytes();
        if (availNow > 0 && availNow < _minSystemHeadroomBytes + requiredLength)
        {
            Interlocked.Add(ref _allocatedTotalBytes, -requiredLength);
            Interlocked.Increment(ref _totalDiskFallbacks);
            return null;
        }

        try
        {
            byte[] fresh = GC.AllocateUninitializedArray<byte>(requiredLength);
            Interlocked.Increment(ref _totalRentHits);
            return new PooledRawYuvBuffer(this, fresh, requiredLength);
        }
        catch (OutOfMemoryException)
        {
            Interlocked.Add(ref _allocatedTotalBytes, -requiredLength);
            Interlocked.Increment(ref _totalDiskFallbacks);
            return null;
        }
    }

    internal void Return(byte[] buffer)
    {
        if (Volatile.Read(ref _disposed) != 0 || buffer.Length != _expectedBufferLength)
        {
            Interlocked.Add(ref _allocatedTotalBytes, -buffer.Length);
            return;
        }

        // 若系統可用實體或 Commit 記憶體已低於保護線，主動棄置閒置緩衝並歸還配額，避免緊縮時持續囤積 LOH
        var (_, availNow) = PortableEnvironment.GetSystemMemoryStatusBytes();
        if (availNow > 0 && availNow < _minSystemHeadroomBytes)
        {
            Interlocked.Add(ref _allocatedTotalBytes, -buffer.Length);
            return;
        }

        _idleBuffers.Add(buffer);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        long freedBytes = 0;
        while (_idleBuffers.TryTake(out byte[]? buf))
        {
            freedBytes += buf.Length;
            Interlocked.Add(ref _allocatedTotalBytes, -buf.Length);
        }

        if (freedBytes >= 256L * 1024L * 1024L)
        {
            // 必須採 blocking: true 同步壓縮回收，LOH 大型 YUV 陣列才會真正 Decommit 歸還 Windows Commit Charge！
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}

/// <summary>
/// 具冪等釋放保護的單一 Raw YUV 記憶體影格控點，呼叫 Dispose() 即立即歸還給 RawFrameMemoryPool 重複使用。
/// </summary>
public sealed class PooledRawYuvBuffer : IDisposable
{
    private readonly RawFrameMemoryPool _owner;
    private byte[]? _buffer;

    public int Length { get; }

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PooledRawYuvBuffer));
    public bool IsAlive => Volatile.Read(ref _buffer) != null;

    internal PooledRawYuvBuffer(RawFrameMemoryPool owner, byte[] buffer, int length)
    {
        _owner = owner;
        _buffer = buffer;
        Length = length;
    }

    public void Dispose()
    {
        byte[]? buf = Interlocked.Exchange(ref _buffer, null);
        if (buf != null)
        {
            _owner.Return(buf);
        }
    }
}
