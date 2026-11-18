using System.Diagnostics;
using System.Text;

namespace YT8KBox.Core.Services;

public sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Elapsed);

/// <summary>
/// 高效能非同步子程序執行器：支援無視窗背景執行、UTF-8 輸出串流完整排空讀取（防止非同步 Pipe 截斷）、
/// 以及 CancellationToken 即時終止整個程序樹（無殘留子程序）。
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        int? timeoutMs = null,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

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

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = timeoutMs.HasValue
            ? new CancellationTokenSource(timeoutMs.Value)
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            // 關鍵：WaitForExitAsync 返回後呼叫無參數 WaitForExit()，確保非同步 OutputDataReceived / ErrorDataReceived 管線緩衝區 100% 讀取完畢！
            process.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (cancellationToken.IsCancellationRequested)
                throw;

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

    private static void TryKillProcessTree(Process process)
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
            // 程序已結束
        }
    }
}
