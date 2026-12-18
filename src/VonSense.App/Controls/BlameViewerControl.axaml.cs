using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using VonSense.App.Services;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public partial class BlameViewerControl : UserControl
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly BlameGutterMargin _blameMargin;
    private readonly Dictionary<int, BlameLine> _linesByNumber = [];
    private SyntaxHighlightService? _syntaxService;
    private TextMate.Installation? _textMateInstallation;
    private string? _currentFilePath;
    private IReadOnlyList<BlameTrailEntry> _lastTrail = [];
    private string? _lastRevision;
    private string? _lastTrailFilePath;

    public BlameViewerControl()
    {
        InitializeComponent();
        Editor.Document.UndoStack.SizeLimit = 0;
        _blameMargin = new BlameGutterMargin(this);
        Editor.TextArea.LeftMargins.Insert(0, _blameMargin);
        Editor.Options.HighlightCurrentLine = true;
        Editor.SizeChanged += (_, e) => _blameMargin.Width = WindowBoundsHelper.BlameGutterWidth(e.NewSize.Width);
        ActualThemeVariantChanged += (_, _) =>
            _syntaxService?.UpdateEditorLanguage(_textMateInstallation, _currentFilePath);
    }

    public event EventHandler<BlameLine>? CommitClicked;
    public event EventHandler<string>? GlobalSearchRequested;
    public event EventHandler<BlameLine>? ReblameParentRequested;
    public event EventHandler? ReblameBackRequested;
    public event EventHandler? ReblameResetRequested;

    public int CurrentLine => Math.Max(1, Editor.TextArea.Caret.Line);

    public void Configure(SyntaxHighlightService syntaxService, string fontFamily, double fontSize)
    {
        _syntaxService = syntaxService;
        Editor.FontFamily = CodeFontService.Parse(fontFamily);
        Editor.FontSize = fontSize;

        if (_textMateInstallation is not null)
        {
            syntaxService.UpdateEditorLanguage(_textMateInstallation, _currentFilePath);
        }
        else if (!string.IsNullOrEmpty(_currentFilePath))
        {
            _textMateInstallation = syntaxService.InstallOnEditor(Editor, _currentFilePath);
        }
    }

    public void LoadBlame(BlameDocument document, int? jumpToLine = null)
    {
        _currentFilePath = document.FilePath;
        _linesByNumber.Clear();
        if (document.Lines.Count == 0)
        {
            EmptyOverlay.IsVisible = true;
            Editor.Text = string.Empty;
            Editor.Document.UndoStack.ClearAll();
            _blameMargin.SetLines([]);
            return;
        }

        foreach (var line in document.Lines)
        {
            _linesByNumber[line.LineNumber] = line;
        }

        EmptyOverlay.IsVisible = false;
        Editor.Text = string.Join('\n', document.Lines.Select(l => l.Content));
        Editor.Document.UndoStack.ClearAll();
        _blameMargin.SetLines(document.Lines);

        if (_syntaxService is not null)
        {
            if (_textMateInstallation is null)
            {
                _textMateInstallation = _syntaxService.InstallOnEditor(Editor, document.FilePath);
            }
            else
            {
                _syntaxService.UpdateEditorLanguage(_textMateInstallation, document.FilePath);
            }
        }

        if (jumpToLine is > 0)
        {
            ScrollToLine(jumpToLine.Value);
        }
        else
        {
            Editor.ScrollToLine(1);
        }
    }

    public void ScrollToLine(int lineNumber)
    {
        if (Editor.Document is null || Editor.Document.LineCount == 0)
        {
            return;
        }

        var clamped = Math.Clamp(lineNumber, 1, Editor.Document.LineCount);
        Editor.TextArea.Caret.Line = clamped;
        Editor.ScrollTo(clamped, 1);
    }

    private void RaiseCommitClicked(BlameLine line)
    {
        CommitClicked?.Invoke(this, line);
    }

    public void SetReblameTrail(
        IReadOnlyList<BlameTrailEntry> trail,
        string? currentRevision,
        string? currentFilePath)
    {
        _lastTrail = trail.Count == 0 ? [] : [.. trail];
        _lastRevision = currentRevision;
        _lastTrailFilePath = currentFilePath;

        if (trail.Count == 0)
        {
            ReblameBar.IsVisible = false;
            ReblameBreadcrumbText.Text = string.Empty;
            return;
        }

        ReblameBar.IsVisible = true;
        var currentRevLabel = string.IsNullOrWhiteSpace(currentRevision)
            ? AppLocalization.GetString("Blame_WorkingTreeShort")
            : (currentRevision.Length > 7 ? currentRevision[..7] : currentRevision);
        var currentFileName = string.IsNullOrWhiteSpace(currentFilePath)
            ? string.Empty
            : Path.GetFileName(currentFilePath);
        var crumbs = trail.Select(t =>
            {
                var label = string.IsNullOrWhiteSpace(t.Revision)
                    ? AppLocalization.GetString("Blame_WorkingTreeShort")
                    : t.DisplayLabel;
                return $"{label} (L{t.FocusLine})";
            })
            .Append($"{currentRevLabel} · {currentFileName}");
        ReblameBreadcrumbText.Text = AppLocalization.Format("Blame_BreadcrumbPrefix", string.Join(" → ", crumbs));
    }

    private void OnReblameBackClick(object? sender, RoutedEventArgs e) =>
        ReblameBackRequested?.Invoke(this, EventArgs.Empty);

    private void OnReblameResetClick(object? sender, RoutedEventArgs e) =>
        ReblameResetRequested?.Invoke(this, EventArgs.Empty);

    private void OnReblameParentMenuClick(object? sender, RoutedEventArgs e)
    {
        if (_linesByNumber.TryGetValue(CurrentLine, out var blameLine))
        {
            ReblameParentRequested?.Invoke(this, blameLine);
        }
    }

    private void OnOpenBlameCommitMenuClick(object? sender, RoutedEventArgs e)
    {
        if (_linesByNumber.TryGetValue(CurrentLine, out var blameLine) && !blameLine.IsUncommitted)
        {
            CommitClicked?.Invoke(this, blameLine);
        }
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
        else if (Editor.Document is not null)
        {
            var lineNum = CurrentLine;
            if (lineNum >= 1 && lineNum <= Editor.Document.LineCount)
            {
                var docLine = Editor.Document.GetLineByNumber(lineNum);
                var lineText = Editor.Document.GetText(docLine);
                var ident = IdentifierExtractor.ExtractIdentifierAt(lineText, Math.Max(0, Editor.TextArea.Caret.Column - 1));
                if (ident is { } valid)
                {
                    query = valid.Name;
                }
            }
        }

        GlobalSearchRequested?.Invoke(this, query);
    }

    private sealed class BlameGutterMargin(BlameViewerControl owner) : AbstractMargin
    {
        private readonly BlameViewerControl _owner = owner;
        private readonly Dictionary<int, BlameLine> _linesByNumber = [];
        private string? _hoveredSha;

        public void SetLines(IReadOnlyList<BlameLine> lines)
        {
            _linesByNumber.Clear();
            if (lines.Count == 0)
            {
                _linesByNumber.TrimExcess();
            }

            foreach (var line in lines)
            {
                _linesByNumber[line.LineNumber] = line;
            }

            _hoveredSha = null;
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize) => new(double.IsNaN(Width) ? 248 : Width, 0);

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

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var line = FindBlameLineAtPointer(e);
            var newSha = line is { IsUncommitted: false } ? line.CommitSha : null;
            if (!string.Equals(_hoveredSha, newSha, StringComparison.Ordinal))
            {
                _hoveredSha = newSha;
                Cursor = newSha is not null ? HandCursor : Cursor.Default;
                InvalidateVisual();
            }

            if (line is not null)
            {
                var tip = line.IsUncommitted
                    ? AppLocalization.GetString("Blame_UncommittedSummary")
                    : AppLocalization.Format(
                        "Blame_TooltipCommit",
                        line.ShortSha,
                        line.Author,
                        line.AuthorTime.LocalDateTime.ToString("yyyy-MM-dd HH:mm", AppLocalization.CurrentCulture),
                        line.Summary);
                ToolTip.SetTip(this, tip);
            }
            else
            {
                ToolTip.SetTip(this, null);
            }
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (_hoveredSha is not null)
            {
                _hoveredSha = null;
                Cursor = Cursor.Default;
                InvalidateVisual();
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var point = e.GetCurrentPoint(this);
            var line = FindBlameLineAtPointer(e);
            if (line is not null && _owner.Editor.Document is not null &&
                line.LineNumber >= 1 && line.LineNumber <= _owner.Editor.Document.LineCount)
            {
                _owner.Editor.TextArea.Caret.Line = line.LineNumber;
            }

            if (point.Properties.IsLeftButtonPressed && line is { IsUncommitted: false })
            {
                _owner.RaiseCommitClicked(line);
                e.Handled = true;
            }
        }

        private BlameLine? FindBlameLineAtPointer(PointerEventArgs e)
        {
            var tv = TextView;
            if (tv is null || !tv.VisualLinesValid)
            {
                return null;
            }

            var yDoc = e.GetPosition(this).Y + tv.ScrollOffset.Y;
            foreach (var vl in tv.VisualLines)
            {
                if (yDoc >= vl.VisualTop && yDoc <= vl.VisualTop + vl.Height)
                {
                    return _linesByNumber.GetValueOrDefault(vl.FirstDocumentLine.LineNumber);
                }
            }

            return null;
        }

        public override void Render(DrawingContext context)
        {
            var tv = TextView;
            if (tv is null || !tv.VisualLinesValid)
            {
                return;
            }

            var bgGutter = _owner.FindResource("BgSidebar") as IBrush ?? Brushes.Transparent;
            var bgHover = _owner.FindResource("BgHover") as IBrush ?? Brushes.SlateGray;
            var borderBrush = _owner.FindResource("BorderSubtle") as IBrush ?? Brushes.Gray;
            var accentBrush = _owner.FindResource("AccentBrush") as IBrush ?? Brushes.DodgerBlue;
            var fgSecondary = _owner.FindResource("FgSecondary") as IBrush ?? Brushes.LightGray;
            var fgMuted = _owner.FindResource("FgMuted") as IBrush ?? Brushes.Gray;

            context.FillRectangle(bgGutter, new Rect(0, 0, Bounds.Width, Bounds.Height));
            context.DrawLine(new Pen(borderBrush, 1), new Point(Bounds.Width - 0.5, 0), new Point(Bounds.Width - 0.5, Bounds.Height));

            var monoTypeface = new Typeface(CodeFontService.BundledFontFamily);
            var uiTypeface = Typeface.Default;

            foreach (var vl in tv.VisualLines)
            {
                var lineNum = vl.FirstDocumentLine.LineNumber;
                if (!_linesByNumber.TryGetValue(lineNum, out var info))
                {
                    continue;
                }

                var y = vl.VisualTop - tv.ScrollOffset.Y;
                var h = vl.Height;

                if (!info.IsUncommitted && string.Equals(info.CommitSha, _hoveredSha, StringComparison.Ordinal))
                {
                    context.FillRectangle(bgHover, new Rect(0, y, Bounds.Width - 4, h));
                }

                var heatBrush = _owner.FindResource($"BlameHeat{info.RecencyBucket}") as IBrush ?? accentBrush;
                context.FillRectangle(heatBrush, new Rect(Bounds.Width - 4, y, 3, h));

                var sameAsPrev = lineNum > 1 &&
                                 _linesByNumber.TryGetValue(lineNum - 1, out var prev) &&
                                 string.Equals(prev.CommitSha, info.CommitSha, StringComparison.Ordinal);

                if (sameAsPrev)
                {
                    continue;
                }

                if (lineNum > 1)
                {
                    context.DrawLine(new Pen(borderBrush, 0.7), new Point(0, y), new Point(Bounds.Width - 4, y));
                }

                var culture = AppLocalization.CurrentCulture;
                var shaText = info.IsUncommitted ? AppLocalization.GetString("Blame_WorkingTreeShort") : info.ShortSha;
                var shaFt = new FormattedText(
                    shaText,
                    culture,
                    FlowDirection.LeftToRight,
                    monoTypeface,
                    11.5,
                    info.IsUncommitted ? fgMuted : accentBrush)
                {
                    MaxTextWidth = 60,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                context.DrawText(shaFt, new Point(6, y + Math.Max(0, (h - shaFt.Height) / 2)));

                var ageText = info.IsUncommitted ? string.Empty : AppLocalization.FormatRelativeTime(info.AuthorTime, includeMonths: true);
                FormattedText? ageFt = null;
                var ageX = Bounds.Width - 10;
                if (Bounds.Width >= 240 && !string.IsNullOrEmpty(ageText))
                {
                    ageFt = new FormattedText(
                        ageText,
                        culture,
                        FlowDirection.LeftToRight,
                        uiTypeface,
                        11,
                        fgMuted);
                    ageX = Math.Max(160, Bounds.Width - 10 - ageFt.Width);
                }

                var rawAuthor = info.IsUncommitted ? AppLocalization.GetString("Blame_UncommittedAuthor") : info.Author;
                var authorFt = new FormattedText(
                    rawAuthor,
                    culture,
                    FlowDirection.LeftToRight,
                    uiTypeface,
                    11.5,
                    fgSecondary)
                {
                    MaxTextWidth = Math.Max(36, ageX - 70 - 6),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                context.DrawText(authorFt, new Point(70, y + Math.Max(0, (h - authorFt.Height) / 2)));

                if (ageFt is not null)
                {
                    context.DrawText(ageFt, new Point(ageX, y + Math.Max(0, (h - ageFt.Height) / 2)));
                }
            }
        }
    }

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
        if (_lastTrail.Count > 0)
        {
            SetReblameTrail(_lastTrail, _lastRevision, _lastTrailFilePath);
        }

        _blameMargin.InvalidateVisual();
    }

    public void Clear()
    {
        _currentFilePath = null;
        _linesByNumber.Clear();
        _linesByNumber.TrimExcess();
        _blameMargin.SetLines([]);
        _lastTrail = [];
        _lastRevision = null;
        _lastTrailFilePath = null;
        ReblameBar.IsVisible = false;
        ReblameBreadcrumbText.Text = string.Empty;
        EmptyOverlay.IsVisible = true;
        if (!string.IsNullOrEmpty(Editor.Text))
        {
            Editor.Text = string.Empty;
        }

        Editor.Document.UndoStack.ClearAll();
    }

    public void DisposeResources()
    {
        Clear();
        _textMateInstallation?.Dispose();
        _textMateInstallation = null;
    }
}
