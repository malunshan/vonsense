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
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            var output = process.StandardOutput;
            var outputTask = readOutput is null ? output.ReadToEndAsync(ct) : null;
            if (stdinContent is not null)
            {
                var bytes = Utf8NoBom.GetBytes(stdinContent);
                await process.StandardInput.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }

            var stoppedEarly = readOutput is not null && await readOutput(output, ct).ConfigureAwait(false);
            if (stoppedEarly) Stop(process);
            var text = outputTask is null ? string.Empty : await outputTask.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new GitCommandResult(stoppedEarly ? 0 : process.ExitCode, text, error);
        }
        catch
        {
            Stop(process);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // 进程在检查和终止之间已退出。
        }
    }
}
