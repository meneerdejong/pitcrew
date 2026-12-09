using System.IO.Compression;
using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Manages coaching language packs: download, caching, and audio file lookup.
/// Each language pack contains translated coaching text templates and pre-recorded audio files.
/// </summary>
public class LanguagePackManager
{
    private string _basePath = "";
    private string _currentLang = "en";
    private readonly Dictionary<string, string> _audioIndex = new(); // "Jack_fuel_low_0" -> full path

    public event Action<string>? OnDiagnostic;

    /// <summary>The currently active language pack code (e.g., "en", "nl").</summary>
    public string CurrentLanguage => _currentLang;

    /// <summary>
    /// Initialize with the user data folder path.
    /// Language packs are stored under LanguagePacks/{lang}/audio/
    /// </summary>
    public void Initialize(string userDataPath)
    {
        _basePath = Path.Combine(userDataPath, "LanguagePacks");
        Directory.CreateDirectory(_basePath);
    }

    /// <summary>
    /// Set the active language for audio lookups.
    /// </summary>
    public void SetLanguage(string lang)
    {
        _currentLang = lang;
        BuildAudioIndex(lang);
    }

    /// <summary>
    /// Check if a language pack exists locally (has cached translations or audio).
    /// Checks both audio files on disk AND translation metadata in SQLite.
    /// </summary>
    public bool HasPack(string lang, LocalTelemetryStore? store = null)
    {
        // Check for audio files on disk
        var langDir = Path.Combine(_basePath, lang, "audio");
        if (Directory.Exists(langDir) && Directory.GetFiles(langDir, "*.wav").Length > 0)
            return true;

        // Check for translation metadata in SQLite (pack was downloaded but no audio available)
        if (store != null && store.GetLanguagePackVersion(lang) > 0)
            return true;

        return false;
    }

    /// <summary>
    /// Get the audio file path for a specific coaching response.
    /// Returns null if no pre-recorded audio exists.
    /// </summary>
    public string? GetAudioPath(string coach, string triggerType, int variantIndex)
    {
        var key = $"{coach}_{triggerType}_{variantIndex}";
        if (_audioIndex.TryGetValue(key, out var path) && File.Exists(path))
            return path;
        return null;
    }

    /// <summary>
    /// Build the audio file index for a language by scanning the audio directory.
    /// </summary>
    private void BuildAudioIndex(string lang)
    {
        _audioIndex.Clear();
        var audioDir = Path.Combine(_basePath, lang, "audio");
        if (!Directory.Exists(audioDir)) return;

        foreach (var file in Directory.GetFiles(audioDir, "*.wav"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            _audioIndex[name] = file;
        }

        OnDiagnostic?.Invoke($"LanguagePack: built audio index for {lang}, {_audioIndex.Count} files");
    }

    /// <summary>
    /// Download a language pack from the server (translations + audio ZIP).
    /// </summary>
    public async Task<bool> DownloadPackAsync(
        string lang,
        PitCrewApiClient apiClient,
        LocalTelemetryStore localStore,
        IProgress<(int percent, string status)>? progress,
        CancellationToken ct)
    {
        try
        {
            progress?.Report((5, L.Get("langpack.fetching_translations", lang)));

            // Step 1: Download translations JSON
            var translationsJson = await apiClient.GetTranslationsAsync(lang);
            if (translationsJson == null)
            {
                OnDiagnostic?.Invoke($"LanguagePack: failed to download translations for {lang}");
                return false;
            }

            // Parse translations
            var translations = new List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)>();
            int serverVersion = 1;

            if (translationsJson.Value.TryGetProperty("version", out var verEl))
                serverVersion = verEl.GetInt32();

            if (translationsJson.Value.TryGetProperty("translations", out var transArr))
            {
                foreach (var t in transArr.EnumerateArray())
                {
                    translations.Add((
                        t.GetProperty("coach").GetString() ?? "",
                        t.GetProperty("trigger_type").GetString() ?? "",
                        t.GetProperty("variant_index").GetInt32(),
                        t.GetProperty("response_text").GetString() ?? "",
                        t.TryGetProperty("is_static", out var s) && s.GetInt32() == 1,
                        t.TryGetProperty("has_audio", out var a) && a.GetInt32() == 1,
                        t.TryGetProperty("audio_filename", out var f) ? f.GetString() : null
                    ));
                }
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report((20, L.Get("langpack.translations_saved", translations.Count)));

            // Step 2: Save translations to local SQLite
            localStore.SaveTranslations(lang, translations);

            // Step 3: Download audio ZIP
            var audioDir = Path.Combine(_basePath, lang, "audio");
            Directory.CreateDirectory(audioDir);

            progress?.Report((30, L.Get("langpack.downloading_audio")));
            bool audioDownloaded = await apiClient.DownloadAudioPackAsync(
                lang, audioDir,
                new Progress<int>(p => progress?.Report((30 + (int)(p * 0.6), L.Get("langpack.downloading_audio_pct", p)))),
                ct);

            int audioCount = 0;
            if (audioDownloaded)
            {
                audioCount = Directory.GetFiles(audioDir, "*.wav").Length;
                OnDiagnostic?.Invoke($"LanguagePack: downloaded {audioCount} audio files for {lang}");
            }
            else
            {
                OnDiagnostic?.Invoke($"LanguagePack: no audio pack available for {lang}, using TTS fallback");
            }

            // Step 4: Update local metadata
            localStore.SetLanguagePackVersion(lang, serverVersion, audioCount);

            // Step 5: Build audio index
            BuildAudioIndex(lang);

            progress?.Report((100, L.Get("langpack.pack_ready", lang, translations.Count, audioCount)));
            return true;
        }
        catch (OperationCanceledException)
        {
            OnDiagnostic?.Invoke($"LanguagePack: download cancelled for {lang}");
            return false;
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"LanguagePack: download error for {lang}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Load cached language pack from local storage (no network needed).
    /// </summary>
    public bool LoadCachedPack(string lang, LocalTelemetryStore store)
    {
        var version = store.GetLanguagePackVersion(lang);
        if (version == 0) return false;

        var translations = store.GetTranslations(lang);
        if (translations.Count == 0) return false;

        _currentLang = lang;
        BuildAudioIndex(lang);
        OnDiagnostic?.Invoke($"LanguagePack: loaded cached {lang} pack v{version}, {translations.Count} translations, {_audioIndex.Count} audio");
        return true;
    }

    /// <summary>
    /// Check if a language pack update is available on the server.
    /// </summary>
    public async Task<(bool Available, int ServerVersion)> CheckForUpdateAsync(string lang, PitCrewApiClient apiClient, LocalTelemetryStore localStore)
    {
        try
        {
            var info = await apiClient.GetLanguagePackInfoAsync(lang);
            if (info == null) return (false, 0);

            int serverVersion = 1;
            if (info.Value.TryGetProperty("version", out var ver))
                serverVersion = ver.GetInt32();

            int localVersion = localStore.GetLanguagePackVersion(lang);
            return (serverVersion > localVersion, serverVersion);
        }
        catch
        {
            return (false, 0);
        }
    }

    /// <summary>
    /// Get list of locally cached language packs.
    /// </summary>
    public List<(string Lang, int Version, int AudioCount)> GetCachedPacks(LocalTelemetryStore store)
    {
        return store.GetCachedLanguagePacks()
            .Select(p => (p.Lang, p.Version, p.AudioCount))
            .ToList();
    }

    /// <summary>
    /// Delete a cached language pack (files + database entries).
    /// </summary>
    public void DeletePack(string lang, LocalTelemetryStore store)
    {
        store.DeleteLanguagePack(lang);

        var langDir = Path.Combine(_basePath, lang);
        if (Directory.Exists(langDir))
        {
            try { Directory.Delete(langDir, true); }
            catch { /* ignore cleanup errors */ }
        }

        if (_currentLang == lang)
        {
            _currentLang = "en";
            _audioIndex.Clear();
        }

        OnDiagnostic?.Invoke($"LanguagePack: deleted pack for {lang}");
    }
}
