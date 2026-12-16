//! Port of `Coaching/TalkBack.Setup.cs`.
//!
//! Telling Carlo what the car can do, in its setup screen (the owner, 23 October 2026: "I want to be able to tell Carlo
//! what my available car setup options are when I'm in the car setup screen"). Carlo asked three times that day for
//! negative camber the AC EVO car did not have left ("Carlo, camber is already on the max"), and for lower tyre
//! pressures in LMU.
//!
//! A sentence is a setup fact when it names a setting (camber, rear wing, traction control...) and says one of four
//! things: on its highest step, on its lowest, not adjustable on this car, adjustable after all. Without a setting
//! ("that's already at the maximum") it is about the change Carlo asked for last. A question ("is the wing at max?")
//! is no fact. The words are as [`TalkBack::normalize`] leaves them: lower case, Latin letters without accents (Polish
//! ł stays), the names also as Whisper mishears them ("gamers" and "gambres" for camber, in three voice notes).

use super::re::{r, static_regex, Re};
use super::{base, by_lang, has_question_mark, TalkBack};
use crate::setup::setup_model::{Axle, SetupParam};
use std::collections::HashMap;
use std::sync::OnceLock;

/// What the driver tells Carlo about the setup: a limit or that a setting is (not) adjustable.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum SetupFactKind {
    AtMax,
    AtMin,
    Fixed,
    Adjustable,
}

impl SetupFactKind {
    /// The name as the C# `ToString()` gives it.
    pub fn name(self) -> &'static str {
        match self {
            SetupFactKind::AtMax => "AtMax",
            SetupFactKind::AtMin => "AtMin",
            SetupFactKind::Fixed => "Fixed",
            SetupFactKind::Adjustable => "Adjustable",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupFact {
    pub kind: SetupFactKind,
    /// The settings named; empty for "it", "that one": the change Carlo asked for last.
    pub params: Vec<SetupParam>,
    /// Front or rear when said, else both.
    pub axle: Axle,
}

#[derive(Default)]
struct SetupWords {
    /// The settings, the most specific first: what one matches is taken out before the next is tried ("brake pressure"
    /// is not the tyre pressure, "rear wing" not a wing on the front).
    params: Vec<(&'static [SetupParam], Re)>,
    /// A wing without "front" or "rear" in its name: the axle said decides, the rear when none.
    wing: Re,
    front: Re,
    rear: Re,
    at_max: Re,
    at_min: Re,
    fixed: Re,
    adjustable: Re,
    /// A sentence that names no setting must point at one ("it", "that", "already"): "maximum attack" is no fact.
    refer: Re,
}

const DAMPERS: &[SetupParam] = &[SetupParam::SlowBump, SetupParam::SlowRebound, SetupParam::FastBump, SetupParam::FastRebound];
const BUMP: &[SetupParam] = &[SetupParam::SlowBump, SetupParam::FastBump];
const REBOUND: &[SetupParam] = &[SetupParam::SlowRebound, SetupParam::FastRebound];
const DIFF: &[SetupParam] = &[SetupParam::DiffPower, SetupParam::DiffCoast, SetupParam::DiffPreload];
const GEARING: &[SetupParam] = &[SetupParam::FinalDrive, SetupParam::GearRatios];

/// The C# `P(...)`: the settings one pattern names.
fn p(params: &'static [SetupParam]) -> &'static [SetupParam] {
    params
}

fn setup_words(lang: &str) -> Option<&'static SetupWords> {
    static ALL: OnceLock<HashMap<&'static str, SetupWords>> = OnceLock::new();
    by_lang(&ALL, lang_setup, lang)
}

fn lang_setup(lang: &str) -> Option<SetupWords> {
    use SetupParam::*;
    Some(match lang {
        "en" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bbrake pressures?\b")),
                (p(&[BrakeBias]), r(r"\bbrake (bias|balance)\b|\bbias\b")),
                (p(&[BrakeDucts]), r(r"\bbrake (ducts?|cooling)\b|\bducts?\b")),
                (p(&[FrontWing]), r(r"\bfront wings?\b|\bsplitter\b|\bdive planes?\b")),
                (p(&[RearWing]), r(r"\brear wings?\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\b(tyres?|tires?) pressures?\b|\bpressures?\b|\bpsi\b")),
                (p(&[Camber]), r(r"\bcambers?\b|\bcamper\b|\bkamber\b|\bgambres?\b|\bgamber\b|\bgamers?\b|\bcamera\b")),
                (p(&[Toe]), r(r"\btoe( in| out)?\b")),
                (p(&[Caster]), r(r"\bcast[eo]r\b")),
                (p(&[AntiRollBar]), r(r"\banti ?roll ?bars?\b|\barbs?\b|\bsway ?bars?\b|\broll ?bars?\b|\bstabili[sz]ers?\b")),
                (p(&[Springs]), r(r"\bsprings?\b|\bspring rates?\b")),
                (BUMP, r(r"\bbump\b")),
                (REBOUND, r(r"\brebound\b")),
                (DAMPERS, r(r"\bdampers?\b|\bshocks?\b|\bdamping\b")),
                (p(&[RideHeight]), r(r"\bride ?h(e)?ights?\b|\bclearance\b|\bheight\b")),
                (p(&[Packers]), r(r"\bpackers?\b|\bbump ?stops?\b")),
                (p(&[Radiator]), r(r"\bradiators?\b|\brad\b|\bcooling\b")),
                (p(&[DiffPreload]), r(r"\bpre ?load\b")),
                (p(&[DiffPower]), r(r"\b(diff|differential) (power|on throttle|acceleration)\b|\bpower (lock|ramp)\b")),
                (p(&[DiffCoast]), r(r"\b(diff|differential) (coast|off throttle)\b|\bcoast (lock|ramp)\b")),
                (p(&[FinalDrive]), r(r"\bfinal (drive|driver|ratio|gear)\b")),
                (DIFF, r(r"\bdiffs?\b|\bdifferentials?\b")),
                (p(&[GearRatios]), r(r"\bgear ratios?\b|\bgears\b|\bgearbox\b")),
                (GEARING, r(r"\bgearings?\b|\bgaring\b|\bratios?\b")),
                (p(&[TractionControl]), r(r"\btraction( control)?\b|\btc\b|\btcs\b")),
                (p(&[Abs]), r(r"\babs\b|\banti ?lock\b")),
                (p(&[EngineBraking]), r(r"\bengine brak\w*")),
                (p(&[EngineMap]), r(r"\b(engine|motor) (map|maps|mapping|mode)\b|\bmap\b|\bmapping\b")),
            ],
            wing: r(r"\bwings?\b|\baero\b|\bdownforce\b"),
            front: r(r"\b(front|fronts|nose)\b"),
            rear: r(r"\b(rear|rears|back)\b"),
            at_max: r(r"\b(max|maximum|maxed|maximal|highest|limit)\b|\b(cant|cannot|can not) go (any )?(higher|more|further|up|stiffer|harder)\b|\bas (high|far|much) as (it|they) (goes|go|can)\b|\bno (more|higher)\b"),
            // "shortest" (the gearing), "detached" (an anti-roll bar off its links): voice notes of 23 October
            at_min: r(r"\b(min|minimum|minimal|lowest|shortest|detached|disconnected)\b|\b(cant|cannot|can not) go (any )?(lower|less|down|softer|shorter)\b|\bas (low|little) as (it|they) (goes|go|can)\b|\bno (lower|less)\b"),
            fixed: r(r"\b(fixed|locked|non ?adjustable|not adjustable|unadjustable)\b|\b(cant|cannot|can not) (be )?(adjust|adjusted|change|changed|set|touch)\b|\b(there is|theres|there are) no\b|\bno \w+( \w+)? (on|in|for) (this|the) car\b|\b(doesnt|does not|dont|do not) have\b|\b(not|isnt|arent) available\b|\bno option\b"),
            adjustable: r(r"\badjustable\b|\bcan be (adjusted|changed|set)\b|\b(it|the car|this car) (has|have)\b|\b(there is|theres|there are)\b|\bi can (adjust|change|set)\b"),
            refer: r(r"\b(it|its|that|thats|this|already|setting|one)\b"),
        ..Default::default() },
        "nl" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\brem ?druk\b")),
                (p(&[BrakeBias]), r(r"\bremverdeling\b|\brem ?balans\b|\bbrake bias\b|\bbias\b")),
                (p(&[BrakeDucts]), r(r"\brem ?koeling\b|\bremkanalen\b|\bbrake ducts?\b")),
                (p(&[FrontWing]), r(r"\bvoor ?vleugel\b|\bvoorspoiler\b|\bfront wing\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\bachter ?vleugel\b|\bachterspoiler\b|\bspoiler\b|\brear wing\b")),
                (p(&[TyrePressure]), r(r"\bbanden ?spanning\b|\bbanden ?druk\b|\bspanning\b|\bdruk\b|\bpressure\b")),
                (p(&[Camber]), r(r"\bcamber\b|\bkamber\b|\bcamper\b|\bwielvlucht\b")),
                (p(&[Toe]), r(r"\btoe( in| out)?\b|\btoespoor\b|\bsporing\b")),
                (p(&[Caster]), r(r"\bcaster\b|\bnaloop\b")),
                (p(&[AntiRollBar]), r(r"\bstabilisator\w*|\banti ?rol ?stang\w*|\brolstang\w*|\banti roll bars?\b|\barb\b")),
                (p(&[Springs]), r(r"\bveren\b|\bvering\b|\bveer\b|\bsprings?\b")),
                (BUMP, r(r"\bbump\b")),
                (REBOUND, r(r"\brebound\b")),
                (DAMPERS, r(r"\bdempers?\b|\bdemping\b|\bschokbrekers?\b|\bdampers?\b")),
                (p(&[RideHeight]), r(r"\brij ?hoogte\b|\bbodemvrijheid\b|\bhoogte\b|\bride height\b")),
                (p(&[Packers]), r(r"\bpackers?\b|\baanslagrubbers?\b")),
                (p(&[Radiator]), r(r"\bradiat(eu)?r\b|\bkoeling\b|\bkoelopening\b")),
                (p(&[DiffPreload]), r(r"\bvoorspanning\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\beind ?overbrenging\b|\beindreductie\b|\bfinal drive\b")),
                (DIFF, r(r"\bsper\w*|\bdifferentieel\b|\bdiff\b")),
                (p(&[GearRatios]), r(r"\bversnellingen\b|\btandwielen\b|\bversnellingsbak\b|\bgear ratios?\b")),
                (GEARING, r(r"\boverbrenging\w*|\bgearing\b")),
                (p(&[TractionControl]), r(r"\btractie ?controle\b|\btractie\b|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"\bmotor ?rem\w*")),
                (p(&[EngineMap]), r(r"\bmotor ?map\w*|\bmap\b|\bmapping\b")),
            ],
            wing: r(r"\bvleugels?\b|\bwing\b|\baero\b|\bdownforce\b"),
            front: r(r"\b(voor|vooras|voorkant|voorwielen|voorbanden|front)\b"),
            rear: r(r"\b(achter|achteras|achterkant|achterwielen|achterbanden|rear)\b"),
            at_max: r(r"\b(max|maximum|maximaal|hoogst\w*|limiet)\b|\bkan niet (meer )?(hoger|meer|verder|stijver|harder)\b|\bhelemaal (open|hoog|vol)\b"),
            at_min: r(r"\b(min|minimum|minimaal|laagst\w*|kortst\w*|losgekoppeld|ontkoppeld)\b|\bkan niet (meer )?(lager|minder|zachter|omlaag|korter)\b|\bhelemaal (dicht|laag)\b"),
            fixed: r(r"\b(niet|geen) (verstelbaar|instelbaar|aanpasbaar|aan te passen|in te stellen)\b|\bkan (je |ik )?niet (verstellen|aanpassen|instellen|veranderen|wijzigen)\b|\bvast\b|\bgeen \w+( \w+)? (op|in|bij) deze auto\b|\bheeft geen\b|\bis er niet\b|\bzit er niet (op|in)\b|\bniet beschikbaar\b"),
            adjustable: r(r"\b(verstelbaar|instelbaar|aanpasbaar)\b|\bkan (je |ik )?(wel )?(verstellen|aanpassen|instellen)\b|\bheeft (wel )?\b|\ber is (wel )?\b|\bzit (er )?(wel )?op\b"),
            refer: r(r"\b(het|dat|die|deze|dit|al|instelling)\b"),
        ..Default::default() },
        "de" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bbremsdruck\b")),
                (p(&[BrakeBias]), r(r"\bbremsbalance\b|\bbrems(kraft)?verteilung\b|\bbrake bias\b|\bbias\b")),
                (p(&[BrakeDucts]), r(r"\bbrems(kuhlung|beluftung|schacht\w*)\b|\bbrake ducts?\b")),
                (p(&[FrontWing]), r(r"\bfront ?flugel\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\bheck ?flugel\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\breifendruck\w*|\bluftdruck\b|\bdruck\b")),
                (p(&[Camber]), r(r"\bsturz\b|\bcamber\b")),
                (p(&[Toe]), r(r"\b(vor|nach)?spur\b|\btoe\b")),
                (p(&[Caster]), r(r"\bnachlauf\b|\bcaster\b")),
                (p(&[AntiRollBar]), r(r"\b(quer)?stabi\w*|\banti ?roll ?bars?\b")),
                (p(&[Springs]), r(r"\bfeder\w*")),
                (BUMP, r(r"\bbump\b|\bdruckstufe\w*")),
                (REBOUND, r(r"\brebound\b|\bzugstufe\w*")),
                (DAMPERS, r(r"\b(stoss)?dampf\w*")),
                (p(&[RideHeight]), r(r"\b(fahrzeug|fahr)?hohe\b|\bbodenfreiheit\b|\bride height\b")),
                (p(&[Packers]), r(r"\bpacker\w*|\b(anschlag)?puffer\b")),
                (p(&[Radiator]), r(r"\bkuhler\w*|\bkuhlung\b")),
                (p(&[DiffPreload]), r(r"\bvorspannung\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\bachs ?ubersetzung\b|\bend ?(unter|uber)setzung\b|\bachsantrieb\b|\bfinal drive\b")),
                (DIFF, r(r"\bdifferen[tz]ial\b|\bdiff\w*|\b(sperr\w*|sperre)\b")),
                (p(&[GearRatios]), r(r"\bgange[n]?\b|\bgetriebe\w*")),
                (GEARING, r(r"\bubersetzung\w*")),
                (p(&[TractionControl]), r(r"\btraktions?kontrolle\b|\btraktion\b|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"\bmotorbremse\b")),
                (p(&[EngineMap]), r(r"\bmotor ?(map|mapping|kennfeld)\b|\bkennfeld\b|\bmapping\b|\bmap\b")),
            ],
            wing: r(r"\bflugel\b|\baero\b|\babtrieb\b"),
            front: r(r"\b(vorne|vorder\w*|front)\b"),
            rear: r(r"\b(hinten|hinter\w*|heck)\b"),
            at_max: r(r"\b(max|maximum|maximal|hochst\w*|anschlag|limit)\b|\bgeht nicht (mehr )?(hoher|mehr|weiter)\b|\bganz (oben|offen|hoch)\b"),
            at_min: r(r"\b(min|minimum|minimal|niedrigst\w*|tiefst\w*|kurzest\w*|abgekoppelt|ausgehangt)\b|\bgeht nicht (mehr )?(niedriger|tiefer|weniger|runter|kurzer)\b|\bganz (unten|zu|niedrig)\b"),
            fixed: r(r"\bnicht (verstellbar|einstellbar|anpassbar)\b|\bkann (man |ich )?(es |das )?nicht (verstellen|einstellen|andern|anpassen)\b|\b(fest|fix)\b|\bgibt es nicht\b|\bgibts nicht\b|\bhat (keine?n?|es nicht)\b|\bkein\w* \w+( \w+)? (an|bei|in) diesem auto\b|\bnicht (vorhanden|verfugbar)\b"),
            adjustable: r(r"\b(verstellbar|einstellbar)\b|\bkann (man |ich )?(es |das )?(verstellen|einstellen)\b|\bhat (eine?n?|es)\b|\bgibt es\b|\bvorhanden\b"),
            refer: r(r"\b(es|das|der|die|den|schon|bereits|einstellung)\b"),
        ..Default::default() },
        "fr" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bpression (de |des |du )?frein\w*")),
                (p(&[BrakeBias]), r(r"\brepartition( de freinage)?\b|\bbalance (de |des )?frein\w*|\bbrake bias\b")),
                (p(&[BrakeDucts]), r(r"\b[ld]?(ecopes?|conduits?) (de |des )?frein\w*|\brefroidissement (des )?frein\w*")),
                (p(&[FrontWing]), r(r"\b[ld]?aileron avant\b|\blame avant\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\b[ld]?aileron arriere\b|\bbecquet\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\bpressions?( des pneus)?\b")),
                (p(&[Camber]), r(r"\bcarrossage\b|\bcamber\b|\bcambre\b")),
                (p(&[Toe]), r(r"\bparallelisme\b|\bpincement\b|\btoe\b")),
                (p(&[Caster]), r(r"\bchasse\b|\bcaster\b")),
                (p(&[AntiRollBar]), r(r"\b(barres? )?[ld]?anti ?roulis\b|\bbarres? stabilisatrices?\b|\bstabilisateurs?\b")),
                (p(&[Springs]), r(r"\bressorts?\b")),
                (BUMP, r(r"\bcompression\b|\bbump\b")),
                (REBOUND, r(r"\bdetente\b|\brebond\b|\brebound\b")),
                (DAMPERS, r(r"\b[ld]?amortisseurs?\b|\b[ld]?amortissement\b")),
                (p(&[RideHeight]), r(r"\bhauteur( de caisse)?\b|\bgarde au sol\b")),
                (p(&[Packers]), r(r"\bbutees?\b|\bpackers?\b")),
                (p(&[Radiator]), r(r"\bradiateurs?\b|\brefroidissement\b")),
                (p(&[DiffPreload]), r(r"\bprecharge\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\brapport final\b|\bdemultiplication finale\b|\bpont\b|\bfinal drive\b")),
                (DIFF, r(r"\bdifferentiel\b|\bdiff\b")),
                (p(&[GearRatios]), r(r"\brapports( de boite)?\b|\bboite( de vitesses)?\b|\b[ld]?etagement\b")),
                (p(&[TractionControl]), r(r"\b[ld]?antipatinage\b|\bcontrole de traction\b|\btraction\b|\btc\b")),
                (p(&[Abs]), r(r"\b[ld]?abs\b")),
                (p(&[EngineBraking]), r(r"\bfrein moteur\b")),
                (p(&[EngineMap]), r(r"\bcartographie\b|\bcarto\b|\bmode moteur\b|\bmap\b|\bmapping\b")),
            ],
            wing: r(r"\b[ld]?ailerons?\b|\b[ld]?aero\b|\b[ld]?appui\b"),
            front: r(r"\b(avant|devant)\b"),
            rear: r(r"\b(arriere|derriere)\b"),
            at_max: r(r"\b(max|maximum|maxi|limite)\b|\bau plus haut\b|\bpas (aller )?plus (haut|loin)\b|\ba fond\b"),
            at_min: r(r"\b(min|minimum|mini|deconnectee?s?|detachee?s?)\b|\bau plus bas\b|\ble plus court\b|\bpas (aller )?plus bas\b|\bpas (descendre|baisser)( plus)?\b"),
            fixed: r(r"\b(pas|non) (reglable|ajustable)s?\b|\bpas (le |la |les )?(regler|changer|modifier|ajuster)\b|\bfixes?\b|\bil ny a pas\b|\bna pas de\b|\bpas de \w+( \w+)? sur (cette|la) voiture\b|\bpas disponible\b|\bbloquee?s?\b"),
            adjustable: r(r"\b(reglable|ajustable)s?\b|\bon peut (le |la |les )?(regler|ajuster)\b|\bil y a\b|\belle a\b"),
            refer: r(r"\b(ca|cela|ce|cest|le|la|deja|reglage)\b"),
        ..Default::default() },
        "es" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bpresion (de |del )?fren\w*")),
                (p(&[BrakeBias]), r(r"\breparto( de frenada)?\b|\bbalance (de )?fren\w*|\bbrake bias\b")),
                (p(&[BrakeDucts]), r(r"\b(conductos?|tomas?) (de )?fren\w*|\brefrigeracion (de )?fren\w*")),
                (p(&[FrontWing]), r(r"\baleron delantero\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\baleron trasero\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\bpresion\w*( de (los )?neumaticos)?\b")),
                (p(&[Camber]), r(r"\bcaida\b|\bcamber\b|\bcomba\b")),
                (p(&[Toe]), r(r"\b(con|di)vergencia\b|\btoe\b")),
                (p(&[Caster]), r(r"\bavance\b|\bcaster\b")),
                (p(&[AntiRollBar]), r(r"\bbarras? estabilizadoras?\b|\bestabilizador\w*|\bantivuelco\b|\bbarras? antibalanceo\b")),
                (p(&[Springs]), r(r"\bmuelles?\b|\bresortes?\b")),
                (BUMP, r(r"\bcompresion\b|\bbump\b")),
                (REBOUND, r(r"\bextension\b|\brebote\b|\brebound\b")),
                (DAMPERS, r(r"\bamortiguador\w*|\bamortiguacion\b")),
                (p(&[RideHeight]), r(r"\baltura( libre| de (la )?carroceria)?\b")),
                (p(&[Packers]), r(r"\btopes?\b|\bpackers?\b")),
                (p(&[Radiator]), r(r"\bradiador\w*|\brefrigeracion\b")),
                (p(&[DiffPreload]), r(r"\bprecarga\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\brelacion final\b|\bdesarrollo final\b|\bgrupo\b|\bfinal drive\b")),
                (DIFF, r(r"\bdiferencial\b|\bdiff\b")),
                (p(&[GearRatios]), r(r"\bmarchas\b|\brelaciones( de (cambio|marchas))?\b|\bcaja( de cambios)?\b|\bcambio\b")),
                (p(&[TractionControl]), r(r"\bcontrol de traccion\b|\btraccion\b|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"\bfreno motor\b")),
                (p(&[EngineMap]), r(r"\bmapa( (de )?motor)?\b|\bmapping\b|\bmodo motor\b")),
            ],
            wing: r(r"\balerones?\b|\baero\b|\bcarga( aerodinamica)?\b"),
            front: r(r"\b(delanter[oa]s?|adelante|delante)\b"),
            rear: r(r"\b(traser[oa]s?|atras|detras)\b"),
            at_max: r(r"\b(maximo|max|tope|limite)\b|\bno (se )?(puede|va|da) (subir )?mas( alto| arriba)?\b|\ba tope\b"),
            at_min: r(r"\b(minimo|min|desconectad[ao]s?)\b|\bmas cort[ao]s? posible\b|\bno (se )?(puede|va|da) bajar( mas)?\b|\bno puedo bajar\b|\bmas bajo no\b"),
            fixed: r(r"\bno (es |son )?(ajustable|regulable)s?\b|\bno se puede (ajustar|cambiar|regular|tocar)\b|\bno (puedo|podemos) (ajustar|cambiar|regular)\b|\bfij[oa]s?\b|\bno (hay|tiene)\b|\bno esta disponible\b|\bbloquead[oa]s?\b"),
            adjustable: r(r"\b(ajustable|regulable)s?\b|\bse puede (ajustar|regular)\b|\btiene\b|\bhay\b"),
            refer: r(r"\b(eso|esto|lo|la|el|ya|ajuste)\b"),
        ..Default::default() },
        "it" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bpressione (dei |del )?fren\w*")),
                (p(&[BrakeBias]), r(r"\bripartizione( (di |della )?frenata)?\b|\bbilanciamento (dei )?freni\b|\bbrake bias\b")),
                (p(&[BrakeDucts]), r(r"\bprese (d )?aria (dei )?freni\b|\braffreddamento (dei )?freni\b|\bcondotti (dei )?freni\b")),
                (p(&[FrontWing]), r(r"\b[ld]?(ala|alettone) anteriore\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\b[ld]?(ala|alettone) posteriore\b|\b[ld]?alettone\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\bpression[ei]( (delle |degli )?(gomme|pneumatici))?\b")),
                (p(&[Camber]), r(r"\bcampanatura\b|\bcamber\b")),
                (p(&[Toe]), r(r"\b(con|di)vergenza\b|\btoe\b")),
                (p(&[Caster]), r(r"\bincidenza\b|\bcaster\b")),
                (p(&[AntiRollBar]), r(r"\b(barre? )?[ld]?antirollio\b|\bbarre? stabilizzatric\w*|\bstabilizzator\w*")),
                (p(&[Springs]), r(r"\bmoll[ae]\b")),
                (BUMP, r(r"\bcompressione\b|\bbump\b")),
                (REBOUND, r(r"\bestensione\b|\britorno\b|\brebound\b")),
                (DAMPERS, r(r"\b[ld]?ammortizzator\w*|\bsmorzamento\b")),
                (p(&[RideHeight]), r(r"\b[ld]?altezza( da terra)?\b|\b[ld]?assetto\b")),
                (p(&[Packers]), r(r"\btamponi\b|\bpackers?\b")),
                (p(&[Radiator]), r(r"\bradiator\w*|\braffreddamento\b")),
                (p(&[DiffPreload]), r(r"\bprecarico\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\brapporto finale\b|\bcoppia conica\b|\bfinal drive\b")),
                (DIFF, r(r"\bdifferenziale\b|\bdiff\b")),
                (p(&[GearRatios]), r(r"\brapporti( del cambio)?\b|\bcambio\b|\bmarce\b")),
                (p(&[TractionControl]), r(r"\bcontrollo (di |della )?trazione\b|\btrazione\b|\btc\b")),
                (p(&[Abs]), r(r"\b[ld]?abs\b")),
                (p(&[EngineBraking]), r(r"\bfreno motore\b")),
                (p(&[EngineMap]), r(r"\bmappa( motore)?\b|\bmappatura\b|\bmapping\b")),
            ],
            wing: r(r"\b[ld]?(ali|ala)\b|\b[ld]?aero\b|\bcarico( aerodinamico)?\b"),
            front: r(r"\b(anterior[ei]|davanti)\b"),
            rear: r(r"\b(posterior[ei]|dietro)\b"),
            at_max: r(r"\b(massimo|max|limite)\b|\bnon (si )?(puo|va) (salire )?(di )?piu( in alto| su)?\b|\ba fondo\b"),
            at_min: r(r"\b(minimo|min|scollegat[ao]|staccat[ao])\b|\bil piu corto\b|\bnon (si )?(puo|va) (scendere|abbassare)( di piu)?\b|\bnon (si )?(puo|va) piu (giu|in basso)\b"),
            fixed: r(r"\bnon (e |sono )?regolabil\w*|\bnon (si )?(puo|possono) (regolare|cambiare|modificare)\b|\bfiss[oaie]\b|\bnon ce\b|\bnon ha\b|\bnon disponibile\b|\bbloccat[oaie]\b"),
            adjustable: r(r"\bregolabil\w*|\bsi (puo|possono) regolare\b|\bha\b|\bce\b"),
            refer: r(r"\b(questo|quello|lo|la|il|gia|regolazione)\b"),
        ..Default::default() },
        "pl" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bcisnieni\w* (w )?hamulc\w*|\bsi[łl]\w* hamowania\b")),
                (p(&[BrakeBias]), r(r"\bbalans\w* (hamulc|hamowani)\w*|\brozk[łl]ad\w* (si[łl]y )?hamowania\b|\bbrake bias\b")),
                (p(&[BrakeDucts]), r(r"\bch[łl]odzeni\w* hamulc\w*|\bwloty? (powietrza )?(do )?hamulc\w*")),
                (p(&[FrontWing]), r(r"\bprzedni\w* (skrzyd[łl]\w*|spojler\w*)|\bsplitter\b")),
                (p(&[RearWing]), r(r"\btyln\w* (skrzyd[łl]\w*|spojler\w*)|\bspojler\w*")),
                (p(&[TyrePressure]), r(r"\bcisnieni\w*( (w )?opon\w*)?")),
                (p(&[Camber]), r(r"\bpochyleni\w*( kol)?\b|\bcamber\b|\bkamber\b")),
                (p(&[Toe]), r(r"\b(roz)?zbieznosc\w*|\btoe\b")),
                (p(&[Caster]), r(r"\bwyprzedzeni\w*|\bcaster\b")),
                (p(&[AntiRollBar]), r(r"\b(drazk\w* )?stabilizator\w*")),
                (p(&[Springs]), r(r"\bsprezyn\w*")),
                (BUMP, r(r"\bdobici\w*|\bkompresj\w*|\bbump\b")),
                (REBOUND, r(r"\bodbici\w*|\brebound\b")),
                (DAMPERS, r(r"\bamortyzator\w*|\bt[łl]umieni\w*")),
                (p(&[RideHeight]), r(r"\bprzeswit\w*|\bwysokosc\w*( zawieszenia)?|\bride height\b")),
                (p(&[Packers]), r(r"\bodbojnik\w*|\bpackers?\b")),
                (p(&[Radiator]), r(r"\bch[łl]odnic\w*|\bch[łl]odzeni\w*")),
                (p(&[DiffPreload]), r(r"\bnapieci\w* wstepn\w*|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\bprze[łl]ozeni\w* g[łl]own\w*|\bfinal drive\b")),
                (DIFF, r(r"\bdyferencja[łl]\w*|\bszper\w*|\bdiff\b")),
                (p(&[GearRatios]), r(r"\bbieg\w*|\bskrzyni\w*")),
                (GEARING, r(r"\bprze[łl]ozeni\w*")),
                (p(&[TractionControl]), r(r"\bkontrol\w* trakcji\b|\btrakcj\w*|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"\bhamowani\w* silnikiem\b")),
                (p(&[EngineMap]), r(r"\bmap\w* silnika\b|\bmapowani\w*|\bmap[aey]\b")),
            ],
            wing: r(r"\bskrzyd[łl]\w*|\baero\b|\bdocisk\w*"),
            front: r(r"\b(przod\w*|przedni\w*)\b"),
            rear: r(r"\b(ty[łl]\w*|tyln\w*)\b"),
            at_max: r(r"\b(max|maks|maksimum|maksymaln\w*|limit)\b|\bnie (da sie|mozna|idzie) (juz )?(wyzej|wiecej|dalej)\b|\bna maksa\b|\bdo konca\b"),
            at_min: r(r"\b(min|minimum|minimaln\w*|najkrotsz\w*|od[łl]aczon\w*)\b|\bnie (da sie|mozna|idzie) (juz )?(nizej|mniej|krocej)\b"),
            fixed: r(r"\bnie ma regulacj\w*|\bnieregulowan\w*|\bnie (da sie|mozna) (tego )?(ustawic|zmienic|regulowac|wyregulowac)\b|\bsta[łl][aey]?\b|\bnie ma\b|\bniedostepn\w*|\bzablokowan\w*"),
            adjustable: r(r"\bregulowan\w*|\bmozna (to )?(ustawic|regulowac)\b|\bma\b"),
            refer: r(r"\b(to|tego|ten|ta|juz|ustawieni\w*)\b"),
        ..Default::default() },
        "pt" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bpressao (do |dos |de )?freio\w*")),
                (p(&[BrakeBias]), r(r"\bbalanco (de |do )?freio\w*|\bdistribuicao (de )?frenagem\b|\bbrake bias\b|\bbias\b")),
                (p(&[BrakeDucts]), r(r"\bdutos? (de |do )?freio\w*|\brefrigeracao (dos |do )?freio\w*")),
                (p(&[FrontWing]), r(r"\basa dianteira\b|\bsplitter\b")),
                (p(&[RearWing]), r(r"\basa traseira\b|\baerofolio\b|\bspoiler\b")),
                (p(&[TyrePressure]), r(r"\bpressao\w*( dos pneus)?\b|\bpressoes\b|\bcalibragem\b")),
                (p(&[Camber]), r(r"\bcambagem\b|\bcamber\b|\bcambre\b")),
                (p(&[Toe]), r(r"\b(con|di)vergencia\b|\btoe\b")),
                (p(&[Caster]), r(r"\bcaster\b|\bavanco\b")),
                (p(&[AntiRollBar]), r(r"\bbarras? (estabilizadoras?|anti ?rolagem)\b|\bestabilizador\w*|\banti ?rolagem\b")),
                (p(&[Springs]), r(r"\bmolas?\b")),
                (BUMP, r(r"\bcompressao\b|\bbump\b")),
                (REBOUND, r(r"\bretorno\b|\bextensao\b|\brebound\b")),
                (DAMPERS, r(r"\bamortecedor\w*|\bamortecimento\b")),
                (p(&[RideHeight]), r(r"\baltura( do carro| livre)?\b")),
                (p(&[Packers]), r(r"\bbatentes?\b|\bpackers?\b")),
                (p(&[Radiator]), r(r"\bradiador\w*|\barrefecimento\b|\brefrigeracao\b")),
                (p(&[DiffPreload]), r(r"\bpre ?carga\b|\bpre ?load\b")),
                (p(&[FinalDrive]), r(r"\brelacao final\b|\bcoroa\b|\bfinal drive\b")),
                (DIFF, r(r"\bdiferencial\b|\bdiff\b")),
                (p(&[GearRatios]), r(r"\bmarchas\b|\brelacoes( de marcha)?\b|\bcaixa( de cambio)?\b|\bcambio\b")),
                (p(&[TractionControl]), r(r"\bcontrole de tracao\b|\btracao\b|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"\bfreio motor\b")),
                (p(&[EngineMap]), r(r"\bmapa( do motor)?\b|\bmapeamento\b|\bmapping\b")),
            ],
            wing: r(r"\basas?\b|\baero\b|\bdownforce\b"),
            front: r(r"\b(dianteir[oa]s?|frente)\b"),
            rear: r(r"\b(traseir[oa]s?|atras)\b"),
            at_max: r(r"\b(maximo|max|limite)\b|\bnao (da|pode|vai) (pra |para )?(subir )?mais( alto)?\b|\bno talo\b"),
            at_min: r(r"\b(minimo|min|desconectad[ao]s?)\b|\bmais curt[ao]s? possivel\b|\bnao (da|pode|vai) (pra |para )?(descer|baixar)( mais)?\b"),
            fixed: r(r"\bnao (e |sao )?(ajustave(l|is)|regulave(l|is))\b|\bnao (da|pode) (pra |para )?(ajustar|mudar|regular|alterar)\b|\bfix[oa]s?\b|\bnao (tem|existe|ha)\b|\bnao (esta )?disponivel\b|\btravad[oa]s?\b"),
            adjustable: r(r"\b(ajustave(l|is)|regulave(l|is))\b|\bda (pra |para )?(ajustar|regular)\b|\btem\b|\bexiste\b"),
            refer: r(r"\b(isso|isto|esse|essa|ja|ajuste)\b"),
        ..Default::default() },
        "ru" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"\bдавлени\w* (в )?тормоз\w*|\bтормозн\w* давлени\w*")),
                (p(&[BrakeBias]), r(r"\bбаланс\w* тормоз\w*|\bтормозн\w* баланс\w*|\bраспределени\w* тормозн\w*")),
                (p(&[BrakeDucts]), r(r"\bохлаждени\w* тормоз\w*|\bвоздуховод\w*|\bтормозн\w* (воздуховод|канал)\w*")),
                (p(&[FrontWing]), r(r"\bпередн\w* (анти)?крыл\w*|\bсплиттер\w*")),
                (p(&[RearWing]), r(r"\bзадн\w* (анти)?крыл\w*|\bспойлер\w*")),
                (p(&[TyrePressure]), r(r"\bдавлени\w*( (в )?шин\w*)?")),
                (p(&[Camber]), r(r"\bразвал\w*|\bк[эа]мбер\w*")),
                (p(&[Toe]), r(r"\bсхождени\w*")),
                (p(&[Caster]), r(r"\bкастер\w*")),
                (p(&[AntiRollBar]), r(r"\bстабилизатор\w*")),
                (p(&[Springs]), r(r"\bпружин\w*")),
                (BUMP, r(r"\bсжати\w*|\bбамп\w*")),
                (REBOUND, r(r"\bотбо\w*|\bрибаунд\w*")),
                (DAMPERS, r(r"\bамортизатор\w*|\bдемпф\w*")),
                (p(&[RideHeight]), r(r"\bклиренс\w*|\bвысот\w*|\bдорожн\w* просвет\w*")),
                (p(&[Packers]), r(r"\bпакер\w*|\bотбойник\w*")),
                (p(&[Radiator]), r(r"\bрадиатор\w*|\bохлаждени\w*")),
                (p(&[DiffPreload]), r(r"\bпреднатяг\w*|\bпредварительн\w* натяг\w*")),
                (p(&[FinalDrive]), r(r"\bглавн\w* (пар|передач)\w*")),
                (DIFF, r(r"\bдифференциал\w*|\bдифф\w*")),
                (p(&[GearRatios]), r(r"\bпередач\w*|\bкоробк\w*")),
                (GEARING, r(r"\bпередаточн\w*")),
                (p(&[TractionControl]), r(r"\bтрекшн\w*|\bконтрол\w* тяги\b|\bантипробуксовочн\w*|\bтяг[аиу]\b|\bтс\b|\btc\b")),
                (p(&[Abs]), r(r"\bабс\b|\babs\b")),
                (p(&[EngineBraking]), r(r"\bторможени\w* (двигател|мотор)\w*")),
                (p(&[EngineMap]), r(r"\bкарт\w* (двигател|мотор)\w*|\bмаппинг\w*")),
            ],
            wing: r(r"\b(анти)?крыл\w*|\bаэро\w*|\bприжим\w*"),
            front: r(r"\b(перед\w*|спереди)\b"),
            rear: r(r"\b(зад\w*|сзади)\b"),
            at_max: r(r"\bмаксимум\w*|\bмаксимальн\w*|\bна пределе\b|\bпредел\w*|\b(больше|выше) нельзя\b|\bне (ид[её]т|получается) (выше|больше)\b|\bдо упора\b"),
            at_min: r(r"\bминимум\w*|\bминимальн\w*|\bсамы\w* коротк\w*|\bотсоединен\w*|\b(ниже|меньше|короче) нельзя\b|\bне (ид[её]т|получается) (ниже|меньше)\b"),
            fixed: r(r"\bне регулиру\w*|\bнерегулируем\w*|\bнельзя (менять|регулировать|настроить|изменить)\b|\bфиксирован\w*|\bнет\b|\bнедоступн\w*|\bзаблокирован\w*"),
            adjustable: r(r"\bрегулиру\w*|\bможно (менять|регулировать|настроить)\b|\bесть\b"),
            refer: r(r"\b(это|этот|эта|его|уже|настройк\w*)\b"),
        ..Default::default() },
        "ja" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"ブレーキ圧")), (p(&[BrakeBias]), r(r"ブレーキバイアス|制動配分")),
                (p(&[BrakeDucts]), r(r"ブレーキダクト|ブレーキ冷却")), (p(&[FrontWing]), r(r"フロントウイング|前のウイング")),
                (p(&[RearWing]), r(r"リアウイング|後ろのウイング")), (p(&[TyrePressure]), r(r"タイヤ空気圧|空気圧")),
                (p(&[Camber]), r(r"キャンバー")), (p(&[Toe]), r(r"トー角|トーイン|トーアウト")),
                (p(&[Caster]), r(r"キャスター")), (p(&[AntiRollBar]), r(r"アンチロールバー|スタビライザー")),
                (p(&[Springs]), r(r"スプリング|バネ")), (BUMP, r(r"バンプ")), (REBOUND, r(r"リバウンド")),
                (DAMPERS, r(r"ダンパー|減衰")), (p(&[RideHeight]), r(r"車高")), (p(&[Packers]), r(r"パッカー")),
                (p(&[Radiator]), r(r"ラジエーター")), (p(&[DiffPreload]), r(r"プリロード")),
                (p(&[FinalDrive]), r(r"ファイナルドライブ|最終減速比")), (DIFF, r(r"ディファレンシャル|デフ")),
                (p(&[GearRatios]), r(r"ギア比")), (p(&[TractionControl]), r(r"トラクションコントロール|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")), (p(&[EngineBraking]), r(r"エンジンブレーキ")), (p(&[EngineMap]), r(r"エンジンマップ")),
            ],
            wing: r(r"ウイング|ウィング"), front: r(r"フロント|前輪|前"), rear: r(r"リア|後輪|後ろ"),
            at_max: r(r"最大|上限|これ以上(上げ|増や)せない"), at_min: r(r"最小|下限|これ以上(下げ|減ら)せない"),
            fixed: r(r"固定|調整できない|変更できない"), adjustable: r(r"調整できる|変更できる"),
            refer: r(r"それ|これ|すでに|もう|設定"),
        ..Default::default() },
        "ko" => SetupWords {
            params: vec![
                (p(&[BrakePressure]), r(r"브레이크 ?압력")),
                (p(&[BrakeBias]), r(r"브레이크 ?(바이어스|밸런스)|제동 ?배분")),
                (p(&[BrakeDucts]), r(r"브레이크 ?(덕트|냉각)")),
                (p(&[FrontWing]), r(r"(프론트|앞) ?윙|스플리터")),
                (p(&[RearWing]), r(r"(리어|뒤) ?윙|스포일러")),
                (p(&[TyrePressure]), r(r"공기압|타이어 ?압력|압력")),
                (p(&[Camber]), r(r"캠버")),
                (p(&[Toe]), r(r"토우|토 ?인|토 ?아웃")),
                (p(&[Caster]), r(r"캐스터")),
                (p(&[AntiRollBar]), r(r"안티 ?롤 ?바|스태빌라이저|롤바")),
                (p(&[Springs]), r(r"스프링")),
                (BUMP, r(r"범프")),
                (REBOUND, r(r"리바운드")),
                (DAMPERS, r(r"댐퍼|쇼크|쇽업소버|감쇠")),
                (p(&[RideHeight]), r(r"차고|라이드 ?하이트|지상고")),
                (p(&[Packers]), r(r"패커")),
                (p(&[Radiator]), r(r"라디에이터|냉각")),
                (p(&[DiffPreload]), r(r"프리로드")),
                (p(&[FinalDrive]), r(r"파이널 ?드라이브|최종 ?(감속비|기어비)")),
                (DIFF, r(r"디퍼렌셜|디프|차동")),
                (p(&[GearRatios]), r(r"기어비|기어|변속")),
                (p(&[TractionControl]), r(r"트랙션( ?컨트롤)?|\btc\b")),
                (p(&[Abs]), r(r"\babs\b")),
                (p(&[EngineBraking]), r(r"엔진 ?브레이크")),
                (p(&[EngineMap]), r(r"엔진 ?맵|맵핑|매핑")),
            ],
            wing: r(r"윙|날개|다운포스|에어로"),
            front: r(r"앞|프론트|전륜"),
            rear: r(r"뒤|리어|후륜"),
            at_max: r(r"최대|최고|맥스|한계|더 (올릴|높일|늘릴) 수 없|끝까지"),
            at_min: r(r"최소|최저|가장 ?짧|분리|더 (내릴|낮출|줄일) 수 없"),
            fixed: r(r"(조절|조정)(할 수 | ?)없|고정|없어|없음|없습니다|바꿀 수 없|불가"),
            adjustable: r(r"(조절|조정)(할 수 | ?)있|있어|있음|있습니다"),
            refer: r(r"그거|그것|이거|이것|그건|이건|이미|벌써|설정"),
        ..Default::default() },
        _ => return None,
    })
}

impl TalkBack {
    /// A setup fact may be this long: "Carlo, the rear camber is already on the maximum, I can't add more".
    pub const MAX_SETUP_WORDS: usize = 16;
    /// ... and one that names no setting ("it can't go lower") this short.
    pub const MAX_SETUP_WORDS_UNNAMED: usize = 8;
}

/// A setup fact in what was said (the name, greetings and fillers already taken off), or `None`. The limits are looked
/// for first: "can't go higher" also says it can't be changed, and in Korean the "없" of "더 올릴 수 없어" is the "no" of
/// "not adjustable".
pub(super) fn setup_fact_in(rest: &str, words: usize, heard: &str, lang: &str) -> Option<SetupFact> {
    let v = setup_words(&base(lang))?;
    if words > TalkBack::MAX_SETUP_WORDS {
        return None;
    }
    if has_question_mark(heard) || base(lang) == "ja" && static_regex!(r"(ですか|ますか|なの|でしょうか)$").is_match(&TalkBack::normalize(heard)) {
        return None;
    }

    // The settings named, the most specific first, each taken out of the sentence once found
    let mut found: Vec<SetupParam> = Vec::new();
    let mut left = format!(" {rest} ");
    for (params, re) in &v.params {
        if !re.is_match(&left) {
            continue;
        }
        for param in params.iter() {
            if !found.contains(param) {
                found.push(*param);
            }
        }
        left = re.replace_all(&left, " ").into_owned();
    }
    let front = v.front.is_match(rest);
    let rear = v.rear.is_match(rest);
    let axle = if front == rear {
        Axle::Both
    } else if front {
        Axle::Front
    } else {
        Axle::Rear
    };
    if v.wing.is_match(&left) {
        found.push(if axle == Axle::Front { SetupParam::FrontWing } else { SetupParam::RearWing });
    }

    let kind = if v.at_max.is_match(rest) {
        SetupFactKind::AtMax
    } else if v.at_min.is_match(rest) {
        SetupFactKind::AtMin
    } else if v.fixed.is_match(rest) {
        SetupFactKind::Fixed
    } else if v.adjustable.is_match(rest) {
        SetupFactKind::Adjustable
    } else {
        return None;
    };
    if found.is_empty() {
        // "It's already at the max", "kan niet lager": the change Carlo just asked for. Not for "adjustable": that names
        // the setting it is about.
        if kind == SetupFactKind::Adjustable || words > TalkBack::MAX_SETUP_WORDS_UNNAMED || !v.refer.is_match(rest) {
            return None;
        }
        return Some(SetupFact { kind, params: Vec::new(), axle });
    }
    Some(SetupFact { kind, params: found, axle })
}
