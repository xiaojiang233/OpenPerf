using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using OpenPerf.Core.Localization;
using Semi.Avalonia;
using Ursa.Themes.Semi;

namespace OpenPerf.UI.Services;

/// <summary>Thread-safe UI localization wrapper with live Avalonia property notifications.</summary>
public sealed class LocalizationManager : INotifyPropertyChanged
{
    private readonly ILocalizationService _service;

    public LocalizationManager(string initialLocale = "auto")
    {
        _service = new LocalizationService(initialLocale);
        _service.Changed += OnServiceLocaleChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<LocalizationSnapshot>? LocaleChanged;

    public string CurrentLocale => _service.Current.Locale;

    public IReadOnlyList<string> SupportedLocales => _service.SupportedLocales;

    public string this[string key] => _service.T(key);

    public string T(string key) => _service.T(key);

    public string Format(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, _service.T(key), args);

    public LocalizationSnapshot SetLocale(string locale)
    {
        string target = LocalizationService.IsLocaleSupported(locale) ? locale : LocalizationService.DefaultLocale;
        return _service.SetLocale(target);
    }

    public void ApplyThemeLocale(Application? app, string resolvedLocale)
    {
        if (app is null)
            return;

        CultureInfo culture = CultureInfo.GetCultureInfo(resolvedLocale);
        foreach (var style in app.Styles)
        {
            if (style is SemiTheme semiTheme)
                semiTheme.Locale = culture;
            else if (style is UrsaSemiTheme ursaTheme)
                ursaTheme.Locale = culture;
        }
    }

    private void OnServiceLocaleChanged(LocalizationSnapshot snapshot)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyLocaleChanged(snapshot);
        }
        else
        {
            Dispatcher.UIThread.Post(() => NotifyLocaleChanged(snapshot));
        }
    }

    private void NotifyLocaleChanged(LocalizationSnapshot snapshot)
    {
        ApplyThemeLocale(Application.Current, snapshot.Locale);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLocale)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        LocaleChanged?.Invoke(snapshot);
    }
}
