using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using VonSense.App.ViewModels;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

/// <summary>
/// 原生 Avalonia DrawingContext 自绘项目地图画布：
/// 仅绘制视口可见节点与聚合边（严禁整图位图缓存），支持缩放、平移、悬停高亮、点击选择、双击下钻与键盘焦点遍历。
/// </summary>
public sealed class ProjectMapCanvas : Control
{
    private const double MinZoom = 0.25;
    private const double MaxZoom = 2.5;

    // 静态缓存 24x24 矢量图标几何体（渲染时缩放到 12x12，避免每帧解析几何造成 GC 压力）
    private static readonly Geometry ModuleIconGeometry = StreamGeometry.Parse(
        "M12,2 L21,7 L21,17 L12,22 L3,17 L3,7 Z M12,4.3 L5.8,7.8 L12,11.3 L18.2,7.8 Z M5,9.6 L5,15.8 L11,19.2 L11,13 Z M19,9.6 L13,13 L13,19.2 L19,15.8 Z");
    private static readonly Geometry FolderIconGeometry = StreamGeometry.Parse(
        "M4,4 L10,4 L12,6 L20,6 C21.1,6 22,6.9 22,8 L22,18 C22,19.1 21.1,20 20,20 L4,20 C2.9,20 2,19.1 2,18 L2,6 C2,4.9 2.9,4 4,4 Z M4,8 L4,18 L20,18 L20,8 Z");
    private static readonly Geometry FileIconGeometry = StreamGeometry.Parse(
        "M6,2 L14,2 L20,8 L20,20 C20,21.1 19.1,22 18,22 L6,22 C4.9,22 4,21.1 4,20 L4,4 C4,2.9 4.9,2 6,2 Z M6,4 L6,20 L18,20 L18,9 L13,9 L13,4 Z");

    // 静态缓存默认尺寸文件夹卡片轮廓（原点 0,0），平移缩放每帧复用，零 Skia Path 分配
    private const double DefaultDirectoryBodyWidth = ProjectMapLayoutEngine.NodeWidth - 3.0;
    private const double DefaultDirectoryBodyHeight = ProjectMapLayoutEngine.DirectoryNodeHeight - 3.0;
    private static readonly Geometry DirectoryCardGeometry = CreateFolderCardGeometry(
        new Rect(0, 0, DefaultDirectoryBodyWidth, DefaultDirectoryBodyHeight),
        tabWidth: 46,
        tabHeight: 6,
        radius: 7);

    private ProjectMapLayoutResult? _layout;
    private ProjectMapLayoutResult? _cachedGeometryLayout;
    private (Geometry Curve, Geometry Arrow)[]? _cachedEdgeGeometries;
    private string? _selectedNodeId;
    private string? _selectedEdgeId;
    private string? _hoveredNodeId;
    private string? _hoveredEdgeId;
    private string? _focusedNodeId;

    private double _zoom = 1.0;
    private double _panX = 24.0;
    private double _panY = 24.0;

    private bool _isPanning;
    private bool _panMoved;
    private Point _panStartPointer;
    private double _panStartX;
    private double _panStartY;

    public event Action<ProjectMapNode>? NodeClicked;
    public event Action<ProjectMapNode>? NodeDoubleClicked;
    public event Action<DependencyEdge>? EdgeClicked;
    public event Action<double, double, double>? ViewportChanged;

    public ProjectMapCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public double Zoom => _zoom;
    public double PanX => _panX;
    public double PanY => _panY;

    public void UpdateScene(
        ProjectMapLayoutResult? layout,
        string? selectedNodeId,
        string? selectedEdgeId,
        double zoom,
        double panX,
        double panY)
    {
        if (!ReferenceEquals(_layout, layout))
        {
            _hoveredNodeId = _hoveredEdgeId = null;
            ToolTip.SetTip(this, null);
            _cachedGeometryLayout = null;
            _cachedEdgeGeometries = null;
        }

        else if (_hoveredNodeId != null && layout?.Nodes.FirstOrDefault(n => n.Node.Id == _hoveredNodeId) is { } hovered)
            ToolTip.SetTip(this, NodeTip(hovered, _hoverWorld));
        _layout = layout;
        _selectedNodeId = selectedNodeId;
        _selectedEdgeId = selectedEdgeId;
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        _panX = double.IsFinite(panX) ? panX : 24.0;
        _panY = double.IsFinite(panY) ? panY : 24.0;

        if (_focusedNodeId is not null && (layout is null || !layout.Nodes.Any(n => n.Node.Id == _focusedNodeId)))
        {
            _focusedNodeId = selectedNodeId;
        }

        InvalidateVisual();
    }

    public void FocusSelectedNode()
    {
        _focusedNodeId = _selectedNodeId ?? _layout?.Nodes.FirstOrDefault()?.Node.Id;
        Focus();
        InvalidateVisual();
    }

    public void FitToView()
    {
        if (_layout is not { Nodes.Count: > 0 } layout || Bounds.Width <= 40 || Bounds.Height <= 40)
        {
            return;
        }

        var pad = 28.0;
        var availW = Math.Max(1.0, Bounds.Width - pad * 2);
        var availH = Math.Max(1.0, Bounds.Height - pad * 2);
        var scale = Math.Clamp(Math.Min(availW / Math.Max(1.0, layout.ContentWidth), availH / Math.Max(1.0, layout.ContentHeight)), MinZoom, 1.25);

        _zoom = scale;
        _panX = (Bounds.Width - layout.ContentWidth * scale) * 0.5;
        _panY = (Bounds.Height - layout.ContentHeight * scale) * 0.5;
        ViewportChanged?.Invoke(_zoom, _panX, _panY);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (_layout is not { Nodes.Count: > 0 } layout)
        {
            return;
        }

        var fgPrimary = ResolveBrush("FgPrimary", Brushes.White);
        var fgSecondary = ResolveBrush("FgSecondary", Brushes.Gray);
        var fgMuted = ResolveBrush("FgMuted", Brushes.DarkGray);
        var bgElevated = ResolveBrush("BgElevated", Brushes.Black);
        var bgHover = ResolveBrush("BgHover", Brushes.DimGray);
        var bgSelected = ResolveBrush("BgSelected", Brushes.DimGray);
        var borderSubtle = ResolveBrush("BorderSubtle", Brushes.Gray);
        var borderStrong = ResolveBrush("BorderStrong", Brushes.LightGray);
        var accentBrush = ResolveBrush("AccentBrush", Brushes.White);
        var addedBrush = ResolveBrush("DiffAddedFg", Brushes.LimeGreen);
        var deletedBrush = ResolveBrush("DiffDeletedFg", Brushes.IndianRed);
        var warningBrush = ResolveBrush("WarningBrush", Brushes.Goldenrod);
        var bgBadge = ResolveBrush("BgBadge", Brushes.Black);

        // 视口世界坐标边界（用于裁剪，仅绘制可见节点与边）
        var invZoom = 1.0 / Math.Max(MinZoom, _zoom);
        var visibleWorld = new Rect(
            (-_panX) * invZoom - 64.0,
            (-_panY) * invZoom - 64.0,
            Bounds.Width * invZoom + 128.0,
            Bounds.Height * invZoom + 128.0);

        var highlightNodeId = _hoveredNodeId ?? _selectedNodeId;
        var typefaceRegular = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
        var typefaceSemiBold = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

        EnsureEdgeGeometries(layout);

        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_panX, _panY)))
        {
            // 1. 绘制可见聚合边（复用按当前布局实例缓存的曲线与箭头几何体，平移缩放零每帧分配）
            for (var edgeIndex = 0; edgeIndex < layout.Edges.Count; edgeIndex++)
            {
                var edge = layout.Edges[edgeIndex];
                var edgeBounds = ComputeEdgeBounds(edge);
                if (!edgeBounds.Intersects(visibleWorld))
                {
                    continue;
                }

                var isSelected = string.Equals(edge.Edge.Id, _selectedEdgeId, StringComparison.Ordinal);
                var isHovered = string.Equals(edge.Edge.Id, _hoveredEdgeId, StringComparison.Ordinal);
                var touchesActiveNode = highlightNodeId is not null &&
                    (string.Equals(edge.Edge.SourceNodeId, highlightNodeId, StringComparison.Ordinal) ||
                     string.Equals(edge.Edge.TargetNodeId, highlightNodeId, StringComparison.Ordinal));
                var onChain = SignalMap is { } map && edge.Edge.DiffKind != DependencyDiffKind.Removed &&
                    map.Chain.Contains(edge.Edge.SourceNodeId) && map.Chain.Contains(edge.Edge.TargetNodeId);
                var dimmed = !onChain && highlightNodeId is not null && !touchesActiveNode && !isSelected && !isHovered;

                var strokeBrush = edge.Edge.DiffKind switch
                {
                    DependencyDiffKind.Added => addedBrush,
                    DependencyDiffKind.Removed => deletedBrush,
                    _ => isSelected || isHovered || touchesActiveNode ? accentBrush : borderStrong
                };

                var thickness = isSelected ? 2.4 : (isHovered || touchesActiveNode ? 1.9 : 1.3);
                var dashStyle = edge.Edge.Layer == DependencyLayer.Candidate ? DashStyle.Dash : null;
                var pen = new Pen(strokeBrush, thickness, dashStyle);
                var (curveGeom, arrowGeom) = _cachedEdgeGeometries![edgeIndex];

                using (dimmed ? context.PushOpacity(0.28) : default)
                {
                    if (onChain)
                    {
                        var chainDash = edge.Edge.Layer == DependencyLayer.Candidate || !SignalMap!.ConfirmedChain.Contains(edge.Edge.SourceNodeId)
                            ? DashStyle.Dash
                            : null;
                        context.DrawGeometry(null, new Pen(ResolveBrush("SignalEntryBrush", accentBrush), thickness + 3, chainDash), curveGeom);
                    }
                    context.DrawGeometry(null, pen, curveGeom);
                    context.DrawGeometry(strokeBrush, null, arrowGeom);

                    if (edge.Edge.EvidenceCount > 1 || edge.Edge.DiffKind != DependencyDiffKind.Unchanged)
                    {
                        var mid = EvaluateCubicBezier(edge, 0.5);
                        var label = edge.Edge.DiffKind switch
                        {
                            DependencyDiffKind.Added => $"+{edge.Edge.EvidenceCount}",
                            DependencyDiffKind.Removed => $"-{edge.Edge.EvidenceCount}",
                            _ => edge.Edge.EvidenceCount.ToString(CultureInfo.InvariantCulture)
                        };
                        var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                            typefaceRegular, 10.5, strokeBrush);
                        var pillRect = new Rect(mid.X - ft.Width * 0.5 - 5, mid.Y - ft.Height * 0.5 - 2,
                            ft.Width + 10, ft.Height + 4);
                        context.DrawRectangle(bgElevated, new Pen(borderSubtle, 1), pillRect, 4, 4);
                        context.DrawText(ft, new Point(mid.X - ft.Width * 0.5, mid.Y - ft.Height * 0.5));
                    }
                }
            }

            // 2. 绘制可见节点卡片（按 Module / Directory / File 差异化造型、图标与副标题）
            foreach (var item in layout.Nodes)
            {
                var rect = new Rect(item.X, item.Y, item.Width, item.Height);
                if (!rect.Intersects(visibleWorld))
                {
                    continue;
                }

                var kind = item.Node.Kind;
                var isSelected = string.Equals(item.Node.Id, _selectedNodeId, StringComparison.Ordinal);
                var isHovered = string.Equals(item.Node.Id, _hoveredNodeId, StringComparison.Ordinal);
                var isFocused = IsFocused && string.Equals(item.Node.Id, _focusedNodeId, StringComparison.Ordinal);

                var fill = isSelected ? bgSelected : isHovered ? bgHover : bgElevated;
                var border = isSelected || isFocused
                    ? accentBrush
                    : item.Node.HasChanges
                        ? warningBrush
                        : item.Node.IsDirectUpstreamCandidate
                            ? borderStrong
                            : borderSubtle;
                var borderWidth = isSelected || isFocused ? 2.0 : (item.Node.HasChanges ? 1.5 : 1.0);
                var borderPen = new Pen(border, borderWidth);

                Rect contentBounds;
                if (kind == ProjectMapNodeKind.Directory)
                {
                    // 文件夹造型严格收敛在 [X, X+W] x [Y, Y+H] 内：右下叠层边线 + 左上 46x6 折耳主体
                    var stackRect = new Rect(rect.X + 3, rect.Y + 9, rect.Width - 3, rect.Height - 9);
                    context.DrawRectangle(bgBadge, new Pen(borderSubtle, 1.0), stackRect, 7, 7);

                    var bodyRect = new Rect(rect.X, rect.Y, rect.Width - 3, rect.Height - 3);
                    if (Math.Abs(bodyRect.Width - DefaultDirectoryBodyWidth) < 0.01 &&
                        Math.Abs(bodyRect.Height - DefaultDirectoryBodyHeight) < 0.01)
                    {
                        using (context.PushTransform(Matrix.CreateTranslation(bodyRect.X, bodyRect.Y)))
                        {
                            context.DrawGeometry(fill, borderPen, DirectoryCardGeometry);
                        }
                    }
                    else
                    {
                        var folderGeom = CreateFolderCardGeometry(bodyRect, tabWidth: 46, tabHeight: 6, radius: 7);
                        context.DrawGeometry(fill, borderPen, folderGeom);
                    }
                    contentBounds = new Rect(bodyRect.X, bodyRect.Y + 6, bodyRect.Width, bodyRect.Height - 6);
                }
                else if (kind == ProjectMapNodeKind.Module)
                {
                    // 项目/包边界卡片：圆角 8 + 顶部 2.5px 强调色条
                    context.DrawRectangle(fill, borderPen, rect, 8, 8);
                    var topBarBrush = isSelected || isFocused
                        ? accentBrush
                        : item.Node.HasChanges
                            ? warningBrush
                            : borderStrong;
                    context.DrawRectangle(topBarBrush, null, new Rect(rect.X + 10, rect.Y + 1, rect.Width - 20, 2.5), 1.25, 1.25);
                    contentBounds = new Rect(rect.X, rect.Y + 3, rect.Width, rect.Height - 3);
                }
                else
                {
                    // 单文件卡片：紧凑单层圆角 6，无折耳无叠层
                    context.DrawRectangle(fill, borderPen, rect, 6, 6);
                    contentBounds = rect;
                }

                // 左侧状态色条（变更 / 上游复核候选 / 环依赖）
                if (item.Node.HasChanges || item.Node.IsDirectUpstreamCandidate || item.IsInCycle)
                {
                    var stripeBrush = item.Node.HasChanges
                        ? warningBrush
                        : item.IsInCycle ? deletedBrush : fgSecondary;
                    context.DrawRectangle(stripeBrush, null,
                        new Rect(contentBounds.X + 1.5, contentBounds.Y + 7, 3.0, Math.Max(12, contentBounds.Height - 14)), 1.5, 1.5);
                }

                // 节点类型 12x12 矢量图标
                var isContainer = kind != ProjectMapNodeKind.File;
                var titleTop = kind == ProjectMapNodeKind.File ? contentBounds.Y + 7 : contentBounds.Y + 8;
                var iconX = contentBounds.X + 10;
                var iconY = titleTop + 2;
                var iconGeom = kind switch
                {
                    ProjectMapNodeKind.Module => ModuleIconGeometry,
                    ProjectMapNodeKind.Directory => FolderIconGeometry,
                    _ => FileIconGeometry
                };
                var iconBrush = isSelected || isFocused
                    ? accentBrush
                    : kind == ProjectMapNodeKind.File ? fgMuted : fgSecondary;
                using (context.PushTransform(Matrix.CreateScale(0.5, 0.5) * Matrix.CreateTranslation(iconX, iconY)))
                {
                    context.DrawGeometry(iconBrush, null, iconGeom);
                }

                // 容器节点（Module / Directory）标题右侧弱化 › 下钻提示；文件节点无 ›
                var badges = SignalMap?.Present(new(kind,item.Node.Path)).Badges ?? [];
                var rightReserve = (isContainer ? 20.0 : 10.0) + (badges.Length == 0 ? 0 : badges.Length * 16 + 4);
                if (SignalMap?.Chain.Contains(item.Node.Id) == true)
                    context.DrawRectangle(null,new Pen(ResolveBrush("SignalEntryBrush",accentBrush),2,
                        SignalMap.ConfirmedChain.Contains(item.Node.Id) ? null : DashStyle.Dash),rect.Inflate(3),8,8);
                for (int i = 0; i < badges.Length; i++)
                {
                    var badge = badges[i];
                    var x = rect.X + SignalBadgeLayout.Left(kind,badges.Length) + i*16 + 2;
                    using (context.PushTransform(Matrix.CreateScale(.5,.5)*Matrix.CreateTranslation(x,titleTop+2)))
                        context.DrawGeometry(ResolveBrush(badge.BrushKey,fgPrimary),null,badge.Shape);
                }
                if (isContainer)
                {
                    var chevronFt = new FormattedText(
                        "›",
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        14,
                        isHovered || isSelected ? fgSecondary : fgMuted);
                    context.DrawText(chevronFt, new Point(contentBounds.Right - 14, titleTop - 2));
                }

                // 节点标题
                var titleLeft = iconX + 16;
                var titleText = new FormattedText(
                    item.Node.DisplayName,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typefaceSemiBold,
                    12.5,
                    fgPrimary)
                {
                    MaxTextWidth = Math.Max(20, contentBounds.Right - rightReserve - titleLeft),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                context.DrawText(titleText, new Point(titleLeft, titleTop));

                // 副标题：容器显示「语言 · N 个文件」，单文件去掉冗余「1 个文件」仅显示语言/变更态
                var sub = ProjectMapViewModel.FormatNodeSubtitle(item.Node);

                // 右下角变更/复核候选徽标（单文件副标题已含变更状态时仍可按需展示简短徽标或留出宽度）
                var badgeLabel = item.Node.HasChanges
                    ? (kind == ProjectMapNodeKind.File
                        ? string.Empty
                        : AppLocalization.Format("Map_NodeChangedShort", item.Node.ChangedFileCount))
                    : item.Node.IsDirectUpstreamCandidate
                        ? AppLocalization.GetString("Map_UpstreamCandidateShort")
                        : item.IsInCycle
                            ? AppLocalization.GetString("Map_CycleShort")
                            : string.Empty;

                var badgeWidth = 0.0;
                if (!string.IsNullOrEmpty(badgeLabel))
                {
                    var badgeFg = item.Node.HasChanges ? warningBrush : item.IsInCycle ? deletedBrush : fgSecondary;
                    var badgeFt = new FormattedText(badgeLabel, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        typefaceRegular, 10, badgeFg);
                    var bw = badgeFt.Width + 10;
                    var bh = badgeFt.Height + 2;
                    var bx = contentBounds.Right - bw - 7;
                    var by = contentBounds.Bottom - bh - 5;
                    context.DrawRectangle(bgBadge, new Pen(borderSubtle, 0.8), new Rect(bx, by, bw, bh), 4, 4);
                    context.DrawText(badgeFt, new Point(bx + 5, by + 1));
                    badgeWidth = bw + 10;
                }

                if (!string.IsNullOrEmpty(sub))
                {
                    var subTop = kind == ProjectMapNodeKind.File ? contentBounds.Y + 26 : contentBounds.Y + 28;
                    var subBrush = kind == ProjectMapNodeKind.File && item.Node.HasChanges ? warningBrush : fgMuted;
                    var subText = new FormattedText(
                        sub,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        10.5,
                        subBrush)
                    {
                        MaxTextWidth = Math.Max(20, contentBounds.Right - 10 - badgeWidth - titleLeft),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    context.DrawText(subText, new Point(titleLeft, subTop));
                }
            }
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_layout is null) return;

        var pos = e.GetPosition(this);
        var worldBefore = ScreenToWorld(pos);
        var factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        var nextZoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(nextZoom - _zoom) < 0.0001) return;

        _zoom = nextZoom;
        _panX = pos.X - worldBefore.X * _zoom;
        _panY = pos.Y - worldBefore.Y * _zoom;
        ViewportChanged?.Invoke(_zoom, _panX, _panY);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed && HitTestNode(ScreenToWorld(e.GetPosition(this))) is { } right && SignalMap != null)
        {
            ProjectSignalMenu.Open(this,SignalMap.Present(new(right.Node.Kind,right.Node.Path)));
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var world = ScreenToWorld(pos);

        if (HitTestNode(world) is { } hitNode)
        {
            if (BadgeAt(hitNode,world) is { } badge)
            {
                badge.Open.Execute(null);
                e.Handled = true;
                return;
            }
            _selectedNodeId = hitNode.Node.Id;
            _selectedEdgeId = null;
            _focusedNodeId = hitNode.Node.Id;
            InvalidateVisual();

            if (e.ClickCount == 2)
            {
                NodeDoubleClicked?.Invoke(hitNode.Node);
            }
            else
            {
                NodeClicked?.Invoke(hitNode.Node);
            }

            e.Handled = true;
            return;
        }

        if (HitTestEdge(world) is { } hitEdge)
        {
            _selectedEdgeId = hitEdge.Edge.Id;
            _selectedNodeId = null;
            InvalidateVisual();
            EdgeClicked?.Invoke(hitEdge.Edge);
            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panMoved = false;
        _panStartPointer = pos;
        _panStartX = _panX;
        _panStartY = _panY;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_isPanning)
        {
            var dx = pos.X - _panStartPointer.X;
            var dy = pos.Y - _panStartPointer.Y;
            if (!_panMoved && (dx * dx + dy * dy > 16.0))
            {
                _panMoved = true;
                ToolTip.SetTip(this, null);
            }

            _panX = _panStartX + dx;
            _panY = _panStartY + dy;
            ViewportChanged?.Invoke(_zoom, _panX, _panY);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var world = ScreenToWorld(pos);
        var hit = HitTestNode(world);
        _hoverWorld = world;
        var tip = hit == null ? null : NodeTip(hit, world);
        if (!Equals(ToolTip.GetTip(this),tip)) ToolTip.SetTip(this,tip);
        var nextNode = hit?.Node.Id;
        var nextEdge = nextNode is null ? HitTestEdge(world)?.Edge.Id : null;

        if (!string.Equals(nextNode, _hoveredNodeId, StringComparison.Ordinal) ||
            !string.Equals(nextEdge, _hoveredEdgeId, StringComparison.Ordinal))
        {
            _hoveredNodeId = nextNode;
            _hoveredEdgeId = nextEdge;
            Cursor = nextNode is not null || nextEdge is not null
                ? new Cursor(StandardCursorType.Hand)
                : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isPanning)
        {
            var moved = _panMoved;
            _isPanning = false;
            _panMoved = false;
            e.Pointer.Capture(null);
            if (!moved)
            {
                _selectedNodeId = null;
                _selectedEdgeId = null;
                SignalMap?.SelectNode(null);
                InvalidateVisual();
            }
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isPanning = false;
        _panMoved = false;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetTip(this,null);
        if (_hoveredNodeId is not null || _hoveredEdgeId is not null)
        {
            _hoveredNodeId = null;
            _hoveredEdgeId = null;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) { SignalMap?.SelectNode(null); e.Handled = true; return; }
        if (e.Key == Key.F10 && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && SignalMap is { } vm &&
            _layout?.Nodes.FirstOrDefault(n => n.Node.Id == _focusedNodeId) is { } focus)
        {
            ProjectSignalMenu.Open(this,vm.Present(new(focus.Node.Kind,focus.Node.Path)));
            e.Handled = true;
            return;
        }
        if (_layout is not { Nodes.Count: > 0 } layout)
        {
            return;
        }

        var nodes = layout.Nodes;
        var currentIndex = -1;
        var targetId = _focusedNodeId ?? _selectedNodeId;
        if (targetId is not null)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                if (string.Equals(nodes[i].Node.Id, targetId, StringComparison.Ordinal))
                {
                    currentIndex = i;
                    break;
                }
            }
        }

        switch (e.Key)
        {
            case Key.Right:
            case Key.Down:
            {
                var nextIdx = (currentIndex + 1) % nodes.Count;
                SelectKeyboardNode(nodes[nextIdx]);
                e.Handled = true;
                break;
            }
            case Key.Left:
            case Key.Up:
            {
                var nextIdx = currentIndex <= 0 ? nodes.Count - 1 : currentIndex - 1;
                SelectKeyboardNode(nodes[nextIdx]);
                e.Handled = true;
                break;
            }
            case Key.Enter:
            case Key.Space:
            {
                if (currentIndex >= 0)
                {
                    NodeDoubleClicked?.Invoke(nodes[currentIndex].Node);
                    e.Handled = true;
                }
                break;
            }
        }
    }

    private void SelectKeyboardNode(ProjectMapLayoutNode node)
    {
        _focusedNodeId = node.Node.Id;
        _selectedNodeId = node.Node.Id;
        _selectedEdgeId = null;
        InvalidateVisual();
        NodeClicked?.Invoke(node.Node);
    }

    private Point ScreenToWorld(Point screen) =>
        new((screen.X - _panX) / _zoom, (screen.Y - _panY) / _zoom);

    private ProjectMapLayoutNode? HitTestNode(Point world)
    {
        if (_layout is null) return null;
        for (var i = _layout.Nodes.Count - 1; i >= 0; i--)
        {
            var n = _layout.Nodes[i];
            if (world.X >= n.X && world.X <= n.X + n.Width &&
                world.Y >= n.Y && world.Y <= n.Y + n.Height)
            {
                return n;
            }
        }

        return null;
    }

    private ProjectMapLayoutEdge? HitTestEdge(Point world)
    {
        if (_layout is null) return null;
        var threshold = 9.0 / Math.Max(MinZoom, _zoom);
        var thresholdSq = threshold * threshold;
        ProjectMapLayoutEdge? best = null;
        var bestDistSq = thresholdSq;

        foreach (var edge in _layout.Edges)
        {
            if (!ComputeEdgeBounds(edge).Inflate(threshold).Contains(world))
            {
                continue;
            }

            const int samples = 16;
            var prev = EvaluateCubicBezier(edge, 0);
            for (var s = 1; s <= samples; s++)
            {
                var curr = EvaluateCubicBezier(edge, s / (double)samples);
                var dSq = DistanceToSegmentSquared(world, prev, curr);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = edge;
                }

                prev = curr;
            }
        }

        return best;
    }

    private static Rect ComputeEdgeBounds(ProjectMapLayoutEdge edge)
    {
        var minX = Math.Min(Math.Min(edge.StartX, edge.EndX), Math.Min(edge.Control1X, edge.Control2X));
        var maxX = Math.Max(Math.Max(edge.StartX, edge.EndX), Math.Max(edge.Control1X, edge.Control2X));
        var minY = Math.Min(Math.Min(edge.StartY, edge.EndY), Math.Min(edge.Control1Y, edge.Control2Y));
        var maxY = Math.Max(Math.Max(edge.StartY, edge.EndY), Math.Max(edge.Control1Y, edge.Control2Y));
        return new Rect(minX - 12, minY - 12, Math.Max(24, maxX - minX + 24), Math.Max(24, maxY - minY + 24));
    }

    private static StreamGeometry CreateEdgeGeometry(ProjectMapLayoutEdge edge)
    {
        var geom = new StreamGeometry();
        using var ctx = geom.Open();
        ctx.BeginFigure(new Point(edge.StartX, edge.StartY), isFilled: false);
        ctx.CubicBezierTo(
            new Point(edge.Control1X, edge.Control1Y),
            new Point(edge.Control2X, edge.Control2Y),
            new Point(edge.EndX, edge.EndY));
        ctx.EndFigure(isClosed: false);
        return geom;
    }

    private void EnsureEdgeGeometries(ProjectMapLayoutResult layout)
    {
        if (ReferenceEquals(_cachedGeometryLayout, layout) && _cachedEdgeGeometries is not null)
        {
            return;
        }

        var cache = new (Geometry Curve, Geometry Arrow)[layout.Edges.Count];
        for (var i = 0; i < layout.Edges.Count; i++)
        {
            var edge = layout.Edges[i];
            cache[i] = (CreateEdgeGeometry(edge), CreateArrowHeadGeometry(edge));
        }

        _cachedEdgeGeometries = cache;
        _cachedGeometryLayout = layout;
    }

    private static StreamGeometry CreateArrowHeadGeometry(ProjectMapLayoutEdge edge)
    {
        var tip = new Point(edge.EndX, edge.EndY);
        var tangentX = edge.EndX - edge.Control2X;
        var tangentY = edge.EndY - edge.Control2Y;
        var len = Math.Sqrt(tangentX * tangentX + tangentY * tangentY);
        if (len < 0.001)
        {
            tangentX = edge.EndX - edge.StartX;
            tangentY = edge.EndY - edge.StartY;
            len = Math.Max(0.001, Math.Sqrt(tangentX * tangentX + tangentY * tangentY));
        }

        var ux = tangentX / len;
        var uy = tangentY / len;
        var size = 8.0;
        var wing = 4.2;

        var left = new Point(tip.X - ux * size - uy * wing, tip.Y - uy * size + ux * wing);
        var right = new Point(tip.X - ux * size + uy * wing, tip.Y - uy * size - ux * wing);

        var arrow = new StreamGeometry();
        using (var ctx = arrow.Open())
        {
            ctx.BeginFigure(tip, isFilled: true);
            ctx.LineTo(left);
            ctx.LineTo(right);
            ctx.EndFigure(isClosed: true);
        }

        return arrow;
    }

    private static Point EvaluateCubicBezier(ProjectMapLayoutEdge e, double t)
    {
        var u = 1.0 - t;
        var tt = t * t;
        var uu = u * u;
        var uuu = uu * u;
        var ttt = tt * t;
        var x = uuu * e.StartX + 3 * uu * t * e.Control1X + 3 * u * tt * e.Control2X + ttt * e.EndX;
        var y = uuu * e.StartY + 3 * uu * t * e.Control1Y + 3 * u * tt * e.Control2Y + ttt * e.EndY;
        return new Point(x, y);
    }

    private static double DistanceToSegmentSquared(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 0.0001)
        {
            var px = p.X - a.X;
            var py = p.Y - a.Y;
            return px * px + py * py;
        }

        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        var projX = a.X + t * dx;
        var projY = a.Y + t * dy;
        var rx = p.X - projX;
        var ry = p.Y - projY;
        return rx * rx + ry * ry;
    }

    private static StreamGeometry CreateFolderCardGeometry(Rect rect, double tabWidth, double tabHeight, double radius)
    {
        var r = Math.Min(radius, Math.Min(rect.Width * 0.25, (rect.Height - tabHeight) * 0.25));
        var tr = Math.Min(4.0, tabHeight * 0.65);
        var x = rect.X;
        var y = rect.Y;
        var right = rect.Right;
        var bottom = rect.Bottom;
        var bodyTop = y + tabHeight;
        var tabRight = Math.Min(x + tabWidth, right - r - 8);
        var slopeEnd = tabRight + 7;

        var geom = new StreamGeometry();
        using var ctx = geom.Open();
        ctx.BeginFigure(new Point(x + tr, y), isFilled: true);
        ctx.LineTo(new Point(tabRight - tr, y));
        ctx.QuadraticBezierTo(new Point(tabRight, y), new Point(tabRight + 2, y + 2));
        ctx.LineTo(new Point(slopeEnd, bodyTop));
        ctx.LineTo(new Point(right - r, bodyTop));
        ctx.QuadraticBezierTo(new Point(right, bodyTop), new Point(right, bodyTop + r));
        ctx.LineTo(new Point(right, bottom - r));
        ctx.QuadraticBezierTo(new Point(right, bottom), new Point(right - r, bottom));
        ctx.LineTo(new Point(x + r, bottom));
        ctx.QuadraticBezierTo(new Point(x, bottom), new Point(x, bottom - r));
        ctx.LineTo(new Point(x, y + tr));
        ctx.QuadraticBezierTo(new Point(x, y), new Point(x + tr, y));
        ctx.EndFigure(isClosed: true);
        return geom;
    }

    private IBrush ResolveBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var val) && val is IBrush brush ? brush : fallback;

    public ProjectMapViewModel? SignalMap { get; set; }
    private Point _hoverWorld;
    public string? NodeTip(ProjectMapLayoutNode hit, Point world) =>
        BadgeAt(hit, world)?.Tip ?? (hit.IsInCycle ? SignalMap?.CycleTip(hit.Node.Id) : null);

    private SignalBadge? BadgeAt(ProjectMapLayoutNode hit, Point world)
    {
        var kind = hit.Node.Kind;
        var icons = SignalMap?.Present(new(kind,hit.Node.Path)).Badges;
        if (icons == null) return null;
        var y = world.Y - hit.Y - SignalBadgeLayout.Top(kind);
        var x = world.X - hit.X - SignalBadgeLayout.Left(kind,icons.Length);
        return y is >= 0 and < 16 && x >= 0 && x < icons.Length*16 ? icons[(int)x/16] : null;
    }
}
