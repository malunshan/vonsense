using System.Text.RegularExpressions;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.Git.Parsers;

public static partial class GitBlameParser
{
    private const string UncommittedSha = "0000000000000000000000000000000000000000";

    [GeneratedRegex(@"^([0-9a-f]{40})\s+(\d+)\s+(\d+)(?:\s+(\d+))?$")]
    private static partial Regex BlameHeaderRegex();

    private sealed class CommitMeta(string sha)
    {
        public string Sha { get; } = sha;
        public string ShortSha { get; } = sha[..7];
        public string Author { get; set; } = string.Empty;
        public long AuthorTimeUnix { get; set; }
        public int TzOffsetMinutes { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string Filename { get; set; } = string.Empty;
        public string? PreviousCommitSha { get; set; }
        public string? PreviousFilePath { get; set; }
    }

    public static BlameDocument Parse(string repoPath, string revision, string filePath, string porcelainOutput, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
        {
            return new BlameDocument(repoPath, revision, filePath, []);
        }

        var metaCache = new Dictionary<string, CommitMeta>(StringComparer.Ordinal);
        var entries = new List<(string Sha, int OrigLine, int FinalLine, CommitMeta Meta, string Content)>();

        string? currentSha = null;
        var currentOrigLine = 0;
        var currentFinalLine = 0;
        CommitMeta? currentMeta = null;

        foreach (var range in porcelainOutput.AsSpan().Split('\n'))
        {
            ct.ThrowIfCancellationRequested();
            var raw = porcelainOutput.AsSpan(range);
            var line = (raw.EndsWith("\r") ? raw[..^1] : raw).ToString();
            if (line.Length == 0 && currentSha is null)
            {
                continue;
            }

            if (currentSha is null)
            {
                var match = BlameHeaderRegex().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                currentSha = match.Groups[1].Value;
                currentOrigLine = int.Parse(match.Groups[2].Value);
                currentFinalLine = int.Parse(match.Groups[3].Value);

                if (!metaCache.TryGetValue(currentSha, out currentMeta))
                {
                    currentMeta = new CommitMeta(currentSha) { Filename = filePath };
                    metaCache[currentSha] = currentMeta;
                }

                continue;
            }

            if (line.StartsWith('\t'))
            {
                var codeContent = line[1..];
                entries.Add((currentMeta!.Sha, currentOrigLine, currentFinalLine, currentMeta!, codeContent));
                currentSha = null;
                currentMeta = null;
                continue;
            }

            if (line.StartsWith("author ", StringComparison.Ordinal))
            {
                currentMeta!.Author = line["author ".Length..];
            }
            else if (line.StartsWith("author-time ", StringComparison.Ordinal) &&
                     long.TryParse(line["author-time ".Length..], out var unix))
            {
                currentMeta!.AuthorTimeUnix = unix;
            }
            else if (line.StartsWith("author-tz ", StringComparison.Ordinal))
            {
                currentMeta!.TzOffsetMinutes = ParseTzOffset(line["author-tz ".Length..]);
            }
            else if (line.StartsWith("summary ", StringComparison.Ordinal))
            {
                currentMeta!.Summary = line["summary ".Length..];
            }
            else if (line.StartsWith("previous ", StringComparison.Ordinal))
            {
                var rest = line["previous ".Length..];
                var spaceIdx = rest.IndexOf(' ');
                if (spaceIdx > 0 && spaceIdx < rest.Length - 1)
                {
                    currentMeta!.PreviousCommitSha = rest[..spaceIdx];
                    currentMeta!.PreviousFilePath = rest[(spaceIdx + 1)..];
                }
            }
            else if (line.StartsWith("filename ", StringComparison.Ordinal))
            {
                currentMeta!.Filename = line["filename ".Length..];
            }
        }

        if (entries.Count == 0)
        {
            return new BlameDocument(repoPath, revision, filePath, []);
        }

        // 计算提交年代热力区间（0=最久远，4=最新）
        var committedTimes = metaCache.Values
            .Where(m => m.Sha != UncommittedSha && m.AuthorTimeUnix > 0)
            .Select(m => m.AuthorTimeUnix)
            .ToList();

        var minUnix = committedTimes.Count > 0 ? committedTimes.Min() : 0L;
        var maxUnix = committedTimes.Count > 0 ? committedTimes.Max() : 0L;
        var span = maxUnix - minUnix;

        var resultLines = new List<BlameLine>(entries.Count);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var isUncommitted = string.Equals(entry.Sha, UncommittedSha, StringComparison.Ordinal);
            var shortSha = isUncommitted ? AppLocalization.GetString("Blame_WorkingTreeShort") : entry.Meta.ShortSha;
            var author = isUncommitted ? AppLocalization.GetString("Blame_UncommittedAuthor") : entry.Meta.Author;
            var offset = TimeSpan.FromMinutes(entry.Meta.TzOffsetMinutes);
            var authorTime = entry.Meta.AuthorTimeUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(entry.Meta.AuthorTimeUnix).ToOffset(offset)
                : DateTimeOffset.Now;

            var bucket = 4;
            if (!isUncommitted && span > 0)
            {
                var ratio = (double)(entry.Meta.AuthorTimeUnix - minUnix) / span;
                bucket = Math.Clamp((int)Math.Floor(ratio * 4.999), 0, 4);
            }
            else if (!isUncommitted && span == 0)
            {
                bucket = 3;
            }

            resultLines.Add(new BlameLine(
                LineNumber: entry.FinalLine,
                CommitSha: entry.Sha,
                ShortSha: shortSha,
                Author: author,
                AuthorTime: authorTime,
                Summary: isUncommitted ? AppLocalization.GetString("Blame_UncommittedSummary") : entry.Meta.Summary,
                OriginalFilePath: entry.Meta.Filename,
                OriginalLineNumber: entry.OrigLine,
                Content: entry.Content,
                RecencyBucket: bucket,
                IsUncommitted: isUncommitted,
                PreviousCommitSha: entry.Meta.PreviousCommitSha,
                PreviousFilePath: entry.Meta.PreviousFilePath));
        }

        return new BlameDocument(repoPath, revision, filePath, resultLines);
    }

    private static int ParseTzOffset(string tz)
    {
        var trimmed = tz.Trim();
        if (trimmed.Length < 5)
        {
            return 0;
        }

        var sign = trimmed[0] == '-' ? -1 : 1;
        if (int.TryParse(trimmed[1..3], out var hours) && int.TryParse(trimmed[3..5], out var mins))
        {
            return sign * (hours * 60 + mins);
        }

        return 0;
    }
}
