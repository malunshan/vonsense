using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public sealed record QuickOpenEntry(
    string KindBadge,
    string Title,
    string Subtitle,
    string RightMeta,
    string FilePath,
    int? LineNumber);

public partial class QuickOpenOverlay : UserControl
{
    private IReadOnlyList<string> _files = [];
    private Func<string, CancellationToken, Task<IReadOnlyList<SymbolLocation>>>? _symbolSearchAsync;
    private Func<string, CancellationToken, Task<IReadOnlyList<TextSearchMatch>>>? _textSearchAsync;
    private bool _candidatePickerMode;
    private bool _suppressTextChanged;
    private readonly LatestOperation _search = new();

    public QuickOpenOverlay()
    {
        InitializeComponent();
        KeepShortcut.Text = OperatingSystem.IsMacOS() ? "⌘+Enter" : "Ctrl+Enter";
    }

    private NavigationQuery? _query;
    public event EventHandler<(NavigationQuery Query, QuickOpenEntry[] Entries, bool Keep)>? EntriesActivated;
    public event EventHandler? Closed;

    public void OpenQuickSearch(
        NavigationQuery query,
        IReadOnlyList<string> repoFiles,
        Func<string, CancellationToken, Task<IReadOnlyList<SymbolLocation>>> symbolSearchAsync,
        Func<string, CancellationToken, Task<IReadOnlyList<TextSearchMatch>>> textSearchAsync,
        string initialQuery = "")
    {
        _candidatePickerMode = false;
        _query = query;
        _files = repoFiles;
        _symbolSearchAsync = symbolSearchAsync;
        _textSearchAsync = textSearchAsync;

        QueryBox.IsVisible = true;
        HintLabel.Text = AppLocalization.GetString("QuickOpen_HintDefault");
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

    public void OpenSymbolCandidates(NavigationQuery query, string symbolName, IReadOnlyList<SymbolLocation> candidates)
    {
        Clear();
        _query = query;
        _candidatePickerMode = true;
        QueryBox.IsVisible = false;
        HintLabel.Text = AppLocalization.Format("QuickOpen_HintCandidates", candidates.Count, symbolName);

        var entries = candidates.Select(c => new QuickOpenEntry(
            KindBadge: AppLocalization.GetString("QuickOpen_BadgeDef"),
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
        var wasVisible = IsVisible;
        Clear();
        if (wasVisible)
        {
            Closed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Clear()
    {
        _search.Cancel();
        IsVisible = false;
        _candidatePickerMode = false;
        _query = null;
        _files = [];
        _symbolSearchAsync = null;
        _textSearchAsync = null;
        ResultList.SelectedItem = null;
        ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
    }

    private async void OnQueryBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_candidatePickerMode || _suppressTextChanged || !IsVisible)
        {
            return;
        }

        await UpdateResultsAsync(QueryBox.Text ?? string.Empty, immediate: false);
    }

    private Task UpdateResultsAsync(string rawQuery, bool immediate = false) =>
        _search.RunAsync(async ct =>
        {
            try
            {
                await UpdateResultsCoreAsync(rawQuery, immediate, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ct.IsCancellationRequested) return;
                HintLabel.Text = AppLocalization.Format("Status_OperationFailed", ex.Message);
                ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
            }
        });

    private async Task UpdateResultsCoreAsync(string rawQuery, bool immediate, CancellationToken ct)
    {
        var q = rawQuery.Trim();

        if (q.StartsWith('#'))
        {
            var textQuery = q[1..].Trim();
            if (string.IsNullOrEmpty(textQuery) || _textSearchAsync is null)
            {
                HintLabel.Text = AppLocalization.GetString("QuickOpen_HintTextPrompt");
                ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
                return;
            }

            if (!immediate)
            {
                await Task.Delay(120, ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }

            HintLabel.Text = AppLocalization.Format("QuickOpen_HintTextSearching", textQuery);
            var matches = await _textSearchAsync(textQuery, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            HintLabel.Text = matches.Count == 0
                ? AppLocalization.Format("QuickOpen_HintTextEmpty", textQuery)
                : AppLocalization.Format("QuickOpen_HintTextMatches", textQuery, matches.Count);

            var textEntries = matches.Select(m => new QuickOpenEntry(
                KindBadge: AppLocalization.GetString("QuickOpen_BadgeText"),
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

        HintLabel.Text = AppLocalization.GetString("QuickOpen_HintDefault");

        if (q.StartsWith('@'))
        {
            var symQuery = q[1..].Trim();
            if (_symbolSearchAsync is null)
            {
                ResultList.ItemsSource = Array.Empty<QuickOpenEntry>();
                return;
            }

            var symbols = await _symbolSearchAsync(symQuery, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var entries = symbols.Select(s => new QuickOpenEntry(
                KindBadge: AppLocalization.GetString("QuickOpen_BadgeSymbol"),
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
                KindBadge: AppLocalization.GetString("QuickOpen_BadgeFile"),
                Title: Path.GetFileName(f),
                Subtitle: f,
                RightMeta: string.Empty,
                FilePath: f,
                LineNumber: null))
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
            ActivateSelected(e.KeyModifiers);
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
            ActivateSelected(e.KeyModifiers);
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

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e) => ActivateSelected(e.KeyModifiers);
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismiss();
    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e) => Dismiss();
    private void OnPanelPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void ActivateSelected(KeyModifiers modifiers)
    {
        if (_query is not { } query || ResultList.SelectedItems is not { Count: > 0 } selected) return;
        var entries = selected.OfType<QuickOpenEntry>().ToArray();
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        Dismiss();
        EntriesActivated?.Invoke(this, (query, entries, modifiers.HasFlag(primary)));
    }
}
