using System.Text;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The first ride (9 December 2026): a new player gets one clear route to something useful, without an account, an AI key
/// or a tour of the three voices. Four steps on the Overview, each ticked off by itself: hear Jack (the sound works), start
/// the game and go on track, Jack picks the one corner where the most time is, and his tab shows what it rested on and how
/// the passes since went. Shown only to a profile that never drove with PitCrew; hidden for good by the player or once done.
/// The same steps for the Windows and the Linux app.
/// </summary>
public static class FirstRide
{
    /// <summary>The setting: "" shows the card, "hidden" or "done" keeps it away.</summary>
    public const string Setting = "ui_first_ride";
    /// <summary>Set once the player heard Jack's voice test from the card.</summary>
    public const string VoiceSetting = "ui_first_ride_voice";
    /// <summary>Clean passes of Jack's corner after he picked it before the last step counts as done.</summary>
    public const int PassesToSee = 3;

    /// <summary>Whether the card shows for this profile; a profile that already drove is marked so it never appears.</summary>
    public static bool Wanted(LocalTelemetryStore store)
    {
        var state = store.GetCoachSetting(Setting) ?? "";
        if (state is "hidden" or "done") return false;
        if (state.Length == 0 && store.HasAnySession())
        {
            store.SaveCoachSetting(Setting, "hidden");
            return false;
        }
        return true;
    }

    public readonly record struct Steps(bool Voice, bool Game, bool Focus, bool Result)
    {
        public bool All => Voice && Game && Focus && Result;
    }

    /// <summary>The steps as they stand now.</summary>
    public static Steps Now(LocalTelemetryStore store, CoachingEngine engine) => new(
        store.GetCoachSetting(VoiceSetting) == "1",
        !string.IsNullOrEmpty(engine.GameName),
        engine.JackEvidence != null,
        engine.JackEvidence != null && engine.JackEvidenceSince.Count >= PassesToSee);

    /// <summary>The steps as lines, ticked or open, and the closing line once all are done.</summary>
    public static string Text(Steps s)
    {
        var sb = new StringBuilder();
        void Line(bool done, string key) => sb.AppendLine((done ? "✓  " : "○  ") + L.Get(key));
        Line(s.Voice, "ui.first_ride.step_voice");
        Line(s.Game, "ui.first_ride.step_game");
        Line(s.Focus, "ui.first_ride.step_focus");
        Line(s.Result, "ui.first_ride.step_result");
        if (s.All) sb.AppendLine().Append(L.Get("ui.first_ride.done"));
        return sb.ToString().TrimEnd();
    }
}
