using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// Voice Manager Service — the voices a coach can have: Supertonic's ten (built in, every language) and Piper voices,
/// downloaded from Hugging Face rhasspy/piper-voices or imported, kept in the user's own folder
/// (%LOCALAPPDATA%\PitCrew\Voices) and converted for sherpa-onnx (<see cref="PiperVoiceConverter"/>).
/// </summary>
public class VoiceManagerService : IDisposable
{
    private readonly HttpClient _client;
    private string _voicesPath = "";
    private readonly List<string> _legacyPaths = new();

    /// <summary>Why the last download or import was refused (a voice that cannot be used), for the log and the user.</summary>
    public string LastError { get; private set; } = "";

    /// <summary>
    /// Supertonic's voices, built in and speaking every language Supertonic reads. Their names are those of the model
    /// (F1-F5, M1-M5); the app shows them as "female voice 1" and so on.
    /// </summary>
    public static readonly List<VoiceInfo> SupertonicVoices = SpeechEngine.SupertonicVoiceNames
        .Select(n => new VoiceInfo(SpeechEngine.SupertonicVoice(n), n, "Supertonic", "*", "", "", "", 0, true))
        .ToList();

    private const string BaseUrl = "https://huggingface.co/rhasspy/piper-voices/resolve/main";

    /// <summary>
    /// Curated list of available Piper voices.
    /// Hardcoded for reliability — no API dependency needed.
    /// All voices from https://huggingface.co/rhasspy/piper-voices
    /// </summary>
    public static readonly List<VoiceInfo> CuratedVoices = new()
    {
        // ── English (US) ──────────────────────────────────────────────
        new("en_US-lessac-medium",       "Lessac",        "English (US)", "en", "en_US", "lessac",       "medium", 63_500_000, false),
        new("en_US-lessac-high",         "Lessac HQ",     "English (US)", "en", "en_US", "lessac",       "high",   75_000_000, false),
        new("en_US-lessac-low",          "Lessac LQ",     "English (US)", "en", "en_US", "lessac",       "low",    63_000_000, false),
        new("en_US-ryan-medium",         "Ryan",          "English (US)", "en", "en_US", "ryan",         "medium", 63_500_000, false),
        new("en_US-ryan-high",           "Ryan HQ",       "English (US)", "en", "en_US", "ryan",         "high",   75_000_000, false),
        new("en_US-ryan-low",            "Ryan LQ",       "English (US)", "en", "en_US", "ryan",         "low",    63_000_000, false),
        new("en_US-amy-medium",          "Amy",           "English (US)", "en", "en_US", "amy",          "medium", 63_500_000, false),
        new("en_US-amy-low",             "Amy LQ",        "English (US)", "en", "en_US", "amy",          "low",    63_000_000, false),
        new("en_US-danny-low",           "Danny",         "English (US)", "en", "en_US", "danny",        "low",    63_000_000, false),
        new("en_US-joe-medium",          "Joe",           "English (US)", "en", "en_US", "joe",          "medium", 63_500_000, false),
        new("en_US-kusal-medium",        "Kusal",         "English (US)", "en", "en_US", "kusal",        "medium", 63_500_000, false),
        new("en_US-kristin-medium",      "Kristin",       "English (US)", "en", "en_US", "kristin",      "medium", 63_500_000, false),
        new("en_US-libritts-high",       "LibriTTS HQ",   "English (US)", "en", "en_US", "libritts",     "high",   75_000_000, false),
        new("en_US-hfc_male-medium",     "HFC Male",      "English (US)", "en", "en_US", "hfc_male",     "medium", 63_500_000, false),
        new("en_US-hfc_female-medium",   "HFC Female",    "English (US)", "en", "en_US", "hfc_female",   "medium", 63_500_000, false),
        // ── English (UK) ──────────────────────────────────────────────
        new("en_GB-alan-medium",         "Alan",          "English (UK)", "en", "en_GB", "alan",         "medium", 63_500_000, false),
        new("en_GB-alan-low",            "Alan LQ",       "English (UK)", "en", "en_GB", "alan",         "low",    63_000_000, false),
        new("en_GB-cori-medium",         "Cori",          "English (UK)", "en", "en_GB", "cori",         "medium", 63_500_000, false),
        new("en_GB-cori-high",           "Cori HQ",       "English (UK)", "en", "en_GB", "cori",         "high",   75_000_000, false),
        new("en_GB-jenny_dioco-medium",  "Jenny",         "English (UK)", "en", "en_GB", "jenny_dioco",  "medium", 63_500_000, false),
        new("en_GB-northern_english_male-medium", "Northern", "English (UK)", "en", "en_GB", "northern_english_male", "medium", 63_500_000, false),
        new("en_GB-semaine-medium",      "Semaine",       "English (UK)", "en", "en_GB", "semaine",      "medium", 63_500_000, false),
        new("en_GB-vctk-medium",         "VCTK",          "English (UK)", "en", "en_GB", "vctk",         "medium", 76_600_000, false),
        // ── German ────────────────────────────────────────────────────
        new("de_DE-thorsten-medium",     "Thorsten",      "Deutsch",      "de", "de_DE", "thorsten",     "medium", 63_500_000, false),
        new("de_DE-thorsten-high",       "Thorsten HQ",   "Deutsch",      "de", "de_DE", "thorsten",     "high",   75_000_000, false),
        new("de_DE-thorsten-low",        "Thorsten LQ",   "Deutsch",      "de", "de_DE", "thorsten",     "low",    63_000_000, false),
        new("de_DE-thorsten_emotional-medium", "Thorsten Emotional", "Deutsch", "de", "de_DE", "thorsten_emotional", "medium", 63_500_000, false),
        new("de_DE-eva_k-x_low",         "Eva",           "Deutsch",      "de", "de_DE", "eva_k",        "x_low",  20_600_000, false),
        new("de_DE-mls-medium",          "MLS Multi",     "Deutsch",      "de", "de_DE", "mls",          "medium", 76_600_000, false),
        new("de_DE-karlsson-low",        "Karlsson",      "Deutsch",      "de", "de_DE", "karlsson",     "low",    63_000_000, false),
        new("de_DE-kerstin-low",         "Kerstin",       "Deutsch",      "de", "de_DE", "kerstin",      "low",    63_000_000, false),
        new("de_DE-pavoque-low",         "Pavoque",       "Deutsch",      "de", "de_DE", "pavoque",      "low",    63_000_000, false),
        new("de_DE-ramona-low",          "Ramona",        "Deutsch",      "de", "de_DE", "ramona",       "low",    63_000_000, false),
        // ── Dutch (Netherlands) ───────────────────────────────────────
        new("nl_NL-alex-medium",         "Alex",          "Nederlands",   "nl", "nl_NL", "alex",         "medium", 63_500_000, false),
        new("nl_NL-mls-medium",          "MLS Multi",     "Nederlands",   "nl", "nl_NL", "mls",          "medium", 76_600_000, false),
        new("nl_NL-mls_5809-low",        "MLS 5809",      "Nederlands",   "nl", "nl_NL", "mls_5809",     "low",    63_000_000, false),
        new("nl_NL-mls_7432-low",        "MLS 7432",      "Nederlands",   "nl", "nl_NL", "mls_7432",     "low",    63_000_000, false),
        new("nl_NL-pim-medium",          "Pim",           "Nederlands",   "nl", "nl_NL", "pim",          "medium", 63_500_000, false),
        new("nl_NL-ronnie-medium",       "Ronnie",        "Nederlands",   "nl", "nl_NL", "ronnie",       "medium", 63_500_000, false),
        // ── Dutch (Belgium / Flemish) ─────────────────────────────────
        new("nl_BE-nathalie-medium",     "Nathalie",      "Vlaams",       "nl", "nl_BE", "nathalie",     "medium", 63_200_000, false),
        new("nl_BE-nathalie-x_low",      "Nathalie LQ",   "Vlaams",       "nl", "nl_BE", "nathalie",     "x_low",  20_600_000, false),
        new("nl_BE-rdh-medium",          "RDH",           "Vlaams",       "nl", "nl_BE", "rdh",          "medium", 63_000_000, false),
        new("nl_BE-rdh-x_low",           "RDH LQ",        "Vlaams",       "nl", "nl_BE", "rdh",          "x_low",  20_600_000, false),
        // ── French ────────────────────────────────────────────────────
        new("fr_FR-siwis-medium",        "Siwis",         "Français",     "fr", "fr_FR", "siwis",        "medium", 63_500_000, false),
        new("fr_FR-siwis-low",           "Siwis LQ",      "Français",     "fr", "fr_FR", "siwis",        "low",    63_000_000, false),
        new("fr_FR-upmc-medium",         "UPMC",          "Français",     "fr", "fr_FR", "upmc",         "medium", 63_500_000, false),
        new("fr_FR-tom-medium",          "Tom",           "Français",     "fr", "fr_FR", "tom",          "medium", 63_500_000, false),
        new("fr_FR-gilles-low",          "Gilles",        "Français",     "fr", "fr_FR", "gilles",       "low",    63_000_000, false),
        new("fr_FR-mls-medium",          "MLS Multi",     "Français",     "fr", "fr_FR", "mls",          "medium", 76_600_000, false),
        new("fr_FR-mls_1840-low",        "MLS 1840",      "Français",     "fr", "fr_FR", "mls_1840",     "low",    63_000_000, false),
        // ── Spanish ───────────────────────────────────────────────────
        new("es_ES-davefx-medium",       "Dave",          "Español",      "es", "es_ES", "davefx",       "medium", 63_500_000, false),
        new("es_ES-sharvard-medium",     "Sharvard",      "Español",      "es", "es_ES", "sharvard",     "medium", 63_500_000, false),
        new("es_ES-mls_9972-low",        "MLS 9972",      "Español",      "es", "es_ES", "mls_9972",     "low",    63_000_000, false),
        new("es_ES-mls_10246-low",       "MLS 10246",     "Español",      "es", "es_ES", "mls_10246",    "low",    63_000_000, false),
        new("es_MX-ald-medium",          "Ald",           "Español (MX)", "es", "es_MX", "ald",          "medium", 63_500_000, false),
        // ── Italian ───────────────────────────────────────────────────
        new("it_IT-paola-medium",        "Paola",         "Italiano",     "it", "it_IT", "paola",        "medium", 63_511_038, false),
        new("it_IT-riccardo-x_low",      "Riccardo",      "Italiano",     "it", "it_IT", "riccardo",     "x_low",  28_130_791, false),
        // ── Polish (all five pass IsPiperCompatible, checked 2026-10-01) ──
        new("pl_PL-darkman-medium",      "Darkman",       "Polski",       "pl", "pl_PL", "darkman",      "medium", 63_200_000, false),
        new("pl_PL-gosia-medium",        "Gosia",         "Polski",       "pl", "pl_PL", "gosia",        "medium", 63_200_000, false),
        new("pl_PL-mc_speech-medium",    "MC Speech",     "Polski",       "pl", "pl_PL", "mc_speech",    "medium", 63_200_000, false),
        new("pl_PL-bass-high",           "Bass HQ",       "Polski",       "pl", "pl_PL", "bass",         "high",  114_200_000, false),
        new("pl_PL-mls_6892-low",        "MLS 6892",      "Polski",       "pl", "pl_PL", "mls_6892",     "low",    63_100_000, false),
        // ── Portuguese ────────────────────────────────────────────────
        new("pt_BR-faber-medium",        "Faber",         "Português (BR)", "pt", "pt_BR", "faber",      "medium", 63_500_000, false),
        // ── Russian ───────────────────────────────────────────────────
        new("ru_RU-irina-medium",        "Irina",         "Русский",      "ru", "ru_RU", "irina",        "medium", 63_500_000, false),
    };

    public VoiceManagerService()
    {
        _client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    /// <summary>
    /// Initialize with the user's voices folder (%LOCALAPPDATA%\PitCrew\Voices) and the folders of earlier versions that
    /// may still hold voices (only read; <see cref="TtsService.ResolveVoice"/> copies a voice over when it is used).
    /// </summary>
    public void Initialize(string voicesPath, IEnumerable<string>? legacyPaths = null)
    {
        _voicesPath = voicesPath;
        if (!Directory.Exists(_voicesPath))
            Directory.CreateDirectory(_voicesPath);
        _legacyPaths.Clear();
        if (legacyPaths != null) _legacyPaths.AddRange(legacyPaths.Where(Directory.Exists));
        RemoveKnownBrokenVoices();
        foreach (var tmp in Directory.GetFiles(_voicesPath, "*.onnx.tmp"))
        {
            try { File.Delete(tmp); } catch { }   // a conversion that was cut off
        }
    }

    /// <summary>
    /// Voices this app offered in a development build and that turned out to be unusable with the bundled Piper (see
    /// <see cref="IsPiperCompatible"/>). Whoever downloaded them has 180 MB of files that never make a sound.
    /// </summary>
    private static readonly string[] KnownBrokenVoices = { "it_IT-serena-medium", "it_IT-serena-high" };

    private void RemoveKnownBrokenVoices()
    {
        foreach (var id in KnownBrokenVoices)
        {
            try
            {
                foreach (var ext in new[] { ".onnx", ".onnx.json" })
                {
                    var path = Path.Combine(_voicesPath, id + ext);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VoiceMgr] Could not remove {id}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Piper's front end reads one codepoint per phoneme: piper.exe of 2023 that the app used to ship, and sherpa-onnx's
    /// that it uses now. Newer voices, Italian Serena and the Korean voice among them, write a diphthong as a single symbol
    /// ("aɪ"); piper.exe died on them with "is not a single codepoint" (two silent Italian voices in the second real drive),
    /// and sherpa-onnx does not offer them either. Supertonic speaks both languages.
    /// </summary>
    public static bool IsPiperCompatible(string configJson, out string reason)
    {
        reason = "";
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.TryGetProperty("phoneme_id_map", out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in map.EnumerateObject())
                {
                    if (entry.Name.EnumerateRunes().Skip(1).Any())
                    {
                        reason = $"phoneme \"{entry.Name}\" is more than one codepoint";
                        return false;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not readable: leave it to Piper to say.
        }
        return true;
    }

    private static readonly ConcurrentDictionary<string, (long Stamp, bool Ok)> UsableCache = new();

    /// <summary>
    /// Can this installed Piper voice be used? Judged by the .onnx.json next to it; without one it cannot be converted for
    /// sherpa-onnx (<see cref="PiperVoiceConverter"/>), so no. The answer is kept per file (size and time), reading a few
    /// KB once.
    /// </summary>
    public static bool IsInstalledVoiceUsable(string onnxPath)
    {
        try
        {
            var configPath = onnxPath + ".json";
            if (!File.Exists(configPath)) return false;
            var info = new FileInfo(configPath);
            long stamp = info.Length ^ info.LastWriteTimeUtc.Ticks;
            if (UsableCache.TryGetValue(configPath, out var known) && known.Stamp == stamp) return known.Ok;

            bool ok = IsPiperCompatible(File.ReadAllText(configPath), out _);
            UsableCache[configPath] = (stamp, ok);
            return ok;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Get list of installed Piper voice IDs (scan .onnx files in the voices folder and in an earlier version's folder).
    /// Supertonic's voices are always there and not in this list.
    /// </summary>
    public List<string> GetInstalledVoiceIds()
    {
        if (string.IsNullOrEmpty(_voicesPath) || !Directory.Exists(_voicesPath))
            return new List<string>();

        return new[] { _voicesPath }.Concat(_legacyPaths)
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.GetFiles(dir, "*.onnx"))
            .Where(IsInstalledVoiceUsable)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(f => !string.IsNullOrEmpty(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    /// <summary>A voice the coaches can use right now: a Supertonic voice, or an installed Piper voice.</summary>
    public bool IsAvailable(string voiceId) =>
        SpeechEngine.IsSupertonic(voiceId) || GetInstalledVoiceIds().Contains(voiceId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Get all voices for a language family (e.g. "nl", "en", "de") with installed status: Supertonic's first (they speak
    /// it, built in), then the curated Piper voices of that language, then installed voices from other languages.
    /// </summary>
    public List<VoiceListItem> GetVoicesForLanguage(string langFamily)
    {
        var installed = GetInstalledVoiceIds();
        var result = new List<VoiceListItem>();

        if (SpeechEngine.SupertonicLanguages.Contains(langFamily))
            result.AddRange(SupertonicVoices.Select(v => new VoiceListItem { Info = v, IsInstalled = true }));

        // Then: the Piper voices for the requested language
        var langVoices = CuratedVoices
            .Where(v => v.Family == langFamily)
            .Select(v => new VoiceListItem { Info = v, IsInstalled = installed.Contains(v.Id) })
            .OrderByDescending(v => v.IsInstalled)               // installed first
            .ThenByDescending(v => v.Info.Quality == "high")     // then high quality
            .ThenByDescending(v => v.Info.Quality == "medium")   // then medium
            .ThenBy(v => v.Info.Name)
            .ToList();
        result.AddRange(langVoices);

        // Then: voices made in the Voice Lab or shared by the community, in this language (their name is in their
        // config), and after them installed voices from other languages (user may have custom voices)
        var otherInstalled = installed
            .Where(id => !CuratedVoices.Any(v => v.Id == id && v.Family == langFamily))
            .Select(id =>
            {
                var curated = CuratedVoices.FirstOrDefault(v => v.Id == id);
                if (curated != null)
                    return new VoiceListItem { Info = curated, IsInstalled = true };
                // Custom imported voice — create minimal info
                return new VoiceListItem { Info = CustomVoiceInfo(id), IsInstalled = true };
            })
            .OrderByDescending(v => v.Info.Family == langFamily)
            .ToList();

        if (otherInstalled.Any())
            result.AddRange(otherInstalled);

        return result;
    }

    /// <summary>
    /// A voice that is not in the curated list. A Voice Lab or community voice (nl_NL-pitcrew_andre-medium,
    /// nl_NL-community_12-medium) has its language in its id and its name in its config ("pitcrew": {"name": ...}).
    /// </summary>
    private VoiceInfo CustomVoiceInfo(string id)
    {
        var name = id;
        var family = "";
        if (id.Contains("-pitcrew_", StringComparison.Ordinal) || id.Contains("-community_", StringComparison.Ordinal))
        {
            family = id.Split('_', '-')[0];
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_voicesPath, id + ".onnx.json")));
                if (doc.RootElement.TryGetProperty("pitcrew", out var meta) && meta.TryGetProperty("name", out var n)
                    && n.GetString() is { Length: > 0 } label)
                    name = label;
            }
            catch { }
        }
        return new VoiceInfo(id, name, "Custom", family, "", "", "", 0, false);
    }

    /// <summary>
    /// Build download URL for a voice model file
    /// Pattern: {base}/{family}/{langcode}/{name}/{quality}/{id}.onnx
    /// </summary>
    private string BuildDownloadUrl(VoiceInfo voice, string extension)
    {
        // URL: https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/en/en_US/lessac/medium/en_US-lessac-medium.onnx
        return $"{BaseUrl}/{voice.Family}/{voice.LangCode}/{voice.ModelName}/{voice.Quality}/{voice.Id}{extension}";
    }

    /// <summary>
    /// Download a voice model (.onnx + .onnx.json) with progress reporting
    /// </summary>
    public async Task<bool> DownloadVoiceAsync(string voiceId, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var voice = CuratedVoices.FirstOrDefault(v => v.Id == voiceId);
        if (voice == null)
        {
            Debug.WriteLine($"[VoiceMgr] Unknown voice: {voiceId}");
            return false;
        }

        if (string.IsNullOrEmpty(_voicesPath))
        {
            Debug.WriteLine("[VoiceMgr] Voices path not initialized");
            return false;
        }

        try
        {
            // The config first (small, a few KB): a voice the bundled Piper cannot load is refused before 60 MB come in.
            var jsonUrl = BuildDownloadUrl(voice, ".onnx.json");
            var jsonPath = Path.Combine(_voicesPath, $"{voice.Id}.onnx.json");
            Debug.WriteLine($"[VoiceMgr] Downloading {jsonUrl}");

            progress?.Report(0);
            if (!await DownloadFileAsync(jsonUrl, jsonPath, null, ct))
                return false;
            if (!IsPiperCompatible(File.ReadAllText(jsonPath), out var reason))
            {
                Debug.WriteLine($"[VoiceMgr] {voiceId} cannot be used with this Piper: {reason}");
                LastError = reason;
                CleanupPartialDownload(voiceId);
                return false;
            }

            // The model itself (large, ~60MB)
            var onnxUrl = BuildDownloadUrl(voice, ".onnx");
            var onnxPath = Path.Combine(_voicesPath, $"{voice.Id}.onnx");
            Debug.WriteLine($"[VoiceMgr] Downloading {onnxUrl}");

            if (!await DownloadFileAsync(onnxUrl, onnxPath, progress, ct))
            {
                // No model, no use for the config either
                try { File.Delete(jsonPath); } catch { }
                return false;
            }

            if (!PiperVoiceConverter.EnsureConverted(onnxPath, out var error))
            {
                Debug.WriteLine($"[VoiceMgr] {voiceId} could not be converted: {error}");
                LastError = error;
                CleanupPartialDownload(voiceId);
                return false;
            }

            progress?.Report(100);
            Debug.WriteLine($"[VoiceMgr] Voice {voiceId} downloaded successfully");
            return true;
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine($"[VoiceMgr] Download cancelled: {voiceId}");
            // Clean up partial files
            CleanupPartialDownload(voiceId);
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceMgr] Download error: {ex.Message}");
            CleanupPartialDownload(voiceId);
            return false;
        }
    }

    private async Task<bool> DownloadFileAsync(string url, string destPath, IProgress<int>? progress, CancellationToken ct)
    {
        using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            Debug.WriteLine($"[VoiceMgr] HTTP {response.StatusCode} for {url}");
            return false;
        }

        var totalBytes = response.Content.Headers.ContentLength ?? -1;
        long downloadedBytes = 0;

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);

        var buffer = new byte[81920];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
            downloadedBytes += bytesRead;

            if (progress != null && totalBytes > 0)
            {
                var percent = (int)(downloadedBytes * 95 / totalBytes); // Reserve 5% for json download
                progress.Report(Math.Min(percent, 95));
            }
        }

        return true;
    }

    /// <summary>
    /// Import a Piper voice the user has (.onnx with its .onnx.json next to it): copied into the voices folder and
    /// converted. False with <see cref="LastError"/> set when it cannot be used; nothing is left behind then.
    /// </summary>
    public bool ImportVoice(string sourceOnnx, out string voiceId)
    {
        voiceId = Path.GetFileNameWithoutExtension(sourceOnnx);
        LastError = "";
        var jsonSource = sourceOnnx + ".json";
        if (!File.Exists(jsonSource))
        {
            LastError = $"{Path.GetFileName(jsonSource)} is missing next to the model";
            return false;
        }
        if (!IsPiperCompatible(File.ReadAllText(jsonSource), out var reason))
        {
            LastError = reason;
            return false;
        }

        var destPath = Path.Combine(_voicesPath, Path.GetFileName(sourceOnnx));
        try
        {
            File.Copy(jsonSource, destPath + ".json", overwrite: true);
            File.Copy(sourceOnnx, destPath, overwrite: true);
            if (PiperVoiceConverter.EnsureConverted(destPath, out var error)) return true;
            LastError = error;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        CleanupPartialDownload(voiceId);
        return false;
    }

    private void CleanupPartialDownload(string voiceId)
    {
        foreach (var name in new[] { $"{voiceId}.onnx", $"{voiceId}.onnx.json", $"{voiceId}.tokens.txt", $"{voiceId}.onnx.tmp" })
        {
            try
            {
                var path = Path.Combine(_voicesPath, name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Information about a Piper voice model
/// </summary>
public record VoiceInfo(
    string Id,           // e.g. "en_US-lessac-medium"
    string Name,         // e.g. "Lessac"
    string Language,     // e.g. "English (US)"
    string Family,       // e.g. "en" (for URL path)
    string LangCode,     // e.g. "en_US" (for URL path)
    string ModelName,    // e.g. "lessac" (for URL path)
    string Quality,      // e.g. "medium" (for URL path)
    long SizeBytes,      // approximate download size
    bool PreInstalled    // included in installer
);

/// <summary>
/// Voice list item with installed status
/// </summary>
public class VoiceListItem
{
    public VoiceInfo Info { get; set; } = null!;
    public bool IsInstalled { get; set; }

    public string DisplayName => $"{Info.Name} ({Info.Language}) [{Info.Quality}]";
}
