using OpenPerf.UI.ViewModels;
using Ursa.Controls;

namespace OpenPerf.UI.Views;

public sealed partial class ReportWindow : UrsaWindow
{
    private ReportsViewModel? _subscribedVm;

    public ReportWindow()
    {
        InitializeComponent();
        DataContextChanged += OnWindowDataContextChanged;
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
            _subscribedVm.WindowTitleChanged -= OnWindowTitleChanged;

        _subscribedVm = DataContext as ReportsViewModel;
        if (_subscribedVm is not null)
            _subscribedVm.WindowTitleChanged += OnWindowTitleChanged;
    }

    private void OnWindowTitleChanged(string title) => Title = title;

    protected override void OnClosed(EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.WindowTitleChanged -= OnWindowTitleChanged;
            _subscribedVm = null;
        }
        DataContext = null;
        base.OnClosed(e);
    }
}
