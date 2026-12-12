using System.Diagnostics;
using System.Text;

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
                    ? $"Git 命令执行失败 (ExitCode={ExitCode}): {msg.Trim()}"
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
        _gitExecutable = string.IsNullOrWhiteSpace(path) ? "git" : path.Trim();
    }

    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        string? stdinContent = null,
        CancellationToken ct = default)
    {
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
            throw new InvalidOperationException($"无法启动 Git 进程: {_gitExecutable}");
        }

        if (stdinContent is not null)
        {
            var bytes = Utf8NoBom.GetBytes(stdinContent);
            await process.StandardInput.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }

        // 并行读取标准输出与错误输出，避免管道缓冲区满导致死锁
        var stdOutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stdErrTask = process.StandardError.ReadToEndAsync(ct);

        await Task.WhenAll(stdOutTask, stdErrTask).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        return new GitCommandResult(process.ExitCode, stdOutTask.Result, stdErrTask.Result);
    }
}
