using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace PitCrewSharp.Services.Localization;

/// <summary>
/// Singleton localization service. Loads translations from embedded JSON resources.
/// Fallback chain: current language → English → raw key.
/// </summary>
public class LocalizationService
{
    public static LocalizationService Instance { get; } = new();

    private string _currentLang = "en";
    private CultureInfo _culture = CultureInfo.GetCultureInfo("en");
    private Dictionary<string, string> _currentStrings = new();
    private Dictionary<string, string> _fallbackStrings = new(); // always English

    public string CurrentLanguage => _currentLang;

    /// <summary>The culture of the interface language: what {0:F1}, dates and day names in a string follow.</summary>
    public CultureInfo Culture => _culture;

    /// <summary>Fires when the language changes. Parameter is the new language code.</summary>
    public event Action<string>? LanguageChanged;

    private LocalizationService()
    {
        // Load English as fallback immediately
        _fallbackStrings = LoadEmbeddedJson("en");
        _currentStrings = _fallbackStrings;
    }

    /// <summary>
    /// Switch the active language. Loads the corresponding JSON and fires LanguageChanged.
    /// </summary>
    public void SetLanguage(string lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) lang = "en";
        lang = lang.ToLowerInvariant();

        _currentLang = lang;
        try { _culture = CultureInfo.GetCultureInfo(lang); }
        catch (CultureNotFoundException) { _culture = CultureInfo.GetCultureInfo("en"); }
        // Numbers and dates follow the app's language, not the PC's regional settings: on a Dutch PC with English chosen,
        // every number a coach said was "1,5" ("one comma five") instead of "1.5" (the owner, 9 October 2026). Text meant for
        // machines (JSON, the AI driver XML, settings) is written with the invariant culture and is not affected.
        CultureInfo.DefaultThreadCurrentCulture = _culture;
        CultureInfo.CurrentCulture = _culture;

        if (lang == "en")
        {
            _currentStrings = _fallbackStrings;
        }
        else
        {
            // A regional language ("es-ar") holds only what differs from its base ("es"): voseo, other words. The base
            // fills in the rest, English what both lack.
            var loaded = LoadEmbeddedJson(lang);
            var dash = lang.IndexOf('-');
            if (dash > 0)
            {
                var basis = LoadEmbeddedJson(lang[..dash]);
                foreach (var (key, value) in loaded) basis[key] = value;
                loaded = basis;
            }
            _currentStrings = loaded.Count > 0 ? loaded : _fallbackStrings;
        }

        LanguageChanged?.Invoke(lang);
    }

    /// <summary>
    /// Get a localized string by key. Returns the key itself if not found.
    /// </summary>
    public string Get(string key)
    {
        if (_currentStrings.TryGetValue(key, out var val))
            return val;
        if (_fallbackStrings.TryGetValue(key, out var fallback))
            return fallback;
        return key; // last resort: return the key so missing translations are visible
    }

    /// <summary>
    /// Get a localized string with string.Format parameters.
    /// </summary>
    public string Get(string key, params object?[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(_culture, template, args);
        }
        catch (FormatException)
        {
            return template; // mismatched args? return unformatted template
        }
    }

    /// <summary>The current language's own file has this key (no fallback to English): for forms only some languages have.</summary>
    public bool HasOwn(string key) => _currentStrings.ContainsKey(key);

    private readonly Dictionary<string, Dictionary<string, string>> _byLanguage = new();

    /// <summary>
    /// A string in the given language, whichever language the interface is in (the coach editor shows the default
    /// prompt of the language tab that is open). Falls back to English, then to the key.
    /// </summary>
    public string GetIn(string lang, string key)
    {
        lang = string.IsNullOrWhiteSpace(lang) ? "en" : lang.ToLowerInvariant();
        Dictionary<string, string> strings;
        lock (_byLanguage)
        {
            if (!_byLanguage.TryGetValue(lang, out strings!))
                _byLanguage[lang] = strings = lang == "en" ? _fallbackStrings : LoadEmbeddedJson(lang);
        }
        if (strings.TryGetValue(key, out var value)) return value;
        if (lang.IndexOf('-') is > 0 and var dash) return GetIn(lang[..dash], key);   // "es-ar" -> "es" -> English
        return _fallbackStrings.TryGetValue(key, out var fallback) ? fallback : key;
    }

    private static Dictionary<string, string> LoadEmbeddedJson(string lang)
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = $"PitCrew.Services.Localization.Strings.{lang}.json";

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null) return new();

            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();

            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new();
        }
        catch
        {
            return new();
        }
    }
}
