using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;

namespace VonSense.Git;

public sealed record GitCommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool IsSuccess => ExitCode == 0;

    public void EnsureSuccess(string? context = null)
    {
        if (ExitCode != 0)
        {
            var msg = string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdErr;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(context)
                    ? AppLocalization.Format("Git_CommandFailed", ExitCode, msg.Trim())
                    : $"{context}: {msg.Trim()}");
        }
    }
}

public sealed class GitProcessRunner
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private string _gitExecutable = "git";

    public void SetGitExecutable(string? path)
    {
        var normalized = SettingsHelper.NormalizeExecutablePath(path);
        _gitExecutable = string.IsNullOrEmpty(normalized) ? "git" : normalized;
    }

    public Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        string? stdinContent = null,
        CancellationToken ct = default) =>
        RunCoreAsync(workingDirectory, arguments, stdinContent, null, ct);

    // 返回 true 表示调用方已得到足够的结果，可以提前结束只读查询。
    internal Task<GitCommandResult> RunStreamingAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        Func<StreamReader, CancellationToken, Task<bool>> readOutput,
        CancellationToken ct) =>
        RunCoreAsync(workingDirectory, arguments, null, readOutput, ct);

    private async Task<GitCommandResult> RunCoreAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        string? stdinContent,
        Func<StreamReader, CancellationToken, Task<bool>>? readOutput,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = _gitExecutable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinContent is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // 强制禁用路径八进制转义与颜色控制符，确保跨平台 UTF-8 稳定解析
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("i18n.logOutputEncoding=utf-8");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("color.ui=false");

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException(AppLocalization.Format("Git_ProcessStartFailed", _gitExecutable));
        }

        using var registration = ct.Register(static state => Stop((Process)state!), process);
        // 两条管道必须同时排空，包括写入较长 stdin 的情况。
        using var output = process.StandardOutput;
        using var errorReader = process.StandardError;
        var errorTask = errorReader.ReadToEndAsync(ct);
        Task<string>? outputTask = null;
        try
        {
            if (readOutput is null) outputTask = output.ReadToEndAsync(ct);
            if (stdinContent is not null)
            {
                var bytes = Utf8NoBom.GetBytes(stdinContent);
                using var input = process.StandardInput;
                await input.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }

            var stoppedEarly = readOutput is not null && await readOutput(output, ct).ConfigureAwait(false);
            if (stoppedEarly && !Stop(process))
            {
                // 无权终止时仍需排空管道，否则 Git 可能阻塞在写入上。
                await output.BaseStream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            }
            var text = outputTask is null ? string.Empty : await outputTask.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new GitCommandResult(stoppedEarly ? 0 : process.ExitCode, text, error);
        }
        catch
        {
            var stopped = Stop(process);
            // 写入 stdin 失败时 stdout 仍可能在读取。观察两条管道的异常，保留原始失败。
            var cleanup = Task.WhenAll(errorTask, outputTask ?? Task.CompletedTask);
            if (stopped)
            {
                await process.WaitForExitAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await cleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            else
            {
                // 进程仍在运行时关闭本端管道，不无限等待。
                _ = cleanup.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static bool Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            // 进程在检查和终止之间已退出。
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or AggregateException)
        {
            // 枚举或终止子进程失败时，仍尝试终止 Git 本身。取消回调不能抛出清理异常。
            try
            {
                process.Kill();
                return true;
            }
            catch (Exception fallback) when (fallback is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 面向批量二进制协议（如 git cat-file --batch）的流式通道：同时写入 stdin、排空 stderr 并逐字节读取 stdout。
    /// </summary>
    internal async Task<GitCommandResult> RunBatchStreamAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        Func<Stream, CancellationToken, Task> writeInput,
        Func<Stream, CancellationToken, Task<bool>> readOutput,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = _gitExecutable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("color.ui=false");
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException(AppLocalization.Format("Git_ProcessStartFailed", _gitExecutable));
        }

        using var registration = ct.Register(static state => Stop((Process)state!), process);
        using var errorReader = process.StandardError;
        var errorTask = errorReader.ReadToEndAsync(ct);

        var writeTask = Task.Run(async () =>
        {
            using var input = process.StandardInput;
            await writeInput(input.BaseStream, ct).ConfigureAwait(false);
            await input.BaseStream.FlushAsync(ct).ConfigureAwait(false);
        }, ct);

        try
        {
            var stoppedEarly = await readOutput(process.StandardOutput.BaseStream, ct).ConfigureAwait(false);
            if (stoppedEarly)
            {
                if (!Stop(process))
                {
                    await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                }

                await writeTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            else
            {
                await writeTask.ConfigureAwait(false);
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new GitCommandResult(stoppedEarly ? 0 : process.ExitCode, string.Empty, error);
        }
        catch
        {
            var stopped = Stop(process);
            var cleanup = Task.WhenAll(errorTask, writeTask);
            if (stopped)
            {
                await process.WaitForExitAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await cleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            else
            {
                _ = cleanup.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }

            ct.ThrowIfCancellationRequested();
            throw;
        }
    }
}
