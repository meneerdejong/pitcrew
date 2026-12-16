using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Talking back to the coaches on the voice-note button (22 October 2026): a short note is heard by Whisper
/// (<see cref="SpeechRecognizer"/>) and, when it is a question or a command (<see cref="TalkBack"/>), a coach answers. The
/// note is kept either way. Needs the speech model (a download of its own) and a language the commands are written for.
///
/// Where the button talks to is one choice in the Sound tab since 30 October 2026 (MainWindow.VoiceRoute.cs, the routes since
/// 10 November 2026). "Hey Jack" always goes to the coaches.
/// </summary>
public partial class MainWindow
{
    private readonly SpeechRecognizer _speechRecognizer = new() { ReleaseAfterUse = true };
    private CancellationTokenSource? _talkBackDownload;

    private static readonly string[] Coaches = { "Jack", "Carlo", "Fred" };

    /// <summary>From StartVoiceNotes.</summary>
    private void StartTalkBack()
    {
        _speechRecognizer.OnDiagnostic += m => LogAction("TalkBack", m);
        _voiceNotes.Listener = ListenToNote;
        // Whisper loads while the driver is still talking (for the game's chat too) (half a second for base, more for small in French and Korean), not
        // after the button is let go; after a change of language, the model of the new one.
        _voiceNotes.OnRecordingChanged += (s, recording) =>
        {
            var lang = L.Lang;
            if (recording && (TalkBackReady || _talkRoute == TalkRoute.GameChat && _speechRecognizer.IsInstalled(lang)) && !_speechRecognizer.IsLoaded(lang))
                Task.Run(() => _speechRecognizer.Load(lang));
        };
    }

    /// <summary>Whisper can hear this language: its model is there and the commands are written for it.</summary>
    private bool SpeechModelReady => TalkBack.Understands(L.Lang) && _speechRecognizer.IsInstalled(L.Lang);

    private bool TalkBackReady => _talkRoute == TalkRoute.Coaches && SpeechModelReady;

    /// <summary>A short note, on a worker thread: what it says, and the coach's answer if it asks something.</summary>
    private VoiceNoteHeard? ListenToNote(float[] samples, int rate, VoiceNoteContext? context)
    {
        // The game's own chat: the message, or the yes or no to it (MainWindow.GameChat.cs)
        if (_talkRoute == TalkRoute.GameChat && context?.WokenBy == null) return GameChatHeard(samples, rate);
        // "Hey Carlo" is for the coaches whatever the button is set to
        if (!SpeechModelReady || (_talkRoute != TalkRoute.Coaches && context?.WokenBy == null)) return null;
        string lang = L.Lang;
        string heard = _speechRecognizer.Transcribe(samples, rate, lang);
        if (heard.Length == 0) return null;
        // A note a wake word started: the wake phrase as Whisper wrote it goes ("Hekarlo", "Ej Jack"), and its coach is the one
        // spoken to ("hey Carlo" ... "how much fuel?"), unless what is left names another one first
        if (context?.WokenBy is { } woken)
        {
            string rest = WakePhraseOf(woken) is { } own ? TalkBack.WithoutPhrase(heard, own) : TalkBack.WithoutWakePhrase(heard, woken, lang);
            heard = rest.Length == 0 ? woken : TalkBack.CoachSpokenTo(rest, lang) == null ? $"{woken}, {rest}" : rest;
        }
        var request = TalkBack.Understand(heard, lang);
        string? answered = null;
        string? named = null;
        // A question for Carlo's own answers that they would miss: put to Jack or Fred, or asked out of the car, where Carlo
        // can only say "ask me on track" ("Fred, wat is het weer in Groningen vandaag?" got the track's weather from Carlo,
        // 24 October 2026). With the AI on, the coach asked answers it with the AI.
        if (request is { ForCarlo: true } carloQuestion && AiTalkBackOn
            && (carloQuestion.Coach is "Jack" or "Fred" || !Dispatcher.Invoke(() => _coachingEngine.InCarForTalkBack)))
        {
            named = carloQuestion.Coach.Length > 0 ? carloQuestion.Coach : "Carlo";
            request = null;
        }
        // Anything the rules have no answer for: the AI, when there is one and it may (the note is kept either way)
        else if (request == null && AiTalkBackOn) named = TalkBack.AiQuestion(heard, lang);
        if (named != null)
        {
            string last = context?.RecentLines.LastOrDefault()?.Coach ?? "";
            string coach = Dispatcher.Invoke(() => _coachingEngine.AnswererFor(named, last));
            if (coach.Length > 0)
            {
                answered = $"asked the AI as {coach}";
                // Codex and Antigravity take 10 to 30 s (a run per question): the coach says so first, so the press isn't met with silence
                if (AiModelCatalog.IsCli(_aiChatService.Provider)) Dispatcher.Invoke(() => _coachingEngine.SayTalkLine(coach, "talk_ai_wait"));
                _ = AnswerWithAiAsync(heard, coach);
            }
        }
        try
        {
            // The coaching engine runs on the UI thread with the telemetry tick: the answer too, not beside it on this worker.
            if (request != null) answered = Dispatcher.Invoke(() => Answer(request, context));
        }
        catch (Exception ex)
        {
            LogAction("TalkBack", $"answer failed: {ex.Message}");
        }
        LogAction("TalkBack", $"\"{heard}\" -> {(request == null ? "note" : $"{request.Ask} {request.Coach}{(request.Everyone ? "everyone" : "")}")}"
                              + (answered == null ? (request == null ? "" : ", nobody answered") : $", {answered}"));
        return new VoiceNoteHeard(heard, answered);
    }

    /// <summary>The AI may answer talk-back questions: the switch on and a provider set. Codex too since 24 October 2026: the
    /// owner set it up and asked through the button, and got only notes; it is slow (a run per question), so the coach says
    /// he is on it first (talk_ai_wait).</summary>
    private bool AiTalkBackOn => _aiChatService.TalkBackAi && _aiChatService.IsConfigured;

    /// <summary>A talk-back answer later than this is about a moment long gone: not said (a Codex run can take half a minute).</summary>
    private const double TalkBackAiSeconds = 45;

    /// <summary>
    /// A talk-back question for the AI, answered in the coach's voice: the coach's tools on the live session (or the latest one,
    /// in the menu), a short answer, the number guard on, nothing kept in the coach's chat history. Silent when it fails or
    /// comes too late (the note is kept).
    /// </summary>
    private async Task AnswerWithAiAsync(string question, string coach)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_profileSync.ProfileToken);
        limit.CancelAfter(TimeSpan.FromSeconds(TalkBackAiSeconds));
        try
        {
            // Real racing (the last F1 race, Fred & Ed's commentary on it) from PitCrew's own reports (MainWindow.RealRaceContext)
            string lang = L.Lang;
            var context = await Dispatcher.InvokeAsync(() => RealRaceContextAsync(coach, question)).Task.Unwrap();
            var reply = await _aiChatService.ChatWithToolsAsync(coach,
                L.Get("chat.radio_question", question) + "\n\n" + AiChatService.LanguageInstruction(lang),
                AiCoachTools.For(coach, _currentSessionId), answerTokens: 160, context: context, ct: limit.Token, remember: false);
            limit.Token.ThrowIfCancellationRequested();
            string text = reply.Failed ? "" : TalkBack.FirstSentences(reply.Text, 2);
            bool inLang = text.Length == 0 || PitCrewSharp.Services.Ai.SpokenLineCheck.InLanguage(text, lang);
            bool said = text.Length > 0 && inLang && Dispatcher.Invoke(() => _coachingEngine.SayAnswer(text, coach));
            LogAction("TalkBack", $"AI as {coach}: {reply.Rounds} rounds, tools {string.Join(" ", reply.Calls.Select(c => c.Name))}"
                + (reply.Unbacked.Count > 0 ? $", number guard left out {string.Join(" ", reply.Unbacked)}" : "")
                + (!inLang ? $", refused (not in {lang}): \"{text}\"" : "")
                + (reply.Failed ? $", failed: {reply.Text}" : said ? $", said \"{text}\"" : ", not said"));
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            LogAction("TalkBack", $"AI as {coach}: no answer within {TalkBackAiSeconds:0} s, not said");
        }
        catch (Exception ex)
        {
            LogAction("TalkBack", $"AI answer failed: {ex.Message}");
        }
    }

    /// <summary>Who answered and how ("Fuel by Carlo"), or null when nobody did (then it is only a note).</summary>
    private string? Answer(TalkBackRequest r, VoiceNoteContext? context)
    {
        // Talking with the coaches (TalkBack.Chat): Fred on the race, Jack on the driving, and what anyone says back to thanks,
        // a radio check or a feeling (the coach named, else the one heard last)
        if (r.Ask == TalkBackAsk.RaceStatus || r.Ask is (TalkBackAsk.Leader or TalkBackAsk.FastestLap) && r.Coach == "Fred")
            return _coachingEngine.AskFred(r) is { Length: > 0 } fred ? $"{r.Ask} by Fred" : null;
        if (TalkBack.ForJack(r.Ask) && r.Ask != TalkBackAsk.Gear)
            return _coachingEngine.AskJack(r) is { Length: > 0 } jack ? $"{r.Ask} by Jack" : null;
        if (r.Ask == TalkBackAsk.MuteThat)
            return _coachingEngine.MuteLast(r.Coach) is { Length: > 0 } ? "MuteThat answered" : null;
        if (TalkBack.IsReaction(r.Ask))
        {
            string last = context?.RecentLines.LastOrDefault()?.Coach ?? "";
            return _coachingEngine.React(r, last) is { Length: > 0 } said ? $"{r.Ask} answered" : null;
        }
        if (r.ForCarlo)
            return _coachingEngine.AnswerQuestion(r.Ask).Length > 0 ? $"{r.Ask} by Carlo" : null;
        // What the car's setup can do, said in its setup screen: Carlo takes it, whoever was named
        if (r.Ask == TalkBackAsk.SetupFact && r.Setup is { } fact)
            return _coachingEngine.TellSetup(fact).Length > 0 ? "Setup by Carlo" : null;
        // What the race will be like: into Carlo's race plan, whoever was named
        if (r.Ask == TalkBackAsk.RaceInfo && r.Race is { } race) return TellCarloRace(race);
        // Another corner to practise, traffic in the way, the gear: Jack takes it, whoever was named
        if (r.Ask is TalkBackAsk.Corner or TalkBackAsk.Traffic or TalkBackAsk.NoTraffic or TalkBackAsk.Gear)
            return _coachingEngine.TellJack(r) is { Length: > 0 } did ? $"{did} by Jack" : null;

        var lines = context?.RecentLines ?? new List<VoiceNoteLine>();
        switch (r.Ask)
        {
            case TalkBackAsk.Repeat:
            {
                // The last line before the button went down; of the coach named, if one was.
                var line = lines.LastOrDefault(l => l.Coach.Length > 0 && (r.Coach.Length == 0 || l.Coach == r.Coach));
                return line != null && _coachingEngine.SayAgain(line.Coach, line.Text) ? $"Repeat by {line.Coach}" : null;
            }
            case TalkBackAsk.Quiet:
            {
                // Named, everyone, or the coach who spoke last (his spotter calls go on: they are never quieted).
                var last = lines.LastOrDefault(l => l.Coach.Length > 0)?.Coach;
                var who = r.Everyone ? Coaches
                        : r.Coach.Length > 0 ? new[] { r.Coach }
                        : last is "Jack" or "Carlo" or "Fred" ? new[] { last }
                        : Coaches;
                var said = _coachingEngine.SetQuiet(who, quiet: true);
                return said.Length > 0 ? $"Quiet: {string.Join(", ", who)}" : null;
            }
            case TalkBackAsk.TalkAgain:
            {
                var who = r.Coach.Length > 0 && !r.Everyone ? new List<string> { r.Coach } : _coachingEngine.QuietCoaches();
                if (who.Count == 0) return null;
                var said = _coachingEngine.SetQuiet(who, quiet: false);
                return said.Length > 0 ? $"Talk again: {string.Join(", ", who)}" : null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// The download button and the line under it: installed, downloading, or not for this language. Of the model for the
    /// app's language (French and Korean have one of their own), so a change of language shows it again
    /// (RefreshLocalizedLabels).
    /// </summary>
    private void ShowTalkBackStatus()
    {
        if (TalkBackStatusText == null) return;
        int mb = (int)Math.Round(SpeechRecognizer.ModelFor(L.Lang).DownloadBytes / 1_000_000.0);
        bool installed = _speechRecognizer.IsInstalled(L.Lang);
        bool downloading = _talkBackDownload != null;
        TalkBackDownloadBtn.Content = L.Get("ui.talkback.download", mb);
        TalkBackDownloadBtn.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        TalkBackDownloadBtn.IsEnabled = !downloading;
        if (downloading) return;
        TalkBackStatusText.Text = !TalkBack.Understands(L.Lang) ? L.Get("ui.talkback.not_language")
                                : installed ? L.Get("ui.talkback.installed", mb)
                                : "";
    }

    private async void TalkBackDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_talkBackDownload != null) return;
        _talkBackDownload = new CancellationTokenSource();
        ShowTalkBackStatus();
        var progress = new Progress<double>(p => TalkBackStatusText.Text = L.Get("ui.talkback.downloading", (int)(p * 100)));
        string error = "";
        void Failed(string m) { if (m.StartsWith("download failed: ")) error = m["download failed: ".Length..]; }
        _speechRecognizer.OnDiagnostic += Failed;
        bool ok;
        try
        {
            string lang = L.Lang;
            LogAction("TalkBack", $"downloading Whisper {SpeechRecognizer.ModelFor(lang).Name} to {_speechRecognizer.FolderFor(lang)}");
            ok = await _speechRecognizer.DownloadAsync(lang, progress, _talkBackDownload.Token);
        }
        finally
        {
            _speechRecognizer.OnDiagnostic -= Failed;
            _talkBackDownload.Dispose();
            _talkBackDownload = null;
        }
        ShowTalkBackStatus();
        if (!ok) TalkBackStatusText.Text = L.Get("ui.talkback.failed", error);
        else ApplyWakeWord();   // switched on before the speech model was there
    }
}
