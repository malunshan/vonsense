using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using VonSense.App.Services;
using VonSense.Core.Helpers;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public sealed record FormattedCodePayload(
    string Text,
    IReadOnlyList<SyntaxTokenSpan>? SyntaxSpans,
    IReadOnlyList<InlineWordSpan> WordSpans,
    IBrush? WordHighlightBrush,
    IBrush? EffectiveBackgroundBrush = null,
    IBrush? FallbackPrimaryForeground = null);

public sealed class SymbolClickedEventArgs(
    RoutedEvent routedEvent,
    string symbolName,
    int? lineNumber,
    int column,
    DiffSide side) : RoutedEventArgs(routedEvent)
{
    public string SymbolName { get; } = symbolName;
    public int? LineNumber { get; } = lineNumber;
    public int Column { get; } = column;
    public DiffSide Side { get; } = side;
}

/// <summary>
/// 支持语法高亮前景、WCAG 对比度保护、词级差异背景以及 Ctrl+Click 符号跳转的只读代码行控件。
/// </summary>
public sealed class SyntaxCodeBlock : SelectableTextBlock
{
    private Cursor? _ibeamCursor;
    private Cursor? _handCursor;

    public SyntaxCodeBlock()
    {
        // 移除 SelectableTextBlock 默认仅含复制的 Flyout，让右键统一由 DiffViewerControl 上下文菜单处理
        ContextFlyout = null;
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public static readonly StyledProperty<FormattedCodePayload?> PayloadProperty =
        AvaloniaProperty.Register<SyntaxCodeBlock, FormattedCodePayload?>(nameof(Payload));

    public static readonly StyledProperty<int?> LineNumberProperty =
        AvaloniaProperty.Register<SyntaxCodeBlock, int?>(nameof(LineNumber));

    public static readonly StyledProperty<DiffSide> SideProperty =
        AvaloniaProperty.Register<SyntaxCodeBlock, DiffSide>(nameof(Side), DiffSide.Right);

    public static readonly StyledProperty<IBrush?> SelectionOverlayBrushProperty =
        AvaloniaProperty.Register<SyntaxCodeBlock, IBrush?>(nameof(SelectionOverlayBrush));

    public static readonly RoutedEvent<SymbolClickedEventArgs> SymbolClickedEvent =
        RoutedEvent.Register<SyntaxCodeBlock, SymbolClickedEventArgs>(
            nameof(SymbolClicked),
            RoutingStrategies.Bubble);

    public event EventHandler<SymbolClickedEventArgs>? SymbolClicked
    {
        add => AddHandler(SymbolClickedEvent, value);
        remove => RemoveHandler(SymbolClickedEvent, value);
    }

    public FormattedCodePayload? Payload
    {
        get => GetValue(PayloadProperty);
        set => SetValue(PayloadProperty, value);
    }

    public int? LineNumber
    {
        get => GetValue(LineNumberProperty);
        set => SetValue(LineNumberProperty, value);
    }

    public DiffSide Side
    {
        get => GetValue(SideProperty);
        set => SetValue(SideProperty, value);
    }

    public IBrush? SelectionOverlayBrush
    {
        get => GetValue(SelectionOverlayBrushProperty);
        set => SetValue(SelectionOverlayBrushProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ContextFlyout = null;
        Cursor = EnsureIbeamCursor();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PayloadProperty)
        {
            SelectionStart = 0;
            SelectionEnd = 0;
            RebuildInlines(change.GetNewValue<FormattedCodePayload?>());
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        Cursor = IsPrimaryModifierHeld(e.KeyModifiers) && TryHitIdentifier(e.GetPosition(this), out _)
            ? EnsureHandCursor()
            : EnsureIbeamCursor();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (IsPrimaryModifierHeld(e.KeyModifiers) &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            TryHitIdentifier(e.GetPosition(this), out var hit))
        {
            RaiseEvent(new SymbolClickedEventArgs(
                SymbolClickedEvent,
                hit.Name,
                LineNumber,
                hit.Start + 1,
                Side));
            e.Handled = true;
            return;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        // 单行及跨多行选区均由 DiffViewerControl 统一控制，避免被内置单行状态机打断
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        var start = SelectionStart;
        var end = SelectionEnd;
        base.OnLostFocus(e);
        if (start != end)
        {
            SelectionStart = start;
            SelectionEnd = end;
        }
    }

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        base.RenderTextLayout(context, origin);

        if (SelectionStart != SelectionEnd &&
            SelectionOverlayBrush is { } overlay &&
            Payload is { WordSpans.Count: > 0, Text.Length: > 0 })
        {
            var start = Math.Clamp(Math.Min(SelectionStart, SelectionEnd), 0, Payload.Text.Length);
            var end = Math.Clamp(Math.Max(SelectionStart, SelectionEnd), 0, Payload.Text.Length);
            var length = end - start;
            if (length > 0)
            {
                var rects = TextLayout.HitTestTextRange(start, length);
                using (context.PushTransform(Matrix.CreateTranslation(origin)))
                {
                    foreach (var rect in rects)
                    {
                        context.FillRectangle(overlay, rect);
                    }
                }
            }
        }
    }

    public int HitTestCharOffset(Point localPoint)
    {
        var text = Payload?.Text;
        if (string.IsNullOrEmpty(text) || localPoint.X <= 0)
        {
            return 0;
        }

        var adjusted = new Point(
            Math.Max(0, localPoint.X - Padding.Left),
            Math.Max(0, localPoint.Y - Padding.Top));
        var hit = TextLayout.HitTestPoint(adjusted);
        var offset = hit.CharacterHit.FirstCharacterIndex + hit.CharacterHit.TrailingLength;
        return Math.Clamp(offset, 0, text.Length);
    }

    public void SetVisualSelection(int start, int end)
    {
        var len = Payload?.Text.Length ?? 0;
        var clampedStart = Math.Clamp(start, 0, len);
        var clampedEnd = Math.Clamp(end, 0, len);
        if (SelectionStart != clampedStart || SelectionEnd != clampedEnd)
        {
            SelectionStart = clampedStart;
            SelectionEnd = clampedEnd;
            InvalidateVisual();
        }
    }

    private Cursor EnsureIbeamCursor() => _ibeamCursor ??= new Cursor(StandardCursorType.Ibeam);
    private Cursor EnsureHandCursor() => _handCursor ??= new Cursor(StandardCursorType.Hand);

    private bool TryHitIdentifier(Point point, out IdentifierSpan span)
    {
        span = default;
        var text = Payload?.Text;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var hit = TextLayout.HitTestPoint(point);
        var extracted = IdentifierExtractor.ExtractIdentifierAt(text, hit.TextPosition);
        if (extracted is not { } valid)
        {
            return false;
        }

        span = valid;
        return true;
    }

    private static bool IsPrimaryModifierHeld(KeyModifiers modifiers)
    {
        return OperatingSystem.IsMacOS()
            ? modifiers.HasFlag(KeyModifiers.Meta)
            : modifiers.HasFlag(KeyModifiers.Control);
    }

    private void RebuildInlines(FormattedCodePayload? payload)
    {
        Inlines?.Clear();
        if (payload is null || string.IsNullOrEmpty(payload.Text))
        {
            return;
        }

        var text = payload.Text;
        var syntax = payload.SyntaxSpans;
        var words = payload.WordSpans;

        if ((syntax is null || syntax.Count == 0) && words.Count == 0)
        {
            Inlines?.Add(new Run(text));
            return;
        }

        var boundaries = new SortedSet<int> { 0, text.Length };
        if (syntax is not null)
        {
            foreach (var s in syntax)
            {
                var start = Math.Clamp(s.Start, 0, text.Length);
                var end = Math.Clamp(s.Start + s.Length, 0, text.Length);
                boundaries.Add(start);
                boundaries.Add(end);
            }
        }

        foreach (var w in words)
        {
            var start = Math.Clamp(w.Start, 0, text.Length);
            var end = Math.Clamp(w.Start + w.Length, 0, text.Length);
            boundaries.Add(start);
            boundaries.Add(end);
        }

        var pts = boundaries.ToArray();
        for (var i = 0; i < pts.Length - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (b <= a)
            {
                continue;
            }

            var run = new Run(text[a..b]);

            var inWordSpan = false;
            if (payload.WordHighlightBrush is not null)
            {
                foreach (var w in words)
                {
                    if (a >= w.Start && b <= w.Start + w.Length)
                    {
                        run.Background = payload.WordHighlightBrush;
                        inWordSpan = true;
                        break;
                    }
                }
            }

            var activeBg = inWordSpan ? payload.WordHighlightBrush : payload.EffectiveBackgroundBrush;

            if (syntax is not null)
            {
                foreach (var s in syntax)
                {
                    if (a >= s.Start && b <= s.Start + s.Length)
                    {
                        if (s.Foreground is not null)
                        {
                            run.Foreground = EnsureReadableForeground(
                                s.Foreground,
                                activeBg,
                                payload.FallbackPrimaryForeground);
                        }

                        if (s.IsBold)
                        {
                            run.FontWeight = FontWeight.Bold;
                        }

                        if (s.IsItalic)
                        {
                            run.FontStyle = FontStyle.Italic;
                        }

                        break;
                    }
                }
            }

            Inlines?.Add(run);
        }
    }

    private static IBrush EnsureReadableForeground(
        IBrush candidate,
        IBrush? background,
        IBrush? fallbackPrimary)
    {
        if (fallbackPrimary is null ||
            candidate is not ISolidColorBrush fgSolid ||
            background is not ISolidColorBrush bgSolid ||
            bgSolid.Color.A == 0)
        {
            return candidate;
        }

        var fg = fgSolid.Color;
        var bg = bgSolid.Color;
        return ColorContrastHelper.IsReadable(fg.R, fg.G, fg.B, bg.R, bg.G, bg.B, minRatio: 4.0)
            ? candidate
            : fallbackPrimary;
    }
}

public abstract record DiffDisplayRow
{
    public virtual int? AnchorLine => null;
    public virtual DiffSide AnchorSide => DiffSide.Right;
}

public sealed record DiffHunkHeaderRow(
    DiffHunk Hunk,
    string HeaderText,
    bool CanStageHunk,
    bool CanUnstageHunk,
    bool CanDiscardHunk) : DiffDisplayRow
{
    public override int? AnchorLine => Hunk.NewStart > 0 ? Hunk.NewStart : Hunk.OldStart;
}

public sealed record DiffExpandGapRow(
    int GapIndex,
    int HiddenCount,
    bool CanStepExpand,
    string ExpandAllText) : DiffDisplayRow;

public sealed record DiffUnifiedLineRow(
    string OldNumberText,
    string NewNumberText,
    string Marker,
    IBrush RowBackground,
    IBrush GutterBackground,
    IBrush MarkerForeground,
    FormattedCodePayload CodePayload,
    int? TargetLine,
    DiffSide TargetSide) : DiffDisplayRow
{
    public override int? AnchorLine => TargetLine;
    public override DiffSide AnchorSide => TargetSide;
}

public sealed record DiffSplitCell(
    string NumberText,
    string Marker,
    IBrush Background,
    IBrush GutterBackground,
    IBrush MarkerForeground,
    FormattedCodePayload? CodePayload,
    int? LineNumber,
    DiffSide Side);

public sealed record DiffSplitLineRow(
    DiffSplitCell Left,
    DiffSplitCell Right) : DiffDisplayRow
{
    public override int? AnchorLine => Right.LineNumber ?? Left.LineNumber;
    public override DiffSide AnchorSide => Right.LineNumber.HasValue ? DiffSide.Right : DiffSide.Left;
}

public sealed record DiffInlineCommentRow(
    ReviewComment Comment,
    string SeverityLabel,
    IBrush SeverityBrush,
    string LineRangeText) : DiffDisplayRow
{
    public override int? AnchorLine => Comment.EndLine;
    public override DiffSide AnchorSide => Comment.Side;
}
