using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using VonSense.App.Services;
using VonSense.Core.Helpers;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public enum SourceLineChangeKind
{
    Added,
    Modified,
    DeletedAfter
}

public partial class SourceViewerControl : UserControl
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly ChangeMarkerMargin _changeMargin;
    private readonly FlashLineRenderer _flashRenderer;
    private readonly DispatcherTimer _flashTimer;
    private readonly List<(int Offset, int Length, int Line)> _findMatches = [];

    private SyntaxHighlightService? _syntaxService;
    private SyntaxHighlightService.EditorHighlightSession? _editorHighlight;
    private string? _currentFilePath;
    private int _findIndex = -1;

    public SourceViewerControl()
    {
        InitializeComponent();
        Editor.Document.UndoStack.SizeLimit = 0;

        _changeMargin = new ChangeMarkerMargin(this);
        Editor.TextArea.LeftMargins.Insert(0, _changeMargin);

        _flashRenderer = new FlashLineRenderer(this);
        Editor.TextArea.TextView.BackgroundRenderers.Add(_flashRenderer);

        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            _flashRenderer.FlashLine = 0;
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        };

        Editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            CurrentLineChanged?.Invoke(this, Editor.TextArea.Caret.Line);
        };

        Editor.TextArea.TextView.AddHandler(PointerMovedEvent, OnTextViewPointerMoved, RoutingStrategies.Tunnel);
        Editor.TextArea.TextView.AddHandler(PointerPressedEvent, OnTextViewPointerPressed, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) =>
        {
            if (_syntaxService is not null && !string.IsNullOrEmpty(_currentFilePath) && !string.IsNullOrEmpty(Editor.Text))
            {
                _syntaxService.ApplyEditorLanguage(Editor, ref _editorHighlight, _currentFilePath);
            }
        };
    }

    public event EventHandler<int>? CurrentLineChanged;
    public event EventHandler<(int LineNumber, int Column, string SymbolName)>? GoToDefinitionRequested;
    public event EventHandler<(int StartLine, int EndLine)>? AddCommentRequested;
    public event EventHandler<string>? GlobalSearchRequested;

    public int CurrentLine => Math.Max(1, Editor.TextArea.Caret.Line);

    public void Configure(SyntaxHighlightService syntaxService, string fontFamily, double fontSize)
    {
        _syntaxService = syntaxService;
        Editor.FontFamily = CodeFontService.Parse(fontFamily);
        Editor.FontSize = fontSize;

        if (!string.IsNullOrEmpty(_currentFilePath) && !string.IsNullOrEmpty(Editor.Text))
        {
            syntaxService.ApplyEditorLanguage(Editor, ref _editorHighlight, _currentFilePath);
        }
    }

    public void LoadDocument(string filePath, string content, FileDiff? activeDiff, int? jumpToLine = null)
    {
        _currentFilePath = filePath;
        EmptyOverlay.IsVisible = string.IsNullOrEmpty(content);
        var effectivePath = string.IsNullOrEmpty(content) ? null : filePath;
        _syntaxService?.PrepareEditorForLoad(Editor, ref _editorHighlight, effectivePath);
        Editor.Text = content;
        Editor.Document.UndoStack.ClearAll();

        if (_syntaxService is not null)
        {
            _syntaxService.ApplyEditorLanguage(Editor, ref _editorHighlight, effectivePath);
        }

        _changeMargin.UpdateMarkers(BuildLineMarkers(activeDiff));
        if (FindBar.IsVisible)
        {
            RunSearch(FindInput.Text ?? string.Empty, jumpToMatch: false);
        }

        if (jumpToLine is > 0)
        {
            ScrollToLine(jumpToLine.Value, flash: true);
        }
        else if (Editor.Document.LineCount > 0)
        {
            Editor.ScrollToLine(1);
        }
    }

    public void ScrollToLine(int lineNumber, bool flash = true)
    {
        if (Editor.Document is null || Editor.Document.LineCount == 0)
        {
            return;
        }

        var clamped = Math.Clamp(lineNumber, 1, Editor.Document.LineCount);
        Editor.TextArea.Caret.Line = clamped;
        Editor.TextArea.Caret.Column = 1;
        Editor.ScrollTo(clamped, 1);

        if (flash)
        {
            _flashRenderer.FlashLine = clamped;
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            _flashTimer.Stop();
            _flashTimer.Start();
        }
    }

    public void OpenFindBar()
    {
        FindBar.IsVisible = true;
        FindInput.Focus();
        FindInput.SelectAll();
        RunSearch(FindInput.Text ?? string.Empty, jumpToMatch: false);
    }

    public (int Line, int Column, string SymbolName)? TryGetSymbolAtCaret()
    {
        return ExtractSymbolAtLocation(Editor.TextArea.Caret.Line, Editor.TextArea.Caret.Column);
    }

    public (int StartLine, int EndLine) GetSelectedLineRange()
    {
        if (Editor.Document is null || Editor.Document.LineCount == 0)
        {
            return (1, 1);
        }

        if (Editor.SelectionLength > 0)
        {
            var startLoc = Editor.Document.GetLocation(Editor.SelectionStart);
            var endOffset = Math.Max(Editor.SelectionStart, Editor.SelectionStart + Editor.SelectionLength - 1);
            var endLoc = Editor.Document.GetLocation(endOffset);
            return (Math.Min(startLoc.Line, endLoc.Line), Math.Max(startLoc.Line, endLoc.Line));
        }

        var line = CurrentLine;
        return (line, line);
    }

    private (int Line, int Column, string SymbolName)? ExtractSymbolAtLocation(int lineNumber, int column)
    {
        if (Editor.Document is null || lineNumber < 1 || lineNumber > Editor.Document.LineCount)
        {
            return null;
        }

        var docLine = Editor.Document.GetLineByNumber(lineNumber);
        var lineText = Editor.Document.GetText(docLine);
        var ident = IdentifierExtractor.ExtractIdentifierAt(lineText, Math.Max(0, column - 1));
        return ident is { } valid ? (lineNumber, valid.Start + 1, valid.Name) : null;
    }

    private void OnTextViewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (IsPrimaryModifierHeld(e.KeyModifiers))
        {
            var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor));
            if (pos is { } tvp && ExtractSymbolAtLocation(tvp.Line, tvp.Column) is not null)
            {
                if (!ReferenceEquals(Editor.TextArea.TextView.Cursor, HandCursor))
                {
                    Editor.TextArea.TextView.Cursor = HandCursor;
                }

                return;
            }
        }

        if (Editor.TextArea.TextView.Cursor != Cursor.Default)
        {
            Editor.TextArea.TextView.Cursor = Cursor.Default;
        }
    }

    private void OnTextViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryModifierHeld(e.KeyModifiers) ||
            !e.GetCurrentPoint(Editor.TextArea.TextView).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor));
        if (pos is { } tvp && ExtractSymbolAtLocation(tvp.Line, tvp.Column) is { } sym)
        {
            e.Handled = true;
            GoToDefinitionRequested?.Invoke(this, sym);
        }
    }

    private void OnGoToDefinitionMenuClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetSymbolAtCaret() is { } sym)
        {
            GoToDefinitionRequested?.Invoke(this, sym);
        }
    }

    private void OnAddCommentMenuClick(object? sender, RoutedEventArgs e)
    {
        AddCommentRequested?.Invoke(this, GetSelectedLineRange());
    }

    private void OnGlobalSearchMenuClick(object? sender, RoutedEventArgs e)
    {
        var query = string.Empty;
        if (!string.IsNullOrWhiteSpace(Editor.SelectedText))
        {
            var lines = Editor.SelectedText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0)
            {
                query = lines[0].Trim();
            }
        }
        else if (TryGetSymbolAtCaret() is { } sym)
        {
            query = sym.SymbolName;
        }

        GlobalSearchRequested?.Invoke(this, query);
    }

    private static bool IsPrimaryModifierHeld(KeyModifiers modifiers)
    {
        return OperatingSystem.IsMacOS()
            ? modifiers.HasFlag(KeyModifiers.Meta)
            : modifiers.HasFlag(KeyModifiers.Control);
    }

    private void CloseFindBar()
    {
        FindBar.IsVisible = false;
        _findMatches.Clear();
        _findIndex = -1;
        FindCountText.Text = "0 / 0";
        Editor.Focus();
    }

    private void OnFindInputTextChanged(object? sender, TextChangedEventArgs e)
    {
        RunSearch(FindInput.Text ?? string.Empty, jumpToMatch: true);
    }

    private void OnFindInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseFindBar();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            StepMatch(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        }
    }

    private void OnFindPrevClick(object? sender, RoutedEventArgs e) => StepMatch(-1);
    private void OnFindNextClick(object? sender, RoutedEventArgs e) => StepMatch(1);
    private void OnFindCloseClick(object? sender, RoutedEventArgs e) => CloseFindBar();

    private void RunSearch(string query, bool jumpToMatch)
    {
        _findMatches.Clear();
        _findIndex = -1;

        var doc = Editor.Document;
        if (doc is null || string.IsNullOrEmpty(query))
        {
            FindCountText.Text = "0 / 0";
            return;
        }

        var text = doc.Text;
        var pos = 0;
        while (pos < text.Length)
        {
            var idx = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                break;
            }

            var line = doc.GetLineByOffset(idx).LineNumber;
            _findMatches.Add((idx, query.Length, line));
            pos = idx + Math.Max(1, query.Length);
        }

        if (_findMatches.Count == 0)
        {
            FindCountText.Text = "0 / 0";
            return;
        }

        _findIndex = 0;
        if (jumpToMatch)
        {
            SelectCurrentMatch();
        }
        else
        {
            FindCountText.Text = $"1 / {_findMatches.Count}";
        }
    }

    private void StepMatch(int delta)
    {
        if (_findMatches.Count == 0)
        {
            return;
        }

        _findIndex = (_findIndex + delta + _findMatches.Count) % _findMatches.Count;
        SelectCurrentMatch();
    }

    private void SelectCurrentMatch()
    {
        if (_findIndex < 0 || _findIndex >= _findMatches.Count)
        {
            return;
        }

        var match = _findMatches[_findIndex];
        Editor.Select(match.Offset, match.Length);
        Editor.ScrollToLine(match.Line);
        FindCountText.Text = $"{_findIndex + 1} / {_findMatches.Count}";
    }

    private static Dictionary<int, SourceLineChangeKind> BuildLineMarkers(FileDiff? diff)
    {
        var markers = new Dictionary<int, SourceLineChangeKind>();
        if (diff is null)
        {
            return markers;
        }

        foreach (var hunk in diff.Hunks)
        {
            var i = 0;
            while (i < hunk.Lines.Count)
            {
                var line = hunk.Lines[i];
                if (line.Kind == DiffLineKind.Deleted)
                {
                    var delCount = 0;
                    while (i < hunk.Lines.Count && hunk.Lines[i].Kind == DiffLineKind.Deleted)
                    {
                        delCount++;
                        i++;
                    }

                    var addCount = 0;
                    while (i < hunk.Lines.Count && hunk.Lines[i].Kind == DiffLineKind.Added)
                    {
                        var addLine = hunk.Lines[i];
                        if (addLine.NewLineNumber is > 0)
                        {
                            markers[addLine.NewLineNumber.Value] = addCount < delCount
                                ? SourceLineChangeKind.Modified
                                : SourceLineChangeKind.Added;
                        }

                        addCount++;
                        i++;
                    }

                    if (addCount == 0 && i < hunk.Lines.Count && hunk.Lines[i].NewLineNumber is > 0)
                    {
                        markers.TryAdd(hunk.Lines[i].NewLineNumber!.Value, SourceLineChangeKind.DeletedAfter);
                    }
                }
                else if (line.Kind == DiffLineKind.Added)
                {
                    if (line.NewLineNumber is > 0)
                    {
                        markers[line.NewLineNumber.Value] = SourceLineChangeKind.Added;
                    }

                    i++;
                }
                else
                {
                    i++;
                }
            }
        }

        return markers;
    }

    private sealed class ChangeMarkerMargin(SourceViewerControl owner) : AbstractMargin
    {
        private readonly SourceViewerControl _owner = owner;
        private Dictionary<int, SourceLineChangeKind> _markers = [];

        public void UpdateMarkers(Dictionary<int, SourceLineChangeKind> markers)
        {
            _markers = markers;
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize) => new(6, 0);

        protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
        {
            if (oldTextView is not null)
            {
                oldTextView.VisualLinesChanged -= OnViewUpdated;
                oldTextView.ScrollOffsetChanged -= OnViewUpdated;
            }

            base.OnTextViewChanged(oldTextView, newTextView);

            if (newTextView is not null)
            {
                newTextView.VisualLinesChanged += OnViewUpdated;
                newTextView.ScrollOffsetChanged += OnViewUpdated;
            }
        }

        private void OnViewUpdated(object? sender, EventArgs e) => InvalidateVisual();

        public override void Render(DrawingContext context)
        {
            var textView = TextView;
            if (textView is null || !textView.VisualLinesValid || _markers.Count == 0)
            {
                return;
            }

            var addedBrush = _owner.FindResource("SuccessBrush") as IBrush ?? Brushes.MediumSeaGreen;
            var modBrush = _owner.FindResource("AccentBrush") as IBrush ?? Brushes.DodgerBlue;
            var delBrush = _owner.FindResource("DangerBrush") as IBrush ?? Brushes.IndianRed;

            foreach (var vl in textView.VisualLines)
            {
                var lineNum = vl.FirstDocumentLine.LineNumber;
                if (!_markers.TryGetValue(lineNum, out var kind))
                {
                    continue;
                }

                var y = vl.VisualTop - textView.ScrollOffset.Y;
                if (kind == SourceLineChangeKind.DeletedAfter)
                {
                    context.FillRectangle(delBrush, new Rect(1, y, 4, 2));
                }
                else
                {
                    var brush = kind == SourceLineChangeKind.Modified ? modBrush : addedBrush;
                    context.FillRectangle(brush, new Rect(1.5, y, 3, vl.Height));
                }
            }
        }
    }

    private sealed class FlashLineRenderer(SourceViewerControl owner) : IBackgroundRenderer
    {
        private readonly SourceViewerControl _owner = owner;

        public int FlashLine { get; set; }
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (FlashLine <= 0 || !textView.VisualLinesValid)
            {
                return;
            }

            var flashBrush = _owner.FindResource("LineFlashBg") as IBrush ?? Brushes.CornflowerBlue;
            foreach (var vl in textView.VisualLines)
            {
                if (vl.FirstDocumentLine.LineNumber == FlashLine)
                {
                    var y = vl.VisualTop - textView.ScrollOffset.Y;
                    drawingContext.FillRectangle(flashBrush, new Rect(0, y, textView.Bounds.Width, vl.Height));
                    break;
                }
            }
        }
    }

    public void Clear()
    {
        _flashTimer.Stop();
        _flashRenderer.FlashLine = 0;
        _currentFilePath = null;
        _findMatches.Clear();
        _findMatches.TrimExcess();
        _findIndex = -1;
        FindBar.IsVisible = false;
        FindCountText.Text = "0 / 0";
        _changeMargin.UpdateMarkers([]);
        EmptyOverlay.IsVisible = true;
        SyntaxHighlightService.UninstallFromEditor(Editor, ref _editorHighlight);
        if (!string.IsNullOrEmpty(Editor.Text))
        {
            Editor.Text = string.Empty;
        }

        Editor.Document.UndoStack.ClearAll();
    }

    public void DisposeResources()
    {
        Clear();
    }

    public ReadingViewportAnchor? CaptureViewport() => AvaloniaEditViewportHelper.Capture(Editor);

    public Task RestoreViewportAsync(ReadingViewportAnchor anchor, CancellationToken ct) =>
        AvaloniaEditViewportHelper.RestoreAsync(Editor, anchor, ct);
}
