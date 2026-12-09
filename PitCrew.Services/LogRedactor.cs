using System.Text.RegularExpressions;

namespace PitCrewSharp.Services;

/// <summary>
/// Haalt uit tekst wat er niet in een bugmelding hoort voordat die de PC verlaat.
///
/// De logbestanden van PitCrew staan vol Windows-paden (C:\Users\{naam}\AppData\...),
/// en foutmeldingen kunnen tokens of sleutels bevatten. Het rapport gaat naar de
/// ontwikkelaar, maar de Windows-accountnaam van de gebruiker heeft daar niets te zoeken.
///
/// Het PitCrew-account (de gebruikersnaam in "AutoLogin: OK user=...") blijft staan:
/// de melding hangt op de server toch aan dat account, en het is precies wat de
/// ontwikkelaar nodig heeft om een sessie terug te vinden.
///
/// Faalt de opschoning (een regex die te lang duurt), dan komt er geen tekst terug in
/// plaats van de onopgeschoonde tekst: liever een log te weinig dan een sleutel te veel.
/// </summary>
public static class LogRedactor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private const RegexOptions Opt = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // C:\Users\naam\...  ook als JSON-tekst (C:\\Users\\naam\\) of met schuine strepen.
    private static readonly Regex WindowsProfile = new(
        @"(?<=[A-Za-z]:(?:\\\\|\\|/)Users(?:\\\\|\\|/))[^\\/\r\n""'<>|:*?]+",
        Opt | RegexOptions.IgnoreCase, Timeout);

    // /home/naam/... op Linux, ook als de naam te kort is voor het vervangen als los woord.
    private static readonly Regex LinuxProfile = new(
        @"(?<=/home/)[^/\s""'<>|:*?]+", Opt, Timeout);

    private static readonly Regex Bearer = new(
        @"(?<=\bBearer\s+)[A-Za-z0-9._~+/=\-]{12,}", Opt | RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{6,}", Opt, Timeout);

    // OpenAI (sk-...), Anthropic (sk-ant-...), OpenRouter (sk-or-...) en Google (AIza...).
    private static readonly Regex ProviderKey = new(
        @"\b(?:sk-[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,})", Opt, Timeout);

    // api_key=..., "token": "...", password: ... : de waarde weg, de naam blijft (dat is nuttig).
    private static readonly Regex Secret = new(
        @"(?<name>\b(?:api[_\-]?key|access[_\-]?token|auth[_\-]?token|refresh[_\-]?token|token|password|passwd|secret|authorization|xi-api-key)[""']?\s*[:=]\s*)(?<quote>[""']?)[^\s""',;}]+",
        Opt | RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", Opt, Timeout);

    /// <summary>
    /// Geeft de tekst zonder paden, sleutels en e-mailadressen terug, of null als opschonen
    /// niet lukte. <paramref name="windowsUser"/> en <paramref name="machineName"/> worden
    /// ook buiten paden weggehaald (standaard: de huidige gebruiker en computer).
    /// </summary>
    /// <summary>
    /// Alleen geheimen weg (JWT, Bearer, API-sleutels, token=...), paden en namen blijven: voor de logbestanden op de eigen
    /// pc. crash.log en startup.log bewaarden de inlogtoken uit de socket-URL (6 oktober 2026). Lukt het niet, dan "".
    /// </summary>
    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        try
        {
            var result = Bearer.Replace(text, "<redacted>");
            result = Jwt.Replace(result, "<jwt>");
            result = ProviderKey.Replace(result, "<api-key>");
            return Secret.Replace(result, "${name}${quote}<redacted>");
        }
        catch (RegexMatchTimeoutException)
        {
            return "";
        }
    }

    public static string? Redact(string? text, string? windowsUser = null, string? machineName = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        windowsUser ??= Environment.UserName;
        machineName ??= Environment.MachineName;

        try
        {
            var result = WindowsProfile.Replace(text, "<user>");
            result = LinuxProfile.Replace(result, "<user>");
            result = Bearer.Replace(result, "<redacted>");
            result = Jwt.Replace(result, "<jwt>");
            result = ProviderKey.Replace(result, "<api-key>");
            result = Secret.Replace(result, "${name}${quote}<redacted>");
            result = Email.Replace(result, "<email>");
            result = ReplaceWord(result, windowsUser, "<user>");
            result = ReplaceWord(result, machineName, "<pc>");
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Een naam als los woord vervangen. Korte namen ("Jo", "PC") blijven staan: die zouden
    /// gewone woorden in de log raken zonder iets te beschermen.
    /// </summary>
    private static string ReplaceWord(string text, string name, string replacement)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 4) return text;
        var pattern = new Regex(@"(?<![\p{L}\p{N}_])" + Regex.Escape(name.Trim()) + @"(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
        return pattern.Replace(text, replacement);
    }
}
