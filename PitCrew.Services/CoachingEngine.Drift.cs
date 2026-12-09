using PitCrewSharp.Core.Drift;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack als driftcoach. De DriftScorer beslist wat er gebeurde; hier wordt alleen
/// gekozen of het het zeggen waard is. Gewone cooldowns (CanSpeak) gelden ook hier,
/// zodat Jack niet elke ketting becommentarieert.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>
    /// Drift- of destructie-modus: rij-waarschuwingen, bochtcoach en rondecommentaar staan uit (dwars staan en slopen is
    /// daar de bedoeling). Welke van de twee zegt <see cref="DestructionMode"/>.
    /// </summary>
    public bool DriftMode { get; set; }

    /// <summary>
    /// Destructie-modus (monstertrucks): Jack praat over sloop en stunts, niet over driften, en Carlo niet over banden,
    /// brandstof en setup (2 oktober: "we are drifting today" en "anti-lock at level 0" bij een monstertruck).
    /// </summary>
    public bool DestructionMode { get; set; }

    // Kettingen onder deze score zijn te klein om iets over te zeggen.
    private const float DriftChainWorthMentioning = 800f;
    private const float DriftMultiplierWorthMentioning = 2f;
    // Ruimte tot de muur (m) waaronder een near miss het zeggen waard is.
    private const float DriftNearMissWorthMentioning = 0.4f;

    /// <param name="e">Gebeurtenis uit de scorer.</param>
    /// <param name="chainsBankedThisRun">Aantal verzilverde kettingen in deze run, na deze gebeurtenis.</param>
    public void OnDriftEvent(DriftEvent e, int chainsBankedThisRun)
    {
        if (!DriftMode || DestructionMode) return;

        string? trigger = e.Kind switch
        {
            // De eerste ketting van een run is altijd "de beste"; pas daarna is een record nieuws.
            DriftEventKind.NewBestChain when chainsBankedThisRun > 1 && e.Points >= DriftChainWorthMentioning
                => "drift_new_best",
            DriftEventKind.ChainBanked when e.Points >= DriftChainWorthMentioning && e.Value >= 2
                => "drift_chain_banked",
            DriftEventKind.DirectionChange when e.Multiplier >= DriftMultiplierWorthMentioning
                => "drift_good_transition",
            DriftEventKind.ChainLostSpin when e.Points >= DriftChainWorthMentioning => "drift_chain_lost_spin",
            DriftEventKind.ChainLostHit when e.Points >= DriftChainWorthMentioning => "drift_chain_lost_hit",
            DriftEventKind.ThrottleLifted => "drift_throttle_lift",
            // Alleen de echt krappe: op 40 cm langs een muur is nieuws, op 50 niet.
            DriftEventKind.NearMiss when e.Value <= DriftNearMissWorthMentioning => "drift_near_miss",
            DriftEventKind.Tandem => "drift_tandem",
            DriftEventKind.Full360 => "drift_360",
            DriftEventKind.PartLost => "drift_part_lost",
            DriftEventKind.ChainLostCrash => "drift_crash",
            DriftEventKind.AngleTooShallow => "drift_angle_shallow",
            DriftEventKind.AngleTooDeep => "drift_angle_deep",
            _ => null,
        };
        if (trigger == null || !CanSpeak(trigger)) return;

        var message = _responseManager.GetRandomResponse("Jack", trigger);
        if (string.IsNullOrEmpty(message)) return;
        Speak(message, "Jack", trigger);
    }
}
