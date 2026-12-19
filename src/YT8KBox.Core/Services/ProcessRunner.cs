using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace YT8KBox.Core.Services;

public sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Elapsed);

/// <summary>
/// 高效能非同步子程序執行器：
/// 1. 支援無視窗背景執行與 UTF-8 輸出串流完整排空讀取（防止非同步 Pipe 截斷）。
/// 2. 內建 Win32 Job Object (KILL_ON_JOB_CLOSE) 守護，即使主程式被工作管理員強制結束亦絕不殘留孤兒 ffmpeg.exe。
/// 3. CancellationToken 取消時強制終止程序樹並等待檔案控制代碼完全釋放，且拋出呼叫端原始 Token 避免狀態機誤判。
/// </summary>
public static class ProcessRunner
{
    private static readonly IntPtr ChildJobHandle = CreateKillOnCloseJobObject();

    public static Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        int? timeoutMs = null,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal) =>
        RunCoreAsync(fileName, arguments, writeStdInAsync: null, readBinaryStdOutAsync: null, cancellationToken, timeoutMs, priority);

    /// <summary>
    /// 支援非同步二進位串流寫入 StandardInput（例如直傳 Raw P010LE/NV12 幀至熱啟動 GPU 編碼管線）：
    /// 同步排空 Stdout/Stderr 防止 Pipe 死鎖，且於子程序提早異常退出時安全結束寫入並回傳完整錯誤日誌。
    /// </summary>
    public static Task<ProcessRunResult> RunWithStdInAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<Stream, CancellationToken, Task> writeStdInAsync,
        CancellationToken cancellationToken = default,
        int? timeoutMs = null,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal) =>
        RunCoreAsync(fileName, arguments, writeStdInAsync, readBinaryStdOutAsync: null, cancellationToken, timeoutMs, priority);

    /// <summary>
    /// 支援雙向或單向二進位串流（可同時透過 pipe:0 餵入 Raw YUV、並透過 pipe:1 將 FFmpeg 編碼輸出直接收進大記憶體緩衝池，0 Bytes SSD 中繼寫入）：
    /// 完整排空 Stderr 防止 Pipe 死鎖，並維持 Win32 Job Object 守護與完整逾時/取消終止保護。
    /// </summary>
    public static Task<ProcessRunResult> RunWithBinaryOutputAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<Stream, CancellationToken, Task> readBinaryStdOutAsync,
        Func<Stream, CancellationToken, Task>? writeStdInAsync = null,
        CancellationToken cancellationToken = default,
        int? timeoutMs = null,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal) =>
        RunCoreAsync(fileName, arguments, writeStdInAsync, readBinaryStdOutAsync, cancellationToken, timeoutMs, priority);

    private static async Task<ProcessRunResult> RunCoreAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<Stream, CancellationToken, Task>? writeStdInAsync,
        Func<Stream, CancellationToken, Task>? readBinaryStdOutAsync,
        CancellationToken cancellationToken,
        int? timeoutMs,
        ProcessPriorityClass priority)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = writeStdInAsync != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (readBinaryStdOutAsync == null)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
        }

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        if (readBinaryStdOutAsync == null)
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (stdoutBuilder)
                    {
                        if (stdoutBuilder.Length < 1024 * 1024)
                            stdoutBuilder.AppendLine(e.Data);
                    }
                }
            };
        }

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (stderrBuilder)
                {
                    if (stderrBuilder.Length < 1024 * 1024)
                        stderrBuilder.AppendLine(e.Data);
                }
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"無法啟動外部處理程序：{fileName}");
        }

        TryAssignProcessToJob(process);

        try
        {
            if (priority != ProcessPriorityClass.Normal)
            {
                process.PriorityClass = priority;
            }
        }
        catch
        {
            // 部分環境限制調整優先權時安全忽略
        }

        if (readBinaryStdOutAsync == null)
        {
            process.BeginOutputReadLine();
        }
        process.BeginErrorReadLine();

        using var timeoutCts = timeoutMs.HasValue
            ? new CancellationTokenSource(timeoutMs.Value)
            : null;
        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : null;
        CancellationToken effectiveCt = linkedCts?.Token ?? cancellationToken;

        try
        {
            if (writeStdInAsync != null || readBinaryStdOutAsync != null)
            {
                using var ioAbortCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt);
                CancellationToken ioCt = ioAbortCts.Token;
                ExceptionDispatchInfo? primaryIoFault = null;
                int abortTriggered = 0;

                void KillProcessFast()
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // 程序可能已結束
                    }
                }

                void TriggerIoAbort(Exception ex)
                {
                    if (Interlocked.Exchange(ref abortTriggered, 1) == 0)
                    {
                        primaryIoFault = ExceptionDispatchInfo.Capture(ex);
                        try { ioAbortCts.Cancel(); } catch { }
                        // 立即強制終止子程序並中斷雙向 Pipe，徹底根除「讀取端/寫入端任一拋出例外導致子程序塞滿 Pipe、Task.WhenAll 永久死鎖」之風險！
                        KillProcessFast();
                    }
                }

                // Windows 匿名 Pipe 的同步讀寫不會單靠 CancellationToken 中斷，註冊外層取消立即終止子程序以瞬間解除 Pipe 阻塞
                using var externalCancelReg = effectiveCt.Register(KillProcessFast);

                Task waitExitTask = process.WaitForExitAsync(ioCt);

                Task writeTask = writeStdInAsync != null
                    ? Task.Run(async () =>
                    {
                        try
                        {
                            await writeStdInAsync(process.StandardInput.BaseStream, ioCt).ConfigureAwait(false);
                            await process.StandardInput.BaseStream.FlushAsync(ioCt).ConfigureAwait(false);
                        }
                        catch (IOException)
                        {
                            // 子程序若提早結束或被中止會關閉 Pipe，安全忽略並等待取得完整 stderr 與 ExitCode
                        }
                        catch (ObjectDisposedException)
                        {
                            // 同上
                        }
                        catch (OperationCanceledException) when (ioCt.IsCancellationRequested)
                        {
                            // 預期內的取消或讀取端異常中止
                        }
                        catch (Exception ex)
                        {
                            TriggerIoAbort(ex);
                        }
                        finally
                        {
                            try { process.StandardInput.Close(); } catch { }
                        }
                    }, CancellationToken.None)
                    : Task.CompletedTask;

                Task readTask = readBinaryStdOutAsync != null
                    ? Task.Run(async () =>
                    {
                        try
                        {
                            await readBinaryStdOutAsync(process.StandardOutput.BaseStream, ioCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ioCt.IsCancellationRequested)
                        {
                            // 預期內的取消或寫入端異常中止
                        }
                        catch (Exception ex)
                        {
                            TriggerIoAbort(ex);
                        }
                    }, CancellationToken.None)
                    : Task.CompletedTask;

                await Task.WhenAll(writeTask, readTask).ConfigureAwait(false);

                // 外層取消/逾時優先權高於內部 Pipe 例外
                effectiveCt.ThrowIfCancellationRequested();

                if (primaryIoFault != null)
                {
                    await TryKillAndWaitProcessTreeAsync(process).ConfigureAwait(false);
                    primaryIoFault.Throw();
                }

                await waitExitTask.ConfigureAwait(false);
            }
            else
            {
                await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
            }

            // WaitForExitAsync 返回後呼叫有界 WaitForExit(2000)，確保非同步管線緩衝區讀取完畢且不因防毒殘留 Handle 無限卡死
            process.WaitForExit(2000);
        }
        catch (OperationCanceledException)
        {
            await TryKillAndWaitProcessTreeAsync(process).ConfigureAwait(false);

            // 關鍵：使用呼叫端原始 cancellationToken 拋出例外，而非即將釋放的 linkedCts.Token！
            cancellationToken.ThrowIfCancellationRequested();

            string partialOut;
            string partialErr;
            lock (stdoutBuilder) { partialOut = stdoutBuilder.ToString(); }
            lock (stderrBuilder) { partialErr = stderrBuilder.ToString(); }

            return new ProcessRunResult(
                -999,
                partialOut,
                partialErr + "\n[Timeout] 處理程序執行逾時已強制終止。",
                sw.Elapsed);
        }

        sw.Stop();
        string finalOut;
        string finalErr;
        lock (stdoutBuilder) { finalOut = stdoutBuilder.ToString(); }
        lock (stderrBuilder) { finalErr = stderrBuilder.ToString(); }

        return new ProcessRunResult(process.ExitCode, finalOut, finalErr, sw.Elapsed);
    }

    private static async Task TryKillAndWaitProcessTreeAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 程序可能已自行結束
        }

        // Windows 下 Process.Kill 為非同步核心請求，必須等待子程序真正結束並釋放暫存檔鎖定！
        try
        {
            using var waitCts = new CancellationTokenSource(3000);
            await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            process.WaitForExit(200);
        }
        catch
        {
            // Ignore timeout or already disposed
        }
    }

    #region Win32 Job Object Child Process Lifecycle Guard

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoType,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static IntPtr CreateKillOnCloseJobObject()
    {
        IntPtr hJob = IntPtr.Zero;
        try
        {
            hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
                return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                CloseHandle(hJob);
                return IntPtr.Zero;
            }

            return hJob;
        }
        catch
        {
            if (hJob != IntPtr.Zero)
            {
                try { CloseHandle(hJob); } catch { }
            }
            return IntPtr.Zero;
        }
    }

    private static void TryAssignProcessToJob(Process process)
    {
        if (ChildJobHandle == IntPtr.Zero)
            return;

        try
        {
            if (!process.HasExited)
            {
                AssignProcessToJobObject(ChildJobHandle, process.Handle);
            }
        }
        catch
        {
            // 受限巢狀 Job 環境下安全忽略
        }
    }

    #endregion
}
