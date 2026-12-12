using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public sealed record QuickOpenEntry(
    string KindBadge,
    string Title,
    string Subtitle,
    string RightMeta,
    string FilePath,
    int LineNumber);

public partial class QuickOpenOverlay : UserControl
{
    private IReadOnlyList<string> _files = [];
    private Func<string, Task<IReadOnlyList<SymbolLocation>>>? _symbolSearchAsync;
    private Func<string, Task<IReadOnlyList<TextSearchMatch>>>? _textSearchAsync;
    private bool _candidatePickerMode;
    private bool _suppressTextChanged;
    private int _searchGeneration;

    public QuickOpenOverlay()
    {
        InitializeComponent();
    }

    public event EventHandler<QuickOpenEntry>? EntryActivated;
    public event EventHandler? Closed;

    public void OpenQuickSearch(
        IReadOnlyList<string> repoFiles,
        Func<string, Task<IReadOnlyList<SymbolLocation>>> symbolSearchAsync,
        Func<string, Task<IReadOnlyList<TextSearchMatch>>> textSearchAsync,
        string initialQuery = "")
    {
        _candidatePickerMode = false;
        _files = repoFiles;
        _symbolSearchAsync = symbolSearchAsync;
        _textSearchAsync = textSearchAsync;

        QueryBox.IsVisible = true;
        HintLabel.Text = "提示：直接输入搜文件 · @ 搜符号定义 · # 搜全局代码文本（Enter 跳转，Esc 关闭）";
        IsVisible = true;

        _suppressTextChanged = true;
        try
        {
            QueryBox.Text = initialQuery;
        }
        finally
        {
            _suppressTextChanged = false;
        }

        QueryBox.Focus();
        if (string.IsNullOrEmpty(initialQuery))
        {
            QueryBox.SelectAll();
        }
        else
        {
            QueryBox.CaretIndex = initialQuery.Length;
        }

        _ = UpdateResultsAsync(initialQuery, immediate: true);
    }

    public void OpenSymbolCandidates(string symbolName, IReadOnlyList<SymbolLocation> candidates)
    {
        _candidatePickerMode = true;
        QueryBox.IsVisible = false;
        HintLabel.Text = $"「{symbolName}」找到 {candidates.Count} 处定义，请选择目标位置（Enter 跳转，Esc 取消）：";

        var entries = candidates.Select(c => new QuickOpenEntry(
            KindBadge: "定义",
            Title: string.IsNullOrWhiteSpace(c.SignaturePreview) ? c.SymbolName : c.SignaturePreview,
            Subtitle: c.FilePath,
            RightMeta: $"L{c.LineNumber}",
            FilePath: c.FilePath,
            LineNumber: c.LineNumber)).ToList();

        ResultList.ItemsSource = entries;
        if (entries.Count > 0)
        {
            ResultList.SelectedIndex = 0;
        }

        IsVisible = true;
        ResultList.Focus();
    }

    public void Dismiss()
    {
        if (!IsVisible)
        {
            return;
        }

        IsVisible = false;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private async void OnQueryBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_candidatePickerMode || _suppressTextChanged || !IsVisible)
        {
            return;
        }

        await UpdateResultsAsync(QueryBox.Text ?? string.Empty, immediate: false);
    }

    private async Task UpdateResultsAsync(string rawQuery, bool immediate = false)
    {
        var gen = ++_searchGeneration;
        var q = rawQuery.Trim();

        if (q.StartsWith('#'))
        {
            var textQuery = q[1..].Trim();
            if (string.IsNullOrEmpty(textQuery) || _textSearchAsync is null)
            {
                HintLabel.Text = "提示：请在 # 后输入要全局搜索的代码文本...";
                ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
                return;
            }

            if (!immediate)
            {
                await Task.Delay(120);
                if (gen != _searchGeneration)
                {
                    return;
                }
            }

            HintLabel.Text = $"正在全局搜索「{textQuery}」...";
            var matches = await _textSearchAsync(textQuery);
            if (gen != _searchGeneration)
            {
                return;
            }

            HintLabel.Text = matches.Count == 0
                ? $"未在仓库中搜索到「{textQuery}」"
                : $"全局搜索「{textQuery}」命中 {matches.Count} 处（Enter 跳转，Esc 关闭）";

            var textEntries = matches.Select(m => new QuickOpenEntry(
                KindBadge: "文本",
                Title: m.LineText,
                Subtitle: m.FilePath,
                RightMeta: $"L{m.LineNumber}",
                FilePath: m.FilePath,
                LineNumber: m.LineNumber)).ToList();

            ResultList.ItemsSource = textEntries;
            if (textEntries.Count > 0)
            {
                ResultList.SelectedIndex = 0;
            }

            return;
        }

        HintLabel.Text = "提示：直接输入搜文件 · @ 搜符号定义 · # 搜全局代码文本（Enter 跳转，Esc 关闭）";

        if (q.StartsWith('@'))
        {
            var symQuery = q[1..].Trim();
            if (_symbolSearchAsync is null)
            {
                ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
                return;
            }

            var symbols = await _symbolSearchAsync(symQuery);
            if (gen != _searchGeneration)
            {
                return;
            }

            var entries = symbols.Select(s => new QuickOpenEntry(
                KindBadge: "符号",
                Title: s.SymbolName,
                Subtitle: string.IsNullOrWhiteSpace(s.SignaturePreview) ? s.FilePath : $"{s.FilePath}  ·  {s.SignaturePreview}",
                RightMeta: $"L{s.LineNumber}",
                FilePath: s.FilePath,
                LineNumber: s.LineNumber)).ToList();

            ResultList.ItemsSource = entries;
            if (entries.Count > 0)
            {
                ResultList.SelectedIndex = 0;
            }

            return;
        }

        IEnumerable<string> matchedStream = string.IsNullOrEmpty(q)
            ? _files
            : _files
                .Where(f => MatchesSubsequenceOrContains(f, q))
                .OrderBy(f => Path.GetFileName(f).Contains(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f.Length);

        var matchedFiles = matchedStream
            .Take(60)
            .Select(f => new QuickOpenEntry(
                KindBadge: "文件",
                Title: Path.GetFileName(f),
                Subtitle: f,
                RightMeta: string.Empty,
                FilePath: f,
                LineNumber: 1))
            .ToList();

        ResultList.ItemsSource = matchedFiles;
        if (matchedFiles.Count > 0)
        {
            ResultList.SelectedIndex = 0;
        }
    }

    private static bool MatchesSubsequenceOrContains(string path, string query)
    {
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var qi = 0;
        for (var pi = 0; pi < path.Length && qi < query.Length; pi++)
        {
            if (char.ToUpperInvariant(path[pi]) == char.ToUpperInvariant(query[qi]))
            {
                qi++;
            }
        }

        return qi == query.Length;
    }

    private void OnQueryBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleNavigationKeys(e))
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ActivateSelected();
        }
    }

    private void OnResultListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ActivateSelected();
        }
    }

    private bool HandleNavigationKeys(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismiss();
            return true;
        }

        if (e.Key == Key.Down && ResultList.ItemCount > 0)
        {
            e.Handled = true;
            ResultList.SelectedIndex = Math.Min(ResultList.ItemCount - 1, ResultList.SelectedIndex + 1);
            if (ResultList.SelectedItem is not null)
            {
                ResultList.ScrollIntoView(ResultList.SelectedItem);
            }

            return true;
        }

        if (e.Key == Key.Up && ResultList.ItemCount > 0)
        {
            e.Handled = true;
            ResultList.SelectedIndex = Math.Max(0, ResultList.SelectedIndex - 1);
            if (ResultList.SelectedItem is not null)
            {
                ResultList.ScrollIntoView(ResultList.SelectedItem);
            }

            return true;
        }

        return false;
    }

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e) => ActivateSelected();
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismiss();
    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e) => Dismiss();
    private void OnPanelPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void ActivateSelected()
    {
        if (ResultList.SelectedItem is QuickOpenEntry entry)
        {
            Dismiss();
            EntryActivated?.Invoke(this, entry);
        }
    }
}
