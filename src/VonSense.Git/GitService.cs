using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git.Parsers;

namespace VonSense.Git;

public sealed class GitService : IGitService
{
    public const string EmptyTreeHash = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";
    private readonly GitProcessRunner _runner = new();

    public void SetCustomGitPath(string? gitPath)
    {
        _runner.SetGitExecutable(gitPath);
    }

    public async Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default)
    {
        var root = await GetRepositoryRootAsync(path, ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(root);
    }

    public async Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return null;
        }

        try
        {
            var res = await _runner.RunAsync(dir, ["rev-parse", "--show-toplevel"], ct: ct).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return null;
            }

            var toplevel = res.StdOut.Trim();
            return string.IsNullOrEmpty(toplevel) ? null : Path.GetFullPath(toplevel);
        }
        catch
        {
            return null;
        }
    }

    public async Task<WorkingTreeStatus> GetWorkingTreeStatusAsync(string repoPath, CancellationToken ct = default)
    {
        // Read-only refreshes must not rewrite the index and trigger another watcher generation.
        var statusTask = _runner.RunAsync(repoPath, ["--no-optional-locks", "status", "--porcelain=v2", "-z", "--branch"], ct: ct);
        var unstagedStatTask = _runner.RunAsync(repoPath, ["--no-optional-locks", "diff", "--numstat", "-z"], ct: ct);
        var stagedStatTask = _runner.RunAsync(repoPath, ["--no-optional-locks", "diff", "--cached", "--numstat", "-z"], ct: ct);

        await Task.WhenAll(statusTask, unstagedStatTask, stagedStatTask).ConfigureAwait(false);

        statusTask.Result.EnsureSuccess(AppLocalization.GetString("Git_StatusFailed"));

        var numstat = new Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>();
        if (unstagedStatTask.Result.IsSuccess)
        {
            GitStatusParser.ParseNumstatNullSeparated(unstagedStatTask.Result.StdOut, isStaged: false, numstat);
        }

        if (stagedStatTask.Result.IsSuccess)
        {
            GitStatusParser.ParseNumstatNullSeparated(stagedStatTask.Result.StdOut, isStaged: true, numstat);
        }

        return GitStatusParser.Parse(statusTask.Result.StdOut, numstat);
    }

    public async Task<IReadOnlyList<GitCommit>> GetLogAsync(
        string repoPath,
        int skip = 0,
        int take = 200,
        string? searchQuery = null,
        CancellationToken ct = default)
    {
        var args = new List<string>
        {
            "log",
            $"--max-count={take}",
            $"--skip={skip}",
            "--topo-order",
            $"--format={GitLogParser.FormatString}"
        };

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            args.Add("--regexp-ignore-case");
            args.Add($"--grep={searchQuery.Trim()}");
        }

        var res = await _runner.RunAsync(repoPath, args, ct: ct).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            // 刚初始化尚无任何提交的仓库
            if (res.StdErr.Contains("does not have any commits", StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            res.EnsureSuccess(AppLocalization.GetString("Git_LogFailed"));
        }

        return GitLogParser.Parse(res.StdOut);
    }

    public async Task<IReadOnlyList<FileChangeItem>> GetCommitFilesAsync(
        string repoPath,
        string sha,
        CancellationToken ct = default)
    {
        var nameStatusTask = _runner.RunAsync(
            repoPath,
            ["diff-tree", "--root", "--no-commit-id", "-r", "-m", "--first-parent", "-M", "--name-status", "-z", sha],
            ct: ct);
        var numstatTask = _runner.RunAsync(
            repoPath,
            ["diff-tree", "--root", "--no-commit-id", "-r", "-m", "--first-parent", "-M", "--numstat", "-z", sha],
            ct: ct);

        await Task.WhenAll(nameStatusTask, numstatTask).ConfigureAwait(false);
        nameStatusTask.Result.EnsureSuccess(AppLocalization.Format("Git_CommitFilesFailed", sha));

        var numstat = new Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>();
        if (numstatTask.Result.IsSuccess)
        {
            GitStatusParser.ParseNumstatNullSeparated(numstatTask.Result.StdOut, isStaged: false, numstat);
        }

        return ParseDiffTreeNameStatus(nameStatusTask.Result.StdOut, numstat);
    }

    public async Task<FilePreview> GetFilePreviewAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        bool ignoreWhitespace = false,
        DiffSide? sourceSide = null,
        CancellationToken ct = default,
        bool allowDeferredContext = false)
    {
        if (file.Status == FileChangeStatus.Untracked && target is WorkingTreeTarget or StashTarget)
        {
            return await ReadUntrackedPreviewAsync(repoPath, target, file, sourceSide, ct).ConfigureAwait(false);
        }

        // 补丁、折叠行和源码必须读取同一组快照，即使调用方传入通用工作区目标。
        if (target is WorkingTreeTarget { StagedOnly: false } && file.IsStaged)
        {
            target = new WorkingTreeTarget(StagedOnly: true);
        }

        var diff = await GetFileDiffAsync(repoPath, target, file, ignoreWhitespace, ct).ConfigureAwait(false);
        var oldPath = file.OldPath ?? file.Path;
        // Git 只报告整份差异是否为二进制。源码视图单独探测请求侧，另一侧可能是文本。
        if (sourceSide is { } side)
        {
            var path = side == DiffSide.Left ? oldPath : file.Path;
            var content = await GetFileContentAsync(repoPath, target, path, side, ct).ConfigureAwait(false);
            return new FilePreview(diff, content, [], []);
        }

        if (diff.IsBinary || (allowDeferredContext && diff.Hunks.Count == 0))
            return new FilePreview(diff, string.Empty, [], []);

        // 单侧为空时，完整的另一侧已在补丁中。复用行字符串，避免再次读取整个文件。
        if (!ignoreWhitespace && diff.Hunks is [var hunk])
        {
            if (hunk.OldStart == 0 && hunk.OldCount == 0 && hunk.NewStart == 1 && hunk.NewCount == hunk.Lines.Count)
                return new FilePreview(diff, string.Empty, [], HunkText(hunk));
            if (hunk.NewStart == 0 && hunk.NewCount == 0 && hunk.OldStart == 1 && hunk.OldCount == hunk.Lines.Count)
                return new FilePreview(diff, string.Empty, HunkText(hunk), []);
        }

        if (allowDeferredContext && !ignoreWhitespace && TryGetBaseBlob(diff) is { } blob)
        {
            var preview = await TryReadContextAsync(repoPath, diff, blob, ct).ConfigureAwait(false);
            if (preview is not null) return preview;
        }

        var left = GetDiffLinesAsync(repoPath, target, oldPath, DiffSide.Left, ct);
        var right = GetDiffLinesAsync(repoPath, target, file.Path, DiffSide.Right, ct);
        await Task.WhenAll(left, right).ConfigureAwait(false);
        return new FilePreview(diff, string.Empty, left.Result, right.Result);
    }

    private static string[] HunkText(DiffHunk hunk) => hunk.Lines.Select(line => line.Text).ToArray();

    private async Task<FilePreview> ReadUntrackedPreviewAsync(
        string repoPath, ReviewTarget target, FileChangeItem file, DiffSide? sourceSide, CancellationToken ct)
    {
        string? content;
        if (target is StashTarget stash)
        {
            var blob = await ReadBlobTextAsync(repoPath, $"{stash.Revision}^3:{file.Path}", ct)
                .ConfigureAwait(false);
            content = blob.Found ? blob.Text : string.Empty;
        }
        else
        {
            content = await ReadWorktreeTextAsync(ToNativePath(repoPath, file.Path), ct).ConfigureAwait(false);
        }

        var diff = GitDiffParser.CreateSyntheticAddedDiff(file.Path, content ?? string.Empty, content is null, ct);
        var source = sourceSide == DiffSide.Right
            ? content ?? AppLocalization.GetString("Git_BinaryPreviewUnavailable") : string.Empty;
        var lines = sourceSide is null && diff.Hunks is [var hunk] ? HunkText(hunk) : [];
        return new FilePreview(diff, source, [], lines);
    }

    public async Task<FileDiff> GetFileDiffAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        bool ignoreWhitespace = false,
        CancellationToken ct = default)
    {
        if (file.Status == FileChangeStatus.Untracked && target is WorkingTreeTarget or StashTarget)
        {
            return (await ReadUntrackedPreviewAsync(repoPath, target, file, DiffSide.Right, ct).ConfigureAwait(false)).Diff;
        }

        var args = new List<string> { "diff", "--unified=3", "--full-index", "--no-ext-diff", "--submodule=short", "-M" };
        if (ignoreWhitespace)
        {
            args.Add("-w");
        }

        if (target is WorkingTreeTarget wt)
        {
            if (wt.StagedOnly || file.IsStaged)
            {
                args.Add("--cached");
            }
        }
        else
        {
            var (leftRev, rightRev) = await TryResolveRevisionPairAsync(repoPath, target, ct).ConfigureAwait(false);
            args.Add(leftRev);
            args.Add(rightRev);
        }

        args.Add("--");
        if (!string.IsNullOrEmpty(file.OldPath))
        {
            args.Add(file.OldPath);
        }

        args.Add(file.Path);

        var res = await _runner.RunAsync(repoPath, args, ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_FileDiffFailed", file.Path));
        return GitDiffParser.ParseSingleFile(res.StdOut, file, ct);
    }

    public Task<string> GetFileContentAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        DiffSide side = DiffSide.Right,
        CancellationToken ct = default)
    {
        return ReadFileAsync(repoPath, target, filePath, side, ReadWorktreeAsync, ReadBlobAsync, string.Empty, ct);

        async Task<string> ReadWorktreeAsync(string path) =>
            await ReadWorktreeTextAsync(path, ct).ConfigureAwait(false)
                ?? AppLocalization.GetString("Git_BinaryPreviewUnavailable");

        async Task<string?> ReadBlobAsync(string spec)
        {
            var blob = await ReadBlobTextAsync(repoPath, spec, ct).ConfigureAwait(false);
            if (!blob.Found) return null;
            return blob.Text ?? AppLocalization.GetString("Git_BinaryPreviewUnavailable");
        }
    }

    private static string? TryGetBaseBlob(FileDiff diff)
    {
        if (diff.Status == FileChangeStatus.Submodule) return null;
        var header = diff.RawFileHeaders.FirstOrDefault(h => h.StartsWith("index ", StringComparison.Ordinal));
        if (header is null || header.EndsWith(" 160000", StringComparison.Ordinal)) return null;
        var separator = header.IndexOf("..", StringComparison.Ordinal);
        if (separator - 6 is not (40 or 64)) return null;
        var id = header[6..separator];
        return id.All(char.IsAsciiHexDigit) && id.Any(c => c != '0') ? id : null;
    }

    private async Task<FilePreview?> TryReadContextAsync(
        string repoPath, FileDiff diff, string blob, CancellationToken ct)
    {
        if (diff.Hunks.Any(h => h.OldCount == 0 || h.NewCount == 0 ||
            h.OldStart < 1 || h.NewStart < 1 || h.Lines.Count(l => l.NewLineNumber.HasValue) != h.NewCount))
            return null;
        // 补丁只给出最后一块的位置。流式统计旧版行数即可算出两侧尾部折叠区大小。
        (DiffLineSource? Snapshot, int LineCount, IReadOnlyList<string> SyntaxPrefix) baseline = (null, 0, []);
        var result = await _runner.RunStreamingAsync(repoPath, ["cat-file", "blob", blob], async (reader, token) =>
        {
            baseline = await DiffLineSource.ReadForPreviewAsync(reader.BaseStream, token).ConfigureAwait(false);
            return false;
        }, ct).ConfigureAwait(false);
        if (!result.IsSuccess) return null;
        var last = diff.Hunks[^1];
        var trailing = baseline.LineCount - (last.OldStart + last.OldCount - 1);
        if (trailing < 0) return null;
        var newCount = checked(last.NewStart + last.NewCount - 1 + trailing);
        if (baseline.Snapshot is { } small)
        {
            var endsWithLf = trailing > 0
                ? small.Count > baseline.LineCount
                : !last.Lines.Last(l => l.NewLineNumber.HasValue).NoNewlineAtEndOfFile;
            var current = DiffContextHelper.ApplyHunks(small, diff.Hunks, newCount, endsWithLf);
            return new FilePreview(diff, string.Empty, small, current);
        }

        var context = new DeferredDiffContext(baseline.LineCount, newCount,
            (first, count, token) => ReadBlobRangeAsync(repoPath, blob, first, count, token))
        {
            SyntaxPrefix = baseline.SyntaxPrefix
        };
        return new FilePreview(diff, string.Empty, [], [], context);
    }

    private async Task<string[]> ReadBlobRangeAsync(
        string repoPath, string blob, int first, int count, CancellationToken ct)
    {
        string[] lines = [];
        var result = await _runner.RunStreamingAsync(repoPath, ["cat-file", "blob", blob], async (reader, token) =>
        {
            lines = await DiffLineSource.ReadRangeAsync(reader.BaseStream, first, count, token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        result.EnsureSuccess();
        return lines;
    }

    private Task<IReadOnlyList<string>> GetDiffLinesAsync(
        string repoPath, ReviewTarget target, string filePath, DiffSide side, CancellationToken ct)
    {
        return ReadFileAsync<IReadOnlyList<string>>(repoPath, target, filePath, side,
            ReadWorktreeAsync, ReadBlobAsync, [], ct);

        async Task<IReadOnlyList<string>> ReadWorktreeAsync(string path)
        {
            if (!File.Exists(path)) return [];
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await DiffLineSource.ReadAsync(stream, ct).ConfigureAwait(false);
        }

        async Task<IReadOnlyList<string>?> ReadBlobAsync(string spec)
        {
            DiffLineSource? lines = null;
            var result = await _runner.RunStreamingAsync(repoPath, ["show", spec], async (reader, token) =>
            {
                lines = await DiffLineSource.ReadAsync(reader.BaseStream, token).ConfigureAwait(false);
                return false;
            }, ct).ConfigureAwait(false);
            return result.IsSuccess ? lines : null;
        }
    }

    private async Task<T> ReadFileAsync<T>(
        string repoPath, ReviewTarget target, string filePath, DiffSide side,
        Func<string, Task<T>> readWorktree, Func<string, Task<T?>> readBlob, T missing,
        CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (target is WorkingTreeTarget wt)
        {
            if (side == DiffSide.Right && !wt.StagedOnly)
                return await readWorktree(ToNativePath(repoPath, filePath)).ConfigureAwait(false);

            var spec = side == DiffSide.Left && wt.StagedOnly ? $"HEAD:{filePath}" : $":{filePath}";
            return await readBlob(spec).ConfigureAwait(false) ?? missing;
        }

        if (target is StashTarget stash)
        {
            if (side == DiffSide.Left)
                return await readBlob($"{stash.Revision}^1:{filePath}").ConfigureAwait(false) ?? missing;

            return await readBlob($"{stash.Revision}:{filePath}").ConfigureAwait(false)
                ?? await readBlob($"{stash.Revision}^3:{filePath}").ConfigureAwait(false) ?? missing;
        }

        var (leftRev, rightRev) = await TryResolveRevisionPairAsync(repoPath, target, ct).ConfigureAwait(false);
        if (side == DiffSide.Left && leftRev == EmptyTreeHash) return missing;
        var revision = side == DiffSide.Right ? rightRev : leftRev;
        return await readBlob($"{revision}:{filePath}").ConfigureAwait(false) ?? missing;
    }

    public async Task<BlameDocument> GetBlameAsync(
        string repoPath,
        string? revision,
        string filePath,
        CancellationToken ct = default)
    {
        var args = new List<string> { "blame", "-w", "-M", "-C", "--porcelain" };
        if (!string.IsNullOrWhiteSpace(revision))
        {
            args.Add(revision);
        }

        args.Add("--");
        args.Add(filePath);

        var res = await _runner.RunAsync(repoPath, args, ct: ct).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            if (res.StdErr.Contains("no such path", StringComparison.OrdinalIgnoreCase) ||
                res.StdErr.Contains("cannot stat", StringComparison.OrdinalIgnoreCase) ||
                res.StdErr.Contains("fatal: file", StringComparison.OrdinalIgnoreCase))
            {
                return new BlameDocument(repoPath, revision ?? "WORKING", filePath, []);
            }

            res.EnsureSuccess(AppLocalization.Format("Git_BlameFailed", filePath));
        }

        return GitBlameParser.Parse(repoPath, revision ?? "WORKING", filePath, res.StdOut, ct);
    }

    public async Task StageFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default)
    {
        var args = new List<string> { "add", "-A", "--", file.Path };
        var res = await _runner.RunAsync(repoPath, args, ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_StageFileFailed", file.Path));
    }

    public async Task UnstageFileAsync(string repoPath, string filePath, CancellationToken ct = default)
    {
        var res = await _runner.RunAsync(repoPath, ["restore", "--staged", "--", filePath], ct: ct)
            .ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            // 当仓库尚无任何 HEAD 提交时，git restore --staged 会失败，回退至 git rm --cached
            var fallback = await _runner.RunAsync(repoPath, ["rm", "--cached", "-q", "--", filePath], ct: ct)
                .ConfigureAwait(false);
            fallback.EnsureSuccess(AppLocalization.Format("Git_UnstageFileFailed", filePath));
        }
    }

    public async Task DiscardFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default)
    {
        if (file.Status == FileChangeStatus.Untracked)
        {
            var fullPath = ToNativePath(repoPath, file.Path);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            return;
        }

        var res = await _runner.RunAsync(repoPath, ["restore", "--worktree", "--", file.Path], ct: ct)
            .ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_DiscardFileFailed", file.Path));
    }

    public async Task StageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default)
    {
        var patch = GitDiffParser.BuildHunkPatch(fileDiff, hunk);
        var res = await _runner.RunAsync(repoPath, ["apply", "--cached", "--whitespace=nowarn", "-"], patch, ct)
            .ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_StageHunkFailed"));
    }

    public async Task UnstageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default)
    {
        var patch = GitDiffParser.BuildHunkPatch(fileDiff, hunk);
        var res = await _runner.RunAsync(repoPath, ["apply", "--cached", "-R", "--whitespace=nowarn", "-"], patch, ct)
            .ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_UnstageHunkFailed"));
    }

    public async Task DiscardHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default)
    {
        var patch = GitDiffParser.BuildHunkPatch(fileDiff, hunk);
        var res = await _runner.RunAsync(repoPath, ["apply", "-R", "--whitespace=nowarn", "-"], patch, ct)
            .ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_DiscardHunkFailed"));
    }

    public async Task CommitAsync(string repoPath, string message, bool amend = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException(AppLocalization.GetString("Git_CommitMessageEmpty"), nameof(message));
        }

        var args = new List<string> { "commit", "-F", "-" };
        if (amend)
        {
            args.Add("--amend");
        }

        var res = await _runner.RunAsync(repoPath, args, message, ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_CommitFailed"));
    }

    public async Task<IReadOnlyList<string>> ListRepositoryFilesAsync(
        string repoPath,
        string? revision = null,
        CancellationToken ct = default,
        bool indexOnly = false)
    {
        GitCommandResult res;
        if (string.IsNullOrWhiteSpace(revision))
        {
            res = await _runner.RunAsync(
                repoPath,
                indexOnly ? ["ls-files", "--cached", "-z"] : ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
                ct: ct).ConfigureAwait(false);
        }
        else
        {
            res = await _runner.RunAsync(
                repoPath,
                ["ls-tree", "-r", "--name-only", "-z", revision],
                ct: ct).ConfigureAwait(false);
        }

        if (!res.IsSuccess || string.IsNullOrEmpty(res.StdOut))
        {
            return [];
        }

        return res.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<IReadOnlyList<TextSearchMatch>> SearchTextAsync(
        string repoPath,
        string query,
        string? revision = null,
        int maxResults = 100,
        CancellationToken ct = default,
        bool indexOnly = false)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
        {
            return [];
        }

        var args = new List<string> { "grep", "-n", "-I", "-F", "-i", "-z", "--max-count=50" };
        if (string.IsNullOrWhiteSpace(revision))
        {
            args.Add(indexOnly ? "--cached" : "--untracked");
            args.Add("-e");
            args.Add(query);
        }
        else
        {
            args.Add("-e");
            args.Add(query);
            args.Add(revision);
        }

        var results = new List<TextSearchMatch>();
        var revPrefix = !string.IsNullOrWhiteSpace(revision) ? $"{revision}:" : null;
        var res = await _runner.RunStreamingAsync(repoPath, args,
            (output, token) => ReadMatchesAsync(output, revPrefix, maxResults, results, token), ct).ConfigureAwait(false);
        // git grep 没有匹配项时返回 1。
        if (res.ExitCode != 1) res.EnsureSuccess(AppLocalization.GetString("Git_SearchTextFailed"));
        return results;
    }

    internal static async Task<bool> ReadMatchesAsync(TextReader output, string? revPrefix,
        int maxResults, List<TextSearchMatch> results, CancellationToken token)
    {
        // -z 输出为 path\0line\0text\n。路径本身可含换行，必须先读到 NUL。
        var buffer = new char[8192];
        var field = new StringBuilder();
        string? path = null;
        int? number = null;
        int count;
        while ((count = await output.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            token.ThrowIfCancellationRequested();
            var start = 0;
            while (start < count)
            {
                var delimiter = number.HasValue ? '\n' : '\0';
                var end = Array.IndexOf(buffer, delimiter, start, count - start);
                if (end < 0)
                {
                    field.Append(buffer, start, count - start);
                    break;
                }

                field.Append(buffer, start, end - start);
                var value = field.ToString();
                field.Clear();
                start = end + 1;
                if (path is null)
                {
                    path = revPrefix is not null && value.StartsWith(revPrefix, StringComparison.Ordinal)
                        ? value[revPrefix.Length..] : value;
                }
                else if (!number.HasValue)
                {
                    number = int.TryParse(value, out var lineNumber) ? lineNumber : 0;
                }
                else
                {
                    if (number.Value > 0) results.Add(new TextSearchMatch(path, number.Value, value.Trim()));
                    if (results.Count >= maxResults) return true;
                    path = null;
                    number = null;
                }
            }
        }

        // 最后一条记录可能没有换行。只有路径和行号都已完整读入时才接收。
        if (path is not null && number is > 0)
            results.Add(new TextSearchMatch(path, number.Value, field.ToString().Trim()));
        return false;
    }

    private async Task<string> ResolveFirstParentOrEmptyTreeAsync(string repoPath, string sha, CancellationToken ct)
    {
        return await HasParentAsync(repoPath, sha, ct).ConfigureAwait(false)
            ? $"{sha}^1"
            : EmptyTreeHash;
    }

    private async Task<bool> HasParentAsync(string repoPath, string sha, CancellationToken ct)
    {
        var res = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", $"{sha}^1"], ct: ct)
            .ConfigureAwait(false);
        return res.IsSuccess && !string.IsNullOrWhiteSpace(res.StdOut);
    }

    private async Task<(bool Found, string? Text)> ReadBlobTextAsync(string repoPath, string objectSpec, CancellationToken ct)
    {
        string? text = null;
        var result = await _runner.RunStreamingAsync(repoPath, ["show", objectSpec], async (reader, token) =>
        {
            text = await ReadTextAsync(reader.BaseStream, skipUtf8Bom: true, token).ConfigureAwait(false);
            return text is null;
        }, ct).ConfigureAwait(false);
        return (result.IsSuccess, text);
    }

    private static IReadOnlyList<FileChangeItem> ParseDiffTreeNameStatus(
        string output,
        IReadOnlyDictionary<(string Path, bool IsStaged), (int Adds, int Dels)> numstat)
    {
        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<FileChangeItem>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var codeToken = tokens[i];
            if (codeToken.Length == 0)
            {
                continue;
            }

            var code = codeToken[0];
            if ((code == 'R' || code == 'C') && i + 2 < tokens.Length)
            {
                var oldPath = tokens[++i];
                var newPath = tokens[++i];
                var status = code == 'R' ? FileChangeStatus.Renamed : FileChangeStatus.Copied;
                numstat.TryGetValue((newPath, false), out var counts);
                result.Add(new FileChangeItem(newPath, oldPath, status, IsStaged: false, counts.Adds, counts.Dels));
            }
            else if (i + 1 < tokens.Length)
            {
                var path = tokens[++i];
                var status = code switch
                {
                    'A' => FileChangeStatus.Added,
                    'D' => FileChangeStatus.Deleted,
                    'T' or 'M' => FileChangeStatus.Modified,
                    _ => FileChangeStatus.Modified
                };
                numstat.TryGetValue((path, false), out var counts);
                result.Add(new FileChangeItem(path, null, status, IsStaged: false, counts.Adds, counts.Dels));
            }
        }

        return result;
    }

    private static string ToNativePath(string repoPath, string gitRelativePath) =>
        Path.Combine(repoPath, gitRelativePath.Replace('/', Path.DirectorySeparatorChar));

    private static async Task<string?> ReadWorktreeTextAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return string.Empty;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadTextAsync(stream, skipUtf8Bom: false, ct).ConfigureAwait(false);
    }

    // null 表示二进制。Git 管道不可回退，保留探测字节并跨块解码 UTF-8。
    private static async Task<string?> ReadTextAsync(Stream stream, bool skipUtf8Bom, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)
            .ConfigureAwait(false);
        if (buffer.AsSpan(0, read).Contains((byte)0)) return null;
        var offset = skipUtf8Bom && buffer.AsSpan(0, read).StartsWith(Encoding.UTF8.Preamble)
            ? Encoding.UTF8.Preamble.Length : 0;
        if (read < buffer.Length) return Encoding.UTF8.GetString(buffer, offset, read - offset);

        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var text = new StringBuilder(buffer.Length);
        while (true)
        {
            var length = decoder.GetChars(buffer, offset, read - offset, chars, 0, flush: read == 0);
            text.Append(chars, 0, length);
            if (read == 0) return text.ToString();
            offset = 0;
            read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<FileChangeItem>> GetTargetFilesAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct = default)
    {
        if (target is WorkingTreeTarget wt)
        {
            var status = await GetWorkingTreeStatusAsync(repoPath, ct).ConfigureAwait(false);
            return wt.StagedOnly
                ? status.Staged
                : [.. status.Staged, .. status.Unstaged, .. status.Untracked];
        }

        if (target is SingleCommitTarget commit)
        {
            return await GetCommitFilesAsync(repoPath, commit.Sha, ct).ConfigureAwait(false);
        }

        var (leftRev, rightRev) = await TryResolveRevisionPairAsync(repoPath, target, ct).ConfigureAwait(false);
        var nameStatusTask = _runner.RunAsync(
            repoPath,
            ["diff", "--name-status", "-z", "-M", leftRev, rightRev],
            ct: ct);
        var numstatTask = _runner.RunAsync(
            repoPath,
            ["diff", "--numstat", "-z", "-M", leftRev, rightRev],
            ct: ct);

        await Task.WhenAll(nameStatusTask, numstatTask).ConfigureAwait(false);
        nameStatusTask.Result.EnsureSuccess(AppLocalization.Format("Git_TargetFilesFailed", target.DisplayTitle));

        var numstat = new Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>();
        if (numstatTask.Result.IsSuccess)
        {
            GitStatusParser.ParseNumstatNullSeparated(numstatTask.Result.StdOut, isStaged: false, numstat);
        }

        var items = ParseDiffTreeNameStatus(nameStatusTask.Result.StdOut, numstat).ToList();
        if (target is StashTarget stash && await HasCommitObjectAsync(repoPath, $"{stash.Revision}^3", ct).ConfigureAwait(false))
        {
            var untrackedRes = await _runner.RunAsync(
                repoPath,
                ["ls-tree", "-r", "--name-only", "-z", $"{stash.Revision}^3"],
                ct: ct).ConfigureAwait(false);
            if (untrackedRes.IsSuccess && !string.IsNullOrEmpty(untrackedRes.StdOut))
            {
                var seen = items.Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
                foreach (var path in untrackedRes.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (seen.Add(path))
                    {
                        items.Add(new FileChangeItem(path, null, FileChangeStatus.Untracked, IsStaged: false, 0, 0));
                    }
                }
            }
        }

        return items;
    }

    public async Task<IReadOnlyList<GitBranch>> GetBranchesAsync(
        string repoPath,
        CancellationToken ct = default)
    {
        var res = await _runner.RunAsync(
            repoPath,
            ["for-each-ref", "--format=%(HEAD)%00%(refname:short)%00%(refname)%00%(objectname)", "refs/heads", "refs/remotes"],
            ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_BranchesFailed"));

        if (string.IsNullOrWhiteSpace(res.StdOut))
        {
            return [];
        }

        var branches = new List<GitBranch>();
        foreach (var raw in res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            var parts = line.Split('\0');
            if (parts.Length < 4)
            {
                continue;
            }

            var headMark = parts[0].Trim();
            var shortName = parts[1].Trim();
            var fullRef = parts[2].Trim();
            var tipSha = parts[3].Trim();

            if (fullRef.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            var isCurrent = headMark == "*";
            var isRemote = fullRef.StartsWith("refs/remotes/", StringComparison.Ordinal);
            branches.Add(new GitBranch(shortName, isCurrent, isRemote, tipSha));
        }

        return branches
            .OrderBy(b => b.IsRemote ? 1 : 0)
            .ThenByDescending(b => b.IsCurrent)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task SwitchBranchAsync(
        string repoPath,
        string branchName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            throw new ArgumentException(AppLocalization.GetString("Git_BranchNameEmpty"), nameof(branchName));
        }

        var res = await _runner.RunAsync(repoPath, ["switch", branchName], ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_SwitchBranchFailed", branchName));
    }

    public async Task<IReadOnlyList<GitStash>> GetStashesAsync(
        string repoPath,
        CancellationToken ct = default)
    {
        var res = await _runner.RunAsync(
            repoPath,
            ["stash", "list", "--format=%gd%x00%gs%x00%cI%x00%H"],
            ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_StashesFailed"));

        if (string.IsNullOrWhiteSpace(res.StdOut))
        {
            return [];
        }

        var list = new List<GitStash>();
        foreach (var raw in res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            var parts = line.Split('\0');
            if (parts.Length < 4)
            {
                continue;
            }

            var refName = parts[0].Trim();
            var subject = parts[1].Trim();
            var dateStr = parts[2].Trim();

            var index = list.Count;
            var openBrace = refName.IndexOf('{');
            var closeBrace = refName.IndexOf('}');
            if (openBrace >= 0 && closeBrace > openBrace &&
                int.TryParse(refName[(openBrace + 1)..closeBrace], out var parsedIdx))
            {
                index = parsedIdx;
            }

            var branchName = string.Empty;
            var message = subject;
            var colonIdx = subject.IndexOf(": ", StringComparison.Ordinal);
            if (colonIdx > 0)
            {
                var prefix = subject[..colonIdx];
                if (prefix.StartsWith("WIP on ", StringComparison.Ordinal))
                {
                    branchName = prefix["WIP on ".Length..];
                }
                else if (prefix.StartsWith("On ", StringComparison.Ordinal))
                {
                    branchName = prefix["On ".Length..];
                }

                message = subject[(colonIdx + 2)..];
            }

            var createdAt = DateTimeOffset.TryParse(dateStr, out var dt) ? dt : DateTimeOffset.Now;
            list.Add(new GitStash(index, refName, branchName, message, createdAt, parts[3]));
        }

        return list;
    }

    public async Task CreateStashAsync(
        string repoPath,
        string? message = null,
        bool includeUntracked = true,
        CancellationToken ct = default)
    {
        var args = new List<string> { "stash", "push" };
        if (includeUntracked)
        {
            args.Add("-u");
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            args.Add("-m");
            args.Add(message);
        }

        var res = await _runner.RunAsync(repoPath, args, ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.GetString("Git_CreateStashFailed"));
    }

    private async Task VerifyStashAsync(string repoPath, GitStash stash, CancellationToken ct)
    {
        var result = await _runner.RunAsync(repoPath,
            ["rev-parse", "--verify", "--quiet", "--end-of-options", $"refs/{stash.RefName}"], ct: ct).ConfigureAwait(false);
        if (!result.IsSuccess || !string.Equals(result.StdOut.Trim(), stash.Sha, StringComparison.Ordinal))
            throw new InvalidOperationException(AppLocalization.Format("Git_StashChanged", stash.RefName));
    }

    public async Task ApplyStashAsync(string repoPath, GitStash stash, CancellationToken ct = default)
    {
        await VerifyStashAsync(repoPath, stash, ct).ConfigureAwait(false);
        var res = await _runner.RunAsync(repoPath, ["stash", "apply", stash.Sha], ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_ApplyStashFailed", stash.RefName));
    }

    public async Task PopStashAsync(string repoPath, GitStash stash, CancellationToken ct = default)
    {
        // apply 可以直接使用 SHA，drop 只接受序号。应用成功后再次核对序号，冲突时保留储藏。
        await ApplyStashAsync(repoPath, stash, ct).ConfigureAwait(false);
        try
        {
            await DropStashAsync(repoPath, stash, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(AppLocalization.Format("Git_PopStashFailed", stash.RefName, ex.Message), ex);
        }
    }

    public async Task DropStashAsync(string repoPath, GitStash stash, CancellationToken ct = default)
    {
        await VerifyStashAsync(repoPath, stash, ct).ConfigureAwait(false);
        var res = await _runner.RunAsync(repoPath, ["stash", "drop", stash.RefName], ct: ct).ConfigureAwait(false);
        res.EnsureSuccess(AppLocalization.Format("Git_DropStashFailed", stash.RefName));
    }

    public async Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(
        string repoPath,
        ReviewTarget target,
        FileChangeItem file,
        CancellationToken ct = default)
    {
        var diff = await GetFileDiffAsync(repoPath, target, file, ct: ct).ConfigureAwait(false);
        return await GetSubmoduleDiffSummaryAsync(repoPath, diff, ct).ConfigureAwait(false);
    }

    public async Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(
        string repoPath, FileDiff diff, CancellationToken ct = default)
    {
        // 历史提交的文件状态可能只是 Modified，需同时识别 gitlink 模式。
        if (diff.Status != FileChangeStatus.Submodule &&
            !diff.RawFileHeaders.Any(h => h.EndsWith(" 160000", StringComparison.Ordinal) &&
                (h.StartsWith("index ", StringComparison.Ordinal) || h.Contains("mode ", StringComparison.Ordinal))))
        {
            return null;
        }

        string? oldSha = null;
        string? newSha = null;
        var isDirty = false;
        const string prefix = "Subproject commit ";
        foreach (var line in diff.Hunks.SelectMany(h => h.Lines))
        {
            if (!line.Text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var value = line.Text[prefix.Length..].Trim();
            if (line.Kind == DiffLineKind.Deleted)
            {
                oldSha = value;
            }
            else if (line.Kind == DiffLineKind.Added)
            {
                isDirty = value.EndsWith("-dirty", StringComparison.Ordinal);
                newSha = isDirty ? value[..^"-dirty".Length] : value;
            }
        }

        if (oldSha is null && newSha is null)
        {
            return null;
        }

        IReadOnlyList<string> commits = [];
        var submoduleDir = ToNativePath(repoPath, diff.FilePath);
        var gitMarker = Path.Combine(submoduleDir, ".git");
        var isInitialized = Directory.Exists(submoduleDir) && (Directory.Exists(gitMarker) || File.Exists(gitMarker));
        if (isInitialized && !string.IsNullOrEmpty(oldSha) && !string.IsNullOrEmpty(newSha) &&
            !string.Equals(oldSha, newSha, StringComparison.Ordinal))
        {
            var logRes = await _runner.RunAsync(
                submoduleDir,
                ["log", "--oneline", "-n", "20", $"{oldSha}..{newSha}"],
                ct: ct).ConfigureAwait(false);
            if (logRes.IsSuccess && !string.IsNullOrWhiteSpace(logRes.StdOut))
            {
                commits = logRes.StdOut
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.TrimEnd('\r'))
                    .ToList();
            }
        }

        var summaryText = AppLocalization.FormatSubmoduleSummary(oldSha, newSha, isDirty, isInitialized);
        return new SubmoduleDiffSummary(diff.FilePath, oldSha, newSha, isDirty, summaryText, commits, isInitialized);
    }

    private async Task<(string LeftRev, string RightRev)> TryResolveRevisionPairAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct)
    {
        switch (target)
        {
            case SingleCommitTarget commit:
                var parent = await ResolveFirstParentOrEmptyTreeAsync(repoPath, commit.Sha, ct).ConfigureAwait(false);
                return (parent, commit.Sha);

            case CommitRangeTarget range:
                var left = string.IsNullOrWhiteSpace(range.BaseSha) ? EmptyTreeHash : range.BaseSha;
                return (left, range.HeadSha);

            case BranchCompareTarget compare:
                if (!compare.ThreeDot)
                {
                    return (compare.BaseRef, compare.TargetRef);
                }

                var mbRes = await _runner.RunAsync(
                    repoPath,
                    ["merge-base", compare.BaseRef, compare.TargetRef],
                    ct: ct).ConfigureAwait(false);
                var mergeBase = mbRes.IsSuccess ? mbRes.StdOut.Trim() : string.Empty;
                return (string.IsNullOrEmpty(mergeBase) ? EmptyTreeHash : mergeBase, compare.TargetRef);

            case StashTarget stash:
                return ($"{stash.Revision}^1", stash.Revision);

            default:
                throw new NotSupportedException(AppLocalization.Format("Git_UnsupportedReviewTarget", target.GetType().Name));
        }
    }

    private async Task<bool> HasCommitObjectAsync(string repoPath, string revSpec, CancellationToken ct)
    {
        var res = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", revSpec], ct: ct)
            .ConfigureAwait(false);
        return res.IsSuccess && !string.IsNullOrWhiteSpace(res.StdOut);
    }

    // 查找服务读取目标右侧。左侧查询先转换到同一份索引或历史树，回跳仍保留原审查目标。
    public async Task<ReviewTarget> GetLookupTargetAsync(
        string repoPath, ReviewTarget target, DiffSide side, CancellationToken ct = default)
    {
        if (side == DiffSide.Right) return target;
        if (target is WorkingTreeTarget wt)
            return wt.StagedOnly ? new SingleCommitTarget("HEAD") : new WorkingTreeTarget(true);

        var (left, _) = await TryResolveRevisionPairAsync(repoPath, target, ct).ConfigureAwait(false);
        return new SingleCommitTarget(left);
    }

    public async Task<ProjectMapSnapshotKey?> ResolveProjectMapSnapshotKeyAsync(
        string repoPath,
        ReviewTarget target,
        long workingTreeGeneration = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        switch (target)
        {
            case WorkingTreeTarget { StagedOnly: true }:
            {
                var headRes = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", "HEAD"], ct: ct)
                    .ConfigureAwait(false);
                var headSha = headRes.IsSuccess ? headRes.StdOut.Trim() : string.Empty;
                var hasHead = !string.IsNullOrEmpty(headSha);
                return new ProjectMapSnapshotKey(
                    repoPath,
                    target.TargetKey,
                    hasHead ? ProjectMapSnapshotSideKind.Commit : ProjectMapSnapshotSideKind.Empty,
                    hasHead ? headSha : EmptyTreeHash,
                    ProjectMapSnapshotSideKind.Index,
                    null,
                    workingTreeGeneration);
            }

            case WorkingTreeTarget { StagedOnly: false }:
                return new ProjectMapSnapshotKey(
                    repoPath,
                    target.TargetKey,
                    ProjectMapSnapshotSideKind.Index,
                    null,
                    ProjectMapSnapshotSideKind.WorkingDisk,
                    null,
                    workingTreeGeneration);

            case SingleCommitTarget commit:
            {
                var resolvedHead = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", commit.Sha], ct: ct)
                    .ConfigureAwait(false);
                var headSha = resolvedHead.IsSuccess && !string.IsNullOrWhiteSpace(resolvedHead.StdOut)
                    ? resolvedHead.StdOut.Trim()
                    : commit.Sha;
                var parentRes = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", $"{headSha}^1"], ct: ct)
                    .ConfigureAwait(false);
                var parentSha = parentRes.IsSuccess ? parentRes.StdOut.Trim() : string.Empty;
                var hasParent = !string.IsNullOrEmpty(parentSha);
                return new ProjectMapSnapshotKey(
                    repoPath,
                    target.TargetKey,
                    hasParent ? ProjectMapSnapshotSideKind.Commit : ProjectMapSnapshotSideKind.Empty,
                    hasParent ? parentSha : EmptyTreeHash,
                    ProjectMapSnapshotSideKind.Commit,
                    headSha);
            }

            case CommitRangeTarget range:
            {
                var baseEmpty = string.IsNullOrWhiteSpace(range.BaseSha) ||
                                string.Equals(range.BaseSha, EmptyTreeHash, StringComparison.OrdinalIgnoreCase);
                string baseRev = EmptyTreeHash;
                if (!baseEmpty)
                {
                    var baseRes = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", range.BaseSha], ct: ct)
                        .ConfigureAwait(false);
                    baseRev = baseRes.IsSuccess && !string.IsNullOrWhiteSpace(baseRes.StdOut)
                        ? baseRes.StdOut.Trim()
                        : range.BaseSha;
                }

                var headRes = await _runner.RunAsync(repoPath, ["rev-parse", "--verify", "-q", range.HeadSha], ct: ct)
                    .ConfigureAwait(false);
                var headRev = headRes.IsSuccess && !string.IsNullOrWhiteSpace(headRes.StdOut)
                    ? headRes.StdOut.Trim()
                    : range.HeadSha;

                return new ProjectMapSnapshotKey(
                    repoPath,
                    target.TargetKey,
                    baseEmpty ? ProjectMapSnapshotSideKind.Empty : ProjectMapSnapshotSideKind.Commit,
                    baseRev,
                    ProjectMapSnapshotSideKind.Commit,
                    headRev);
            }

            default:
                // BranchCompareTarget / StashTarget 留到 v1.5，显式返回 null 触发不支持提示。
                return null;
        }
    }

    public async Task<ProjectSnapshotFileListResult> ListSnapshotFilesAsync(
        string repoPath,
        ProjectMapSnapshotSideKind sideKind,
        string? revision,
        int maxEntries = 50_000,
        long maxBytes = 8 * 1024 * 1024,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxEntries <= 0 || maxBytes <= 0)
        {
            return new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.Truncated, [], [], 0);
        }

        if (sideKind == ProjectMapSnapshotSideKind.Empty ||
            (sideKind == ProjectMapSnapshotSideKind.Commit &&
             string.Equals(revision, EmptyTreeHash, StringComparison.OrdinalIgnoreCase)))
        {
            return new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.EmptyRepository, [], [], 0);
        }

        try
        {
            return sideKind switch
            {
                ProjectMapSnapshotSideKind.Commit => await ListCommitTreeFilesAsync(repoPath, revision!, maxEntries, maxBytes, ct).ConfigureAwait(false),
                ProjectMapSnapshotSideKind.Index => await ListIndexFilesAsync(repoPath, maxEntries, maxBytes, ct).ConfigureAwait(false),
                ProjectMapSnapshotSideKind.WorkingDisk => await ListWorkingDiskFilesAsync(repoPath, maxEntries, maxBytes, ct).ConfigureAwait(false),
                _ => new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.EmptyRepository, [], [], 0)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.Failed, [], [], 0, ex.Message);
        }
    }

    private async Task<ProjectSnapshotFileListResult> ListCommitTreeFilesAsync(
        string repoPath,
        string revision,
        int maxEntries,
        long maxBytes,
        CancellationToken ct)
    {
        var entries = new List<ProjectSnapshotFileEntry>();
        long totalBytes = 0;
        var truncated = false;

        var res = await _runner.RunStreamingAsync(
            repoPath,
            ["ls-tree", "-r", "-z", revision],
            async (reader, token) =>
            {
                await foreach (var record in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    totalBytes += Encoding.UTF8.GetByteCount(record) + 1;
                    if (totalBytes > maxBytes || entries.Count >= maxEntries)
                    {
                        truncated = true;
                        return true;
                    }

                    // 格式: "<mode> <type> <object>\t<path>"
                    var tab = record.IndexOf('\t');
                    if (tab <= 0 || tab + 1 >= record.Length)
                    {
                        continue;
                    }

                    var meta = record[..tab];
                    var path = record[(tab + 1)..];
                    var parts = meta.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3 || !string.Equals(parts[1], "blob", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    entries.Add(new ProjectSnapshotFileEntry(path, parts[2]));
                }

                return false;
            },
            ct).ConfigureAwait(false);

        if (!truncated && !res.IsSuccess)
        {
            if (res.StdErr.Contains("Not a valid object name", StringComparison.OrdinalIgnoreCase))
            {
                return new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.EmptyRepository, [], [], totalBytes);
            }

            return new ProjectSnapshotFileListResult(
                ProjectSnapshotListStatus.Failed, [], [], totalBytes,
                string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut.Trim() : res.StdErr.Trim());
        }

        var status = truncated
            ? ProjectSnapshotListStatus.Truncated
            : entries.Count == 0 ? ProjectSnapshotListStatus.EmptyRepository : ProjectSnapshotListStatus.Success;
        return new ProjectSnapshotFileListResult(status, entries, [], totalBytes);
    }

    private async Task<ProjectSnapshotFileListResult> ListIndexFilesAsync(
        string repoPath,
        int maxEntries,
        long maxBytes,
        CancellationToken ct)
    {
        var entries = new List<ProjectSnapshotFileEntry>();
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var seenNormal = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        var truncated = false;

        var res = await _runner.RunStreamingAsync(
            repoPath,
            ["ls-files", "--stage", "-z"],
            async (reader, token) =>
            {
                await foreach (var record in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    totalBytes += Encoding.UTF8.GetByteCount(record) + 1;
                    if (totalBytes > maxBytes || entries.Count + conflicted.Count >= maxEntries)
                    {
                        truncated = true;
                        return true;
                    }

                    // 格式: "<mode> <object> <stage>\t<path>"
                    var tab = record.IndexOf('\t');
                    if (tab <= 0 || tab + 1 >= record.Length)
                    {
                        continue;
                    }

                    var meta = record[..tab];
                    var path = record[(tab + 1)..];
                    var parts = meta.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3 || string.Equals(parts[0], "160000", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var stage = parts[2];
                    if (!string.Equals(stage, "0", StringComparison.Ordinal))
                    {
                        conflicted.Add(path);
                        continue;
                    }

                    if (seenNormal.Add(path))
                    {
                        entries.Add(new ProjectSnapshotFileEntry(path, parts[1]));
                    }
                }

                return false;
            },
            ct).ConfigureAwait(false);

        if (!truncated && !res.IsSuccess)
        {
            return new ProjectSnapshotFileListResult(
                ProjectSnapshotListStatus.Failed, [], [], totalBytes,
                string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut.Trim() : res.StdErr.Trim());
        }

        if (conflicted.Count > 0)
        {
            entries.RemoveAll(e => conflicted.Contains(e.Path));
            foreach (var cPath in conflicted.OrderBy(p => p, StringComparer.Ordinal))
            {
                entries.Add(new ProjectSnapshotFileEntry(cPath, null, IsConflicted: true));
            }
        }

        var status = truncated
            ? ProjectSnapshotListStatus.Truncated
            : entries.Count == 0 ? ProjectSnapshotListStatus.EmptyRepository : ProjectSnapshotListStatus.Success;
        return new ProjectSnapshotFileListResult(status, entries, conflicted.OrderBy(p => p, StringComparer.Ordinal).ToArray(), totalBytes);
    }

    private async Task<ProjectSnapshotFileListResult> ListWorkingDiskFilesAsync(
        string repoPath,
        int maxEntries,
        long maxBytes,
        CancellationToken ct)
    {
        var deletedPaths = new HashSet<string>(StringComparer.Ordinal);
        var conflictedPaths = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;

        // 1. 收集工作区已删除路径（这些路径不应进入工作区磁盘快照，但旧侧索引仍保留删除证据）
        var deletedRes = await _runner.RunStreamingAsync(
            repoPath,
            ["ls-files", "--deleted", "-z"],
            async (reader, token) =>
            {
                await foreach (var path in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    if (path.Length > 0) deletedPaths.Add(path);
                    if (deletedPaths.Count >= maxEntries) return true;
                }

                return false;
            },
            ct).ConfigureAwait(false);

        // 2. 收集索引未合并冲突路径
        var unmergedRes = await _runner.RunStreamingAsync(
            repoPath,
            ["ls-files", "--unmerged", "-z"],
            async (reader, token) =>
            {
                await foreach (var record in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    var tab = record.IndexOf('\t');
                    if (tab > 0 && tab + 1 < record.Length)
                    {
                        conflictedPaths.Add(record[(tab + 1)..]);
                    }

                    if (conflictedPaths.Count >= maxEntries) return true;
                }

                return false;
            },
            ct).ConfigureAwait(false);

        // 3. 收集未跟踪未忽略路径以标明 IsUntracked
        var untrackedPaths = new HashSet<string>(StringComparer.Ordinal);
        await _runner.RunStreamingAsync(
            repoPath,
            ["ls-files", "--others", "--exclude-standard", "-z"],
            async (reader, token) =>
            {
                await foreach (var path in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    if (path.Length > 0) untrackedPaths.Add(path);
                    if (untrackedPaths.Count >= maxEntries) return true;
                }

                return false;
            },
            ct).ConfigureAwait(false);

        // 4. 枚举全部索引 + 未忽略未跟踪路径，剔除已删除路径并应用硬预算上限
        var entries = new List<ProjectSnapshotFileEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;

        var listRes = await _runner.RunStreamingAsync(
            repoPath,
            ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
            async (reader, token) =>
            {
                await foreach (var path in ReadNullTerminatedRecordsAsync(reader, token).ConfigureAwait(false))
                {
                    if (path.Length == 0) continue;
                    totalBytes += Encoding.UTF8.GetByteCount(path) + 1;
                    if (totalBytes > maxBytes || entries.Count >= maxEntries)
                    {
                        truncated = true;
                        return true;
                    }

                    if (deletedPaths.Contains(path) || !seen.Add(path))
                    {
                        continue;
                    }

                    var fullPath = ToNativePath(repoPath, path);
                    if (!File.Exists(fullPath))
                    {
                        // 过滤子模块目录、失效符号链接或并发刚删除的路径
                        continue;
                    }

                    entries.Add(new ProjectSnapshotFileEntry(
                        path,
                        BlobId: null,
                        IsConflicted: conflictedPaths.Contains(path),
                        IsDeleted: false,
                        IsUntracked: untrackedPaths.Contains(path)));
                }

                return false;
            },
            ct).ConfigureAwait(false);

        if (!truncated && (!listRes.IsSuccess || !deletedRes.IsSuccess || !unmergedRes.IsSuccess))
        {
            var err = !listRes.IsSuccess ? listRes.StdErr : !deletedRes.IsSuccess ? deletedRes.StdErr : unmergedRes.StdErr;
            return new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.Failed, [], [], totalBytes, err.Trim());
        }

        var status = truncated
            ? ProjectSnapshotListStatus.Truncated
            : entries.Count == 0 ? ProjectSnapshotListStatus.EmptyRepository : ProjectSnapshotListStatus.Success;
        return new ProjectSnapshotFileListResult(
            status,
            entries,
            conflictedPaths.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            totalBytes);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> ReadBlobsBatchAsync(
        string repoPath,
        IReadOnlyList<string> objectIds,
        int maxFileBytes = 512 * 1024,
        long maxTotalBytes = 64 * 1024 * 1024,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var distinctIds = objectIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (distinctIds.Length == 0)
        {
            return new Dictionary<string, byte[]>(StringComparer.Ordinal);
        }

        var results = new Dictionary<string, byte[]>(distinctIds.Length, StringComparer.Ordinal);
        long totalRead = 0;

        await _runner.RunBatchStreamAsync(
            repoPath,
            ["cat-file", "--batch"],
            async (stdin, token) =>
            {
                var sb = new StringBuilder(distinctIds.Length * 42);
                foreach (var oid in distinctIds)
                {
                    sb.Append(oid).Append('\n');
                }

                var payload = Encoding.UTF8.GetBytes(sb.ToString());
                await stdin.WriteAsync(payload, token).ConfigureAwait(false);
            },
            async (stdout, token) =>
            {
                var discardBuf = new byte[8192];
                for (var i = 0; i < distinctIds.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var header = await ReadAsciiLineAsync(stdout, token).ConfigureAwait(false);
                    if (header is null)
                    {
                        break;
                    }

                    // 格式: "<oid> missing" 或 "<oid> <type> <size>"
                    var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || string.Equals(parts[1], "missing", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (parts.Length < 3 || !long.TryParse(parts[2], out var size) || size < 0)
                    {
                        continue;
                    }

                    var oid = parts[0];
                    var isBlob = string.Equals(parts[1], "blob", StringComparison.Ordinal);

                    if (!isBlob || size > maxFileBytes || totalRead + size > maxTotalBytes)
                    {
                        if (totalRead + size > maxTotalBytes && isBlob && size <= maxFileBytes)
                        {
                            // 累计读取已触预算上限，立即提前结束管道
                            return true;
                        }

                        await SkipExactlyAsync(stdout, size + 1, discardBuf, token).ConfigureAwait(false);
                        continue;
                    }

                    var data = new byte[size];
                    if (size > 0)
                    {
                        await stdout.ReadExactlyAsync(data, token).ConfigureAwait(false);
                    }

                    // 读取对象末尾分隔符 '\n'
                    var lf = new byte[1];
                    await stdout.ReadExactlyAsync(lf, token).ConfigureAwait(false);

                    totalRead += size;
                    results[oid] = data;
                }

                return false;
            },
            ct).ConfigureAwait(false);

        return results;
    }

    private static async IAsyncEnumerable<string> ReadNullTerminatedRecordsAsync(
        StreamReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new char[8192];
        var current = new StringBuilder(256);
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var start = 0;
            while (start < read)
            {
                var nul = Array.IndexOf(buffer, '\0', start, read - start);
                if (nul < 0)
                {
                    current.Append(buffer, start, read - start);
                    break;
                }

                current.Append(buffer, start, nul - start);
                yield return current.ToString();
                current.Clear();
                start = nul + 1;
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static async Task<string?> ReadAsciiLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(96);
        var single = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(single, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }

            if (single[0] == (byte)'\n')
            {
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }

                return Encoding.ASCII.GetString(bytes.ToArray());
            }

            bytes.Add(single[0]);
        }
    }

    private static async Task SkipExactlyAsync(Stream stream, long count, byte[] scratch, CancellationToken ct)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(remaining, scratch.Length);
            var n = await stream.ReadAsync(scratch.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n == 0) break;
            remaining -= n;
        }
    }
}
