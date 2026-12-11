using System.ComponentModel;
using Avalonia.Controls;
using OpenPerf.UI.ViewModels;
using Ursa.Controls;

namespace OpenPerf.UI.Views;

public sealed partial class MainWindow : UrsaWindow
{
    private MainWindowViewModel? _subscribedVm;

    public MainWindow()
    {
        InitializeComponent();
        SideNavMenu.SelectedItem = NavHardwareItem;
        DataContextChanged += OnWindowDataContextChanged;
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;

        _subscribedVm = DataContext as MainWindowViewModel;
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged += OnViewModelPropertyChanged;
            SyncSelectedNavItem(_subscribedVm.SelectedNavKey);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.SelectedNavKey) && _subscribedVm is not null)
            SyncSelectedNavItem(_subscribedVm.SelectedNavKey);
    }

    private void SyncSelectedNavItem(string key)
    {
        NavMenuItem target = key switch
        {
            MainWindowViewModel.NavMonitoring => NavMonitoringItem,
            MainWindowViewModel.NavReports => NavReportsItem,
            MainWindowViewModel.NavSettings => NavSettingsItem,
            _ => NavHardwareItem
        };

        if (!ReferenceEquals(SideNavMenu.SelectedItem, target))
            SideNavMenu.SelectedItem = target;
    }

    private void OnNavSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (SideNavMenu.SelectedItem is NavMenuItem item && item.Tag is string key)
            vm.NavigateTo(key);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedVm = null;
        }
        DataContext = null;
        base.OnClosed(e);
    }
}
