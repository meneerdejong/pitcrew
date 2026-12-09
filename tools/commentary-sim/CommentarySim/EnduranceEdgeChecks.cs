using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;

/// <summary>Real tracker/scheduler edge cases beyond the uninterrupted six-car endurance run.</summary>
static class EnduranceEdgeChecks
{
    public static int Run()
    {
        int failed = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}");
            if (!ok) failed++;
        }

        var coverage = new Fixture();
        coverage.Until(() => coverage.Requests.Count >= 2);
        Check(coverage.Requests.Count >= 2 && coverage.Requests.All(f =>
            new[] { "LMDh", "GT3", "GT4" }.All(cls =>
                f.Cars.Any(c => c.CarClass == cls && c.ClassPosition == 1)
                && f.Cars.Any(c => c.CarClass == cls && c.ClassPosition == 2))),
            "24-car AI snapshots include each class leader and challenger with the player leading overall");
        var extras = coverage.Requests.Select(f => f.Cars.Where(c => c.Position > 5 && c.ClassPosition > 2)
            .Select(c => c.Name).ToHashSet()).ToList();
        Check(extras.Count >= 2 && extras[0].Count > 0 && extras[1].Count > 0 && !extras[0].SetEquals(extras[1]),
            "successive AI snapshots rotate other drivers beyond the overall leaders");

        var late = new Fixture();
        var slowAnswer = new TaskCompletionSource<string?>();
        late.Answer = _ => slowAnswer.Task;
        late.Until(() => late.Requests.Count > 0);
        late.Seconds += 13;
        slowAnswer.SetResult("Deze oude momentopname mag niet klinken.");
        late.Tick();
        Check(late.Requests.Count > 0 && late.Log.Any(m => m.Contains("expired"))
            && late.Air.Lines.All(l => l.Trigger != "ai_colour"),
            "an already completed AI answer is rejected when first observed after its deadline");

        var delayed = new Fixture();
        delayed.Answer = _ =>
        {
            delayed.Air.Clear = false;
            return Task.FromResult<string?>("Dit oude verhaal mag de nieuwe gebeurtenis niet volgen.");
        };
        delayed.Until(() => delayed.Requests.Count > 0);
        delayed.Seconds += 0.1;
        delayed.Commentary.PostServerEvent(new RaceCommentary.ServerEvent("kicked", "Driver A00"));
        delayed.Air.Clear = true;
        delayed.Tick();
        delayed.Seconds += 14;
        delayed.Tick();
        Check(delayed.Requests.Count > 0 && delayed.Air.Lines.Any(l => l.Trigger == "race_director_kick")
            && delayed.Air.Lines.All(l => l.Trigger != "ai_colour"),
            "AI waiting for airtime cannot follow a newer race event with its old snapshot");

        var suspended = new Fixture();
        var previousAnswer = new TaskCompletionSource<string?>();
        CancellationToken previousToken = default;
        suspended.Answer = token => { previousToken = token; return previousAnswer.Task; };
        suspended.Until(() => suspended.Requests.Count > 0);
        suspended.Commentary.Suspend();
        previousAnswer.SetResult("Deze regel hoort bij de vorige replaypositie.");
        suspended.Seconds += 1;
        suspended.Tick();
        Check(suspended.Requests.Count > 0 && previousToken.IsCancellationRequested
            && suspended.Air.Lines.All(l => l.Trigger != "ai_colour"),
            "suspending replay cancels pending AI and ignores its eventual completion");
        return failed == 0 ? 0 : 1;
    }

    private sealed class Fixture
    {
        public double Seconds;
        private readonly DateTime _epoch = new(2000, 1, 1);
        private readonly ParticipantTracker _tracker;
        public readonly TestAir Air = new();
        public readonly RaceCommentary Commentary;
        public readonly List<CalmMoments.RaceFacts> Requests = new();
        public readonly List<string> Log = new();
        public Func<CancellationToken, Task<string?>> Answer = _ => Task.FromResult<string?>("Een nieuw perspectief op de wedstrijd.");

        public Fixture()
        {
            var responses = new ResponseManager();
            responses.SetLanguage("nl");
            _tracker = new ParticipantTracker { Clock = Now };
            _tracker.StartSession(5000, true);
            Commentary = new RaceCommentary(responses, Air, 11) { Clock = Now, ReplayViewing = true };
            Commentary.Attach(_tracker);
            Commentary.AiLog += Log.Add;
            Commentary.AiColour = (_, facts, token) => { Requests.Add(facts); return Answer(token); };
            Commentary.StartSession(Frame(), "AMS2", quietIntro: true);
        }

        private DateTime Now() => _epoch.AddSeconds(Seconds);
        public void Until(Func<bool> done)
        {
            while (!done() && Seconds < 1200)
            {
                Tick();
                if (done()) return;
                Seconds += 1;
            }
        }
        public void Tick()
        {
            var t = Frame();
            _tracker.Update(t);
            Commentary.Observe(t);
            Commentary.SpeakNext();
        }
        private TelemetryData Frame()
        {
            var participants = Enumerable.Range(0, 24).Select(i =>
            {
                double distance = 100000 + Seconds * 50 - i * 600;
                return new ParticipantData
                {
                    IsActive = true, Name = $"Driver A{i:00}", CarClass = i < 8 ? "LMDh" : i < 16 ? "GT3" : "GT4",
                    RacePosition = i + 1, LapsCompleted = (int)(distance / 5000), CurrentLap = (int)(distance / 5000) + 1,
                    CurrentLapDistance = (float)(distance % 5000), Speed = 50, RaceState = RaceState.Racing,
                    LastLapTime = 100, FastestLapTime = 100,
                };
            }).ToArray();
            return new TelemetryData
            {
                GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
                TrackName = "Spa", TrackLength = 5000, PlayerName = "Driver A00", Position = 1,
                Participants = participants, ViewingOtherCar = true, TrackTemp = 28,
                SessionDuration = 86400, SessionTimeRemaining = (float)(84400 - Seconds),
            };
        }
    }

    private sealed class TestAir : RaceCommentary.IAir
    {
        public bool Clear = true;
        public readonly List<(string Trigger, string Text)> Lines = new();
        public bool IsClear() => Clear;
        public bool Say(string text, string persona, string trigger)
        { Lines.Add((trigger, text)); return true; }
    }
}
