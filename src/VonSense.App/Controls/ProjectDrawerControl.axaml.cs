using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VonSense.App.ViewModels;

namespace VonSense.App.Controls;

public partial class ProjectDrawerControl : UserControl
{
    private ProjectExplorerDrawerViewModel? _vm;

    public ProjectDrawerControl()
    {
        InitializeComponent();
    }

    public void Bind(ProjectExplorerDrawerViewModel vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        DetachViewModel();
        _vm = vm;
        DataContext = vm;
        vm.ScrollToUnresolvedRequested += OnScrollToUnresolved;
        vm.ScrollToTreeRowRequested += OnScrollToTreeRowRequested;
    }

    public void Clear()
    {
        DetachViewModel();
        DataContext = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (_vm is null) return;
        _vm.ScrollToUnresolvedRequested -= OnScrollToUnresolved;
        _vm.ScrollToTreeRowRequested -= OnScrollToTreeRowRequested;
        _vm = null;
    }

    private void OnScrollToTreeRowRequested(ProjectTreeRowViewModel row)
    {
        var vm = _vm;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm is null || !ReferenceEquals(vm, _vm) || vm.SelectedTreePath != row.Path ||
                !ReferenceEquals(vm.SelectedTreeRow, row)) return;
            DirectoryTreeList.ScrollIntoView(row);
        }, DispatcherPriority.Loaded);
    }

    private void OnRelationItemClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { DataContext: ProjectRelationRowViewModel row })
        {
            _vm.RequestOpenRelation(row);
        }
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not ListBox list || e.Source is not Visual source ||
            source.FindAncestorOfType<Button>(includeSelf: true) is not null ||
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } item ||
            !ReferenceEquals(item.FindAncestorOfType<ListBox>(), list) ||
            list.IndexFromContainer(item) < 0) return;

        list.SelectedItem = item.DataContext;
        ActivateRow(list.SelectedItem);
        e.Handled = true;
    }

    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ListBox { SelectedItem: { } row } ||
            e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;

        e.Handled = true;
        ActivateRow(row);
    }

    private void ActivateRow(object? row)
    {
        switch (row)
        {
            case ProjectTreeRowViewModel tree:
                _vm?.ActivateTreeRow(tree);
                break;
            case ProjectEvidenceRowViewModel evidence:
                _vm?.RequestOpenEvidence(evidence);
                break;
            case ProjectUnresolvedRowViewModel unresolved:
                _vm?.RequestOpenUnresolved(unresolved);
                break;
        }
    }

    private void OnSignalMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectTreeRowViewModel { Presentation: { } p } } control)
        {
            ProjectSignalMenu.Open(control,p);
            e.Handled = true;
        }
    }

    private void OnShowSignals(object? sender, RoutedEventArgs e) => _vm?.ShowCurrentSignals();

    private void OnScrollToUnresolved()
    {
        var vm = _vm;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm is not { IsUnresolvedExpanded: true, HasUnresolved: true } || !ReferenceEquals(vm, _vm)) return;
            UnresolvedList.ScrollIntoView(0);
            UnresolvedList.BringIntoView();
            UnresolvedList.Focus();
        }, DispatcherPriority.Loaded);
    }
}
