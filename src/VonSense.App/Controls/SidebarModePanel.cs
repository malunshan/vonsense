using Avalonia;
using Avalonia.Controls;

namespace VonSense.App.Controls;

/// <summary>先为四个模式按钮留足文字宽度，再平分剩余空间。单行放不下时改为两列。</summary>
public sealed class SidebarModePanel : Panel
{
    private double _singleRowWidth;
    private bool _twoColumns;

    protected override Size MeasureOverride(Size availableSize)
    {
        _singleRowWidth = 0;
        double maxWidth = 0;
        double maxHeight = 0;
        foreach (var button in Children)
        {
            button.Measure(Size.Infinity);
            _singleRowWidth += button.DesiredSize.Width;
            maxWidth = Math.Max(maxWidth, button.DesiredSize.Width);
            maxHeight = Math.Max(maxHeight, button.DesiredSize.Height);
        }

        _twoColumns = _singleRowWidth > availableSize.Width;
        return _twoColumns
            ? new Size(maxWidth * 2, maxHeight * 2)
            : new Size(_singleRowWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_twoColumns)
        {
            var width = finalSize.Width / 2;
            var height = finalSize.Height / 2;
            for (var i = 0; i < Children.Count; i++)
            {
                Children[i].Arrange(new Rect(i % 2 * width, i / 2 * height, width, height));
            }
        }
        else if (Children.Count > 0)
        {
            var extra = (finalSize.Width - _singleRowWidth) / Children.Count;
            double x = 0;
            foreach (var button in Children)
            {
                var width = button.DesiredSize.Width + extra;
                button.Arrange(new Rect(x, 0, width, finalSize.Height));
                x += width;
            }
        }

        return finalSize;
    }
}
