using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services;

/// <summary>
/// What the coaches say: per language, coach and trigger a list of variants, one picked at random.
///
/// The lines are data, not code (Resources/coaching_responses.json, every language). Three layers, each replacing a
/// trigger's whole list:
/// 1. built in: the JSON shipped with the app;
/// 2. server: lines PitCrew changed after this app was built (an admin edit, an approved user suggestion), fetched with
///    <see cref="ApplyServerUpdates"/>; a server line older than the built-in text is ignored, so a server that has
///    not been updated can never bring back older wording;
/// 3. user: the user's own edits (Coach settings > Response templates), <see cref="SetUserTexts"/>.
/// A language without a trigger falls back to English, so a coach never goes silent for want of a translation; a user
/// who empties a trigger's list does silence it.
/// </summary>
public partial class ResponseManager
{
    // lang -> coach -> trigger -> variants
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> _builtIn = new();
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> _server = new();
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> _user = new();
    // "{lang}:{coach}_{trigger}" -> the language pack's lines with their pre-recorded audio
    private readonly Dictionary<string, List<TranslatedResponse>> _packAudio = new();
    private readonly Dictionary<string, Dictionary<string, string>> _notes = new();
    private readonly List<string> _coachOrder = new();
    private readonly object _lock = new();
    private readonly Random _random = Replay.ReplayMode.NewRandom();
    private string _currentLang = "en";

    private static readonly Regex PlaceholderPattern = new(@"\{(\d+)(?::[^{}]*)?\}", RegexOptions.Compiled);

    /// <summary>When the built-in lines were made (the JSON's _generated): a server line counts only when it is newer.</summary>
    public DateTime BuiltInGenerated { get; private set; } = DateTime.MinValue;

    /// <summary>
    /// The variant index of the last response returned by GetRandomResponse().
    /// Used by CoachingEngine to look up the matching pre-recorded audio file.
    /// </summary>
    public int LastChosenVariantIndex { get; private set; }

    /// <summary>
    /// Whether the last returned response was a static message (no placeholders).
    /// </summary>
    public bool LastChosenIsStatic { get; private set; }

    /// <summary>
    /// Whether the last returned response has pre-recorded audio available.
    /// </summary>
    public bool LastChosenHasAudio { get; private set; }

    /// <summary>The coach of the last response returned by <see cref="GetRandomResponse"/>.</summary>
    public string LastChosenCoach { get; private set; } = "";

    /// <summary>The trigger of the last response returned by <see cref="GetRandomResponse"/>.</summary>
    public string LastChosenTrigger { get; private set; } = "";

    /// <summary>The exact text of the last response returned by <see cref="GetRandomResponse"/>.</summary>
    public string LastChosenText { get; private set; } = "";

    /// <summary>The language in which the last response was resolved.</summary>
    public string LastChosenLanguage { get; private set; } = "";

    /// <summary>
    /// Wat er gezegd wordt is niet de laatst gekozen tekst alleen (twee teksten
    /// achter elkaar): dan past de ingesproken opname van die tekst er niet bij.
    /// </summary>
    public void ForgetLastChoice()
    {
        LastChosenHasAudio = false;
        LastChosenIsStatic = false;
        LastChosenCoach = "";
        LastChosenTrigger = "";
        LastChosenText = "";
        LastChosenLanguage = "";
    }

    public ResponseManager()
    {
        LoadBuiltIn();
    }

    #region Built-in lines

    private void LoadBuiltIn()
    {
        try
        {
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            var resourceName = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("coaching_responses.json"));
            if (resourceName == null)
            {
                System.Diagnostics.Debug.WriteLine("[ResponseManager] coaching_responses.json not found as embedded resource");
                return;
            }
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream != null) LoadBuiltIn(stream);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ResponseManager] Loading the coach lines failed: {ex.Message}");
        }
    }

    /// <summary>Read the lines from a coaching_responses.json (the embedded one; a test can give its own).</summary>
    internal void LoadBuiltIn(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        lock (_lock)
        {
            foreach (var langProp in doc.RootElement.EnumerateObject())
            {
                switch (langProp.Name)
                {
                    case "_generated":
                        if (DateTime.TryParse(langProp.Value.GetString(), CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var generated))
                            BuiltInGenerated = generated;
                        continue;
                    case "_notes":
                        foreach (var coach in langProp.Value.EnumerateObject())
                            _notes[coach.Name] = coach.Value.EnumerateObject().ToDictionary(t => t.Name, t => t.Value.GetString() ?? "");
                        continue;
                }
                if (langProp.Name.StartsWith('_') || langProp.Value.ValueKind != JsonValueKind.Object) continue;

                var lang = langProp.Name;
                foreach (var coachProp in langProp.Value.EnumerateObject())
                {
                    if (lang == "en" && !_coachOrder.Contains(coachProp.Name)) _coachOrder.Add(coachProp.Name);
                    foreach (var triggerProp in coachProp.Value.EnumerateObject())
                    {
                        var texts = triggerProp.Value.EnumerateArray()
                            .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.TryGetProperty("t", out var t) ? t.GetString() ?? "" : "")
                            .Where(t => t.Length > 0)
                            .ToList();
                        Layer(_builtIn, lang, coachProp.Name)[triggerProp.Name] = texts;
                    }
                }
            }
        }
    }

    private static Dictionary<string, List<string>> Layer(
        Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> layer, string lang, string coach)
    {
        if (!layer.TryGetValue(lang, out var coaches)) layer[lang] = coaches = new();
        if (!coaches.TryGetValue(coach, out var triggers)) coaches[coach] = triggers = new();
        return triggers;
    }

    private static List<string>? Find(
        Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> layer, string lang, string coach, string trigger) =>
        layer.TryGetValue(lang, out var coaches) && coaches.TryGetValue(coach, out var triggers)
            && triggers.TryGetValue(trigger, out var list) ? list : null;

    /// <summary>The user's lines, else the server's, else the built-in ones; null when the language has none.</summary>
    private List<string>? Resolve(string lang, string coach, string trigger)
    {
        coach = CurrentCoach(coach);
        // The spotter's lines were Jack's until 30 October 2026: a driver's own edits of them, saved under Jack, still count
        var before = coach == "Carlo" && SpotterLine(trigger) ? "Jack" : null;
        return Find(_user, lang, coach, trigger) ?? (before != null ? Find(_user, lang, before, trigger) : null)
               ?? Find(_server, lang, coach, trigger) ?? Find(_builtIn, lang, coach, trigger);
    }

    #endregion

    #region Language

    /// <summary>
    /// Set the active language for coaching responses.
    /// When set to a non-English language, GetRandomResponse will return translated text.
    /// </summary>
    public void SetLanguage(string lang)
    {
        _currentLang = string.IsNullOrWhiteSpace(lang) ? "en" : lang.ToLowerInvariant();
    }

    /// <summary>
    /// Current active language code (e.g., "en", "nl", "de").
    /// </summary>
    public string CurrentLanguage => _currentLang;

    /// <summary>The app has lines in this language (built in or from the server).</summary>
    public bool HasTranslationsForLanguage(string lang)
    {
        lock (_lock) return lang == "en" || _builtIn.ContainsKey(lang) || _server.ContainsKey(lang)
                            || (lang.IndexOf('-') is > 0 and var dash && HasTranslationsForLanguage(lang[..dash]));
    }

    #endregion

    #region Choosing a line

    /// <summary>
    /// Get a random response for a coach and trigger type, in the current language, else in English.
    /// </summary>
    public string GetRandomResponse(string coachName, string triggerType) =>
        Choose(coachName, triggerType).Text;

    /// <summary>
    /// Als <see cref="GetRandomResponse"/>: valt terug op de Engelse tekst als er voor de gekozen taal (nog) geen
    /// vertaling is. Voor Jacks bochtcoaching: liever Engels dan een coach die zwijgt waar je om gevraagd hebt.
    /// </summary>
    public string GetRandomResponseOrEnglish(string coachName, string triggerType) => GetRandomResponse(coachName, triggerType);

    /// <summary>
    /// Get a random response with full metadata (text, audio info, variant index).
    /// Used by CoachingEngine for hybrid playback (pre-recorded audio vs speech made in the app).
    /// </summary>
    public CoachResponseMeta GetRandomResponseWithMeta(string coachName, string triggerType) => Choose(coachName, triggerType);

    /// <summary>
    /// Every variant of a trigger in the current language (else its base language, else English), for lines made ready ahead
    /// of time (Max's spotter clips).
    /// </summary>
    public List<string> GetAllResponses(string coachName, string triggerType)
    {
        string lang = _currentLang;
        lock (_lock)
        {
            var list = Resolve(lang, coachName, triggerType);
            if (list == null && lang.IndexOf('-') is > 0 and var dash) list = Resolve(lang[..dash], coachName, triggerType);
            if (list == null && lang != "en") list = Resolve("en", coachName, triggerType);
            return list?.ToList() ?? new List<string>();
        }
    }

    /// <summary>The variants a trigger used last, per language, coach and trigger (see <see cref="PickFresh"/>).</summary>
    private readonly Dictionary<string, Queue<int>> _recentPicks = new();

    /// <summary>
    /// A random variant that was not among the last ones of this trigger (half its variants, at most all but one): in the race
    /// at Imola on 2 October Fred's overtake line came 49 times from 6 variants, picked at random, sometimes the same one twice
    /// in a row. Call inside the lock.
    /// </summary>
    private int PickFresh(string key, int count)
    {
        if (count <= 1) return 0;
        if (!_recentPicks.TryGetValue(key, out var recent)) _recentPicks[key] = recent = new Queue<int>();
        var allowed = Enumerable.Range(0, count).Where(i => !recent.Contains(i)).ToList();
        int index = allowed.Count > 0 ? allowed[_random.Next(allowed.Count)] : _random.Next(count);
        recent.Enqueue(index);
        int keep = Math.Min(count - 1, Math.Max(1, count / 2));
        while (recent.Count > keep) recent.Dequeue();
        return index;
    }

    private CoachResponseMeta Choose(string coach, string trigger)
    {
        string lang = _currentLang;
        List<string>? list;
        TranslatedResponse? audio = null;
        string text;
        int index;
        lock (_lock)
        {
            list = Resolve(lang, coach, trigger);
            // A regional language ("es-ar") has only the lines that differ from its base ("es")
            if (list == null && lang.IndexOf('-') is > 0 and var dash)
            {
                lang = lang[..dash];
                list = Resolve(lang, coach, trigger);
            }
            if (list == null && lang != "en")
            {
                lang = "en";
                list = Resolve(lang, coach, trigger);
            }
            if (list == null || list.Count == 0)
            {
                LastChosenVariantIndex = 0;
                LastChosenIsStatic = false;
                LastChosenHasAudio = false;
                LastChosenCoach = "";
                LastChosenTrigger = "";
                LastChosenText = "";
                LastChosenLanguage = lang;
                return new CoachResponseMeta { Text = "", Language = lang };
            }
            index = PickFresh($"{lang}:{coach}:{trigger}", list.Count);
            text = list[index];
            if (_packAudio.TryGetValue($"{lang}:{coach}_{trigger}", out var pack))
                audio = pack.FirstOrDefault(p => p.VariantIndex == index && p.HasAudio && p.Text == text);
        }

        LastChosenVariantIndex = index;
        LastChosenIsStatic = !HasPlaceholder(text);
        LastChosenHasAudio = audio != null;
        LastChosenCoach = coach;
        LastChosenTrigger = trigger;
        LastChosenText = text;
        LastChosenLanguage = lang;
        return new CoachResponseMeta
        {
            Text = text,
            VariantIndex = index,
            IsStatic = LastChosenIsStatic,
            HasAudio = audio != null,
            AudioFilename = audio?.AudioFilename,
            Language = lang
        };
    }

    #endregion

    #region Lists (the editor, the tests)

    /// <summary>
    /// The lines a coach speaks in a language, per trigger: only the triggers the language has (English has all).
    /// </summary>
    public Dictionary<string, List<string>> GetTranslatedResponsesForCoach(string coachName, string lang)
    {
        var result = new Dictionary<string, List<string>>();
        lock (_lock)
        {
            var triggers = new List<string>();
            if (_builtIn.TryGetValue("en", out var en) && en.TryGetValue(coachName, out var enTriggers))
                triggers.AddRange(enTriggers.Keys);
            foreach (var layer in new[] { _builtIn, _server, _user })
                if (layer.TryGetValue(lang, out var coaches) && coaches.TryGetValue(coachName, out var own))
                    triggers.AddRange(own.Keys.Where(t => !triggers.Contains(t)));
            foreach (var trigger in triggers)
            {
                var list = Resolve(lang, coachName, trigger);
                if (list != null) result[trigger] = list.ToList();
            }
        }
        return result;
    }

    /// <summary>
    /// Get all trigger types for a coach (in the order of the English lines)
    /// </summary>
    public List<string> GetTriggerTypes(string coachName)
    {
        lock (_lock)
        {
            return _builtIn.TryGetValue("en", out var en) && en.TryGetValue(coachName, out var triggers)
                ? triggers.Keys.ToList()
                : new List<string>();
        }
    }

    /// <summary>
    /// Get all coach names
    /// </summary>
    public List<string> GetCoachNames()
    {
        lock (_lock) return _coachOrder.ToList();
    }

    /// <summary>
    /// Get total response count
    /// </summary>
    public int TotalResponses
    {
        get
        {
            lock (_lock)
                return _builtIn.TryGetValue("en", out var en) ? en.Values.Sum(t => t.Values.Sum(v => v.Count)) : 0;
        }
    }

    /// <summary>What the {n} of a trigger hold, where the data says ("{0} = player, {1} = position"); empty when it does not.</summary>
    public string Note(string coach, string trigger)
    {
        lock (_lock) return _notes.TryGetValue(coach, out var n) && n.TryGetValue(trigger, out var note) ? note : "";
    }

    /// <summary>The lines without the user's edits: the server's update, else the built-in ones. Null when the language has none.</summary>
    public IReadOnlyList<string>? DefaultTexts(string lang, string coach, string trigger)
    {
        lock (_lock)
        {
            var list = Find(_server, lang, coach, trigger) ?? Find(_builtIn, lang, coach, trigger);
            if (list == null && lang.IndexOf('-') is > 0 and var dash)   // "es-ar" -> "es"
                list = Find(_server, lang[..dash], coach, trigger) ?? Find(_builtIn, lang[..dash], coach, trigger);
            return list?.ToList();
        }
    }

    /// <summary>The user's own lines for a trigger, null when there are none.</summary>
    public IReadOnlyList<string>? UserTexts(string lang, string coach, string trigger)
    {
        lock (_lock) return Find(_user, lang, coach, trigger)?.ToList();
    }

    #endregion

    #region Placeholders

    private static bool HasPlaceholder(string text) => PlaceholderPattern.IsMatch(text);

    /// <summary>The numbers of the {n} in a text: "{0} and {1:F1}" gives 0 and 1.</summary>
    public static SortedSet<int> Placeholders(string text) =>
        new(PlaceholderPattern.Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));

    /// <summary>
    /// The {n} a trigger's lines may use: those of its built-in English lines, which is what the code fills in. A line
    /// with another one would make the app fail on it (string.Format), so such a line is refused.
    /// </summary>
    public SortedSet<int> AllowedPlaceholders(string coach, string trigger)
    {
        lock (_lock)
        {
            var allowed = new SortedSet<int>();
            foreach (var text in Find(_builtIn, "en", coach, trigger) ?? new List<string>())
                allowed.UnionWith(Placeholders(text));
            return allowed;
        }
    }

    private bool Usable(string coach, string trigger, IEnumerable<string> texts)
    {
        var allowed = AllowedPlaceholders(coach, trigger);
        return texts.All(t => Placeholders(t).IsSubsetOf(allowed) && t.Count(c => c == '{') == t.Count(c => c == '}'));
    }

    #endregion

    #region The user's edits

    /// <summary>
    /// The user's own lines for a coach in a language, per trigger (all of them: what is not in here goes back to the
    /// default). A trigger whose lines use a {n} the code never fills in is not taken; those triggers come back.
    /// </summary>
    public List<string> SetUserTexts(string coach, string lang, IReadOnlyDictionary<string, List<string>> texts)
    {
        bool merged = coach != CurrentCoach(coach);
        coach = CurrentCoach(coach);
        var refused = new List<string>();
        var accepted = new Dictionary<string, List<string>>();
        foreach (var (trigger, list) in texts)
        {
            var clean = list.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            if (Usable(coach, trigger, clean)) accepted[trigger] = clean;
            else refused.Add(trigger);
        }
        lock (_lock)
        {
            var coaches = _user.TryGetValue(lang, out var c) ? c : _user[lang] = new();
            // Edits saved for Max or Ed join Jack's or Fred's (their triggers have their own names, nothing is overwritten)
            if (merged && coaches.TryGetValue(coach, out var own))
                foreach (var (trigger, list) in accepted) own[trigger] = list;
            else coaches[coach] = accepted;
        }
        return refused;
    }

    /// <summary>
    /// The coach who says a line now. Max's spotter lines and flags went to Jack and Ed's to Fred (23 October 2026, the
    /// owner: one voice less each, PitCrew lighter on the PC): edits and server rows saved under the old names land there.
    /// </summary>
    public static string CurrentCoach(string coach) => coach switch
    {
        "Max" => "Jack",
        "Ed" => "Fred",
        _ => coach,
    };

    /// <summary>A spotter call or a flag he calls: Carlo's lines since 30 October 2026, Jack's (and Max's) before.</summary>
    public static bool SpotterLine(string trigger) =>
        trigger.StartsWith("spot_", StringComparison.Ordinal) || PitCrewSharp.Core.Coaching.RaceAwareness.IsSpotterFlag(trigger);

    /// <summary>Forget all the user's own lines (another user logs in).</summary>
    public void ClearUserTexts()
    {
        lock (_lock) _user.Clear();
    }

    #endregion

    #region Server updates

    /// <summary>
    /// Lay the server's lines for a language over the built-in ones: per trigger, all its variants, when one of them
    /// changed after this app's lines were made (<see cref="BuiltInGenerated"/>). Older rows are left out: the server
    /// may not have this app's newest wording yet. Replaces what an earlier call gave for the language. Returns the
    /// number of triggers taken.
    /// </summary>
    public int ApplyServerUpdates(string lang, IEnumerable<CoachTextRow> rows)
    {
        var builtInUnix = BuiltInGenerated == DateTime.MinValue ? 0 : new DateTimeOffset(BuiltInGenerated, TimeSpan.Zero).ToUnixTimeSeconds();
        var layer = new Dictionary<string, Dictionary<string, List<string>>>();
        int taken = 0;
        foreach (var group in rows.GroupBy(r => (r.Coach, r.Trigger)))
        {
            if (group.Max(r => r.UpdatedUnix) <= builtInUnix) continue;
            var texts = group.OrderBy(r => r.Index).Select(r => r.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            string coach = CurrentCoach(group.Key.Coach);
            if (coach == "Jack" && SpotterLine(group.Key.Trigger)) coach = "Carlo";   // a server that still has them as Jack's
            if (texts.Count == 0 || !Usable(coach, group.Key.Trigger, texts)) continue;
            if (!layer.TryGetValue(coach, out var triggers)) layer[coach] = triggers = new();
            triggers[group.Key.Trigger] = texts;
            taken++;
        }
        lock (_lock) _server[lang] = layer;
        return taken;
    }

    #endregion

    #region Language pack audio

    /// <summary>
    /// The language pack's lines (from the server or the local cache): only for their pre-recorded audio, which plays
    /// when the line chosen is exactly the line that was recorded. The text itself comes from the layers above.
    /// </summary>
    public void LoadTranslations(string lang, List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)> entries)
    {
        lock (_lock)
        {
            foreach (var key in _packAudio.Keys.Where(k => k.StartsWith($"{lang}:")).ToList())
                _packAudio.Remove(key);

            foreach (var entry in entries)
            {
                var key = $"{lang}:{entry.Coach}_{entry.TriggerType}";
                if (!_packAudio.TryGetValue(key, out var list)) _packAudio[key] = list = new List<TranslatedResponse>();
                list.Add(new TranslatedResponse
                {
                    VariantIndex = entry.VariantIndex,
                    Text = entry.Text,
                    IsStatic = entry.IsStatic,
                    HasAudio = entry.HasAudio,
                    AudioFilename = entry.AudioFilename
                });
            }
        }
    }

    #endregion
}

/// <summary>One line from the server: a variant of a trigger, and when it last changed (Unix seconds, UTC).</summary>
public record CoachTextRow(string Coach, string Trigger, int Index, string Text, long UpdatedUnix);

/// <summary>
/// Extended response metadata including translation and audio information.
/// Used for the hybrid playback system (pre-recorded audio vs speech made in the app).
/// </summary>
public class CoachResponseMeta
{
    public string Text { get; set; } = "";
    public int VariantIndex { get; set; }
    public bool IsStatic { get; set; }
    public bool HasAudio { get; set; }
    public string? AudioFilename { get; set; }
    public string Language { get; set; } = "en";
}

/// <summary>
/// Internal translated response entry with audio metadata.
/// </summary>
internal class TranslatedResponse
{
    public int VariantIndex { get; set; }
    public string Text { get; set; } = "";
    public bool IsStatic { get; set; }
    public bool HasAudio { get; set; }
    public string? AudioFilename { get; set; }
}
