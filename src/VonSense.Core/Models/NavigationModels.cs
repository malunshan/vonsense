namespace VonSense.Core.Models;

public enum CodeViewMode
{
    Source,
    Diff,
    Blame
}

public enum DiffLayoutMode
{
    Split,
    Unified
}

public enum AppThemeMode
{
    System,
    Dark,
    Light
}

public enum AppLanguageMode
{
    System,
    ZhCn,
    EnUs
}

public sealed record NavigationLocation(
    ReviewTarget Target,
    string FilePath,
    CodeViewMode ViewMode,
    int LineNumber = 1,
    DiffSide Side = DiffSide.Right);

/// <summary>
/// 维护最多 100 步的 IDE 级代码导航历史（支持前进与后退）。
/// </summary>
public sealed class NavigationHistory
{
    private const int MaxEntries = 100;
    private readonly List<NavigationLocation> _entries = [];
    private int _index = -1;

    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
    public NavigationLocation? Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;

    public void Push(NavigationLocation location)
    {
        if (Current is { } current && IsSameLocation(current, location))
        {
            if (location.Target is StashTarget) _entries[_index] = location;
            return;
        }

        if (_index < _entries.Count - 1)
        {
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        }

        _entries.Add(location);
        if (_entries.Count > MaxEntries)
        {
            _entries.RemoveAt(0);
        }

        _index = _entries.Count - 1;
    }

    public NavigationLocation? GoBack()
    {
        if (!CanGoBack)
        {
            return null;
        }

        _index--;
        return _entries[_index];
    }

    public NavigationLocation? GoForward()
    {
        if (!CanGoForward)
        {
            return null;
        }

        _index++;
        return _entries[_index];
    }

    public void Clear()
    {
        _entries.Clear();
        _index = -1;
    }

    public void RefreshStashTargets(IReadOnlyDictionary<string, StashTarget> targets)
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Target is StashTarget stash && targets.TryGetValue(stash.TargetKey, out var current))
                _entries[i] = entry with { Target = current };
        }
    }

    private static bool IsSameLocation(NavigationLocation a, NavigationLocation b) =>
        string.Equals(a.Target.TargetKey, b.Target.TargetKey, StringComparison.Ordinal) &&
        string.Equals(a.FilePath, b.FilePath, StringComparison.Ordinal) &&
        a.ViewMode == b.ViewMode &&
        a.LineNumber == b.LineNumber &&
        a.Side == b.Side;
}
