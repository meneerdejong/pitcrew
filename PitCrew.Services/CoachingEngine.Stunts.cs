using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Rally;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack bij de destructie-modus (monstertrucks) en de rally-modus. Net als bij drift beslist de
/// telling wat er gebeurde; hier alleen of het het zeggen waard is. De gewone cooldowns gelden.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>
    /// Rally-modus (een proef, geen circuit). Glijden op gravel is de techniek, niet een fout, een proef
    /// rij je één keer (geen "koude banden in de eerste ronden"), en er is geen veld voor Fred en Ed.
    /// Van de rij-waarschuwingen blijven schade, klappen en remtemperatuur over.
    /// </summary>
    public bool RallyMode { get; set; }

    // Een combo onder deze score is geen nieuws.
    private const float StuntComboWorthMentioning = 3000f;
    // Een klap bij een ander vanaf zoveel schade (BeamNG-eenheid; zwaar is 5000) is een "die is plat" waard.
    private const float StuntHitWorthMentioning = 3000f;

    public void OnStuntEvent(StuntEvent e)
    {
        if (!DestructionMode) return;
        string? trigger = e.Kind switch
        {
            // What you do to the other cars first: that is what the mode is about
            StuntEventKind.Wreck => "stunt_wreck",
            StuntEventKind.Crush when e.Value >= StuntHitWorthMentioning => "stunt_hit",
            StuntEventKind.Backflip or StuntEventKind.Frontflip or StuntEventKind.BarrelRoll => "stunt_flip",
            StuntEventKind.BigAir => "stunt_big_air",
            StuntEventKind.ComboBanked when e.Points >= StuntComboWorthMentioning => "stunt_combo",
            StuntEventKind.CrashLanding or StuntEventKind.Rollover => "stunt_crash",
            StuntEventKind.PartLost => "stunt_part_lost",
            _ => null,
        };
        if (trigger == null || !CanSpeak(trigger)) return;
        var message = _responseManager.GetRandomResponse("Jack", trigger);
        if (string.IsNullOrEmpty(message)) return;
        Speak(message, "Jack", trigger);
    }

    /// <summary>Een destructie-run is bewaard: Jack zegt het bij een nieuw record, of als er auto's total loss gingen.</summary>
    public void OnDestructionRunFinished(bool newBest, int carsWrecked)
    {
        if (!DestructionMode) return;
        string trigger = newBest ? "destruction_new_best" : carsWrecked > 0 ? "destruction_run_wrecks" : "";
        if (trigger.Length == 0 || !CanSpeak(trigger)) return;
        var message = _responseManager.GetRandomResponse("Jack", trigger);
        if (string.IsNullOrEmpty(message)) return;
        Speak(SafeFormat(message, carsWrecked) ?? message, "Jack", trigger);
    }

    /// <param name="deltaToBest">Verschil van een uitgereden proef met de beste (s), NaN zonder.</param>
    // Eén kilometer tegen dezelfde kilometer van je beste run: pas vanaf zoveel is het nieuws. Gemeten op
    // 30-09 (Alsace Forêt, 4 runs): de gewone spreiding per kilometer is 1-2 s; een fout kost er 7-14.
    private const float RallySectorLossWorthMentioning = 3f;
    private const float RallySectorGainWorthMentioning = 2f;
    // Zelf getimed (BeamNG): stilstaan zo kort na een klap is een crash, geen finish.
    private const float RallyCrashStopSeconds = 10f;
    // De kilometers van deze proef tot nu toe: een kilometer is pas nieuws als hij afwijkt van je tempo
    // deze proef. Een run die overal 5 s per km langzamer is (Forêt run 4) kreeg anders elke km een melding.
    private readonly List<float> _rallySectorDeltas = new();

    /// <param name="tracker">De proef na deze gebeurtenis (tijden, referentie, staat van de auto).</param>
    /// <param name="pacenote">
    /// De laatste notitie van de navigator (BeamNG-rallymissie), leeg zonder. Die wordt voor de bocht
    /// voorgelezen, en stilstaand komt er geen nieuwe bij: bij een uitstapje is het de bocht waar het gebeurde.
    /// </param>
    public void OnRallyEvent(RallyEvent e, RallyStageTracker tracker, string pacenote = "")
    {
        bool hasNote = !string.IsNullOrWhiteSpace(pacenote);
        var stats = tracker.Stats;
        float deltaToBest = stats.DeltaToBest;
        if (e.Kind == RallyEventKind.StageStarted) _rallySectorDeltas.Clear();
        // Tegen het gemiddelde van de vorige kilometers van deze proef (0 bij de eerste).
        float sectorVsPace = float.NaN;
        if (e.Kind == RallyEventKind.Split && !float.IsNaN(e.SectorDelta))
        {
            sectorVsPace = e.SectorDelta - (_rallySectorDeltas.Count > 0 ? _rallySectorDeltas.Average() : 0f);
            _rallySectorDeltas.Add(e.SectorDelta);
        }
        bool crashStop = e.Kind == RallyEventKind.StageFinished && !tracker.GameTimed
                         && !float.IsNaN(tracker.LastHitTime) && tracker.Time - tracker.LastHitTime < RallyCrashStopSeconds;
        string? trigger = e.Kind switch
        {
            RallyEventKind.StageFinished when crashStop => null,
            RallyEventKind.StageFinished when !float.IsNaN(deltaToBest) && deltaToBest < 0 => "rally_stage_best",
            RallyEventKind.StageFinished when stats.WorstSectorLoss >= RallySectorLossWorthMentioning => "rally_stage_done_where",
            RallyEventKind.StageFinished => "rally_stage_done",
            RallyEventKind.Split when e.SectorDelta >= RallySectorLossWorthMentioning
                                   && sectorVsPace >= RallySectorLossWorthMentioning => "rally_split_loss",
            RallyEventKind.Split when e.SectorDelta <= -RallySectorGainWorthMentioning
                                   && sectorVsPace <= -RallySectorGainWorthMentioning => "rally_split_gain",
            RallyEventKind.BackOnTheRoad => hasNote ? "rally_back_on_road_note" : "rally_back_on_road",
            RallyEventKind.Recovered => hasNote ? "rally_recovered_note" : "rally_recovered",
            // Alleen onderweg: "breng hem naar de finish" na de finish is onzin (BeamNG, 30-09).
            RallyEventKind.ConditionWorse when tracker.Condition == CarCondition.Critical
                                          && tracker.Phase == RallyStageTracker.State.Running => "rally_car_critical",
            _ => null,
        };
        if (trigger == null || !CanSpeak(trigger)) return;
        // The state of the car is the engineer's: Carlo says it (he watches the damage on a stage, rally_intro_engineer).
        string coach = trigger == "rally_car_critical" ? "Carlo" : "Jack";
        if (coach == "Carlo" && !CarloEnabled) return;
        var message = _responseManager.GetRandomResponse(coach, trigger);
        if (string.IsNullOrEmpty(message)) return;
        // {0} de kilometer, {1} hele seconden.
        message = trigger switch
        {
            "rally_split_loss" or "rally_split_gain" => string.Format(L.Culture, message, (int)e.Value, Seconds(e.SectorDelta)),
            "rally_stage_done_where" => string.Format(L.Culture, message, stats.WorstSectorKm, Seconds(stats.WorstSectorLoss)),
            "rally_back_on_road_note" or "rally_recovered_note" => string.Format(L.Culture, message, pacenote.Trim()),
            _ => message,
        };
        Speak(message, coach, trigger);

        static int Seconds(float s) => Math.Max(1, (int)MathF.Round(MathF.Abs(s)));
    }
}
