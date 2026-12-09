using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Markup;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The strings of the interface as a binding source. In XAML a text is written as
/// <c>Text="{loc:Loc ui.some.key}"</c> (namespace <c>xmlns:loc="clr-namespace:PitCrewSharp.App"</c>).
///
/// When the language changes this source announces it, every bound text reads its string again, and the whole
/// interface switches at once, without being rebuilt and without a method that walks through the controls.
/// Texts that code puts on a control (<c>L.Get(...)</c> in code-behind) replace such a binding and are not
/// refreshed by this: a method that sets them has to run again on <see cref="LocalizationService.LanguageChanged"/>.
/// </summary>
public sealed class LocSource : INotifyPropertyChanged
{
    public static LocSource Instance { get; } = new();

    private LocSource()
    {
        LocalizationService.Instance.LanguageChanged += _ =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    /// <summary>The string for <paramref name="key"/> in the current language; the key itself when it is missing.</summary>
    public string this[string key] => L.Get(key);

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary><c>{loc:Loc some.key}</c>: a one-way binding to <see cref="LocSource"/>.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; } = "";

    public LocExtension() { }

    public LocExtension(string key) => Key = key;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]") { Source = LocSource.Instance, Mode = BindingMode.OneWay };
        return binding.ProvideValue(serviceProvider);
    }
}

/// <summary>
/// A championship round's weather and track source in the current language. The championship file keeps them as the
/// Dutch words it has always stored ("Droog", "gekozen"), so files stay readable by older versions; only what the
/// calendar shows is translated. Used in a MultiBinding whose second value is a <see cref="LocSource"/> string, so the
/// cell reads again when the language changes.
/// </summary>
public sealed class ChampWordConverter : IMultiValueConverter
{
    private static readonly Dictionary<string, string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Droog"] = "x.dry",
        ["Nat"] = "x.wet",
        ["Regen verwacht"] = "x.rain_expected",
        ["Droogt op"] = "x.drying",
        ["uit AMS2"] = "ui.champ.src_detected",
        ["gekozen"] = "ui.champ.src_chosen",
        ["willekeurig"] = "ui.champ.src_random",
    };

    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        var word = values.Length > 0 ? values[0] as string ?? "" : "";
        return Keys.TryGetValue(word, out var key) ? L.Get(key) : word;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
