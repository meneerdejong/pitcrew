using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Replay;

/// <summary>Evidence and editable-template boundaries of the real solo commentator.</summary>
public static class ReplaySoloEdgeChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
            Console.WriteLine("PASS " + what); passed++;
        }
        static ResponseManager Lines()
        { var lines = new ResponseManager(); lines.SetLanguage("en"); return lines; }
        static TelemetryData Frame(float speed, float brake = 0, bool physics = true, bool inputs = true) => new()
        {
            GameState = GameState.IngameReplay, SessionState = SessionState.Test,
            TrackName = "Spa-Francorchamps", TrackLength = 7000, Speed = speed, Brake = brake,
            Replay = new ReplayTelemetry
            {
                Active = true, FocusId = "solo:car", VehicleTelemetryAvailable = physics,
                InputsAvailable = inputs, WheelTelemetryAvailable = inputs,
            },
        };

        // Balanced nonnumeric braces pass the current editor validation, but string.Format rejects them.
        // These must actually reach the production solo formatter, rather than being silently replaced by defaults.
        var brokenLines = Lines();
        var refused = brokenLines.SetUserTexts("Fred", "en", new Dictionary<string, List<string>>
        {
            ["replay_speed"] = new() { "SPEED {malformed}" },
            ["history_fact"] = new() { "HISTORY {malformed}" },
        });
        Check(refused.Count == 0 && brokenLines.GetRandomResponse("Fred", "replay_speed").Contains("{malformed}")
            && TrackHistory.Facts("Spa-Francorchamps", "", "en").Count > 0,
            "solo template regression uses a real accepted malformed user edit");
        var brokenAir = new TestAir(); var broken = new ReplaySoloCommentary(brokenLines, brokenAir);
        broken.Observe(Frame(50), 0);
        broken.Observe(Frame(50), 100);
        Check(brokenAir.Lines.Count == 0, "a malformed user speed template cannot crash or leak placeholders from solo commentary");
        broken.Observe(Frame(50, physics: false), 101);
        Check(brokenAir.Lines.Count == 0, "a malformed user history template cannot crash solo track-background commentary");

        var preciseLines = Lines();
        preciseLines.SetUserTexts("Fred", "en", new Dictionary<string, List<string>>
        {
            ["replay_speed"] = new() { "speed:{0}" }, ["replay_braking"] = new() { "brake:{0}" },
            ["history_fact"] = new(),
        });
        var gapAir = new TestAir(); var gap = new ReplaySoloCommentary(preciseLines, gapAir);
        gap.Observe(Frame(50), 0); // a valid 180 km/h before the source becomes unavailable
        gap.Observe(Frame(50, physics: false), 1);
        gap.Observe(Frame(20, 0.8f), 40);
        gap.Observe(Frame(15, 0.8f), 40.3);
        Check(gapAir.Lines.All(l => l.Trigger != "replay_braking"),
            "braking after an unavailable physics interval cannot use an old pre-braking speed");
        gap.Observe(Frame(60), 41); // fresh 216 km/h, after the unavailable segment
        gap.Observe(Frame(40, 0.8f), 42);
        gap.Observe(Frame(30, 0.8f), 42.3);
        Check(gapAir.Lines.Any(l => l.Trigger == "replay_braking" && l.Text == "brake:216"),
            "solo braking resumes with a fresh coherent pre-braking measurement");

        var inputGapAir = new TestAir(); var inputGap = new ReplaySoloCommentary(preciseLines, inputGapAir);
        inputGap.Observe(Frame(60), 0);
        inputGap.Observe(Frame(60, inputs: false), 1);
        inputGap.Observe(Frame(40, 0.8f), 40);
        inputGap.Observe(Frame(30, 0.8f), 40.3);
        Check(inputGapAir.Lines.All(l => l.Trigger != "replay_braking"),
            "returning pedal data does not pretend that an already held brake was just applied");

        var absentAir = new TestAir(); var absent = new ReplaySoloCommentary(preciseLines, absentAir);
        absent.Observe(Frame(100, 0, physics: false, inputs: true), 0);
        absent.Observe(Frame(100, 0.9f, physics: false, inputs: true), 40);
        absent.Observe(Frame(90, 0.9f, physics: false, inputs: true), 40.5);
        absent.Observe(Frame(120, 0, physics: false, inputs: true), 120);
        Check(absentAir.Lines.All(l => l.Trigger is not ("replay_speed" or "replay_braking")),
            "explicitly unavailable physics prevents speed and braking claims even when other flags and values are present");
        return passed;
    }

    private sealed class TestAir : RaceCommentary.IAir
    {
        public readonly List<(string Trigger, string Text)> Lines = new();
        public bool IsClear() => true;
        public bool Say(string text, string persona, string trigger)
        { Lines.Add((trigger, text)); return true; }
    }
}
