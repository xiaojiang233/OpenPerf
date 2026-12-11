using CommunityToolkit.Mvvm.ComponentModel;
using OpenPerf.Core.Localization;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

public abstract class ViewModelBase : ObservableObject, IDisposable
{
    private bool _disposed;

    protected ViewModelBase(LocalizationManager localization)
    {
        Loc = localization;
        Loc.LocaleChanged += HandleLocaleChanged;
    }

    public LocalizationManager Loc { get; }
    protected bool IsDisposed => _disposed;

    private void HandleLocaleChanged(LocalizationSnapshot _) => OnLocaleChanged();

    protected virtual void OnLocaleChanged()
    {
    }

    protected virtual void DisposeManaged()
    {
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Loc.LocaleChanged -= HandleLocaleChanged;
        DisposeManaged();
        GC.SuppressFinalize(this);
    }
}
