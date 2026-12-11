using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenPerf.Core.Localization;

public interface ILocalizationService
{
    IReadOnlyList<string> SupportedLocales { get; }
    LocalizationSnapshot Current { get; }
    event Action<LocalizationSnapshot>? Changed;
    LocalizationSnapshot SetLocale(string locale, CultureInfo? systemCulture = null);
    string T(string key);
}

/// <summary>An immutable lookup table that consumers can hold while the locale changes.</summary>
public sealed class LocalizationSnapshot
{
    private readonly FrozenDictionary<string, string> _translations;
    private readonly FrozenDictionary<string, string> _fallback;

    internal LocalizationSnapshot(string locale, FrozenDictionary<string, string> translations,
        FrozenDictionary<string, string> fallback)
    {
        Locale = locale;
        _translations = translations;
        _fallback = fallback;
    }

    public string Locale { get; }
    public string T(string key) => _translations.TryGetValue(key, out string? value) ? value
        : _fallback.GetValueOrDefault(key, key);
}

public sealed class LocalizationService : ILocalizationService
{
    public const string DefaultLocale = "en-US";
    private static readonly ReadOnlyCollection<string> Locales = Array.AsReadOnly(new[] { DefaultLocale, "zh-CN", "ja-JP" });
    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> Catalog =
        Locales.ToFrozenDictionary(static name => name, Load, StringComparer.OrdinalIgnoreCase);

    private LocalizationSnapshot _current;

    public LocalizationService(string locale = "auto", CultureInfo? systemCulture = null) =>
        _current = Resolve(locale, systemCulture);

    public IReadOnlyList<string> SupportedLocales => Locales;
    public LocalizationSnapshot Current => Volatile.Read(ref _current);
    public event Action<LocalizationSnapshot>? Changed;

    public LocalizationSnapshot SetLocale(string locale, CultureInfo? systemCulture = null)
    {
        LocalizationSnapshot next = Resolve(locale, systemCulture);
        LocalizationSnapshot previous = Interlocked.Exchange(ref _current, next);
        if (previous.Locale != next.Locale)
            Changed?.Invoke(next);
        return next;
    }

    public string T(string key) => Current.T(key);

    public static bool IsLocaleSupported(string? locale) =>
        string.Equals(locale, "auto", StringComparison.OrdinalIgnoreCase) ||
        locale is not null && Catalog.ContainsKey(locale);

    private static LocalizationSnapshot Resolve(string locale, CultureInfo? systemCulture)
    {
        ArgumentNullException.ThrowIfNull(locale);
        string? name = Locales.FirstOrDefault(item => item.Equals(locale, StringComparison.OrdinalIgnoreCase));
        if (name is null && locale.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            CultureInfo culture = systemCulture ?? CultureInfo.CurrentUICulture;
            string language = culture.TwoLetterISOLanguageName;
            name = Locales.FirstOrDefault(item => item.Equals(culture.Name, StringComparison.OrdinalIgnoreCase)) ??
                Locales.FirstOrDefault(item => item.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase));
        }
        else if (name is null)
        {
            throw new ArgumentException("Unsupported locale.", nameof(locale));
        }

        name ??= DefaultLocale;
        return new(name, Catalog[name], Catalog[DefaultLocale]);
    }

    private static FrozenDictionary<string, string> Load(string locale)
    {
        using Stream resource = typeof(LocalizationService).Assembly.GetManifestResourceStream($"OpenPerf.Localization.{locale}.json")
            ?? throw new InvalidOperationException($"Missing embedded locale {locale}.");
        Dictionary<string, string> language = JsonSerializer.Deserialize(resource, LocalizationJsonContext.Default.DictionaryStringString)
            ?? throw new JsonException($"Invalid embedded locale {locale}.");
        return language.Where(static entry => !string.IsNullOrEmpty(entry.Value)).ToFrozenDictionary(StringComparer.Ordinal);
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class LocalizationJsonContext : JsonSerializerContext;
