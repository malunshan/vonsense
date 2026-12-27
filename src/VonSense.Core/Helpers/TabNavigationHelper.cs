using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class TabNavigationHelper
{
    public static bool Matches(ReviewTarget target, FileChangeItem file, NavigationLocation location) =>
        target.TargetKey == location.Target.TargetKey && file.Path == location.FilePath;

    public static bool UsePreview(bool requested, bool forcePermanent, bool? existingPreview) =>
        requested && !forcePermanent && existingPreview != false;

    public static FileChangeItem ResolveFile(NavigationLocation location, FileChangeItem? existing = null)
    {
        if (location.File is { } file && file.Path == location.FilePath &&
            (file.Status != FileChangeStatus.Unchanged || existing is null)) return file;
        return existing?.Path == location.FilePath ? existing :
            new FileChangeItem(location.FilePath, null, FileChangeStatus.Unchanged,
                location.Target is WorkingTreeTarget { StagedOnly: true });
    }

    public static ReadingViewportAnchor? SelectAnchor(int? explicitLine, ReadingViewportAnchor? saved) =>
        explicitLine is > 0 ? null : saved;

    // 从文件名向上逐层扩展。同一路径的不同审查目标再靠目标名区分。
    public static string[] Subtitles(IReadOnlyList<(string Path, ReviewTarget Target)> tabs)
    {
        var result = new string[tabs.Count];
        Array.Fill(result, string.Empty);
        foreach (var group in Enumerable.Range(0, tabs.Count).GroupBy(i => Path.GetFileName(tabs[i].Path)))
        {
            var paths = group.GroupBy(i => tabs[i].Path).ToArray();
            if (paths.Length == 1 && paths[0].Count() == 1) continue;

            var suffixCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in paths)
                foreach (var suffix in Suffixes(path.Key))
                    suffixCounts[suffix] = suffixCounts.GetValueOrDefault(suffix) + 1;

            foreach (var path in paths)
            {
                var parent = paths.Length == 1 ? string.Empty :
                    Suffixes(path.Key).FirstOrDefault(s => suffixCounts[s] == 1) ?? "/";
                var samePath = path.Count() > 1;
                var labels = path.Select(i => ShortLabel(tabs[i].Target)).ToArray();
                var duplicates = labels.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
                foreach (var i in path)
                {
                    var label = ShortLabel(tabs[i].Target);
                    if (duplicates.Contains(label)) label = tabs[i].Target.TargetKey;
                    result[i] = !samePath ? parent : parent.Length == 0 ? label : $"{parent} · {label}";
                }
            }
        }
        return result;
    }

    private static IEnumerable<string> Suffixes(string path)
    {
        var end = path.LastIndexOf('/');
        if (end <= 0) yield break;
        var dir = path[..end];
        for (var pos = dir.Length; pos > 0;)
        {
            pos = dir.LastIndexOf('/', pos - 1);
            yield return dir[(pos + 1)..];
        }
        yield return "/" + dir;
    }

    private static string ShortLabel(ReviewTarget target) => target switch
    {
        SingleCommitTarget c => c.ShortSha,
        StashTarget s => s.StashRef,
        _ => target.DisplayTitle
    };
}

/// <summary>一次按住修饰键的切换使用冻结顺序，松开后以最后访问顺序开始下一轮。</summary>
public sealed class TabMru<T> where T : class
{
    private readonly List<T> _recent = [];
    private T[]? _cycle;
    public int Count => _recent.Count;

    public void Activate(T item, bool cycling = false)
    {
        if (!cycling) EndCycle();
        _recent.Remove(item);
        _recent.Insert(0, item);
    }

    public T? Next(T? current, bool reverse)
    {
        if (_recent.Count < 2 || current is null) return null;
        _cycle ??= _recent.ToArray();
        var index = Array.IndexOf(_cycle, current);
        return _cycle[(index + (reverse ? -1 : 1) + _cycle.Length) % _cycle.Length];
    }

    public void EndCycle() => _cycle = null;
    public void Remove(T item)
    {
        EndCycle();
        _recent.Remove(item);
    }

    public void Clear()
    {
        EndCycle();
        _recent.Clear();
    }
}
