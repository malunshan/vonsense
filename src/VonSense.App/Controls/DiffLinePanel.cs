using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VonSense.App.Services;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

/// <summary>只为已实现的代码行绘制行号、分隔线和标记。保留代码控件的换行、选区和命中测试。</summary>
public sealed class DiffLinePanel : Control
{
    private const double SplitGutter = 42, SplitMarker = 16, UnifiedNumber = 48, UnifiedMarker = 20;
    private static readonly Typeface Typeface = new(CodeFontService.BundledFontFamily);
    private FormattedText? _oldNumber, _newNumber, _leftMarker, _rightMarker;

    private readonly SyntaxCodeBlock _first;
    private SyntaxCodeBlock? _second;

    public DiffLinePanel() => _first = AddCode();

    private SyntaxCodeBlock AddCode()
    {
        var code = new SyntaxCodeBlock { Classes = { "diff-code" }, Margin = new Thickness(4, 1, 6, 1) };
        LogicalChildren.Add(code);
        VisualChildren.Add(code);
        return code;
    }

    // 两个文本控件都在模板挂载前创建，确保字体绑定能解析到同一个 DiffViewerControl。
    public bool Split
    {
        get => _second is not null;
        set
        {
            if (value == Split) return;
            if (value) _second = AddCode();
            else if (_second is not null)
            {
                VisualChildren.Remove(_second);
                LogicalChildren.Remove(_second);
                _second = null;
            }
            InvalidateMeasure();
        }
    }

    private double CodeOffset => Split ? SplitGutter + SplitMarker : 2 * UnifiedNumber + UnifiedMarker;
    private double CellWidth(double width) => Split ? Math.Max(0, (width - 1) / 2) : width;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = Math.Max(0, CellWidth(availableSize.Width) - CodeOffset);
        var constraint = new Size(width, availableSize.Height);
        _first.Measure(constraint);
        _second?.Measure(constraint);
        var desiredWidth = Math.Max(_first.DesiredSize.Width, _second?.DesiredSize.Width ?? 0) + CodeOffset;
        var height = Math.Max(_first.DesiredSize.Height, _second?.DesiredSize.Height ?? 0);
        return new Size(Split ? desiredWidth * 2 + 1 : desiredWidth, Math.Max(20, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cell = CellWidth(finalSize.Width);
        var size = new Size(Math.Max(0, cell - CodeOffset), finalSize.Height);
        _first.Arrange(new Rect(new Point(CodeOffset, 0), size));
        _second?.Arrange(new Rect(new Point(cell + 1 + CodeOffset, 0), size));
        return finalSize;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _oldNumber = _newNumber = _leftMarker = _rightMarker = null;
        if (DataContext is DiffSplitLineRow pair && _second is not null)
        {
            SetCode(_first, pair.Left.LineNumber, DiffSide.Left, pair.Left.CodePayload);
            SetCode(_second, pair.Right.LineNumber, DiffSide.Right, pair.Right.CodePayload);
        }
        else if (DataContext is DiffUnifiedLineRow line)
        {
            SetCode(_first, line.TargetLine, line.TargetSide, line.CodePayload);
        }
        else
        {
            _first.Payload = null;
            if (_second is not null) _second.Payload = null;
        }
        InvalidateMeasure();
        InvalidateVisual();

        static void SetCode(SyntaxCodeBlock code, int? number, DiffSide side, FormattedCodePayload? payload)
        {
            code.Side = side;
            code.LineNumber = number;
            code.Payload = payload;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = CellWidth(Bounds.Width);
        var height = Bounds.Height;
        var separator = this.FindResource("BorderSubtle") as IBrush ?? Brushes.Gray;
        var muted = this.FindResource("FgMuted") as IBrush ?? Brushes.Gray;
        if (DataContext is DiffSplitLineRow pair)
        {
            DrawCell(0, pair.Left, ref _oldNumber, ref _leftMarker);
            context.FillRectangle(separator, new Rect(width, 0, 1, height));
            DrawCell(width + 1, pair.Right, ref _newNumber, ref _rightMarker);
        }
        else if (DataContext is DiffUnifiedLineRow line)
        {
            DrawBackground(0, line.RowBackground, line.GutterBackground, 2 * UnifiedNumber);
            DrawNumber(line.OldLineNumber, UnifiedNumber, ref _oldNumber);
            DrawNumber(line.NewLineNumber, 2 * UnifiedNumber, ref _newNumber);
            DrawMarker(line.Marker, line.MarkerForeground, 2 * UnifiedNumber + UnifiedMarker / 2, ref _leftMarker);
        }

        void DrawCell(double x, DiffSplitCell cell, ref FormattedText? number, ref FormattedText? marker)
        {
            DrawBackground(x, cell.Background, cell.GutterBackground, SplitGutter);
            DrawNumber(cell.LineNumber, x + SplitGutter, ref number);
            DrawMarker(cell.Marker, cell.MarkerForeground, x + SplitGutter + SplitMarker / 2, ref marker);
        }

        void DrawBackground(double x, IBrush bg, IBrush gutter, double gutterWidth)
        {
            context.FillRectangle(bg, new Rect(x, 0, width, height));
            context.FillRectangle(gutter, new Rect(x, 0, gutterWidth, height));
            context.FillRectangle(separator, new Rect(x + gutterWidth - 1, 0, 1, height));
        }

        void DrawNumber(int? line, double right, ref FormattedText? text)
        {
            if (line is null) return;
            text ??= Format(line.Value.ToString(CultureInfo.InvariantCulture), 12, muted);
            context.DrawText(text, new Point(right - 4 - text.Width, 1));
        }

        void DrawMarker(string marker, IBrush brush, double center, ref FormattedText? text)
        {
            if (string.IsNullOrWhiteSpace(marker)) return;
            text ??= Format(marker, 13, brush);
            context.DrawText(text, new Point(center - text.Width / 2, 0));
        }
    }

    private static FormattedText Format(string text, double size, IBrush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface, size, brush);
}
