using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// Piper is the default voice engine again (8 October 2026: Piper "just sounds better" than Supertonic). The coaches start
/// with the language's Piper voices (<see cref="TtsService.PreferredVoiceFor"/>), which are downloaded in the background;
/// until a voice is there the coach speaks with his Supertonic voice.
/// </summary>
public partial class MainWindow
{
    private bool _downloadingCoachVoices;

    /// <summary>
    /// Once per profile: coaches that still have the Supertonic voice PitCrew gave them get the language's Piper voice.
    /// A voice the user picked stays. New profiles go through here too (their coaches start on Supertonic).
    /// </summary>
    private void MoveToPiperDefaultsOnce(string lang)
    {
        try
        {
            string marker = Path.ChangeExtension(_aiSettingsPath, ".piper-default");
            if (!File.Exists(marker))
            {
                int moved = 0;
                foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
                {
                    if (!_ttsService.Voices.TryGetValue(coach, out var settings)) continue;
                    if (settings.ModelFile != TtsService.DefaultVoiceFor(coach)) continue;   // the user's own choice
                    string preferred = TtsService.PreferredVoiceFor(coach, lang);
                    if (preferred == settings.ModelFile) continue;
                    float pitch = settings.Pitch;
                    _ttsService.SetCoachVoice(coach, preferred, settings.Speed);
                    _ttsService.Voices[coach].Pitch = pitch;
                    moved++;
                }
                File.WriteAllText(marker, DateTime.Now.ToString("s"));
                if (moved > 0)
                {
                    LogAction("Voice", $"{moved} coaches moved from their Supertonic voice to the {lang} Piper default");
                    _ = _aiChatService.SaveSettingsAsync(_aiSettingsPath, GetCurrentCoachVoices());
                }
            }

            // Ensure no coach is stuck with a Piper voice from a different language family than the active coaching language
            int mismatched = 0;
            foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            {
                if (!_ttsService.Voices.TryGetValue(coach, out var settings)) continue;
                if (SpeechEngine.IsSupertonic(settings.ModelFile)) continue;
                if (settings.ModelFile.StartsWith(TtsService.LanguageFamily(lang) + "_", StringComparison.OrdinalIgnoreCase)) continue;
                string preferred = TtsService.PreferredVoiceFor(coach, lang);
                if (preferred == settings.ModelFile) continue;
                float pitch = settings.Pitch;
                _ttsService.SetCoachVoice(coach, preferred, settings.Speed);
                _ttsService.Voices[coach].Pitch = pitch;
                mismatched++;
            }
            if (mismatched > 0)
            {
                LogAction("Voice", $"{mismatched} coaches switched from another language's Piper voice to {lang}");
                _ = _aiChatService.SaveSettingsAsync(_aiSettingsPath, GetCurrentCoachVoices());
            }
        }
        catch (Exception ex)
        {
            LogAction("Voice", $"Piper defaults: {ex.Message}");
        }
        _ = DownloadMissingCoachVoicesAsync();
    }

    /// <summary>Download the coaches' Piper voices that are not installed yet, one after the other, in the background.</summary>
    private async Task DownloadMissingCoachVoicesAsync()
    {
        if (_downloadingCoachVoices || _voiceManager == null) return;
        _downloadingCoachVoices = true;
        try
        {
            var missing = _ttsService.Voices.Values
                .Select(v => v.ModelFile)
                .Where(m => !SpeechEngine.IsSupertonic(m))
                .Select(m => Path.GetFileNameWithoutExtension(m))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => !_voiceManager.IsAvailable(id)
                             && VoiceManagerService.CuratedVoices.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var id in missing)
            {
                LogAction("VoiceDownload", $"Downloading coach voice {id}");
                bool ok = await _voiceManager.DownloadVoiceAsync(id);
                LogAction("VoiceDownload", ok ? $"Downloaded {id}" : $"Failed to download {id}");
            }
        }
        catch (Exception ex)
        {
            LogAction("VoiceDownload", $"Error: {ex.Message}");
        }
        finally
        {
            _downloadingCoachVoices = false;
        }
    }
}
