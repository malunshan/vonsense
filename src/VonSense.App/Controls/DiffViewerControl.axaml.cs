using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using VonSense.App.Services;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public partial class DiffViewerControl : UserControl
{
    private sealed class GapExpansionState
    {
        public int BeforeHunk { get; init; }
        public int OldStart { get; init; }
        public int NewStart { get; init; }
        public int TotalCount { get; init; }
        public int HeadExpanded { get; set; }
        public int TailExpanded { get; set; }
        public List<string>? HeadLines { get; set; }
        public List<string>? TailLines { get; set; }
        public SerialOperationQueue? Expansion { get; set; }
        public int Remaining => Math.Max(0, TotalCount - HeadExpanded - TailExpanded);
    }

    private SyntaxHighlightService? _syntaxService;
    private FileDiff? _fileDiff;
    private DeferredDiffContext? _deferredContext;
    private IReadOnlyList<string> _oldLines = [];
    private IReadOnlyList<string> _newLines = [];
    private IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>> _oldSyntax = [];
    private IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>> _newSyntax = [];
    private List<int>? _oldSyntaxNumbers;
    private List<int>? _newSyntaxNumbers;
    private IReadOnlyList<ReviewComment> _comments = [];
    private DiffColorPaletteConfig _diffColors = DiffColorPaletteConfig.DefaultSoft;
    private DiffLayoutMode _layoutMode = DiffLayoutMode.Split;
    private bool _isWorkingTree;
    private readonly List<GapExpansionState> _gaps = [];
    private List<DiffDisplayRow> _rows = [];
    private DiffSelectionRange? _selection;
    private ReviewComment? _focusedComment;
    private Dictionary<(DiffSide Side, int Line), (int Start, int End)>? _commentHighlights;
    private bool _isDraggingSelection;
    private bool _selectionSyncPending;
    private (int RowIndex, int CharOffset, DiffSide Side)? _lastCaretLocation;
    private SubmoduleDiffSummary? _submoduleSummary;

    public static readonly StyledProperty<FontFamily> CodeFontFamilyProperty =
        AvaloniaProperty.Register<DiffViewerControl, FontFamily>(
            nameof(CodeFontFamily),
            CodeFontService.BundledFontFamily);

    public static readonly StyledProperty<double> CodeFontSizeProperty =
        AvaloniaProperty.Register<DiffViewerControl, double>(nameof(CodeFontSize), 13.0);

    public DiffViewerControl()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => RefreshTheme();
        AddHandler(SyntaxCodeBlock.SymbolClickedEvent, OnSymbolClicked);
        AddHandler(PointerPressedEvent, OnDiffPointerPressedTunnel, RoutingStrategies.Tunnel);
        // 更新选区会使文本布局失效，同一移动事件不能在冒泡阶段再次计算字符位置。
        AddHandler(PointerMovedEvent, OnDiffPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnDiffPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        DiffList.ContainerPrepared += OnDiffContainerPrepared;
        DiffList.ContainerClearing += OnDiffContainerClearing;
    }

    public FontFamily CodeFontFamily
    {
        get => GetValue(CodeFontFamilyProperty);
        set => SetValue(CodeFontFamilyProperty, value);
    }

    public double CodeFontSize
    {
        get => GetValue(CodeFontSizeProperty);
        set => SetValue(CodeFontSizeProperty, value);
    }

    public event EventHandler<(int LineNumber, DiffSide Side)>? JumpToSourceRequested;
    public event EventHandler<(int LineNumber, DiffSide Side, int Column, string SymbolName)>? GoToDefinitionRequested;
    public event EventHandler<DiffHunk>? StageHunkRequested;
    public event EventHandler<DiffHunk>? UnstageHunkRequested;
    public event EventHandler<DiffHunk>? DiscardHunkRequested;
    public event EventHandler? AddCommentRequested;
    public event EventHandler<ReviewComment>? EditCommentRequested;
    public event EventHandler<ReviewComment>? DeleteCommentRequested;
    public event EventHandler<string>? GlobalSearchRequested;
    public event EventHandler? OpenSubmoduleRequested;

    public void Configure(
        SyntaxHighlightService syntaxService,
        string fontFamily,
        double fontSize,
        DiffColorPaletteConfig? diffColors = null)
    {
        _syntaxService = syntaxService;
        CodeFontFamily = CodeFontService.Parse(fontFamily);
        CodeFontSize = fontSize;
        if (diffColors is not null)
        {
            _diffColors = diffColors;
        }
    }

    public void LoadDiff(
        FilePreview preview,
        DiffLayoutMode layoutMode,
        bool isWorkingTree,
        int? scrollToLine = null,
        IReadOnlyList<ReviewComment>? comments = null,
        SubmoduleDiffSummary? submoduleSummary = null,
        DiffSide focusSide = DiffSide.Right)
    {
        var diff = _fileDiff = preview.Diff;
        _deferredContext = preview.DeferredContext;
        _layoutMode = layoutMode;
        _isWorkingTree = isWorkingTree;
        _comments = comments ?? [];
        ClearCommentFocus();
        _oldLines = preview.OldLines;
        _newLines = preview.NewLines;

        SetSubmoduleSummary(submoduleSummary);
        ResetGaps();
        RefreshSyntax(diff);
        RebuildRows();

        if (scrollToLine is > 0)
        {
            ScrollToLine(scrollToLine.Value, focusSide);
        }
    }

    public void SetSubmoduleSummary(SubmoduleDiffSummary? summary)
    {
        _submoduleSummary = summary;
        if (summary is null)
        {
            SubmoduleBanner.IsVisible = false;
            SubmoduleSummaryText.Text = string.Empty;
            SubmoduleCommitsText.Text = string.Empty;
            SubmoduleCommitsText.IsVisible = false;
            return;
        }

        SubmoduleBanner.IsVisible = true;
        SubmoduleSummaryText.Text = summary.GetLocalizedSummaryText();
        if (summary.Commits is { Count: > 0 })
        {
            SubmoduleCommitsText.Text = string.Join('\n', summary.Commits);
            SubmoduleCommitsText.IsVisible = true;
        }
        else
        {
            SubmoduleCommitsText.Text = string.Empty;
            SubmoduleCommitsText.IsVisible = false;
        }
    }

    private void OnOpenSubmoduleClick(object? sender, RoutedEventArgs e)
    {
        OpenSubmoduleRequested?.Invoke(this, EventArgs.Empty);
    }

    public void SetComments(IReadOnlyList<ReviewComment> comments)
    {
        _comments = comments;
        ClearCommentFocus();
        ResetGaps();
        if (_deferredContext is not null && _fileDiff is not null) RefreshSyntax(_fileDiff);
        RebuildAtReadingPosition();
    }

    public void SetLayoutMode(DiffLayoutMode layoutMode)
    {
        if (_layoutMode == layoutMode)
        {
            return;
        }

        _layoutMode = layoutMode;
        RebuildAtReadingPosition();
    }

    public void RefreshTheme()
    {
        if (_fileDiff is null)
        {
            return;
        }

        RefreshSyntax(_fileDiff);
        RebuildAtReadingPosition();
    }

    private void RefreshSyntax(FileDiff diff)
    {
        ReleaseSyntax();
        if (_syntaxService is null) return;
        var oldPath = diff.OldFilePath ?? diff.FilePath;
        if (_deferredContext is null)
        {
            _oldSyntax = _syntaxService.TokenizeLines(oldPath, _oldLines);
            _newSyntax = _syntaxService.TokenizeLines(diff.FilePath, _newLines);
            return;
        }

        // 只索引补丁和已经展开的行。行号从 1 开始，语法表下标从 0 开始。
        _oldSyntax = TokenizeVisible(oldPath, DiffSide.Left, out _oldSyntaxNumbers);
        _newSyntax = TokenizeVisible(diff.FilePath, DiffSide.Right, out _newSyntaxNumbers);

        IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>> TokenizeVisible(string path, DiffSide side, out List<int>? numbers)
        {
            numbers = [];
            var text = new List<string>();
            foreach (var (line, value) in EnumerateVisibleLines(diff, side))
            {
                if (text.Count == DiffLineSource.MaxSyntaxLines)
                {
                    numbers = null;
                    return [];
                }
                numbers.Add(line);
                text.Add(value);
            }
            return _syntaxService.TokenizeLines(path, text, numbers, HiddenLines(_deferredContext.SyntaxPrefix));
        }

        // 两侧的隐藏行完全相同。使用旧版行号取值，各侧分别从自己的补丁行推进语法状态。
        IEnumerable<string> HiddenLines(IReadOnlyList<string> prefix)
        {
            foreach (var gap in _gaps)
            {
                if (gap.Remaining == 0) continue;
                var start = gap.OldStart - 1 + gap.HeadExpanded;
                if (start + gap.Remaining > prefix.Count) yield break;
                for (var i = 0; i < gap.Remaining; i++)
                {
                    yield return prefix[start + i];
                }
            }
        }
    }

    private IEnumerable<(int Line, string Text)> EnumerateVisibleLines(FileDiff diff, DiffSide side)
    {
        var gapIndex = 0;
        for (var i = 0; i <= diff.Hunks.Count; i++)
        {
            while (gapIndex < _gaps.Count && _gaps[gapIndex].BeforeHunk == i)
            {
                var gap = _gaps[gapIndex++];
                var start = side == DiffSide.Left ? gap.OldStart : gap.NewStart;
                if (gap.HeadLines is { } head)
                    for (var j = 0; j < head.Count; j++) yield return (start + j, head[j]);
                if (gap.TailLines is { } tail)
                    for (var j = 0; j < tail.Count; j++) yield return (start + gap.TotalCount - tail.Count + j, tail[j]);
            }
            if (i == diff.Hunks.Count) break;
            foreach (var line in diff.Hunks[i].Lines)
            {
                var number = side == DiffSide.Left ? line.OldLineNumber : line.NewLineNumber;
                if (number.HasValue) yield return (number.Value, line.Text);
            }
        }
    }

    private void ReleaseSyntax()
    {
        (_oldSyntax as IDisposable)?.Dispose();
        (_newSyntax as IDisposable)?.Dispose();
        _oldSyntax = [];
        _newSyntax = [];
        _oldSyntaxNumbers = _newSyntaxNumbers = null;
    }

    private void RebuildAtReadingPosition()
    {
        var anchor = CaptureViewport();
        var (line, side) = GetAnchorLineAndSide();
        RebuildRows();
        if (anchor is not null) RestoreRows(anchor);
        else if (line > 0) ScrollToLine(line, side);
    }

    public int GetAnchorLine()
    {
        if (DiffList.SelectedItem is DiffDisplayRow selected && selected.AnchorLine is > 0)
        {
            return selected.AnchorLine.Value;
        }

        if (_fileDiff is { Hunks.Count: > 0 })
        {
            var first = _fileDiff.Hunks[0];
            return first.NewStart > 0 ? first.NewStart : Math.Max(1, first.OldStart);
        }

        return 1;
    }

    public (int Line, DiffSide Side) GetAnchorLineAndSide()
    {
        if (DiffList.SelectedItem is DiffDisplayRow selected && selected.AnchorLine is > 0)
        {
            return (selected.AnchorLine.Value, selected.AnchorSide);
        }

        return (GetAnchorLine(), DiffSide.Right);
    }

    public (int Line, DiffSide Side, int Column, string SymbolName)? TryGetSelectedSymbol()
    {
        var selected = GetSelectedText();
        if (!string.IsNullOrWhiteSpace(selected) && _selection is not null)
        {
            var ident = IdentifierExtractor.ExtractIdentifierAt(selected.Trim(), 0);
            if (ident is { } valid)
            {
                var (start, _) = _selection.GetOrdered();
                var lineInfo = ResolveSelectableLine(start.RowIndex, _selection.Side);
                var lineNum = lineInfo?.LineNumber ?? GetAnchorLine();
                return (lineNum, _selection.Side, Math.Max(1, start.CharOffset + 1), valid.Name);
            }
        }

        if (_lastCaretLocation is { } caret)
        {
            var lineInfo = ResolveSelectableLine(caret.RowIndex, caret.Side);
            if (lineInfo is { Text.Length: > 0 } info)
            {
                var ident = IdentifierExtractor.ExtractIdentifierAt(info.Text, caret.CharOffset);
                if (ident is { } valid)
                {
                    return (info.LineNumber ?? GetAnchorLine(), caret.Side, valid.Start + 1, valid.Name);
                }
            }
        }

        return null;
    }

    public void RequestJumpToSelectedOrAnchor()
    {
        if (DiffList.SelectedItem is DiffDisplayRow row && row.AnchorLine is > 0)
        {
            JumpToSourceRequested?.Invoke(this, (row.AnchorLine.Value, row.AnchorSide));
            return;
        }

        JumpToSourceRequested?.Invoke(this, (GetAnchorLine(), DiffSide.Right));
    }

    public void ScrollToLine(int targetLine, DiffSide side = DiffSide.Right)
    {
        var match = _rows.FirstOrDefault(row => row switch
        {
            DiffSplitLineRow split => (side == DiffSide.Left ? split.Left : split.Right).LineNumber == targetLine,
            DiffUnifiedLineRow line => (side == DiffSide.Left ? line.OldLineNumber : line.NewLineNumber) == targetLine,
            _ => false
        })
            ?? _rows.FirstOrDefault(r => r is not DiffInlineCommentRow && r.AnchorLine == targetLine)
            ?? _rows.FirstOrDefault(r => r is not DiffInlineCommentRow && r.AnchorLine is > 0 && r.AnchorLine >= targetLine);
        if (match is not null)
        {
            DiffList.SelectedItem = match;
            DiffList.ScrollIntoView(match);
        }
    }

    public void JumpToNextHunk()
    {
        var hunkRows = _rows.OfType<DiffHunkHeaderRow>().ToList();
        if (hunkRows.Count == 0)
        {
            return;
        }

        var currentIdx = DiffList.SelectedIndex;
        var next = _rows
            .Select((r, idx) => (Row: r, Index: idx))
            .FirstOrDefault(x => x.Index > currentIdx && x.Row is DiffHunkHeaderRow)
            .Row ?? hunkRows[0];

        DiffList.SelectedItem = next;
        DiffList.ScrollIntoView(next);
    }

    public void JumpToPreviousHunk()
    {
        var hunkRows = _rows.OfType<DiffHunkHeaderRow>().ToList();
        if (hunkRows.Count == 0)
        {
            return;
        }

        var currentIdx = DiffList.SelectedIndex;
        if (currentIdx < 0)
        {
            currentIdx = _rows.Count;
        }

        var prev = _rows
            .Select((r, idx) => (Row: r, Index: idx))
            .LastOrDefault(x => x.Index < currentIdx && x.Row is DiffHunkHeaderRow)
            .Row ?? hunkRows[^1];

        DiffList.SelectedItem = prev;
        DiffList.ScrollIntoView(prev);
    }

    private void OnSymbolClicked(object? sender, SymbolClickedEventArgs e)
    {
        if (e.LineNumber is > 0)
        {
            GoToDefinitionRequested?.Invoke(this, (e.LineNumber.Value, e.Side, e.Column, e.SymbolName));
        }
    }

    private void ClearGaps()
    {
        foreach (var gap in _gaps) gap.Expansion?.Cancel();
        GapError.IsVisible = false;
        _gaps.Clear();
    }

    private void ResetGaps()
    {
        ClearGaps();
        if (_fileDiff is null || _fileDiff.IsBinary || (_fileDiff.Hunks.Count == 0 && _comments.Count == 0))
        {
            return;
        }

        var oldCount = _deferredContext?.OldLineCount ?? _oldLines.Count;
        var newCount = _deferredContext?.NewLineCount ?? _newLines.Count;
        int oldStart = 1, newStart = 1;
        for (var i = 0; i < _fileDiff.Hunks.Count; i++)
        {
            var hunk = _fileDiff.Hunks[i];
            AddContext(i, Math.Min(hunk.OldStart - oldStart, hunk.NewStart - newStart));
            oldStart = Math.Max(oldStart, hunk.OldStart + hunk.OldCount);
            newStart = Math.Max(newStart, hunk.NewStart + hunk.NewCount);
        }

        AddContext(_fileDiff.Hunks.Count, Math.Min(oldCount - oldStart + 1, newCount - newStart + 1));

        void AddContext(int beforeHunk, int count)
        {
            if (count <= 0 || newStart + count - 1 > newCount) return;
            foreach (var part in DiffContextHelper.SplitAtComments(oldStart, newStart, count, _comments))
            {
                _gaps.Add(new GapExpansionState
                {
                    BeforeHunk = beforeHunk,
                    OldStart = oldStart + part.Offset,
                    NewStart = newStart + part.Offset,
                    TotalCount = part.Count,
                    TailExpanded = part.RevealLast ? 1 : 0
                });
            }
        }
    }

    private void RebuildRows()
    {
        _selection = null;
        _isDraggingSelection = false;
        _lastCaretLocation = null;

        if (_fileDiff is null)
        {
            InfoOverlayText.Text = AppLocalization.GetString("Diff_InfoSelectFile");
            InfoOverlay.IsVisible = true;
            DiffList.SelectedItem = null;
            DiffList.ItemsSource = Array.Empty<DiffDisplayRow>();
            _rows = [];
            return;
        }

        if (_fileDiff.IsBinary)
        {
            InfoOverlayText.Text = AppLocalization.Format("Diff_InfoBinaryFile", _fileDiff.FilePath);
            InfoOverlay.IsVisible = true;
            DiffList.SelectedItem = null;
            DiffList.ItemsSource = Array.Empty<DiffDisplayRow>();
            _rows = [];
            return;
        }

        if (_fileDiff.Hunks.Count == 0 && _gaps.Count == 0)
        {
            InfoOverlayText.Text = AppLocalization.GetString("Diff_InfoNoTextChanges");
            InfoOverlay.IsVisible = true;
            DiffList.SelectedItem = null;
            DiffList.ItemsSource = Array.Empty<DiffDisplayRow>();
            _rows = [];
            return;
        }

        InfoOverlay.IsVisible = false;
        var rows = new List<DiffDisplayRow>();
        var palette = ResolvePalette();
        var emittedComments = new HashSet<string>(StringComparer.Ordinal);

        void EmitMatchingComments(int? oldLine, int? newLine)
        {
            if (_comments.Count == 0)
            {
                return;
            }

            foreach (var c in _comments)
            {
                if (emittedComments.Contains(c.Id))
                {
                    continue;
                }

                var hit = (c.Side == DiffSide.Right && newLine == c.EndLine) ||
                          (c.Side == DiffSide.Left && oldLine == c.EndLine);
                if (hit)
                {
                    emittedComments.Add(c.Id);
                    rows.Add(CreateInlineCommentRow(c));
                }
            }
        }

        int gapIndex = 0;
        for (var hIdx = 0; hIdx <= _fileDiff.Hunks.Count; hIdx++)
        {
            while (gapIndex < _gaps.Count && _gaps[gapIndex].BeforeHunk == hIdx)
            {
                AppendGapRows(rows, gapIndex, _gaps[gapIndex], palette, EmitMatchingComments);
                gapIndex++;
            }
            if (hIdx == _fileDiff.Hunks.Count) break;

            var hunk = _fileDiff.Hunks[hIdx];
            var canStage = _isWorkingTree && !_fileDiff.IsStaged && _fileDiff.Status != FileChangeStatus.Untracked;
            var canUnstage = _isWorkingTree && _fileDiff.IsStaged;
            var canDiscard = _isWorkingTree && !_fileDiff.IsStaged && _fileDiff.Status != FileChangeStatus.Untracked;

            rows.Add(new DiffHunkHeaderRow(hunk, hunk.Header, canStage, canUnstage, canDiscard));

            if (_layoutMode == DiffLayoutMode.Unified)
            {
                foreach (var line in hunk.Lines)
                {
                    rows.Add(CreateUnifiedRow(line, palette));
                    EmitMatchingComments(line.OldLineNumber, line.NewLineNumber);
                }
            }
            else
            {
                AppendSplitHunkRows(rows, hunk.Lines, palette, EmitMatchingComments);
            }
        }

        // 文件内容已变化时，找不到原行的批注仍展示在末尾。
        foreach (var c in _comments)
        {
            if (!emittedComments.Contains(c.Id))
            {
                rows.Add(CreateInlineCommentRow(c));
            }
        }

        _rows = rows;
        DiffList.ItemsSource = _rows;
    }

    private void AppendGapRows(
        List<DiffDisplayRow> rows,
        int gapIndex,
        GapExpansionState gap,
        DiffPalette palette,
        Action<int?, int?> emitComments)
    {
        if (gap.TotalCount <= 0)
        {
            return;
        }

        for (var i = 0; i < gap.HeadExpanded; i++)
        {
            var oldNum = gap.OldStart + i;
            var newNum = gap.NewStart + i;
            var text = gap.HeadLines?[i] ?? GetNewLineText(newNum);
            var ctxLine = new DiffLine(DiffLineKind.Context, oldNum, newNum, text, false, []);
            rows.Add(_layoutMode == DiffLayoutMode.Unified
                ? CreateUnifiedRow(ctxLine, palette)
                : CreateSplitContextRow(ctxLine, palette));
            emitComments(oldNum, newNum);
        }

        if (gap.Remaining > 0)
        {
            rows.Add(new DiffExpandGapRow(
                gapIndex,
                gap.Remaining,
                gap.Remaining > 20,
                AppLocalization.Format("Diff_ExpandAllLines", gap.Remaining)));
        }

        var tailStartOffset = gap.TotalCount - gap.TailExpanded;
        for (var i = tailStartOffset; i < gap.TotalCount; i++)
        {
            var oldNum = gap.OldStart + i;
            var newNum = gap.NewStart + i;
            var text = gap.TailLines?[i - tailStartOffset] ?? GetNewLineText(newNum);
            var ctxLine = new DiffLine(DiffLineKind.Context, oldNum, newNum, text, false, []);
            rows.Add(_layoutMode == DiffLayoutMode.Unified
                ? CreateUnifiedRow(ctxLine, palette)
                : CreateSplitContextRow(ctxLine, palette));
            emitComments(oldNum, newNum);
        }
    }

    private void AppendSplitHunkRows(
        List<DiffDisplayRow> rows,
        IReadOnlyList<DiffLine> lines,
        DiffPalette palette,
        Action<int?, int?> emitComments)
    {
        var i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Kind == DiffLineKind.Context)
            {
                var ctx = lines[i];
                rows.Add(CreateSplitContextRow(ctx, palette));
                emitComments(ctx.OldLineNumber, ctx.NewLineNumber);
                i++;
                continue;
            }

            var deleted = i;
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Deleted) i++;
            var added = i;
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Added) i++;
            var pairCount = Math.Max(added - deleted, i - added);
            for (var p = 0; p < pairCount; p++)
            {
                var leftLine = deleted + p < added ? lines[deleted + p] : null;
                var rightLine = added + p < i ? lines[added + p] : null;
                rows.Add(new DiffSplitLineRow(
                    CreateSplitCell(leftLine, DiffSide.Left, palette),
                    CreateSplitCell(rightLine, DiffSide.Right, palette)));
                emitComments(leftLine?.OldLineNumber, rightLine?.NewLineNumber);
            }
        }
    }

    private DiffUnifiedLineRow CreateUnifiedRow(DiffLine line, DiffPalette palette)
    {
        var syntax = line.Kind == DiffLineKind.Deleted
            ? GetOldSyntax(line.OldLineNumber)
            : GetNewSyntax(line.NewLineNumber);

        var (bg, gutter, marker, markerFg, wordBg) = line.Kind switch
        {
            DiffLineKind.Added => (palette.AddedBg, palette.AddedGutter, "+", palette.AddedFg, palette.AddedWordBg),
            DiffLineKind.Deleted => (palette.DeletedBg, palette.DeletedGutter, "-", palette.DeletedFg, palette.DeletedWordBg),
            _ => (palette.CanvasBg, palette.GutterBg, " ", palette.MutedFg, null)
        };

        var payload = new FormattedCodePayload(line.Text, syntax, line.WordHighlights, wordBg, bg, palette.PrimaryFg);
        return new DiffUnifiedLineRow(
            line.OldLineNumber, line.NewLineNumber, marker, bg, gutter, markerFg, payload);
    }

    private DiffSplitLineRow CreateSplitContextRow(DiffLine line, DiffPalette palette)
    {
        var left = CreateSplitCell(line, DiffSide.Left, palette);
        // 没有语法高亮时，左右上下文的文本和样式完全相同。
        var right = _oldSyntax.Count == 0 && _newSyntax.Count == 0
            ? left with { Side = DiffSide.Right, LineNumber = line.NewLineNumber }
            : CreateSplitCell(line, DiffSide.Right, palette);
        return new DiffSplitLineRow(left, right);
    }

    private DiffSplitCell CreateSplitCell(DiffLine? line, DiffSide side, DiffPalette palette)
    {
        if (line is null)
        {
            return new DiffSplitCell(string.Empty, palette.GhostBg, palette.GhostBg, palette.MutedFg, null, null, side);
        }

        var lineNum = side == DiffSide.Left ? line.OldLineNumber : line.NewLineNumber;
        var syntax = side == DiffSide.Left ? GetOldSyntax(lineNum) : GetNewSyntax(lineNum);

        var (bg, gutter, marker, markerFg, wordBg) = line.Kind switch
        {
            DiffLineKind.Added => (palette.AddedBg, palette.AddedGutter, "+", palette.AddedFg, palette.AddedWordBg),
            DiffLineKind.Deleted => (palette.DeletedBg, palette.DeletedGutter, "-", palette.DeletedFg, palette.DeletedWordBg),
            _ => (palette.CanvasBg, palette.GutterBg, " ", palette.MutedFg, null)
        };

        return new DiffSplitCell(
            marker,
            bg,
            gutter,
            markerFg,
            new FormattedCodePayload(line.Text, syntax, line.WordHighlights, wordBg, bg, palette.PrimaryFg),
            lineNum,
            side);
    }

    private static DiffInlineCommentRow CreateInlineCommentRow(ReviewComment c)
    {
        var label = AppLocalization.FormatSeverity(c.Severity);

        var range = c.StartLine == c.EndLine ? $"L{c.StartLine}" : $"L{c.StartLine}-L{c.EndLine}";
        if (c.Side == DiffSide.Left)
        {
            range += AppLocalization.GetString("Diff_OldSideSuffix");
        }

        return new DiffInlineCommentRow(c, label, range);
    }

    private void OnJumpToSourceMenuClick(object? sender, RoutedEventArgs e) => RequestJumpToSelectedOrAnchor();

    private void OnJumpLeftToSourceMenuClick(object? sender, RoutedEventArgs e)
    {
        if (DiffList.SelectedItem is DiffSplitLineRow split && split.Left.LineNumber is > 0)
        {
            JumpToSourceRequested?.Invoke(this, (split.Left.LineNumber.Value, DiffSide.Left));
            return;
        }

        if (DiffList.SelectedItem is DiffDisplayRow row && row.AnchorLine is > 0)
        {
            JumpToSourceRequested?.Invoke(this, (row.AnchorLine.Value, DiffSide.Left));
        }
    }

    public ReviewCommentRange? GetCommentRange()
    {
        if (_rows.Count == 0) return null;
        var range = DiffSelectionHelper.ResolveCommentRange(
            _rows.Count, ResolveSelectableLine, _selection, _layoutMode == DiffLayoutMode.Split);
        if (range is not null) return range;

        // 分栏行默认锚点偏向新版，直接点击左栏时优先使用实际点击位置。
        if (_lastCaretLocation is { } caret && caret.RowIndex == DiffList.SelectedIndex &&
            ResolveSelectableLine(caret.RowIndex, caret.Side) is { LineNumber: > 0 } cell)
        {
            return new ReviewCommentRange(cell.LineNumber.Value, cell.LineNumber.Value, cell.Side);
        }

        var (line, side) = GetAnchorLineAndSide();
        return new ReviewCommentRange(line, line, side);
    }

    private void OnDiffMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var range = GetCommentRange();
        AddCommentMenuItem.IsEnabled = range is not null;
        AddCommentMenuItem.Header = range switch
        {
            { Selection.Spans.Count: 1 } when range.StartLine != range.EndLine =>
                AppLocalization.Format("Diff_CtxCommentRange", range.StartLine, range.EndLine),
            { Selection: not null } => AppLocalization.GetString("Diff_CtxCommentSelection"),
            _ => AppLocalization.GetString("Diff_CtxAddComment")
        };
    }

    private void OnAddCommentMenuClick(object? sender, RoutedEventArgs e) =>
        AddCommentRequested?.Invoke(this, EventArgs.Empty);

    public string GetSelectedText()
    {
        return DiffSelectionHelper.ExtractSelectedText(
            _rows.Count,
            ResolveSelectableLine,
            _selection,
            matchSide: _layoutMode == DiffLayoutMode.Split);
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
        {
            return;
        }

        if (IsPrimaryModifierHeld(e.KeyModifiers) && e.Key == Key.C)
        {
            var text = GetSelectedText();
            if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                e.Handled = true;
                await clipboard.SetTextAsync(text);
            }
        }
    }

    private void OnDiffPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var scb = FindSyntaxCodeBlockAncestor(e.Source as Avalonia.Visual);

        if (point.Properties.IsRightButtonPressed)
        {
            if (scb is not null)
            {
                var rowItem = scb.FindAncestorOfType<ListBoxItem>();
                if (rowItem?.DataContext is DiffDisplayRow row && TryGetRowIndex(rowItem, out var rowIdx))
                {
                    var charOffset = scb.HitTestCharOffset(e.GetPosition(scb));
                    _lastCaretLocation = (rowIdx, charOffset, scb.Side);
                    if (_selection is null || _selection.IsEmpty)
                    {
                        DiffList.SelectedItem = row;
                    }
                }
            }

            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (scb is null)
        {
            ClearSelection();
            return;
        }

        // 按住 Ctrl / Cmd 时保留原有符号跳转逻辑
        if (IsPrimaryModifierHeld(e.KeyModifiers))
        {
            return;
        }

        var listItem = scb.FindAncestorOfType<ListBoxItem>();
        if (listItem?.DataContext is not DiffDisplayRow targetRow ||
            !TryGetRowIndex(listItem, out var rowIndex))
        {
            return;
        }

        DiffList.SelectedItem = targetRow;
        DiffList.Focus();
        ClearCommentFocus();

        var offset = scb.HitTestCharOffset(e.GetPosition(scb));
        _lastCaretLocation = (rowIndex, offset, scb.Side);

        var lineText = scb.Payload?.Text ?? string.Empty;
        if (e.ClickCount >= 3)
        {
            _selection = new DiffSelectionRange(
                new DiffSelectionPoint(rowIndex, 0),
                new DiffSelectionPoint(rowIndex, lineText.Length),
                scb.Side);
            _isDraggingSelection = false;
        }
        else if (e.ClickCount == 2)
        {
            var (ws, we) = DiffSelectionHelper.FindWordBounds(lineText, offset);
            _selection = new DiffSelectionRange(
                new DiffSelectionPoint(rowIndex, ws),
                new DiffSelectionPoint(rowIndex, we),
                scb.Side);
            _isDraggingSelection = false;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
                 _selection is not null &&
                 (_layoutMode == DiffLayoutMode.Unified || _selection.Side == scb.Side))
        {
            _selection = _selection with { Active = new DiffSelectionPoint(rowIndex, offset) };
            _isDraggingSelection = true;
            e.Pointer.Capture(this);
        }
        else
        {
            var pt = new DiffSelectionPoint(rowIndex, offset);
            _selection = new DiffSelectionRange(pt, pt, scb.Side);
            _isDraggingSelection = true;
            e.Pointer.Capture(this);
        }

        ApplySelectionToRealizedContainers();
        e.Handled = true;
    }

    private void OnDiffPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSelection || _selection is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _isDraggingSelection = false;
            e.Pointer.Capture(null);
            return;
        }

        var listPt = e.GetPosition(DiffList);
        TryAutoScrollOnDrag(listPt.Y);

        var hitContainer = FindNearestRealizedRow(listPt.Y, out var rowIndex);
        if (hitContainer is null || rowIndex < 0)
        {
            return;
        }

        SyntaxCodeBlock? matchScb = null;
        foreach (var candidate in hitContainer.GetVisualDescendants().OfType<SyntaxCodeBlock>())
        {
            if (_layoutMode != DiffLayoutMode.Split || candidate.Side == _selection.Side)
            {
                matchScb = candidate;
                break;
            }
        }

        int offset;
        if (matchScb is { Payload: { Text.Length: var len } })
        {
            var localPt = e.GetPosition(matchScb);
            if (localPt.X <= 0)
            {
                offset = 0;
            }
            else if (localPt.X >= matchScb.Bounds.Width)
            {
                offset = len;
            }
            else
            {
                var clampedY = Math.Clamp(localPt.Y, 0, Math.Max(0, matchScb.Bounds.Height - 1));
                offset = matchScb.HitTestCharOffset(new Point(localPt.X, clampedY));
            }
        }
        else
        {
            offset = rowIndex >= _selection.Anchor.RowIndex ? int.MaxValue : 0;
        }

        _selection = _selection with { Active = new DiffSelectionPoint(rowIndex, offset) };
        ApplySelectionToRealizedContainers();
    }

    private void OnDiffPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            if (Equals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }
        }
    }

    private void OnDiffContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (_selectionSyncPending || (_selection is null && _focusedComment is null))
        {
            return;
        }

        _selectionSyncPending = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _selectionSyncPending = false;
            ApplySelectionToRealizedContainers();
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    private void OnDiffContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        foreach (var scb in e.Container.GetVisualDescendants().OfType<SyntaxCodeBlock>())
        {
            scb.SetVisualSelection(0, 0);
        }
    }

    private void ClearSelection()
    {
        _isDraggingSelection = false;
        if (_selection is null && _focusedComment is null)
        {
            return;
        }

        _selection = null;
        ClearCommentFocus();
        ApplySelectionToRealizedContainers();
    }

    private bool TryGetRowIndex(ListBoxItem container, out int index)
    {
        index = DiffList.IndexFromContainer(container);
        return (uint)index < (uint)_rows.Count && ReferenceEquals(_rows[index], container.DataContext);
    }

    private void ApplySelectionToRealizedContainers()
    {
        var matchSide = _layoutMode == DiffLayoutMode.Split;
        foreach (var container in DiffList.GetRealizedContainers().OfType<ListBoxItem>())
        {
            if (container.DataContext is not DiffDisplayRow row ||
                !TryGetRowIndex(container, out var rowIndex))
            {
                continue;
            }

            foreach (var scb in container.GetVisualDescendants().OfType<SyntaxCodeBlock>())
            {
                var textLen = scb.Payload?.Text.Length ?? 0;
                var (start, end) = _focusedComment is { } comment
                    ? GetCommentHighlight(comment, row, scb, textLen)
                    : DiffSelectionHelper.GetRowSelectionSlice(rowIndex, textLen, _selection, scb.Side, matchSide);
                scb.SetVisualSelection(start, end);
            }
        }
    }

    private ListBoxItem? FindNearestRealizedRow(double listY, out int rowIndex)
    {
        rowIndex = -1;
        ListBoxItem? topMost = null;
        double topY = double.MaxValue;
        ListBoxItem? bottomMost = null;
        double bottomY = double.MinValue;

        foreach (var item in DiffList.GetRealizedContainers().OfType<ListBoxItem>())
        {
            if (!item.IsVisible || item.Bounds.Height <= 0 ||
                !TryGetRowIndex(item, out var idx))
            {
                continue;
            }

            var origin = item.TranslatePoint(new Point(0, 0), DiffList);
            if (origin is not { } pt)
            {
                continue;
            }

            var y0 = pt.Y;
            var y1 = pt.Y + item.Bounds.Height;
            if (listY >= y0 && listY <= y1)
            {
                rowIndex = idx;
                return item;
            }

            if (y0 < topY)
            {
                topY = y0;
                topMost = item;
            }

            if (y1 > bottomY)
            {
                bottomY = y1;
                bottomMost = item;
            }
        }

        var fallback = listY < topY ? topMost : bottomMost;
        if (fallback is not null && TryGetRowIndex(fallback, out var fbIdx))
        {
            rowIndex = fbIdx;
        }

        return fallback;
    }

    private void TryAutoScrollOnDrag(double listY)
    {
        var sv = DiffList.FindDescendantOfType<ScrollViewer>();
        if (sv is null)
        {
            return;
        }

        if (listY < 8)
        {
            sv.Offset = new Vector(sv.Offset.X, Math.Max(0, sv.Offset.Y - 22));
        }
        else if (listY > DiffList.Bounds.Height - 8)
        {
            sv.Offset = new Vector(sv.Offset.X, sv.Offset.Y + 22);
        }
    }

    private DiffSelectableLine? ResolveSelectableLine(int rowIndex, DiffSide preferredSide)
    {
        if (rowIndex < 0 || rowIndex >= _rows.Count)
        {
            return null;
        }

        return _rows[rowIndex] switch
        {
            DiffUnifiedLineRow { OldLineNumber: > 0 } u when preferredSide == DiffSide.Left =>
                new DiffSelectableLine(rowIndex, DiffSide.Left, u.OldLineNumber, u.CodePayload.Text),
            DiffUnifiedLineRow u => new DiffSelectableLine(rowIndex, u.TargetSide, u.TargetLine, u.CodePayload.Text),
            DiffSplitLineRow s => (preferredSide == DiffSide.Left ? s.Left : s.Right) is { CodePayload: { } payload } cell
                ? new DiffSelectableLine(rowIndex, preferredSide, cell.LineNumber, payload.Text)
                : null,
            _ => null
        };
    }

    private async void OnCopySelectedTextMenuClick(object? sender, RoutedEventArgs e)
    {
        var text = GetSelectedText();
        if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void OnGlobalSearchMenuClick(object? sender, RoutedEventArgs e)
    {
        var query = NormalizeFirstLineQuery(GetSelectedText());
        if (string.IsNullOrEmpty(query) && TryGetSelectedSymbol() is { } sym)
        {
            query = sym.SymbolName;
        }

        GlobalSearchRequested?.Invoke(this, query);
    }

    private static bool IsPrimaryModifierHeld(KeyModifiers modifiers) =>
        OperatingSystem.IsMacOS()
            ? modifiers.HasFlag(KeyModifiers.Meta)
            : modifiers.HasFlag(KeyModifiers.Control);

    private static SyntaxCodeBlock? FindSyntaxCodeBlockAncestor(Avalonia.Visual? visual)
    {
        while (visual is not null)
        {
            if (visual is SyntaxCodeBlock scb)
            {
                return scb;
            }

            visual = visual.GetVisualParent();
        }

        return null;
    }

    private static string NormalizeFirstLineQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return lines.Length > 0 ? lines[0].Trim() : string.Empty;
    }

    private void OnInlineCommentTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border { DataContext: DiffInlineCommentRow row } &&
            e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null)
        {
            FocusComment(row.Comment.Id);
        }
    }

    public void FocusComment(string commentId)
    {
        var comment = _comments.FirstOrDefault(c => c.Id == commentId);
        if (comment is null) return;

        _selection = null;
        _lastCaretLocation = null;
        _focusedComment = comment;
        _commentHighlights = comment.Selection is { } selection
            ? DiffSelectionHelper.ResolveCommentHighlights(selection, _oldLines, _newLines)
            : null;

        // 折叠区已按各片段的首尾行分段，只展开这条批注实际选中的部分。
        if (_commentHighlights is not null)
        {
            var expanded = false;
            foreach (var gap in _gaps)
            {
                if (gap.Remaining <= 0) continue;
                var offset = gap.HeadExpanded;
                if (_commentHighlights.ContainsKey((DiffSide.Left, gap.OldStart + offset)) ||
                    _commentHighlights.ContainsKey((DiffSide.Right, gap.NewStart + offset)))
                {
                    gap.HeadExpanded += gap.Remaining;
                    expanded = true;
                }
            }
            if (expanded) RebuildRows();
        }

        var first = comment.Selection?.Spans[0];
        ScrollToLine(first?.StartLine ?? comment.StartLine, first?.Side ?? comment.Side);
        ApplySelectionToRealizedContainers();
    }

    private void ClearCommentFocus()
    {
        _focusedComment = null;
        _commentHighlights = null;
    }

    private (int Start, int End) GetCommentHighlight(
        ReviewComment comment, DiffDisplayRow row, SyntaxCodeBlock code, int length)
    {
        if (row is DiffUnifiedLineRow unified)
        {
            var right = Slice(DiffSide.Right, unified.NewLineNumber);
            return right == default ? Slice(DiffSide.Left, unified.OldLineNumber) : right;
        }
        return Slice(code.Side, code.LineNumber);

        (int, int) Slice(DiffSide side, int? line)
        {
            if (line is null) return default;
            if (comment.Selection is not null)
                return _commentHighlights?.GetValueOrDefault((side, line.Value)) ?? default;
            return side == comment.Side && line >= comment.StartLine && line <= comment.EndLine
                ? (0, length) : default;
        }
    }

    private void OnEditInlineCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiffInlineCommentRow row })
        {
            EditCommentRequested?.Invoke(this, row.Comment);
        }
    }

    private void OnDeleteInlineCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiffInlineCommentRow row })
        {
            DeleteCommentRequested?.Invoke(this, row.Comment);
        }
    }

    private void OnStageHunkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiffHunkHeaderRow row })
        {
            StageHunkRequested?.Invoke(this, row.Hunk);
        }
    }

    private void OnUnstageHunkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiffHunkHeaderRow row })
        {
            UnstageHunkRequested?.Invoke(this, row.Hunk);
        }
    }

    private void OnDiscardHunkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiffHunkHeaderRow row })
        {
            DiscardHunkRequested?.Invoke(this, row.Hunk);
        }
    }

    private async void OnExpandTopClick(object? sender, RoutedEventArgs e) =>
        await ExpandGapAsync(sender, fromBottom: false, all: false);

    private async void OnExpandBottomClick(object? sender, RoutedEventArgs e) =>
        await ExpandGapAsync(sender, fromBottom: true, all: false);

    private async void OnExpandAllClick(object? sender, RoutedEventArgs e) =>
        await ExpandGapAsync(sender, fromBottom: false, all: true);

    private Task ExpandGapAsync(object? sender, bool fromBottom, bool all)
    {
        if (sender is not Button { DataContext: DiffExpandGapRow row } ||
            (uint)row.GapIndex >= (uint)_gaps.Count) return Task.CompletedTask;

        var gap = _gaps[row.GapIndex];
        return (gap.Expansion ??= new SerialOperationQueue()).RunAsync(async ct =>
        {
            var count = all ? gap.Remaining : Math.Min(20, gap.Remaining);
            if (count == 0) return;
            GapError.IsVisible = false;
            if (_deferredContext is { } context)
            {
                var offset = fromBottom ? gap.TotalCount - gap.TailExpanded - count : gap.HeadExpanded;
                string[] lines;
                try
                {
                    lines = await context.ReadOldLinesAsync(gap.OldStart + offset, count, ct);
                    if (lines.Length != count) throw new EndOfStreamException();
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    GapError.Text = AppLocalization.Format("Status_LoadViewFailed", ex.Message);
                    GapError.IsVisible = true;
                    return;
                }
                if (ct.IsCancellationRequested) return;
                if (fromBottom) (gap.TailLines ??= []).InsertRange(0, lines);
                else (gap.HeadLines ??= []).AddRange(lines);
            }
            if (fromBottom) gap.TailExpanded += count;
            else gap.HeadExpanded += count;
            if (_deferredContext is not null && _fileDiff is not null) RefreshSyntax(_fileDiff);
            RebuildRows();
        });
    }

    private string GetNewLineText(int oneBasedLine)
    {
        var idx = oneBasedLine - 1;
        return idx >= 0 && idx < _newLines.Count ? _newLines[idx] : string.Empty;
    }

    private LineSyntax GetOldSyntax(int? line) =>
        new(_oldSyntax, _oldSyntaxNumbers?.BinarySearch(line.GetValueOrDefault()) ?? line.GetValueOrDefault() - 1);

    private LineSyntax GetNewSyntax(int? line) =>
        new(_newSyntax, _newSyntaxNumbers?.BinarySearch(line.GetValueOrDefault()) ?? line.GetValueOrDefault() - 1);

    private DiffPalette ResolvePalette()
    {
        var theme = ActualThemeVariant == ThemeVariant.Default
            ? Application.Current?.ActualThemeVariant ?? ThemeVariant.Dark
            : ActualThemeVariant;
        var isDark = theme == ThemeVariant.Dark;

        IBrush Find(string key, string fallbackHex) =>
            this.TryFindResource(key, theme, out var res) && res is IBrush b
                ? b
                : new SolidColorBrush(Color.Parse(fallbackHex));

        static IBrush ParseOrFallback(string hex, string fallbackHex) =>
            Color.TryParse(hex, out var c)
                ? new SolidColorBrush(c)
                : new SolidColorBrush(Color.Parse(fallbackHex));

        static IBrush DeriveGutter(IBrush bg, bool dark)
        {
            if (bg is ISolidColorBrush sb)
            {
                var c = sb.Color;
                var delta = dark ? 4 : -6;
                var r = (byte)Math.Clamp(c.R + delta, 0, 255);
                var g = (byte)Math.Clamp(c.G + delta, 0, 255);
                var b = (byte)Math.Clamp(c.B + delta, 0, 255);
                return new SolidColorBrush(Color.FromRgb(r, g, b));
            }

            return bg;
        }

        var softFallback = DiffColorPaletteConfig.DefaultSoft.ResolveEffective(isDark);
        var activeColors = _diffColors.ResolveEffective(isDark);

        var addedBg = ParseOrFallback(activeColors.AddedBg, softFallback.AddedBg);
        var addedWordBg = ParseOrFallback(activeColors.AddedWordBg, softFallback.AddedWordBg);
        var deletedBg = ParseOrFallback(activeColors.DeletedBg, softFallback.DeletedBg);
        var deletedWordBg = ParseOrFallback(activeColors.DeletedWordBg, softFallback.DeletedWordBg);

        return new DiffPalette(
            CanvasBg: Find("BgCanvas", isDark ? "#12151B" : "#FFFFFF"),
            GutterBg: Find("DiffGutterBg", isDark ? "#151820" : "#F6F8FA"),
            GhostBg: Find("DiffGhostBg", isDark ? "#151920" : "#F6F8FA"),
            PrimaryFg: Find("FgPrimary", isDark ? "#E6EDF3" : "#1F2328"),
            MutedFg: Find("FgMuted", isDark ? "#6E7681" : "#8C959F"),
            AddedBg: addedBg,
            AddedGutter: DeriveGutter(addedBg, isDark),
            AddedWordBg: addedWordBg,
            AddedFg: Find("DiffAddedFg", isDark ? "#56C27D" : "#1A7F37"),
            DeletedBg: deletedBg,
            DeletedGutter: DeriveGutter(deletedBg, isDark),
            DeletedWordBg: deletedWordBg,
            DeletedFg: Find("DiffDeletedFg", isDark ? "#E57373" : "#CF222E"));
    }

    private sealed record DiffPalette(
        IBrush CanvasBg,
        IBrush GutterBg,
        IBrush GhostBg,
        IBrush PrimaryFg,
        IBrush MutedFg,
        IBrush AddedBg,
        IBrush AddedGutter,
        IBrush AddedWordBg,
        IBrush AddedFg,
        IBrush DeletedBg,
        IBrush DeletedGutter,
        IBrush DeletedWordBg,
        IBrush DeletedFg);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        AppLocalization.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_submoduleSummary is not null)
        {
            SubmoduleSummaryText.Text = _submoduleSummary.GetLocalizedSummaryText();
        }

        RebuildAtReadingPosition();
    }

    public void Clear()
    {
        ClearGaps();
        _deferredContext = null;
        _fileDiff = null;
        _oldLines = [];
        _newLines = [];
        ReleaseSyntax();
        _comments = [];
        _gaps.TrimExcess();
        _rows = [];
        _selection = null;
        _isDraggingSelection = false;
        _lastCaretLocation = null;
        ClearCommentFocus();
        SetSubmoduleSummary(null);
        foreach (var container in DiffList.GetRealizedContainers().OfType<ListBoxItem>())
        {
            foreach (var scb in container.GetVisualDescendants().OfType<SyntaxCodeBlock>())
            {
                scb.Inlines?.Clear();
                scb.SetVisualSelection(0, 0);
            }
        }

        DiffList.SelectedItem = null;
        DiffList.ItemsSource = null;

        InfoOverlayText.Text = AppLocalization.GetString("Diff_InfoSelectFile");
        InfoOverlay.IsVisible = true;
    }

    public ReadingViewportAnchor? CaptureViewport()
    {
        var selected = DiffList.SelectedItem as DiffDisplayRow;
        var selectedSide = selected?.AnchorSide ?? DiffSide.Right;
        int? column = null;
        if (_lastCaretLocation is { } caret && caret.RowIndex == DiffList.SelectedIndex &&
            selected is not null && LineOnSide(selected, caret.Side).HasValue)
        {
            selectedSide = caret.Side;
            column = caret.CharOffset;
        }
        var firstY = double.MaxValue;
        DiffDisplayRow? first = null;
        foreach (var item in DiffList.GetRealizedContainers().OfType<ListBoxItem>())
        {
            if (item.DataContext is not (DiffSplitLineRow or DiffUnifiedLineRow) ||
                item.TranslatePoint(default, DiffList) is not { } origin ||
                origin.Y + item.Bounds.Height <= 0 || origin.Y >= DiffList.Bounds.Height ||
                origin.Y >= firstY || !TryGetRowIndex(item, out var index)) continue;
            firstY = origin.Y;
            first = _rows[index];
        }

        return first?.AnchorLine is { } line
            ? new ReadingViewportAnchor(line, -firstY, Side: first.AnchorSide,
                SelectedLine: selected is null ? null : LineOnSide(selected, selectedSide) ?? selected.AnchorLine,
                SelectedSide: selectedSide, SelectedColumn: column)
            : null;
    }

    public async Task RestoreViewportAsync(ReadingViewportAnchor anchor, CancellationToken ct)
    {
        if (_fileDiff is null || _fileDiff.IsBinary) return;
        try
        {
            await RevealAnchorAsync(anchor, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // 原快照的折叠内容不可用时，仍可恢复到当前补丁的最近一行。
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ct.IsCancellationRequested && IsEffectivelyVisible) RestoreRows(anchor);
        }, Avalonia.Threading.DispatcherPriority.Loaded, ct);
    }

    private static int? LineOnSide(DiffDisplayRow row, DiffSide side) => row switch
    {
        DiffSplitLineRow split => (side == DiffSide.Left ? split.Left : split.Right).LineNumber,
        DiffUnifiedLineRow unified => side == DiffSide.Left ? unified.OldLineNumber : unified.NewLineNumber,
        _ => null
    };

    private void RestoreRows(ReadingViewportAnchor anchor)
    {
        var row = _rows.FirstOrDefault(r => LineOnSide(r, anchor.Side) == anchor.FirstLine);
        row ??= _rows.Where(r => r is DiffSplitLineRow or DiffUnifiedLineRow)
            .MinBy(r => Math.Abs((r.AnchorLine ?? 0) - anchor.FirstLine));
        if (row is null) return;

        DiffList.SelectedItem = anchor.SelectedLine is { } selected
            ? _rows.FirstOrDefault(r => LineOnSide(r, anchor.SelectedSide) == selected) : null;
        if (DiffList.SelectedIndex >= 0 && anchor.SelectedColumn is { } column)
            _lastCaretLocation = (DiffList.SelectedIndex, column, anchor.SelectedSide);
        DiffList.ScrollIntoView(row);
        DiffList.UpdateLayout();
        if (DiffList.ContainerFromItem(row) is { } container &&
            container.TranslatePoint(default, DiffList) is { } origin &&
            DiffList.FindDescendantOfType<ScrollViewer>() is { } scroller)
        {
            var y = scroller.Offset.Y + origin.Y + anchor.VerticalOffset;
            scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, y));
        }
    }

    // 锚点位于折叠段中时只取视口附近的一段，将其余内容保留为可继续展开的上下两段。
    private async Task RevealAnchorAsync(ReadingViewportAnchor anchor, CancellationToken ct)
    {
        if (_rows.Any(row => LineOnSide(row, anchor.Side) == anchor.FirstLine)) return;
        foreach (var gap in _gaps)
        {
            var start = anchor.Side == DiffSide.Left ? gap.OldStart : gap.NewStart;
            var offset = anchor.FirstLine - start;
            var limit = gap.TotalCount - gap.TailExpanded;
            if (offset < gap.HeadExpanded || offset >= limit) continue;

            var begin = Math.Max(gap.HeadExpanded, offset - 20);
            var end = Math.Min(limit, offset + 100);
            List<string>? lines = null;
            if (_deferredContext is { } context)
            {
                var values = await context.ReadOldLinesAsync(gap.OldStart + begin, end - begin, ct);
                if (ct.IsCancellationRequested || values.Length != end - begin || !_gaps.Contains(gap) ||
                    gap.Expansion is not null) return;
                lines = [.. values];
            }

            var index = _gaps.IndexOf(gap);
            _gaps.RemoveAt(index);
            if (begin > 0)
                _gaps.Insert(index++, new GapExpansionState
                {
                    BeforeHunk = gap.BeforeHunk, OldStart = gap.OldStart, NewStart = gap.NewStart,
                    TotalCount = begin, HeadExpanded = gap.HeadExpanded, HeadLines = gap.HeadLines
                });
            _gaps.Insert(index, new GapExpansionState
            {
                BeforeHunk = gap.BeforeHunk, OldStart = gap.OldStart + begin, NewStart = gap.NewStart + begin,
                TotalCount = gap.TotalCount - begin, HeadExpanded = end - begin, HeadLines = lines,
                TailExpanded = gap.TailExpanded, TailLines = gap.TailLines
            });
            if (_deferredContext is not null && _fileDiff is not null) RefreshSyntax(_fileDiff);
            RebuildRows();
            return;
        }
    }
}
