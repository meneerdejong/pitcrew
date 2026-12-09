using System.Text.RegularExpressions;
using PitCrewSharp.Core.Setup;
using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Coaching;

/// <summary>What the driver tells Carlo about the setup: a limit or that a setting is (not) adjustable.</summary>
public enum SetupFactKind { AtMax, AtMin, Fixed, Adjustable }

/// <param name="Params">The settings named; empty for "it", "that one": the change Carlo asked for last.</param>
/// <param name="Axle">Front or rear when said, else both.</param>
public sealed record SetupFact(SetupFactKind Kind, IReadOnlyList<SetupParam> Params, Axle Axle);

/// <summary>
/// Telling Carlo what the car can do, in its setup screen (the owner, 23 October 2026: "I want to be able to tell Carlo what
/// my available car setup options are when I'm in the car setup screen"). Carlo asked three times that day for negative
/// camber the AC EVO car did not have left ("Carlo, camber is already on the max"), and for lower tyre pressures in LMU.
///
/// A sentence is a setup fact when it names a setting (camber, rear wing, traction control...) and says one of four things:
/// on its highest step, on its lowest, not adjustable on this car, adjustable after all. Without a setting ("that's already at
/// the maximum") it is about the change Carlo asked for last. A question ("is the wing at max?") is no fact. The words are as
/// <see cref="Normalize"/> leaves them: lower case, Latin letters without accents (Polish ł stays), the names also as Whisper
/// mishears them ("gamers" and "gambres" for camber, in three voice notes).
/// </summary>
public static partial class TalkBack
{
    /// <summary>A setup fact may be this long: "Carlo, the rear camber is already on the maximum, I can't add more".</summary>
    public const int MaxSetupWords = 16;
    /// <summary>... and one that names no setting ("it can't go lower") this short.</summary>
    public const int MaxSetupWordsUnnamed = 8;

    private sealed class SetupWords
    {
        /// <summary>The settings, the most specific first: what one matches is taken out before the next is tried ("brake
        /// pressure" is not the tyre pressure, "rear wing" not a wing on the front).</summary>
        public required (SetupParam[] Params, Regex Re)[] Params { get; init; }
        /// <summary>A wing without "front" or "rear" in its name: the axle said decides, the rear when none.</summary>
        public required Regex Wing { get; init; }
        public required Regex Front { get; init; }
        public required Regex Rear { get; init; }
        public required Regex AtMax { get; init; }
        public required Regex AtMin { get; init; }
        public required Regex Fixed { get; init; }
        public required Regex Adjustable { get; init; }
        /// <summary>A sentence that names no setting must point at one ("it", "that", "already"): "maximum attack" is no fact.</summary>
        public required Regex Refer { get; init; }
    }

    private static readonly SetupParam[] Dampers = { SlowBump, SlowRebound, FastBump, FastRebound };
    private static readonly SetupParam[] Bump = { SlowBump, FastBump };
    private static readonly SetupParam[] Rebound = { SlowRebound, FastRebound };
    private static readonly SetupParam[] Diff = { DiffPower, DiffCoast, DiffPreload };
    private static readonly SetupParam[] Gearing = { FinalDrive, GearRatios };
    private static SetupParam[] P(params SetupParam[] p) => p;

    private static readonly Dictionary<string, SetupWords> SetupVocabulary = new()
    {
        ["en"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bbrake pressures?\b")),
                (P(BrakeBias), R(@"\bbrake (bias|balance)\b|\bbias\b")),
                (P(BrakeDucts), R(@"\bbrake (ducts?|cooling)\b|\bducts?\b")),
                (P(FrontWing), R(@"\bfront wings?\b|\bsplitter\b|\bdive planes?\b")),
                (P(RearWing), R(@"\brear wings?\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\b(tyres?|tires?) pressures?\b|\bpressures?\b|\bpsi\b")),
                (P(Camber), R(@"\bcambers?\b|\bcamper\b|\bkamber\b|\bgambres?\b|\bgamber\b|\bgamers?\b|\bcamera\b")),
                (P(Toe), R(@"\btoe( in| out)?\b")),
                (P(Caster), R(@"\bcast[eo]r\b")),
                (P(AntiRollBar), R(@"\banti ?roll ?bars?\b|\barbs?\b|\bsway ?bars?\b|\broll ?bars?\b|\bstabili[sz]ers?\b")),
                (P(Springs), R(@"\bsprings?\b|\bspring rates?\b")),
                (Bump, R(@"\bbump\b")),
                (Rebound, R(@"\brebound\b")),
                (Dampers, R(@"\bdampers?\b|\bshocks?\b|\bdamping\b")),
                (P(RideHeight), R(@"\bride ?h(e)?ights?\b|\bclearance\b|\bheight\b")),
                (P(Packers), R(@"\bpackers?\b|\bbump ?stops?\b")),
                (P(Radiator), R(@"\bradiators?\b|\brad\b|\bcooling\b")),
                (P(DiffPreload), R(@"\bpre ?load\b")),
                (P(DiffPower), R(@"\b(diff|differential) (power|on throttle|acceleration)\b|\bpower (lock|ramp)\b")),
                (P(DiffCoast), R(@"\b(diff|differential) (coast|off throttle)\b|\bcoast (lock|ramp)\b")),
                (P(FinalDrive), R(@"\bfinal (drive|driver|ratio|gear)\b")),
                (Diff, R(@"\bdiffs?\b|\bdifferentials?\b")),
                (P(GearRatios), R(@"\bgear ratios?\b|\bgears\b|\bgearbox\b")),
                (Gearing, R(@"\bgearings?\b|\bgaring\b|\bratios?\b")),
                (P(TractionControl), R(@"\btraction( control)?\b|\btc\b|\btcs\b")),
                (P(Abs), R(@"\babs\b|\banti ?lock\b")),
                (P(EngineBraking), R(@"\bengine brak\w*")),
                (P(EngineMap), R(@"\b(engine|motor) (map|maps|mapping|mode)\b|\bmap\b|\bmapping\b")),
            },
            Wing = R(@"\bwings?\b|\baero\b|\bdownforce\b"),
            Front = R(@"\b(front|fronts|nose)\b"),
            Rear = R(@"\b(rear|rears|back)\b"),
            AtMax = R(@"\b(max|maximum|maxed|maximal|highest|limit)\b|\b(cant|cannot|can not) go (any )?(higher|more|further|up|stiffer|harder)\b|\bas (high|far|much) as (it|they) (goes|go|can)\b|\bno (more|higher)\b"),
            // "shortest" (the gearing), "detached" (an anti-roll bar off its links): voice notes of 23 October
            AtMin = R(@"\b(min|minimum|minimal|lowest|shortest|detached|disconnected)\b|\b(cant|cannot|can not) go (any )?(lower|less|down|softer|shorter)\b|\bas (low|little) as (it|they) (goes|go|can)\b|\bno (lower|less)\b"),
            Fixed = R(@"\b(fixed|locked|non ?adjustable|not adjustable|unadjustable)\b|\b(cant|cannot|can not) (be )?(adjust|adjusted|change|changed|set|touch)\b|\b(there is|theres|there are) no\b|\bno \w+( \w+)? (on|in|for) (this|the) car\b|\b(doesnt|does not|dont|do not) have\b|\b(not|isnt|arent) available\b|\bno option\b"),
            Adjustable = R(@"\badjustable\b|\bcan be (adjusted|changed|set)\b|\b(it|the car|this car) (has|have)\b|\b(there is|theres|there are)\b|\bi can (adjust|change|set)\b"),
            Refer = R(@"\b(it|its|that|thats|this|already|setting|one)\b"),
        },
        ["nl"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\brem ?druk\b")),
                (P(BrakeBias), R(@"\bremverdeling\b|\brem ?balans\b|\bbrake bias\b|\bbias\b")),
                (P(BrakeDucts), R(@"\brem ?koeling\b|\bremkanalen\b|\bbrake ducts?\b")),
                (P(FrontWing), R(@"\bvoor ?vleugel\b|\bvoorspoiler\b|\bfront wing\b|\bsplitter\b")),
                (P(RearWing), R(@"\bachter ?vleugel\b|\bachterspoiler\b|\bspoiler\b|\brear wing\b")),
                (P(TyrePressure), R(@"\bbanden ?spanning\b|\bbanden ?druk\b|\bspanning\b|\bdruk\b|\bpressure\b")),
                (P(Camber), R(@"\bcamber\b|\bkamber\b|\bcamper\b|\bwielvlucht\b")),
                (P(Toe), R(@"\btoe( in| out)?\b|\btoespoor\b|\bsporing\b")),
                (P(Caster), R(@"\bcaster\b|\bnaloop\b")),
                (P(AntiRollBar), R(@"\bstabilisator\w*|\banti ?rol ?stang\w*|\brolstang\w*|\banti roll bars?\b|\barb\b")),
                (P(Springs), R(@"\bveren\b|\bvering\b|\bveer\b|\bsprings?\b")),
                (Bump, R(@"\bbump\b")),
                (Rebound, R(@"\brebound\b")),
                (Dampers, R(@"\bdempers?\b|\bdemping\b|\bschokbrekers?\b|\bdampers?\b")),
                (P(RideHeight), R(@"\brij ?hoogte\b|\bbodemvrijheid\b|\bhoogte\b|\bride height\b")),
                (P(Packers), R(@"\bpackers?\b|\baanslagrubbers?\b")),
                (P(Radiator), R(@"\bradiat(eu)?r\b|\bkoeling\b|\bkoelopening\b")),
                (P(DiffPreload), R(@"\bvoorspanning\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\beind ?overbrenging\b|\beindreductie\b|\bfinal drive\b")),
                (Diff, R(@"\bsper\w*|\bdifferentieel\b|\bdiff\b")),
                (P(GearRatios), R(@"\bversnellingen\b|\btandwielen\b|\bversnellingsbak\b|\bgear ratios?\b")),
                (Gearing, R(@"\boverbrenging\w*|\bgearing\b")),
                (P(TractionControl), R(@"\btractie ?controle\b|\btractie\b|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"\bmotor ?rem\w*")),
                (P(EngineMap), R(@"\bmotor ?map\w*|\bmap\b|\bmapping\b")),
            },
            Wing = R(@"\bvleugels?\b|\bwing\b|\baero\b|\bdownforce\b"),
            Front = R(@"\b(voor|vooras|voorkant|voorwielen|voorbanden|front)\b"),
            Rear = R(@"\b(achter|achteras|achterkant|achterwielen|achterbanden|rear)\b"),
            AtMax = R(@"\b(max|maximum|maximaal|hoogst\w*|limiet)\b|\bkan niet (meer )?(hoger|meer|verder|stijver|harder)\b|\bhelemaal (open|hoog|vol)\b"),
            AtMin = R(@"\b(min|minimum|minimaal|laagst\w*|kortst\w*|losgekoppeld|ontkoppeld)\b|\bkan niet (meer )?(lager|minder|zachter|omlaag|korter)\b|\bhelemaal (dicht|laag)\b"),
            Fixed = R(@"\b(niet|geen) (verstelbaar|instelbaar|aanpasbaar|aan te passen|in te stellen)\b|\bkan (je |ik )?niet (verstellen|aanpassen|instellen|veranderen|wijzigen)\b|\bvast\b|\bgeen \w+( \w+)? (op|in|bij) deze auto\b|\bheeft geen\b|\bis er niet\b|\bzit er niet (op|in)\b|\bniet beschikbaar\b"),
            Adjustable = R(@"\b(verstelbaar|instelbaar|aanpasbaar)\b|\bkan (je |ik )?(wel )?(verstellen|aanpassen|instellen)\b|\bheeft (wel )?\b|\ber is (wel )?\b|\bzit (er )?(wel )?op\b"),
            Refer = R(@"\b(het|dat|die|deze|dit|al|instelling)\b"),
        },
        ["de"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bbremsdruck\b")),
                (P(BrakeBias), R(@"\bbremsbalance\b|\bbrems(kraft)?verteilung\b|\bbrake bias\b|\bbias\b")),
                (P(BrakeDucts), R(@"\bbrems(kuhlung|beluftung|schacht\w*)\b|\bbrake ducts?\b")),
                (P(FrontWing), R(@"\bfront ?flugel\b|\bsplitter\b")),
                (P(RearWing), R(@"\bheck ?flugel\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\breifendruck\w*|\bluftdruck\b|\bdruck\b")),
                (P(Camber), R(@"\bsturz\b|\bcamber\b")),
                (P(Toe), R(@"\b(vor|nach)?spur\b|\btoe\b")),
                (P(Caster), R(@"\bnachlauf\b|\bcaster\b")),
                (P(AntiRollBar), R(@"\b(quer)?stabi\w*|\banti ?roll ?bars?\b")),
                (P(Springs), R(@"\bfeder\w*")),
                (Bump, R(@"\bbump\b|\bdruckstufe\w*")),
                (Rebound, R(@"\brebound\b|\bzugstufe\w*")),
                (Dampers, R(@"\b(stoss)?dampf\w*")),
                (P(RideHeight), R(@"\b(fahrzeug|fahr)?hohe\b|\bbodenfreiheit\b|\bride height\b")),
                (P(Packers), R(@"\bpacker\w*|\b(anschlag)?puffer\b")),
                (P(Radiator), R(@"\bkuhler\w*|\bkuhlung\b")),
                (P(DiffPreload), R(@"\bvorspannung\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\bachs ?ubersetzung\b|\bend ?(unter|uber)setzung\b|\bachsantrieb\b|\bfinal drive\b")),
                (Diff, R(@"\bdifferen[tz]ial\b|\bdiff\w*|\b(sperr\w*|sperre)\b")),
                (P(GearRatios), R(@"\bgange[n]?\b|\bgetriebe\w*")),
                (Gearing, R(@"\bubersetzung\w*")),
                (P(TractionControl), R(@"\btraktions?kontrolle\b|\btraktion\b|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"\bmotorbremse\b")),
                (P(EngineMap), R(@"\bmotor ?(map|mapping|kennfeld)\b|\bkennfeld\b|\bmapping\b|\bmap\b")),
            },
            Wing = R(@"\bflugel\b|\baero\b|\babtrieb\b"),
            Front = R(@"\b(vorne|vorder\w*|front)\b"),
            Rear = R(@"\b(hinten|hinter\w*|heck)\b"),
            AtMax = R(@"\b(max|maximum|maximal|hochst\w*|anschlag|limit)\b|\bgeht nicht (mehr )?(hoher|mehr|weiter)\b|\bganz (oben|offen|hoch)\b"),
            AtMin = R(@"\b(min|minimum|minimal|niedrigst\w*|tiefst\w*|kurzest\w*|abgekoppelt|ausgehangt)\b|\bgeht nicht (mehr )?(niedriger|tiefer|weniger|runter|kurzer)\b|\bganz (unten|zu|niedrig)\b"),
            Fixed = R(@"\bnicht (verstellbar|einstellbar|anpassbar)\b|\bkann (man |ich )?(es |das )?nicht (verstellen|einstellen|andern|anpassen)\b|\b(fest|fix)\b|\bgibt es nicht\b|\bgibts nicht\b|\bhat (keine?n?|es nicht)\b|\bkein\w* \w+( \w+)? (an|bei|in) diesem auto\b|\bnicht (vorhanden|verfugbar)\b"),
            Adjustable = R(@"\b(verstellbar|einstellbar)\b|\bkann (man |ich )?(es |das )?(verstellen|einstellen)\b|\bhat (eine?n?|es)\b|\bgibt es\b|\bvorhanden\b"),
            Refer = R(@"\b(es|das|der|die|den|schon|bereits|einstellung)\b"),
        },
        ["fr"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bpression (de |des |du )?frein\w*")),
                (P(BrakeBias), R(@"\brepartition( de freinage)?\b|\bbalance (de |des )?frein\w*|\bbrake bias\b")),
                (P(BrakeDucts), R(@"\b[ld]?(ecopes?|conduits?) (de |des )?frein\w*|\brefroidissement (des )?frein\w*")),
                (P(FrontWing), R(@"\b[ld]?aileron avant\b|\blame avant\b|\bsplitter\b")),
                (P(RearWing), R(@"\b[ld]?aileron arriere\b|\bbecquet\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\bpressions?( des pneus)?\b")),
                (P(Camber), R(@"\bcarrossage\b|\bcamber\b|\bcambre\b")),
                (P(Toe), R(@"\bparallelisme\b|\bpincement\b|\btoe\b")),
                (P(Caster), R(@"\bchasse\b|\bcaster\b")),
                (P(AntiRollBar), R(@"\b(barres? )?[ld]?anti ?roulis\b|\bbarres? stabilisatrices?\b|\bstabilisateurs?\b")),
                (P(Springs), R(@"\bressorts?\b")),
                (Bump, R(@"\bcompression\b|\bbump\b")),
                (Rebound, R(@"\bdetente\b|\brebond\b|\brebound\b")),
                (Dampers, R(@"\b[ld]?amortisseurs?\b|\b[ld]?amortissement\b")),
                (P(RideHeight), R(@"\bhauteur( de caisse)?\b|\bgarde au sol\b")),
                (P(Packers), R(@"\bbutees?\b|\bpackers?\b")),
                (P(Radiator), R(@"\bradiateurs?\b|\brefroidissement\b")),
                (P(DiffPreload), R(@"\bprecharge\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\brapport final\b|\bdemultiplication finale\b|\bpont\b|\bfinal drive\b")),
                (Diff, R(@"\bdifferentiel\b|\bdiff\b")),
                (P(GearRatios), R(@"\brapports( de boite)?\b|\bboite( de vitesses)?\b|\b[ld]?etagement\b")),
                (P(TractionControl), R(@"\b[ld]?antipatinage\b|\bcontrole de traction\b|\btraction\b|\btc\b")),
                (P(Abs), R(@"\b[ld]?abs\b")),
                (P(EngineBraking), R(@"\bfrein moteur\b")),
                (P(EngineMap), R(@"\bcartographie\b|\bcarto\b|\bmode moteur\b|\bmap\b|\bmapping\b")),
            },
            Wing = R(@"\b[ld]?ailerons?\b|\b[ld]?aero\b|\b[ld]?appui\b"),
            Front = R(@"\b(avant|devant)\b"),
            Rear = R(@"\b(arriere|derriere)\b"),
            AtMax = R(@"\b(max|maximum|maxi|limite)\b|\bau plus haut\b|\bpas (aller )?plus (haut|loin)\b|\ba fond\b"),
            AtMin = R(@"\b(min|minimum|mini|deconnectee?s?|detachee?s?)\b|\bau plus bas\b|\ble plus court\b|\bpas (aller )?plus bas\b|\bpas (descendre|baisser)( plus)?\b"),
            Fixed = R(@"\b(pas|non) (reglable|ajustable)s?\b|\bpas (le |la |les )?(regler|changer|modifier|ajuster)\b|\bfixes?\b|\bil ny a pas\b|\bna pas de\b|\bpas de \w+( \w+)? sur (cette|la) voiture\b|\bpas disponible\b|\bbloquee?s?\b"),
            Adjustable = R(@"\b(reglable|ajustable)s?\b|\bon peut (le |la |les )?(regler|ajuster)\b|\bil y a\b|\belle a\b"),
            Refer = R(@"\b(ca|cela|ce|cest|le|la|deja|reglage)\b"),
        },
        ["es"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bpresion (de |del )?fren\w*")),
                (P(BrakeBias), R(@"\breparto( de frenada)?\b|\bbalance (de )?fren\w*|\bbrake bias\b")),
                (P(BrakeDucts), R(@"\b(conductos?|tomas?) (de )?fren\w*|\brefrigeracion (de )?fren\w*")),
                (P(FrontWing), R(@"\baleron delantero\b|\bsplitter\b")),
                (P(RearWing), R(@"\baleron trasero\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\bpresion\w*( de (los )?neumaticos)?\b")),
                (P(Camber), R(@"\bcaida\b|\bcamber\b|\bcomba\b")),
                (P(Toe), R(@"\b(con|di)vergencia\b|\btoe\b")),
                (P(Caster), R(@"\bavance\b|\bcaster\b")),
                (P(AntiRollBar), R(@"\bbarras? estabilizadoras?\b|\bestabilizador\w*|\bantivuelco\b|\bbarras? antibalanceo\b")),
                (P(Springs), R(@"\bmuelles?\b|\bresortes?\b")),
                (Bump, R(@"\bcompresion\b|\bbump\b")),
                (Rebound, R(@"\bextension\b|\brebote\b|\brebound\b")),
                (Dampers, R(@"\bamortiguador\w*|\bamortiguacion\b")),
                (P(RideHeight), R(@"\baltura( libre| de (la )?carroceria)?\b")),
                (P(Packers), R(@"\btopes?\b|\bpackers?\b")),
                (P(Radiator), R(@"\bradiador\w*|\brefrigeracion\b")),
                (P(DiffPreload), R(@"\bprecarga\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\brelacion final\b|\bdesarrollo final\b|\bgrupo\b|\bfinal drive\b")),
                (Diff, R(@"\bdiferencial\b|\bdiff\b")),
                (P(GearRatios), R(@"\bmarchas\b|\brelaciones( de (cambio|marchas))?\b|\bcaja( de cambios)?\b|\bcambio\b")),
                (P(TractionControl), R(@"\bcontrol de traccion\b|\btraccion\b|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"\bfreno motor\b")),
                (P(EngineMap), R(@"\bmapa( (de )?motor)?\b|\bmapping\b|\bmodo motor\b")),
            },
            Wing = R(@"\balerones?\b|\baero\b|\bcarga( aerodinamica)?\b"),
            Front = R(@"\b(delanter[oa]s?|adelante|delante)\b"),
            Rear = R(@"\b(traser[oa]s?|atras|detras)\b"),
            AtMax = R(@"\b(maximo|max|tope|limite)\b|\bno (se )?(puede|va|da) (subir )?mas( alto| arriba)?\b|\ba tope\b"),
            AtMin = R(@"\b(minimo|min|desconectad[ao]s?)\b|\bmas cort[ao]s? posible\b|\bno (se )?(puede|va|da) bajar( mas)?\b|\bno puedo bajar\b|\bmas bajo no\b"),
            Fixed = R(@"\bno (es |son )?(ajustable|regulable)s?\b|\bno se puede (ajustar|cambiar|regular|tocar)\b|\bno (puedo|podemos) (ajustar|cambiar|regular)\b|\bfij[oa]s?\b|\bno (hay|tiene)\b|\bno esta disponible\b|\bbloquead[oa]s?\b"),
            Adjustable = R(@"\b(ajustable|regulable)s?\b|\bse puede (ajustar|regular)\b|\btiene\b|\bhay\b"),
            Refer = R(@"\b(eso|esto|lo|la|el|ya|ajuste)\b"),
        },
        ["it"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bpressione (dei |del )?fren\w*")),
                (P(BrakeBias), R(@"\bripartizione( (di |della )?frenata)?\b|\bbilanciamento (dei )?freni\b|\bbrake bias\b")),
                (P(BrakeDucts), R(@"\bprese (d )?aria (dei )?freni\b|\braffreddamento (dei )?freni\b|\bcondotti (dei )?freni\b")),
                (P(FrontWing), R(@"\b[ld]?(ala|alettone) anteriore\b|\bsplitter\b")),
                (P(RearWing), R(@"\b[ld]?(ala|alettone) posteriore\b|\b[ld]?alettone\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\bpression[ei]( (delle |degli )?(gomme|pneumatici))?\b")),
                (P(Camber), R(@"\bcampanatura\b|\bcamber\b")),
                (P(Toe), R(@"\b(con|di)vergenza\b|\btoe\b")),
                (P(Caster), R(@"\bincidenza\b|\bcaster\b")),
                (P(AntiRollBar), R(@"\b(barre? )?[ld]?antirollio\b|\bbarre? stabilizzatric\w*|\bstabilizzator\w*")),
                (P(Springs), R(@"\bmoll[ae]\b")),
                (Bump, R(@"\bcompressione\b|\bbump\b")),
                (Rebound, R(@"\bestensione\b|\britorno\b|\brebound\b")),
                (Dampers, R(@"\b[ld]?ammortizzator\w*|\bsmorzamento\b")),
                (P(RideHeight), R(@"\b[ld]?altezza( da terra)?\b|\b[ld]?assetto\b")),
                (P(Packers), R(@"\btamponi\b|\bpackers?\b")),
                (P(Radiator), R(@"\bradiator\w*|\braffreddamento\b")),
                (P(DiffPreload), R(@"\bprecarico\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\brapporto finale\b|\bcoppia conica\b|\bfinal drive\b")),
                (Diff, R(@"\bdifferenziale\b|\bdiff\b")),
                (P(GearRatios), R(@"\brapporti( del cambio)?\b|\bcambio\b|\bmarce\b")),
                (P(TractionControl), R(@"\bcontrollo (di |della )?trazione\b|\btrazione\b|\btc\b")),
                (P(Abs), R(@"\b[ld]?abs\b")),
                (P(EngineBraking), R(@"\bfreno motore\b")),
                (P(EngineMap), R(@"\bmappa( motore)?\b|\bmappatura\b|\bmapping\b")),
            },
            Wing = R(@"\b[ld]?(ali|ala)\b|\b[ld]?aero\b|\bcarico( aerodinamico)?\b"),
            Front = R(@"\b(anterior[ei]|davanti)\b"),
            Rear = R(@"\b(posterior[ei]|dietro)\b"),
            AtMax = R(@"\b(massimo|max|limite)\b|\bnon (si )?(puo|va) (salire )?(di )?piu( in alto| su)?\b|\ba fondo\b"),
            AtMin = R(@"\b(minimo|min|scollegat[ao]|staccat[ao])\b|\bil piu corto\b|\bnon (si )?(puo|va) (scendere|abbassare)( di piu)?\b|\bnon (si )?(puo|va) piu (giu|in basso)\b"),
            Fixed = R(@"\bnon (e |sono )?regolabil\w*|\bnon (si )?(puo|possono) (regolare|cambiare|modificare)\b|\bfiss[oaie]\b|\bnon ce\b|\bnon ha\b|\bnon disponibile\b|\bbloccat[oaie]\b"),
            Adjustable = R(@"\bregolabil\w*|\bsi (puo|possono) regolare\b|\bha\b|\bce\b"),
            Refer = R(@"\b(questo|quello|lo|la|il|gia|regolazione)\b"),
        },
        ["pl"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bcisnieni\w* (w )?hamulc\w*|\bsi[łl]\w* hamowania\b")),
                (P(BrakeBias), R(@"\bbalans\w* (hamulc|hamowani)\w*|\brozk[łl]ad\w* (si[łl]y )?hamowania\b|\bbrake bias\b")),
                (P(BrakeDucts), R(@"\bch[łl]odzeni\w* hamulc\w*|\bwloty? (powietrza )?(do )?hamulc\w*")),
                (P(FrontWing), R(@"\bprzedni\w* (skrzyd[łl]\w*|spojler\w*)|\bsplitter\b")),
                (P(RearWing), R(@"\btyln\w* (skrzyd[łl]\w*|spojler\w*)|\bspojler\w*")),
                (P(TyrePressure), R(@"\bcisnieni\w*( (w )?opon\w*)?")),
                (P(Camber), R(@"\bpochyleni\w*( kol)?\b|\bcamber\b|\bkamber\b")),
                (P(Toe), R(@"\b(roz)?zbieznosc\w*|\btoe\b")),
                (P(Caster), R(@"\bwyprzedzeni\w*|\bcaster\b")),
                (P(AntiRollBar), R(@"\b(drazk\w* )?stabilizator\w*")),
                (P(Springs), R(@"\bsprezyn\w*")),
                (Bump, R(@"\bdobici\w*|\bkompresj\w*|\bbump\b")),
                (Rebound, R(@"\bodbici\w*|\brebound\b")),
                (Dampers, R(@"\bamortyzator\w*|\bt[łl]umieni\w*")),
                (P(RideHeight), R(@"\bprzeswit\w*|\bwysokosc\w*( zawieszenia)?|\bride height\b")),
                (P(Packers), R(@"\bodbojnik\w*|\bpackers?\b")),
                (P(Radiator), R(@"\bch[łl]odnic\w*|\bch[łl]odzeni\w*")),
                (P(DiffPreload), R(@"\bnapieci\w* wstepn\w*|\bpre ?load\b")),
                (P(FinalDrive), R(@"\bprze[łl]ozeni\w* g[łl]own\w*|\bfinal drive\b")),
                (Diff, R(@"\bdyferencja[łl]\w*|\bszper\w*|\bdiff\b")),
                (P(GearRatios), R(@"\bbieg\w*|\bskrzyni\w*")),
                (Gearing, R(@"\bprze[łl]ozeni\w*")),
                (P(TractionControl), R(@"\bkontrol\w* trakcji\b|\btrakcj\w*|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"\bhamowani\w* silnikiem\b")),
                (P(EngineMap), R(@"\bmap\w* silnika\b|\bmapowani\w*|\bmap[aey]\b")),
            },
            Wing = R(@"\bskrzyd[łl]\w*|\baero\b|\bdocisk\w*"),
            Front = R(@"\b(przod\w*|przedni\w*)\b"),
            Rear = R(@"\b(ty[łl]\w*|tyln\w*)\b"),
            AtMax = R(@"\b(max|maks|maksimum|maksymaln\w*|limit)\b|\bnie (da sie|mozna|idzie) (juz )?(wyzej|wiecej|dalej)\b|\bna maksa\b|\bdo konca\b"),
            AtMin = R(@"\b(min|minimum|minimaln\w*|najkrotsz\w*|od[łl]aczon\w*)\b|\bnie (da sie|mozna|idzie) (juz )?(nizej|mniej|krocej)\b"),
            Fixed = R(@"\bnie ma regulacj\w*|\bnieregulowan\w*|\bnie (da sie|mozna) (tego )?(ustawic|zmienic|regulowac|wyregulowac)\b|\bsta[łl][aey]?\b|\bnie ma\b|\bniedostepn\w*|\bzablokowan\w*"),
            Adjustable = R(@"\bregulowan\w*|\bmozna (to )?(ustawic|regulowac)\b|\bma\b"),
            Refer = R(@"\b(to|tego|ten|ta|juz|ustawieni\w*)\b"),
        },
        ["pt"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bpressao (do |dos |de )?freio\w*")),
                (P(BrakeBias), R(@"\bbalanco (de |do )?freio\w*|\bdistribuicao (de )?frenagem\b|\bbrake bias\b|\bbias\b")),
                (P(BrakeDucts), R(@"\bdutos? (de |do )?freio\w*|\brefrigeracao (dos |do )?freio\w*")),
                (P(FrontWing), R(@"\basa dianteira\b|\bsplitter\b")),
                (P(RearWing), R(@"\basa traseira\b|\baerofolio\b|\bspoiler\b")),
                (P(TyrePressure), R(@"\bpressao\w*( dos pneus)?\b|\bpressoes\b|\bcalibragem\b")),
                (P(Camber), R(@"\bcambagem\b|\bcamber\b|\bcambre\b")),
                (P(Toe), R(@"\b(con|di)vergencia\b|\btoe\b")),
                (P(Caster), R(@"\bcaster\b|\bavanco\b")),
                (P(AntiRollBar), R(@"\bbarras? (estabilizadoras?|anti ?rolagem)\b|\bestabilizador\w*|\banti ?rolagem\b")),
                (P(Springs), R(@"\bmolas?\b")),
                (Bump, R(@"\bcompressao\b|\bbump\b")),
                (Rebound, R(@"\bretorno\b|\bextensao\b|\brebound\b")),
                (Dampers, R(@"\bamortecedor\w*|\bamortecimento\b")),
                (P(RideHeight), R(@"\baltura( do carro| livre)?\b")),
                (P(Packers), R(@"\bbatentes?\b|\bpackers?\b")),
                (P(Radiator), R(@"\bradiador\w*|\barrefecimento\b|\brefrigeracao\b")),
                (P(DiffPreload), R(@"\bpre ?carga\b|\bpre ?load\b")),
                (P(FinalDrive), R(@"\brelacao final\b|\bcoroa\b|\bfinal drive\b")),
                (Diff, R(@"\bdiferencial\b|\bdiff\b")),
                (P(GearRatios), R(@"\bmarchas\b|\brelacoes( de marcha)?\b|\bcaixa( de cambio)?\b|\bcambio\b")),
                (P(TractionControl), R(@"\bcontrole de tracao\b|\btracao\b|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"\bfreio motor\b")),
                (P(EngineMap), R(@"\bmapa( do motor)?\b|\bmapeamento\b|\bmapping\b")),
            },
            Wing = R(@"\basas?\b|\baero\b|\bdownforce\b"),
            Front = R(@"\b(dianteir[oa]s?|frente)\b"),
            Rear = R(@"\b(traseir[oa]s?|atras)\b"),
            AtMax = R(@"\b(maximo|max|limite)\b|\bnao (da|pode|vai) (pra |para )?(subir )?mais( alto)?\b|\bno talo\b"),
            AtMin = R(@"\b(minimo|min|desconectad[ao]s?)\b|\bmais curt[ao]s? possivel\b|\bnao (da|pode|vai) (pra |para )?(descer|baixar)( mais)?\b"),
            Fixed = R(@"\bnao (e |sao )?(ajustave(l|is)|regulave(l|is))\b|\bnao (da|pode) (pra |para )?(ajustar|mudar|regular|alterar)\b|\bfix[oa]s?\b|\bnao (tem|existe|ha)\b|\bnao (esta )?disponivel\b|\btravad[oa]s?\b"),
            Adjustable = R(@"\b(ajustave(l|is)|regulave(l|is))\b|\bda (pra |para )?(ajustar|regular)\b|\btem\b|\bexiste\b"),
            Refer = R(@"\b(isso|isto|esse|essa|ja|ajuste)\b"),
        },
        ["ru"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"\bдавлени\w* (в )?тормоз\w*|\bтормозн\w* давлени\w*")),
                (P(BrakeBias), R(@"\bбаланс\w* тормоз\w*|\bтормозн\w* баланс\w*|\bраспределени\w* тормозн\w*")),
                (P(BrakeDucts), R(@"\bохлаждени\w* тормоз\w*|\bвоздуховод\w*|\bтормозн\w* (воздуховод|канал)\w*")),
                (P(FrontWing), R(@"\bпередн\w* (анти)?крыл\w*|\bсплиттер\w*")),
                (P(RearWing), R(@"\bзадн\w* (анти)?крыл\w*|\bспойлер\w*")),
                (P(TyrePressure), R(@"\bдавлени\w*( (в )?шин\w*)?")),
                (P(Camber), R(@"\bразвал\w*|\bк[эа]мбер\w*")),
                (P(Toe), R(@"\bсхождени\w*")),
                (P(Caster), R(@"\bкастер\w*")),
                (P(AntiRollBar), R(@"\bстабилизатор\w*")),
                (P(Springs), R(@"\bпружин\w*")),
                (Bump, R(@"\bсжати\w*|\bбамп\w*")),
                (Rebound, R(@"\bотбо\w*|\bрибаунд\w*")),
                (Dampers, R(@"\bамортизатор\w*|\bдемпф\w*")),
                (P(RideHeight), R(@"\bклиренс\w*|\bвысот\w*|\bдорожн\w* просвет\w*")),
                (P(Packers), R(@"\bпакер\w*|\bотбойник\w*")),
                (P(Radiator), R(@"\bрадиатор\w*|\bохлаждени\w*")),
                (P(DiffPreload), R(@"\bпреднатяг\w*|\bпредварительн\w* натяг\w*")),
                (P(FinalDrive), R(@"\bглавн\w* (пар|передач)\w*")),
                (Diff, R(@"\bдифференциал\w*|\bдифф\w*")),
                (P(GearRatios), R(@"\bпередач\w*|\bкоробк\w*")),
                (Gearing, R(@"\bпередаточн\w*")),
                (P(TractionControl), R(@"\bтрекшн\w*|\bконтрол\w* тяги\b|\bантипробуксовочн\w*|\bтяг[аиу]\b|\bтс\b|\btc\b")),
                (P(Abs), R(@"\bабс\b|\babs\b")),
                (P(EngineBraking), R(@"\bторможени\w* (двигател|мотор)\w*")),
                (P(EngineMap), R(@"\bкарт\w* (двигател|мотор)\w*|\bмаппинг\w*")),
            },
            Wing = R(@"\b(анти)?крыл\w*|\bаэро\w*|\bприжим\w*"),
            Front = R(@"\b(перед\w*|спереди)\b"),
            Rear = R(@"\b(зад\w*|сзади)\b"),
            AtMax = R(@"\bмаксимум\w*|\bмаксимальн\w*|\bна пределе\b|\bпредел\w*|\b(больше|выше) нельзя\b|\bне (ид[её]т|получается) (выше|больше)\b|\bдо упора\b"),
            AtMin = R(@"\bминимум\w*|\bминимальн\w*|\bсамы\w* коротк\w*|\bотсоединен\w*|\b(ниже|меньше|короче) нельзя\b|\bне (ид[её]т|получается) (ниже|меньше)\b"),
            Fixed = R(@"\bне регулиру\w*|\bнерегулируем\w*|\bнельзя (менять|регулировать|настроить|изменить)\b|\bфиксирован\w*|\bнет\b|\bнедоступн\w*|\bзаблокирован\w*"),
            Adjustable = R(@"\bрегулиру\w*|\bможно (менять|регулировать|настроить)\b|\bесть\b"),
            Refer = R(@"\b(это|этот|эта|его|уже|настройк\w*)\b"),
        },
        ["ja"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"ブレーキ圧")), (P(BrakeBias), R(@"ブレーキバイアス|制動配分")),
                (P(BrakeDucts), R(@"ブレーキダクト|ブレーキ冷却")), (P(FrontWing), R(@"フロントウイング|前のウイング")),
                (P(RearWing), R(@"リアウイング|後ろのウイング")), (P(TyrePressure), R(@"タイヤ空気圧|空気圧")),
                (P(Camber), R(@"キャンバー")), (P(Toe), R(@"トー角|トーイン|トーアウト")),
                (P(Caster), R(@"キャスター")), (P(AntiRollBar), R(@"アンチロールバー|スタビライザー")),
                (P(Springs), R(@"スプリング|バネ")), (Bump, R(@"バンプ")), (Rebound, R(@"リバウンド")),
                (Dampers, R(@"ダンパー|減衰")), (P(RideHeight), R(@"車高")), (P(Packers), R(@"パッカー")),
                (P(Radiator), R(@"ラジエーター")), (P(DiffPreload), R(@"プリロード")),
                (P(FinalDrive), R(@"ファイナルドライブ|最終減速比")), (Diff, R(@"ディファレンシャル|デフ")),
                (P(GearRatios), R(@"ギア比")), (P(TractionControl), R(@"トラクションコントロール|\btc\b")),
                (P(Abs), R(@"\babs\b")), (P(EngineBraking), R(@"エンジンブレーキ")), (P(EngineMap), R(@"エンジンマップ")),
            },
            Wing = R(@"ウイング|ウィング"), Front = R(@"フロント|前輪|前"), Rear = R(@"リア|後輪|後ろ"),
            AtMax = R(@"最大|上限|これ以上(上げ|増や)せない"), AtMin = R(@"最小|下限|これ以上(下げ|減ら)せない"),
            Fixed = R(@"固定|調整できない|変更できない"), Adjustable = R(@"調整できる|変更できる"),
            Refer = R(@"それ|これ|すでに|もう|設定"),
        },
        ["ko"] = new SetupWords
        {
            Params = new[]
            {
                (P(BrakePressure), R(@"브레이크 ?압력")),
                (P(BrakeBias), R(@"브레이크 ?(바이어스|밸런스)|제동 ?배분")),
                (P(BrakeDucts), R(@"브레이크 ?(덕트|냉각)")),
                (P(FrontWing), R(@"(프론트|앞) ?윙|스플리터")),
                (P(RearWing), R(@"(리어|뒤) ?윙|스포일러")),
                (P(TyrePressure), R(@"공기압|타이어 ?압력|압력")),
                (P(Camber), R(@"캠버")),
                (P(Toe), R(@"토우|토 ?인|토 ?아웃")),
                (P(Caster), R(@"캐스터")),
                (P(AntiRollBar), R(@"안티 ?롤 ?바|스태빌라이저|롤바")),
                (P(Springs), R(@"스프링")),
                (Bump, R(@"범프")),
                (Rebound, R(@"리바운드")),
                (Dampers, R(@"댐퍼|쇼크|쇽업소버|감쇠")),
                (P(RideHeight), R(@"차고|라이드 ?하이트|지상고")),
                (P(Packers), R(@"패커")),
                (P(Radiator), R(@"라디에이터|냉각")),
                (P(DiffPreload), R(@"프리로드")),
                (P(FinalDrive), R(@"파이널 ?드라이브|최종 ?(감속비|기어비)")),
                (Diff, R(@"디퍼렌셜|디프|차동")),
                (P(GearRatios), R(@"기어비|기어|변속")),
                (P(TractionControl), R(@"트랙션( ?컨트롤)?|\btc\b")),
                (P(Abs), R(@"\babs\b")),
                (P(EngineBraking), R(@"엔진 ?브레이크")),
                (P(EngineMap), R(@"엔진 ?맵|맵핑|매핑")),
            },
            Wing = R(@"윙|날개|다운포스|에어로"),
            Front = R(@"앞|프론트|전륜"),
            Rear = R(@"뒤|리어|후륜"),
            AtMax = R(@"최대|최고|맥스|한계|더 (올릴|높일|늘릴) 수 없|끝까지"),
            AtMin = R(@"최소|최저|가장 ?짧|분리|더 (내릴|낮출|줄일) 수 없"),
            Fixed = R(@"(조절|조정)(할 수 | ?)없|고정|없어|없음|없습니다|바꿀 수 없|불가"),
            Adjustable = R(@"(조절|조정)(할 수 | ?)있|있어|있음|있습니다"),
            Refer = R(@"그거|그것|이거|이것|그건|이건|이미|벌써|설정"),
        },
    };

    /// <summary>
    /// A setup fact in what was said (the name, greetings and fillers already taken off), or null. The limits are looked for
    /// first: "can't go higher" also says it can't be changed, and in Korean the "없" of "더 올릴 수 없어" is the "no" of
    /// "not adjustable".
    /// </summary>
    private static SetupFact? SetupFactIn(string rest, int words, string heard, string lang)
    {
        if (!SetupVocabulary.TryGetValue(Base(lang), out var v) || words > MaxSetupWords) return null;
        if (HasQuestionMark(heard) || Base(lang) == "ja" && Regex.IsMatch(Normalize(heard), @"(ですか|ますか|なの|でしょうか)$")) return null;

        // The settings named, the most specific first, each taken out of the sentence once found
        var found = new List<SetupParam>();
        string left = " " + rest + " ";
        foreach (var (ps, re) in v.Params)
        {
            if (!re.IsMatch(left)) continue;
            foreach (var p in ps) if (!found.Contains(p)) found.Add(p);
            left = re.Replace(left, " ");
        }
        bool front = v.Front.IsMatch(rest), rear = v.Rear.IsMatch(rest);
        var axle = front == rear ? Axle.Both : front ? Axle.Front : Axle.Rear;
        if (v.Wing.IsMatch(left)) found.Add(axle == Axle.Front ? FrontWing : RearWing);

        SetupFactKind? kind = v.AtMax.IsMatch(rest) ? SetupFactKind.AtMax
            : v.AtMin.IsMatch(rest) ? SetupFactKind.AtMin
            : v.Fixed.IsMatch(rest) ? SetupFactKind.Fixed
            : v.Adjustable.IsMatch(rest) ? SetupFactKind.Adjustable
            : null;
        if (kind is not { } k) return null;
        if (found.Count == 0)
        {
            // "It's already at the max", "kan niet lager": the change Carlo just asked for. Not for "adjustable": that names
            // the setting it is about.
            if (k == SetupFactKind.Adjustable || words > MaxSetupWordsUnnamed || !v.Refer.IsMatch(rest)) return null;
            return new SetupFact(k, Array.Empty<SetupParam>(), axle);
        }
        return new SetupFact(k, found, axle);
    }
}
