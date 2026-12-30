using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using VonSense.App.ViewModels;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public partial class ProjectMapControl : UserControl
{
    private ProjectMapViewModel? _vm;

    public ProjectMapControl()
    {
        InitializeComponent();
        MapCanvas.NodeClicked += OnCanvasNodeClicked;
        MapCanvas.NodeDoubleClicked += OnCanvasNodeDoubleClicked;
        MapCanvas.EdgeClicked += OnCanvasEdgeClicked;
        MapCanvas.ViewportChanged += OnCanvasViewportChanged;
        ActualThemeVariantChanged += (_, _) => MapCanvas.InvalidateVisual();
    }

    public ProjectMapCanvas CanvasControl => MapCanvas;

    public void Bind(ProjectMapViewModel vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        DetachViewModel();
        MapCanvas.SignalMap = vm;
        _vm = vm;
        DataContext = vm;
        vm.LayoutChanged += OnViewModelLayoutChanged;
        vm.FitToViewRequested += OnFitToViewRequested;
        SyncCanvas();
    }

    public void Clear()
    {
        DetachViewModel();
        FallbackNodesList.ItemsSource = null;
        FallbackEdgesList.ItemsSource = null;
        DataContext = null;
        MapCanvas.UpdateScene(null, null, null, 1.0, 24.0, 24.0);
    }

    public void FocusSelectedNode() => MapCanvas.FocusSelectedNode();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (_vm is null) return;
        _vm.LayoutChanged -= OnViewModelLayoutChanged;
        _vm.FitToViewRequested -= OnFitToViewRequested;
        MapCanvas.SignalMap = null;
        _vm = null;
    }

    private void OnViewModelLayoutChanged() => SyncCanvas();

    private void OnFitToViewRequested() => MapCanvas.FitToView();

    private void SyncCanvas()
    {
        if (_vm is null)
        {
            MapCanvas.UpdateScene(null, null, null, 1.0, 24.0, 24.0);
            return;
        }

        MapCanvas.UpdateScene(_vm.Layout, _vm.SelectedNodeId, _vm.SelectedEdgeId, _vm.Zoom, _vm.PanX, _vm.PanY);
    }

    private void OnCanvasNodeClicked(ProjectMapNode node) => _vm?.SelectNode(node);

    private void OnCanvasNodeDoubleClicked(ProjectMapNode node) => _vm?.ActivateNode(node);

    private void OnCanvasEdgeClicked(DependencyEdge edge) => _vm?.SelectEdge(edge);

    private void OnCanvasViewportChanged(double zoom, double panX, double panY)
    {
        if (_vm is null) return;
        _vm.Zoom = zoom;
        _vm.PanX = panX;
        _vm.PanY = panY;
    }

    private void OnFallbackNodeSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ProjectMapListNodeItem item })
        {
            _vm?.SelectNode(item.Model);
        }
    }

    private void OnFallbackNodeDrillClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProjectMapListNodeItem item })
        {
            _vm?.ActivateNode(item.Model);
        }
    }

    private void OnFallbackNodeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        // 行内按钮双击交由按钮自身处理，防止双重激活
        if (source is Button || source.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        // 仅双击到真实列表项行时才激活，双击下方空白区不误触发
        var listItem = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (listItem?.DataContext is ProjectMapListNodeItem item)
        {
            _vm?.ActivateNode(item.Model);
            e.Handled = true;
        }
    }

    private void OnFallbackEdgeSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ProjectMapListEdgeItem item })
        {
            _vm?.SelectEdge(item.Model);
        }
    }

    private void OnSignalMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectMapListNodeItem { Presentation: { } p } } control)
        {
            ProjectSignalMenu.Open(control,p);
            e.Handled = true;
        }
    }
}
