using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Threading;
using AvaloniaEdit;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

internal static class AvaloniaEditViewportHelper
{
    public static ReadingViewportAnchor? Capture(TextEditor editor)
    {
        var view = editor.TextArea.TextView;
        if (!view.VisualLinesValid || editor.Document.TextLength == 0) return null;
        var offset = view.ScrollOffset;
        var first = view.VisualLines.FirstOrDefault(line => line.VisualTop + line.Height > offset.Y);
        return first is null ? null :
            new ReadingViewportAnchor(first.FirstDocumentLine.LineNumber, offset.Y - first.VisualTop,
                offset.X, editor.TextArea.Caret.Line, editor.TextArea.Caret.Column);
    }

    public static async Task RestoreAsync(TextEditor editor, ReadingViewportAnchor anchor, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || !editor.IsEffectivelyVisible || editor.Document.TextLength == 0) return;
            editor.UpdateLayout();
            var document = editor.Document;
            var caret = editor.TextArea.Caret;
            caret.Line = Math.Clamp(anchor.CaretLine, 1, document.LineCount);
            caret.Column = Math.Clamp(anchor.CaretColumn, 1, document.GetLineByNumber(caret.Line).Length + 1);
        }, DispatcherPriority.Loaded, ct);

        // AvaloniaEdit 在光标变化后的布局阶段会请求将光标滚入视口，等该请求完成再还原纯滚动。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || !editor.IsEffectivelyVisible || editor.Document.TextLength == 0) return;
            var line = Math.Clamp(anchor.FirstLine, 1, editor.Document.LineCount);
            var top = editor.TextArea.TextView.GetVisualTopByDocumentLine(line);
            var offset = new Vector(anchor.HorizontalOffset, Math.Max(0, top + anchor.VerticalOffset));
            editor.ScrollToVerticalOffset(offset.Y);
            editor.ScrollToHorizontalOffset(offset.X);
            // AvaloniaEdit 12 的偏移 API 在部分模板下不更新内部滚动器。
            if (editor.FindDescendantOfType<ScrollViewer>() is { } scroll && scroll.Offset != offset)
                scroll.Offset = offset;
        }, DispatcherPriority.Background, ct);
    }
}
