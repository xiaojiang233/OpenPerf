using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using OpenPerf.UI.ViewModels;

namespace OpenPerf.UI.Views;

public sealed partial class SettingsView : UserControl
{
    private SettingsViewModel? _boundVm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachVm();
        AttachedToVisualTree += (_, _) => AttachVm();
        DetachedFromVisualTree += (_, _) => DetachVm();
    }

    private void AttachVm()
    {
        if (!this.IsAttachedToVisualTree() || ReferenceEquals(_boundVm, DataContext))
            return;

        DetachVm();
        if (DataContext is SettingsViewModel vm)
        {
            _boundVm = vm;
            vm.CopyTextToClipboardRequested += OnCopyTextRequested;
        }
    }

    private void DetachVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.CopyTextToClipboardRequested -= OnCopyTextRequested;
            _boundVm = null;
        }
    }

    private async void OnCopyTextRequested(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            try { await clipboard.SetTextAsync(text); } catch { }
        }
    }

    private void OnOpenDependencyUrlClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
            SettingsViewModel.LaunchExternalUrl(url);
    }

    private void OnNumericSettingLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm && vm.ApplyBillingAndAdvancedCommand.CanExecute(null))
            vm.ApplyBillingAndAdvancedCommand.Execute(null);
    }

    private async void OnBrowseFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm)
            return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        IReadOnlyList<IStorageFolder> folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = vm.Loc.T("ui.settings.folder_picker_title"),
            AllowMultiple = false
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } localPath)
            vm.SetRecordingDirectory(localPath);
    }
}
