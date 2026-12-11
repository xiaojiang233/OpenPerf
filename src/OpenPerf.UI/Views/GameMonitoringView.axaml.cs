using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OpenPerf.Core.Models;
using OpenPerf.UI.Models;
using OpenPerf.UI.ViewModels;

namespace OpenPerf.UI.Views;

public sealed partial class GameMonitoringView : UserControl
{
    public GameMonitoringView()
    {
        InitializeComponent();
    }

    private async void OnAddProgramClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GameMonitoringViewModel vm)
            return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = vm.Loc.T("ui.monitoring.pick_exe_title"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Programs") { Patterns = ["*.exe"] },
                FilePickerFileTypes.All
            ]
        });

        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } localPath)
            vm.AddExecutableRule(localPath);
    }

    private void OnDeleteRuleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GameRuleItem item } && DataContext is GameMonitoringViewModel vm)
            vm.RemoveRule(item);
    }
}
