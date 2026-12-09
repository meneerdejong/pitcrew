using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

/// <summary>A continuous 24-hour broadcast through the real tracker, commentary, language data and AI scheduler.</summary>
static class EnduranceChecks
{
    public static int Run()
    {
        LocalizationService.Instance.SetLanguage("nl");
        var lines = new ResponseManager();
        lines.SetLanguage("nl");
        double seconds = 0;
        var epoch = new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);
        var air = new Air(() => seconds);
        var tracker = new ParticipantTracker { Clock = () => epoch.AddSeconds(seconds) };
        var commentary = new RaceCommentary(lines, air, 7)
        {
            Clock = () => epoch.AddSeconds(seconds), ReplayViewing = true,
        };
        commentary.Attach(tracker);
        tracker.StartSession(5000, true);
        var requests = new List<(double At, CalmMoments.RaceFacts Facts)>();
        commentary.AiColour = (_, facts, _) =>
        {
            requests.Add((seconds, facts));
            return Task.FromResult<string?>($"{facts.Cars[0].Name} leidt. De strijd gaat verder.");
        };
        TelemetryData Frame(bool clock = true)
        {
            var participants = Enumerable.Range(0, 6).Select(i =>
            {
                double distance = Math.Max(0, seconds * 50 - i * 600);
                return new ParticipantData
                {
                    IsActive = true, Name = "Driver " + (char)('A' + i), CarClass = i < 3 ? "GT3" : "GT4",
                    RacePosition = i + 1, LapsCompleted = (int)(distance / 5000), CurrentLap = (int)(distance / 5000) + 1,
                    CurrentLapDistance = (float)(distance % 5000), Speed = 50, RaceState = RaceState.Racing,
                    LastLapTime = distance > 5000 ? 100 : 0, FastestLapTime = distance > 5000 ? 100 : 0,
                };
            }).ToArray();
            return new TelemetryData
            {
                GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
                ViewingOtherCar = true, TrackName = "Spa", TrackLength = 5000,
                SessionDuration = clock ? 86400 : 0, SessionTimeRemaining = clock ? (float)(86400 - seconds) : 0,
                TrackTemp = seconds < 36000 ? 32 : 25, RainDensity = seconds is >= 20000 and < 30000 ? 0.5f : 0,
                Participants = participants,
            };
        }
        commentary.StartSession(Frame(), "Automobilista 2", quietIntro: true);
        for (seconds = 0; seconds < 86400; seconds++)
        {
            var t = Frame();
            tracker.Update(t);
            commentary.Observe(t);
            commentary.SpeakNext();
        }
        int failed = 0, passed = 0;
        void Check(bool ok, string what)
        {
            if (ok) { passed++; Console.WriteLine("PASS " + what); }
            else { failed++; Console.WriteLine("FAIL " + what); }
        }
        Check(requests.Count > 80 && requests.Any(r => r.At > 23 * 3600), "AI narration continues into hour 24");
        Check(requests.All(r => requests.Count(x => x.At > r.At - 3600 && x.At <= r.At) <= 8), "at most eight AI requests in every rolling hour");
        Check(air.Lines.Count(l => l.Trigger == "endurance_hour") >= 22, "hour milestones through a full endurance race");
        Check(air.Lines.Count(l => l.Trigger == "endurance_final_hour") == 1 && air.Lines.Count(l => l.Trigger == "endurance_final_quarter") == 1,
            "closing phases occur once each and do not declare a winner");
        Check(air.Lines.Any(l => l.Trigger == "endurance_stint" && l.At > 23 * 3600), "offline changing race stories continue in hour 24");
        Check(air.Lines.Count(l => l.Trigger == "endurance_track_cooling") == 1, "temperature change gets one measured follow-up");
        Check(requests.All(r => r.Facts.Replay && r.Facts.RecentEvents.Count <= 48 && r.Facts.RecentCommentary.Count <= 12), "replay facts and race memory stay bounded");
        Check(requests.Any(r => r.Facts.RecentEvents.Any(e => e.Contains("checkpoint"))), "later AI commentary receives actual earlier developments");
        Check(air.Lines.All(l => !l.Text.Contains('{') && !l.Text.Contains('}')), "localized lines resolve every placeholder");
        var question = CalmMoments.ColourQuestion(requests.Last().Facts, "Fred");
        Check(question.Contains("REPLAY:") && question.Contains("RECENTLY SAID") && question.Contains("not prove an undercut"),
            "AI sees replay boundaries, repetition control and strategy uncertainty");

        // Joining another replay with no timer must not inherit hour 24, the old story or future outcomes.
        commentary.StartSession(Frame(clock: false), "Automobilista 2", quietIntro: true);
        var beforeReset = air.Lines.Count;
        commentary.Observe(Frame(clock: false));
        commentary.SpeakNext();
        Check(air.Lines.Skip(beforeReset).All(l => !l.Trigger.StartsWith("endurance_")), "a seek/new segment clears narrative and unknown clocks stay unknown");
        Console.WriteLine($"{passed} passed, {failed} failed; {requests.Count} AI requests, {air.Lines.Count} spoken lines over 24 simulated hours.");
        return failed == 0 ? 0 : 1;
    }

    private sealed class Air(Func<double> clock) : RaceCommentary.IAir
    {
        public readonly List<(double At, string Trigger, string Text)> Lines = new();
        private double _last = -999;
        public bool IsClear() => clock() - _last >= 8;
        public bool Say(string text, string persona, string trigger)
        {
            _last = clock();
            Lines.Add((clock(), trigger, text));
            return true;
        }
    }
}
