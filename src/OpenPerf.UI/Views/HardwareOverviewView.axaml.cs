using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using OpenPerf.UI.ViewModels;

namespace OpenPerf.UI.Views;

public sealed partial class HardwareOverviewView : UserControl
{
    private HardwareOverviewViewModel? _subscribedVm;

    public HardwareOverviewView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachViewModel();
        AttachedToVisualTree += (_, _) => AttachViewModel();
        DetachedFromVisualTree += (_, _) => SetViewModel(null);
    }

    private void AttachViewModel() => SetViewModel(this.IsAttachedToVisualTree() ? DataContext as HardwareOverviewViewModel : null);

    private void SetViewModel(HardwareOverviewViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedVm, viewModel))
            return;
        if (_subscribedVm is not null)
            _subscribedVm.CopySpecsToClipboardRequested -= CopyToClipboard;

        _subscribedVm = viewModel;
        if (_subscribedVm is not null)
            _subscribedVm.CopySpecsToClipboardRequested += CopyToClipboard;
    }

    private async void CopyToClipboard(string text)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }
}
