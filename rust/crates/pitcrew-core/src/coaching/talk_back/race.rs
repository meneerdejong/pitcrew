//! Port of `Coaching/TalkBack.Race.cs`.
//!
//! Telling Carlo about the race (the owner, 23 October 2026: "I also want to be able to tell Carlo race information
//! like how long or how many laps the race will be. What weather is expected. If there is a mandatory pitstop etc. That
//! way he can strategise accordingly"): "the race is 20 laps", "it's a 45 minute race", "rain is expected around lap
//! 12", "there's one mandatory stop", "tyre change is mandatory", "no refuelling", "double fuel usage". Several in one
//! sentence are taken together. The length needs a word that says it is the race's ("race", "long", "lasts"): "10 laps
//! to go" is a question for Carlo.
//!
//! The words as [`TalkBack::normalize`] leaves them, but a decimal point is kept as " point " ("1.5 hours", "1,5x
//! fuel").
//!
//! The C# names the number of a multiplier `n` (and its tenth `d`) in both halves of one pattern; the `regex` crate
//! wants every name once, so the second half has `n2` and `d2` and the one that matched is taken.

use super::answer::{TalkMessage, TalkValue};
use super::jack::jack_words;
use super::re::{r, static_regex, Re};
use super::{base, by_lang, has_question_mark, length, parse_digits, round, split_words, TalkBack, Thrown};
use crate::strategy::{RaceLength, RacePlan, WeatherForecast};
use std::collections::HashMap;
use std::sync::OnceLock;

/// What the driver tells Carlo about the race (talk-back): what is set is what was said, the rest stays as the plan
/// has it.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct RaceFacts {
    pub laps: Option<i32>,
    pub minutes: Option<i32>,
    pub mandatory_stops: Option<i32>,
    pub tyre_change: Option<bool>,
    pub refuelling: Option<bool>,
    pub weather: Option<WeatherForecast>,
    pub weather_lap: Option<i32>,
    pub fuel_multiplier: Option<f32>,
    pub tyre_wear_multiplier: Option<f32>,
}

impl RaceFacts {
    pub fn any(&self) -> bool {
        self.laps.is_some()
            || self.minutes.is_some()
            || self.mandatory_stops.is_some()
            || self.tyre_change.is_some()
            || self.refuelling.is_some()
            || self.weather.is_some()
            || self.fuel_multiplier.is_some()
            || self.tyre_wear_multiplier.is_some()
    }

    /// Into Carlo's race plan (the one on his page, or the championship round's for this session).
    pub fn apply_to(&self, plan: &mut RacePlan) {
        if let Some(laps) = self.laps {
            plan.length_kind = RaceLength::Laps;
            plan.laps = laps;
            plan.minutes = 0;
        }
        if let Some(minutes) = self.minutes {
            plan.length_kind = RaceLength::Minutes;
            plan.minutes = minutes;
            plan.laps = 0;
        }
        if let Some(stops) = self.mandatory_stops {
            plan.mandatory_stops = stops;
            if stops == 0 {
                plan.mandatory_tyre_change = false; // "there is no pit stop in this race": no tyres to change in one either
            }
        }
        if let Some(tyres) = self.tyre_change {
            plan.mandatory_tyre_change = tyres;
            if tyres && plan.mandatory_stops == 0 {
                plan.mandatory_stops = 1;
            }
        }
        if let Some(refuel) = self.refuelling {
            plan.refuelling_allowed = refuel;
        }
        if let Some(weather) = self.weather {
            plan.weather = weather;
            plan.weather_change_lap =
                if matches!(weather, WeatherForecast::RainExpected | WeatherForecast::DryingExpected) { self.weather_lap.unwrap_or(0) } else { 0 };
        }
        if let Some(fuel) = self.fuel_multiplier {
            plan.fuel_multiplier = fuel;
        }
        if let Some(wear) = self.tyre_wear_multiplier {
            plan.tyre_wear_multiplier = wear;
        }
    }

    /// Carlo says back what he took, as phrase keys and values (CarloPhrases makes the sentence).
    pub fn confirmation(&self) -> TalkMessage {
        let mut m = TalkMessage::talkback();
        m.push("talk_race_got", vec![]);
        if let Some(laps) = self.laps {
            m.push("talk_race_laps", vec![TalkValue::LapCount(laps as f32)]);
        }
        if let Some(minutes) = self.minutes {
            m.push("talk_race_minutes", vec![TalkValue::Minutes(minutes as f32)]);
        }
        if let Some(stops) = self.mandatory_stops {
            m.push(if stops == 0 { "talk_race_no_stops" } else { "talk_race_stops" }, vec![TalkValue::StopCount(stops)]);
        }
        if self.tyre_change == Some(true) {
            m.push("talk_race_tyres", vec![]);
        }
        if let Some(refuel) = self.refuelling {
            m.push(if refuel { "talk_race_refuel" } else { "talk_race_no_refuel" }, vec![]);
        }
        match self.weather {
            Some(WeatherForecast::RainExpected) => match self.weather_lap {
                Some(lap) => m.push("talk_race_rain_lap", vec![TalkValue::LapNumber(lap)]),
                None => m.push("talk_race_rain", vec![]),
            },
            Some(WeatherForecast::DryingExpected) => match self.weather_lap {
                Some(lap) => m.push("talk_race_drying_lap", vec![TalkValue::LapNumber(lap)]),
                None => m.push("talk_race_drying", vec![]),
            },
            Some(WeatherForecast::Wet) => m.push("talk_race_wet", vec![]),
            Some(WeatherForecast::Dry) => m.push("talk_race_dry", vec![]),
            None => &mut m,
        };
        if let Some(fuel) = self.fuel_multiplier {
            m.push(if fuel == 0.0 { "talk_race_fuel_off" } else { "talk_race_fuel_mult" }, vec![fuel.into()]);
        }
        if let Some(wear) = self.tyre_wear_multiplier {
            m.push(if wear == 0.0 { "talk_race_wear_off" } else { "talk_race_wear_mult" }, vec![wear.into()]);
        }
        m.add("talk_race_plan", vec![])
    }
}

#[derive(Default)]
struct RaceWords {
    /// The units, as alternatives: "laps?", "minutes?|mins?", "hours?".
    laps: &'static str,
    minutes: &'static str,
    hours: &'static str,
    /// A length is the race's: "race", "long", "lasts".
    context: Re,
    half_hour: Re,
    hour_and_half: Re,
    stops: Re,
    no_stops: Re,
    twice: Re,
    tyre_change: Re,
    no_refuel: Re,
    refuel: Re,
    dry: Re,
    drying: Re,
    rain: Re,
    wet: Re,
    /// The lap the weather turns, with "N" where the number goes.
    weather_lap: &'static str,
    double: &'static str,
    triple: &'static str,
    fuel: &'static str,
    tyre_wear: &'static str,
}

const TIMES_WORDS: &str = "x|times|keer|maal|mal|fois|veces|volte|razy|vezes|раза|раз|배";

/// The Japanese tyre change, `タイヤ交換.*(?:義務|必須)(?!ではない|じゃない|ではありません)|タイヤ.*交換しなければ`: mandatory, said
/// after the tyre change and not taken back ("is not mandatory"), or "the tyres have to be changed".
fn ja_tyre_change(text: &str) -> bool {
    const CHANGE: &str = "タイヤ交換";
    for (at, _) in text.match_indices(CHANGE) {
        // `.` stays on the line
        let after = &text[at + CHANGE.len()..];
        let line = after.split('\n').next().unwrap_or("");
        for word in ["義務", "必須"] {
            for (found, _) in line.match_indices(word) {
                let tail = &after[found + word.len()..];
                if !["ではない", "じゃない", "ではありません"].iter().any(|not| tail.starts_with(not)) {
                    return true;
                }
            }
        }
    }
    static_regex!(r"タイヤ.*交換しなければ").is_match(text)
}

fn race_words(lang: &str) -> Option<&'static RaceWords> {
    static ALL: OnceLock<HashMap<&'static str, RaceWords>> = OnceLock::new();
    by_lang(&ALL, lang_race, lang)
}

fn lang_race(lang: &str) -> Option<RaceWords> {
    Some(match lang {
        "en" => RaceWords {
            laps: "laps?", minutes: "minutes?|mins?", hours: "hours?|hrs?",
            context: r(r"\b(race|long|lasts?|duration|distance|length|raceplan)\b"),
            half_hour: r(r"\bhalf an hour\b|\bhalf hour\b"),
            hour_and_half: r(r"\b(an|one) hour and a half\b|\bone and a half hours?\b"),
            stops: r(r"\b(mandatory|compulsory|required|obligatory)( pit)? ?stops?\b|\bpit ?stops? (is |are )?(mandatory|compulsory|required)\b|\b(have|need|must) to (pit|stop|box)\b|\bmust (pit|stop|box)\b"),
            // "there is no pit stop in this race" (ACC, 11 November 2026) was not understood: any "no pit stop" counts
            no_stops: r(r"\bno (mandatory|compulsory|required)( pit)? ?stops?\b|\bno pit ?stops?\b|\b(there is|there are|theres|there will be|we have|we make|we do) no stops?\b|\bno stops? (in|for|during) (this|the) race\b|\b(dont|do not|wont|will not) have to (pit|stop|box)\b|\b(we|i) (dont|do not|wont|will not|are not going to|am not going to) (pit|box|stop for (tyres|tires|fuel))\b"),
            twice: r(r"\btwice\b|\btwo times\b"),
            tyre_change: r(r"\b(tyre|tire) changes? (is |are )?(mandatory|compulsory|required)\b|\b(mandatory|compulsory|required) (tyre|tire) changes?\b|\b(must|have to|need to) change (the )?(tyres|tires)\b"),
            no_refuel: r(r"\bno refuel\w*|\brefuel\w* (is |are )?(not allowed|banned|forbidden|off|disabled)\b|\b(cant|cannot|can not|not allowed to) refuel\b"),
            refuel: r(r"\brefuel\w* (is |are )?(allowed|on|enabled|permitted)\b"),
            dry: r(r"\b(stays?|staying|will stay|remains?|will remain|will be) dry\b|\bno rain\b|\bdry race\b|\bforecast\w* (says |is )?dry\b"),
            drying: r(r"\bdrying\b|\bdry (out|up)\b|\brain (will )?stops?\b|\bstops? raining\b"),
            rain: r(r"\b(rain|showers?|wet weather)( is| are)? (expected|coming|forecast|predicted|on the way|later)\b|\b(will|going to|gonna|might|could) rain\b|\bforecast\w* (says |is |shows )?(rain|wet|showers)\b"),
            wet: r(r"\b(it is|its|the track is|track is) (wet|raining|soaked)\b|\bwet race\b|\bstarts? (in the )?wet\b"),
            weather_lap: r"\b(around|at|on|from|after|by) lap (N)\b",
            double: "double|twice the", triple: "triple", fuel: r"fuel( usage| consumption| rate)?", tyre_wear: r"(tyre|tire) wear",
        ..Default::default() },
        "nl" => RaceWords {
            // "gronden": Whisper's "ronden", "resplan" its "raceplan" (the owner's wake-word notes, 24 October 2026)
            laps: "ronde|rondes|ronden|rondjes|gronden", minutes: "minuut|minuten|min", hours: "uur|uren",
            context: r(r"\b(race|lang|duurt|duur|afstand|lengte|raceplan|resplan|race plan)\b"),
            half_hour: r(r"\b(een )?half uur\b"),
            hour_and_half: r(r"\banderhalf uur\b"),
            stops: r(r"\bverplicht\w* (pit ?)?stops?\b|\b(pit ?)?stops? (is |zijn )?verplicht\b|\bmoet(en)? (ik |we )?(naar binnen|stoppen|pitten)\b"),
            no_stops: r(r"\bgeen verplicht\w* (pit ?)?stops?\b|\bgeen pit ?stops?\b|\b(er is|er zijn|we maken|we doen) geen stops?\b|\bgeen stops? in deze (race|wedstrijd)\b|\bhoef\w* (ik |we )?niet (naar binnen|te stoppen|te pitten)\b|\b(we|ik) (gaan|ga) niet (naar binnen|pitten)\b"),
            twice: r(r"\btwee ?keer\b|\btweemaal\b"),
            tyre_change: r(r"\b(bandenwissel|banden wissel\w*|nieuwe banden) (is )?verplicht\b|\bverplicht\w* bandenwissel\b|\bmoet(en)? (ik |we )?(van )?banden wisselen\b"),
            no_refuel: r(r"\bgeen (bij)?tanken\b|\b(bij)?tanken (is |mag )?niet\b|\bmag niet (bij)?tanken\b"),
            refuel: r(r"\b(bij)?tanken (mag|is toegestaan)\b"),
            dry: r(r"\bblijft droog\b|\bgeen regen\b|\bdroge race\b|\bvoorspelling\w* (zegt |is )?droog\b"),
            drying: r(r"\bdroogt op\b|\bopdrogen\b|\bstopt met regenen\b|\bregen stopt\b"),
            rain: r(r"\bregen (wordt )?verwacht\b|\bgaat (het )?regenen\b|\bregen op komst\b|\bkomt regen\b|\bvoorspelling\w* (zegt |is )?regen\b|\bbuien\b"),
            wet: r(r"\b(het is|de baan is|baan is) nat\b|\bnatte race\b|\bhet regent\b"),
            weather_lap: r"\b(rond|vanaf|in|na|bij) (ronde|rondje) (N)\b",
            double: "dubbel|dubbele", triple: "driedubbel|driedubbele", fuel: r"(brandstof|verbruik)\w*", tyre_wear: r"bandenslijtage|slijtage",
        ..Default::default() },
        "de" => RaceWords {
            laps: "runde|runden", minutes: "minute|minuten|min", hours: "stunde|stunden|std",
            context: r(r"\b(rennen|race|lang|dauert|dauer|distanz|lange|rennplan)\b"),
            half_hour: r(r"\bhalbe stunde\b"),
            hour_and_half: r(r"\b(eineinhalb|anderthalb) stunden\b"),
            stops: r(r"\bpflicht\w*stopp?\w*|\b(box(en)?stopp?s?|stopps?) (ist |sind )?pflicht\b|\bmuss (ich |man )?(an die box|reinkommen|stoppen)\b"),
            no_stops: r(r"\bkein\w* pflicht\w*|\bkein\w* (box(en)?)?stopp? (notig|pflicht)\b|\bkein\w* (boxen|pit) ?stopps?\b|\bes gibt kein\w* stopps?\b"),
            twice: r(r"\bzwei ?mal\b"),
            tyre_change: r(r"\breifenwechsel (ist )?pflicht\b|\bpflicht\w* reifenwechsel\b|\bmuss (die )?reifen wechseln\b"),
            no_refuel: r(r"\bkein (nach)?tanken\b|\b(nach)?tanken (ist )?(nicht erlaubt|verboten|aus)\b|\bdarf (man )?nicht (nach)?tanken\b"),
            refuel: r(r"\b(nach)?tanken (ist )?erlaubt\b"),
            dry: r(r"\bbleibt trocken\b|\bkein regen\b|\btrockenes rennen\b|\bvorhersage (sagt |ist )?trocken\b"),
            drying: r(r"\btrocknet (ab|auf)\b|\babtrocknen\b|\bregen hort auf\b|\bhort auf zu regnen\b"),
            rain: r(r"\bregen (ist |wird )?(erwartet|angesagt|vorhergesagt)\b|\b(wird|soll) (es )?regnen\b|\bregen kommt\b|\bvorhersage (sagt |ist )?regen\b|\bschauer\b"),
            wet: r(r"\b(es ist|die strecke ist|strecke ist) nass\b|\bnasses rennen\b|\bes regnet\b"),
            weather_lap: r"\b(um|ab|in|nach|gegen) runde (N)\b",
            double: "doppelt|doppelter|doppelte|doppelten", triple: "dreifach|dreifacher|dreifache|dreifachen", fuel: r"(sprit|benzin|kraftstoff|verbrauch)\w*", tyre_wear: r"reifen(verschlei(ss|ß)|abnutzung)|verschlei(ss|ß)",
        ..Default::default() },
        "fr" => RaceWords {
            laps: "tour|tours", minutes: "minute|minutes|min", hours: "heure|heures",
            context: r(r"\b(course|dure|duree|longue|distance)\b"),
            half_hour: r(r"\b(une )?demi heure\b"),
            hour_and_half: r(r"\b(une )?heure et demie\b"),
            stops: r(r"\b(arrets?|stops?|passages? aux stands)( aux stands)? obligatoires?\b|\bfaut (sarreter|passer aux stands|rentrer)\b"),
            no_stops: r(r"\bpas d(arret|e stop|e passage)\w*|\baucun arret\b"),
            twice: r(r"\bdeux fois\b"),
            tyre_change: r(r"\bchangement de pneus obligatoire\b|\bfaut changer (les )?pneus\b"),
            no_refuel: r(r"\bpas de ravitaillement\b|\bravitaillement (est )?(interdit|desactive)\b|\bon ne peut pas ravitailler\b"),
            refuel: r(r"\bravitaillement (est )?(autorise|permis)\b"),
            dry: r(r"\breste(ra)? sec\b|\bpas de pluie\b|\bcourse seche\b|\bmeteo (annonce |dit )?(du )?sec\b"),
            drying: r(r"\b(va )?secher\b|\bsechage\b|\barrete de pleuvoir\b|\bpluie sarrete\b"),
            rain: r(r"\bpluie (est )?(prevue|annoncee|attendue)\b|\bva pleuvoir\b|\bmeteo (annonce |dit )?(de la )?pluie\b|\baverses?\b"),
            wet: r(r"\b(cest|la piste est|piste est) (mouillee?|humide)\b|\bcourse sous la pluie\b|\bil pleut\b"),
            weather_lap: r"\b(vers le|au|a partir du|apres le|au bout du) tour (N)\b",
            double: "double", triple: "triple", fuel: r"(essence|carburant|consommation)", tyre_wear: r"usure( des pneus)?",
        ..Default::default() },
        "es" => RaceWords {
            laps: "vuelta|vueltas", minutes: "minuto|minutos|min", hours: "hora|horas",
            context: r(r"\b(carrera|dura|duracion|larga|distancia)\b"),
            half_hour: r(r"\bmedia hora\b"),
            hour_and_half: r(r"\b(una )?hora y media\b"),
            stops: r(r"\b(parada|paradas|pit ?stops?|entrada a boxes) obligatorias?\b|\b(hay que|tengo que|tenemos que) (parar|entrar)\b"),
            no_stops: r(r"\bno hay parada\w*|\bsin parada\w* obligatoria\w*|\bninguna parada\b"),
            twice: r(r"\bdos veces\b"),
            tyre_change: r(r"\bcambio de neumaticos obligatorio\b|\b(hay que|tengo que) cambiar (los )?neumaticos\b"),
            no_refuel: r(r"\bno se puede repostar\b|\bsin repostaje\b|\brepostaje (esta )?(prohibido|desactivado)\b|\bno hay repostaje\b"),
            refuel: r(r"\brepostaje (esta )?permitido\b|\bse puede repostar\b"),
            dry: r(r"\b(sigue|seguira|se mantiene) seco\b|\bno (va a llover|hay lluvia)\b|\bsin lluvia\b|\bcarrera en seco\b"),
            drying: r(r"\bse (va a )?secar\b|\bsecandose\b|\b(deja|para) de llover\b"),
            rain: r(r"\blluvia (esta )?(prevista|esperada|anunciada)\b|\bva a llover\b|\bse espera lluvia\b|\bpronostico (dice |es )?lluvia\b|\bchubascos\b"),
            wet: r(r"\b(esta|la pista esta|pista esta) mojada\b|\bcarrera en mojado\b|\besta lloviendo\b|\bllueve\b"),
            weather_lap: r"\b(sobre|en|desde|a partir de|hacia) la vuelta (N)\b",
            double: "doble", triple: "triple", fuel: r"(combustible|gasolina|consumo)", tyre_wear: r"desgaste( de (los )?neumaticos)?",
        ..Default::default() },
        "it" => RaceWords {
            laps: "giro|giri", minutes: "minuto|minuti|min", hours: "ora|ore",
            context: r(r"\b(gara|dura|durata|lunga|distanza)\b"),
            half_hour: r(r"\bmezz ?ora\b"),
            hour_and_half: r(r"\b(un ?)?ora e mezza\b"),
            stops: r(r"\b(sosta|soste|pit ?stop) obbligatori[ae]\b|\bobbligo di (sosta|pit stop|fermarsi)\b|\bdevo (fermarmi|rientrare)\b"),
            no_stops: r(r"\bnessuna sosta\b|\bniente soste?\b|\bsenza sost[ae] obbligatori[ae]\b"),
            twice: r(r"\bdue volte\b"),
            tyre_change: r(r"\bcambio (delle )?gomme obbligatorio\b|\bdevo cambiare (le )?gomme\b"),
            no_refuel: r(r"\b(niente|senza) rifornimento\b|\brifornimento (e )?(vietato|disattivato|non consentito)\b|\bnon si puo fare rifornimento\b"),
            refuel: r(r"\brifornimento (e )?(consentito|permesso)\b"),
            dry: r(r"\b(resta|restera|rimane|rimarra) asciutt[ao]\b|\bniente pioggia\b|\bgara asciutta\b"),
            drying: r(r"\bsi asciuga\b|\basciugando\b|\bsmette di piovere\b|\bla pioggia (si )?ferma\b"),
            rain: r(r"\bpioggia (e )?(prevista|attesa|annunciata)\b|\bpiovera\b|\bsta per piovere\b|\bmeteo (dice |da )?pioggia\b|\bacquazzon\w*"),
            wet: r(r"\b(e|la pista e|pista e) bagnat[ao]\b|\bgara sul bagnato\b|\bsta piovendo\b|\bpiove\b"),
            weather_lap: r"\b(verso il|al|dal|dopo il|intorno al) giro (N)\b",
            double: "doppio|doppia", triple: "triplo|tripla", fuel: r"(carburante|benzina|consumo)", tyre_wear: r"usura( (delle )?gomme)?",
        ..Default::default() },
        "pt" => RaceWords {
            laps: "volta|voltas", minutes: "minuto|minutos|min", hours: "hora|horas",
            context: r(r"\b(corrida|dura|duracao|longa|distancia)\b"),
            half_hour: r(r"\bmeia hora\b"),
            hour_and_half: r(r"\b(uma )?hora e meia\b"),
            stops: r(r"\b(parada|paradas|pit ?stops?) obrigatori[ao]s?\b|\b(tenho|temos|tem) que (parar|entrar|fazer pit)\b"),
            no_stops: r(r"\bsem parada\w* obrigatori\w*|\bnao (tem|ha) parada\w*|\bnenhuma parada\b"),
            twice: r(r"\bduas vezes\b"),
            tyre_change: r(r"\btroca de pneus obrigatoria\b|\b(tenho|temos) que trocar (os )?pneus\b"),
            no_refuel: r(r"\bsem reabastecimento\b|\bnao (pode|da) (para )?reabastecer\b|\breabastecimento (e )?(proibido|desligado)\b"),
            refuel: r(r"\breabastecimento (e )?permitido\b|\bpode reabastecer\b"),
            dry: r(r"\b(continua|vai ficar|fica) seco\b|\bsem chuva\b|\bnao vai chover\b|\bcorrida seca\b"),
            drying: r(r"\bvai secar\b|\bsecando\b|\bpara de chover\b|\ba chuva para\b"),
            rain: r(r"\bchuva (e )?(prevista|esperada)\b|\bvai chover\b|\bprevisao (diz |de |e )?chuva\b|\bpancadas\b"),
            wet: r(r"\b(esta|a pista esta|pista esta) molhada\b|\bcorrida na chuva\b|\besta chovendo\b|\bchove\b"),
            weather_lap: r"\b(perto da|na|a partir da|depois da|la pela) volta (N)\b",
            double: "dobro|dobrado|duplo", triple: "triplo", fuel: r"(combustivel|gasolina|consumo)", tyre_wear: r"desgaste( dos pneus)?",
        ..Default::default() },
        // Polish as Normalize leaves it: "okrążenia" is "okrazenia", "wyścig" is "wyscig", "pół" is "pol"; ł kept.
        "pl" => RaceWords {
            laps: "okrazenie|okrazenia|okrazen", minutes: "minuta|minuty|minut|min", hours: "godzina|godziny|godzin|godzine",
            context: r(r"\b(wyscig|wyscigu|trwa|dlugosc|dystans)\b"),
            half_hour: r(r"\bpol godziny\b"),
            hour_and_half: r(r"\bpoltorej godziny\b"),
            stops: r(r"\bobowiazkow\w* (pit ?stop\w*|postoj\w*|zjazd\w*)|\b(pit ?stop\w*|postoj\w*|zjazd\w*) (jest )?obowiazkow\w*|\b(trzeba|musze) zjechac\b"),
            no_stops: r(r"\bbez obowiazkow\w*|\bnie ma obowiazkow\w*|\bnie trzeba zjezdzac\b|\b(nie ma|bez) (pit ?stop\w*|postoj\w*|zjazd\w*)"),
            twice: r(r"\bdwa razy\b|\bdwukrotnie\b"),
            tyre_change: r(r"\bobowiazkow\w* wymian\w* opon\b|\bwymian\w* opon (jest )?obowiazkow\w*|\btrzeba (z|wy)mienic opony\b"),
            no_refuel: r(r"\bbez tankowania\b|\btankowanie (jest )?(zabronione|wy[łl]aczone)\b|\bnie (mozna|wolno) tankowac\b"),
            refuel: r(r"\btankowanie (jest )?dozwolone\b|\bmozna tankowac\b"),
            dry: r(r"\b(bedzie|zostanie|pozostanie) sucho\b|\bbez deszczu\b|\bnie bedzie padac\b|\bsuchy wyscig\b"),
            drying: r(r"\bschnie\b|\bprzesycha\b|\bprzestanie padac\b|\bdeszcz ustanie\b"),
            rain: r(r"\b(deszcz|opady) (jest |sa )?(spodziewan\w*|przewidywan\w*|zapowiadan\w*)|\bbedzie padac\b|\bzacznie padac\b|\bprognoz\w* (mowi |zapowiada )?deszcz\b"),
            wet: r(r"\b(jest|tor jest) mokr\w*|\bmokry wyscig\b|\bpada deszcz\b"),
            weather_lap: r"\b(okolo|od|na|po) (okrazeni\w*|kolku) (N)\b",
            double: r"podwojn\w*", triple: r"potrojn\w*", fuel: r"(paliw\w*|zuzyci\w* paliwa)", tyre_wear: r"zuzyci\w* opon",
        ..Default::default() },
        "ru" => RaceWords {
            laps: "круг|круга|кругов", minutes: "минута|минуты|минут|мин", hours: "час|часа|часов",
            context: r(r"\b(гонка|гонки|гонку|длится|длительность|дистанция)\b"),
            half_hour: r(r"\bполчаса\b"),
            hour_and_half: r(r"\bполтора часа\b"),
            stops: r(r"\bобязательн\w* (пит ?стоп\w*|остановк\w*|заезд\w*)|\b(пит ?стоп\w*|остановк\w*) обязательн\w*|\b(нужно|надо) заехать\b"),
            no_stops: r(r"\bбез обязательн\w*|\bнет обязательн\w*|\b(без|нет|не будет) (пит ?стоп\w*|остановк\w*)"),
            twice: r(r"\bдва раза\b|\bдважды\b"),
            tyre_change: r(r"\bобязательн\w* смен\w* шин\b|\bсмен\w* шин обязательн\w*|\b(нужно|надо) (по)?менять шины\b"),
            no_refuel: r(r"\bбез дозаправк\w*|\bдозаправк\w* (запрещен\w*|отключен\w*)|\bнельзя заправляться\b"),
            refuel: r(r"\bдозаправк\w* разрешен\w*|\bможно заправляться\b"),
            dry: r(r"\b(будет|останется) сухо\b|\bбез дождя\b|\bдождя не будет\b|\bсухая гонка\b"),
            drying: r(r"\bподсыхает\b|\bвысохнет\b|\bдождь (закончится|прекратится)\b"),
            rain: r(r"\b(ожидается|обещают|будет) дождь\b|\bдождь (ожидается|обещают)\b|\bпойд[её]т дождь\b|\bпрогноз\w* (обещает |говорит )?дождь\b|\bливн\w*|\bливень\b"),
            wet: r(r"\bмокро\b|\bмокрая (трасса|гонка)\b|\bтрасса мокрая\b|\bид[её]т дождь\b"),
            weather_lap: r"\b(около|на|с|после|к) (N)\w*(?: \w{1,2})? круг\w*",
            double: r"двойн\w*", triple: r"тройн\w*", fuel: r"(расход\w* топлива|топлив\w*|бензин\w*)", tyre_wear: r"износ\w* шин",
        ..Default::default() },
        "ja" => RaceWords {
            laps: "周", minutes: "分", hours: "時間",
            context: r(r"(レース|決勝|長さ|時間)") ,
            hour_and_half: r(r"(1|一)時間半"), half_hour: r(r"30分|半時間"),
            stops: r(r"(義務|必須).*(ピットストップ|ピットイン|ピット)|ピットストップ.*(義務|必須)"),
            no_stops: r(r"(義務|必須).*(ピットストップ|ピットイン|ピット).*(ない|不要|なし)|(ピットストップ|ピットイン).*(不要|必要ない|なし)"),
            twice: r(r"(2回|二回)"), tyre_change: Re::custom(r"タイヤ交換.*(?:義務|必須)(?!ではない|じゃない|ではありません)|タイヤ.*交換しなければ", ja_tyre_change),
            no_refuel: r(r"給油.*(禁止|不可|できない|許可されていない|許可されません|許可されない)"), refuel: r(r"給油.*(可能|許可|できる)"),
            dry: r(r"(雨は降らない|ドライレース)"), drying: r(r"(路面が乾|雨が止む)"),
            rain: r(r"(雨の予報|雨が降る|雨が予想)"), wet: r(r"(ウェットレース|路面が濡れて)"),
            weather_lap: r"(N)周(?:目(?:ごろ|頃|から|に)?|ごろ|頃|から|に)",
            double: "2倍|二倍", triple: "3倍|三倍", fuel: "燃料", tyre_wear: "タイヤ摩耗",
        ..Default::default() },
        // Korean: digits for the numbers, and parts of words (the particles stay on).
        "ko" => RaceWords {
            laps: "랩|바퀴", minutes: "분", hours: "시간",
            context: r(r"(레이스|경기|길이|동안|진행)"),
            hour_and_half: r(r"(한|1) ?시간 ?반"),
            stops: r(r"(의무 ?(피트 ?스톱|피트|정차|스톱)|(피트 ?스톱|피트인|정차)(이|은|는)? ?의무|꼭 ?(피트|들어가))"),
            no_stops: r(r"(의무 ?(피트|정차|스톱)\w* ?없|피트 ?스톱 ?(안 ?해도|필요 ?없|(이|은|는)? ?없))"),
            twice: r(r"두 ?번"),
            tyre_change: r(r"(타이어 ?교체(가|는)? ?의무|의무 ?타이어 ?교체|타이어를? ?(꼭 ?)?바꿔야)"),
            no_refuel: r(r"((주유|급유) ?(금지|불가|안 ?돼|없))"),
            refuel: r(r"((주유|급유) ?(가능|허용))"),
            dry: r(r"(비 ?(안 ?와|없|안 ?올)|계속 ?건조|드라이 ?레이스)"),
            drying: r(r"(마를|말라|건조해질|비가 ?그칠|비 ?그친)"),
            rain: r(r"(비 ?(예보|예상|올|온대|소식)|비가 ?(올|온대|내릴))"),
            wet: r(r"(웻 ?레이스|노면이 ?젖|비가 ?(와요|오고|내리고))"),
            weather_lap: r"(N) ?랩(쯤|부터|에|째)",
            double: "두 ?배|2 ?배", triple: "세 ?배|3 ?배", fuel: "(연료|기름)", tyre_wear: "타이어 ?(마모|소모)",
        ..Default::default() },
        _ => return None,
    })
}

/// The patterns made of a language's words and numbers.
struct RaceRegexes {
    length: Re,
    weather_lap: Re,
    fuel_times: Re,
    wear_times: Re,
    fuel_words: Re,
    wear_words: Re,
    /// `^(laps)$` and `^(hours)$`: which unit a length was said in.
    laps_unit: Re,
    hours_unit: Re,
}

/// The numbers of a language as an alternative: digits, then its number words (the longest first).
fn number_pattern(lang: &str) -> String {
    match jack_words(lang).filter(|j| !j.numbers.is_empty()) {
        Some(j) => {
            let mut forms: Vec<&str> = j.numbers.iter().flat_map(|n| n.split('|')).collect();
            forms.sort_by_key(|n| std::cmp::Reverse(length(n)));
            format!(r"\d{{1,3}}|{}", forms.iter().map(|n| regex::escape(n)).collect::<Vec<_>>().join("|"))
        }
        None => r"\d{1,3}".to_string(),
    }
}

fn race_regexes(lang: &str) -> Option<&'static RaceRegexes> {
    static ALL: OnceLock<HashMap<&'static str, RaceRegexes>> = OnceLock::new();
    by_lang(
        &ALL,
        |lang| {
            let v = race_words(lang)?;
            let num = number_pattern(lang);
            let end = if lang == "ko" || lang == "ja" { "" } else { r"\b" };
            let start = end;
            let times = |what: &str| {
                r(format!(
                    r"{start}(?<n>\d)(?: point (?<d>\d))? ?(?:{TIMES_WORDS}){end} ?(?:\w+ )?(?:{what})|(?:{what})\w*(?: \w+)? (?:is |at |of )?(?:x ?)?(?<n2>\d)(?: point (?<d2>\d))? ?(?:{TIMES_WORDS}){end}"
                ))
            };
            let said = |what: &str| {
                r(format!(
                    r"(?:{double}) (?:{what})|(?:{what}) (?:is |e |est |es |ist )?(?:{double}){end}|(?<t>(?:{triple})) (?:{what})",
                    double = v.double,
                    triple = v.triple
                ))
            };
            Some(RaceRegexes {
                length: r(format!(r"{start}(?<n>{num})(?: point (?<d>\d))? ?(?<u>{}|{}|{}){end}", v.laps, v.minutes, v.hours)),
                weather_lap: r(v.weather_lap.replace("(N)", &format!("(?<n>{num})"))),
                fuel_times: times(v.fuel),
                wear_times: times(v.tyre_wear),
                fuel_words: said(v.fuel),
                wear_words: said(v.tyre_wear),
                laps_unit: r(format!("^({})$", v.laps)),
                hours_unit: r(format!("^({})$", v.hours)),
            })
        },
        lang,
    )
}

/// A number as said: digits, or a number word of the language ("twenty").
fn number_word(said: &str, lang: &str) -> Option<i32> {
    // `int.TryParse`: the digits 0-9 (what `\d` took in another script is no number to it)
    if !said.is_empty() && said.bytes().all(|b| b.is_ascii_digit()) {
        if let Ok(n) = said.parse::<i32>() {
            return Some(n);
        }
    }
    let j = jack_words(lang)?;
    j.numbers.iter().position(|forms| forms.split('|').any(|f| f == said)).map(|i| i as i32 + 1)
}

/// What the sentence tells Carlo about the race, or `None` when it tells nothing (or asks, or is about a coach).
pub(super) fn race_facts_in(heard: &str, words: usize, lang: &str) -> Result<Option<RaceFacts>, Thrown> {
    let lang = base(lang);
    let lang = lang.as_str();
    let Some(v) = race_words(lang) else {
        return Ok(None);
    };
    if words > TalkBack::MAX_JACK_WORDS {
        return Ok(None);
    }
    if has_question_mark(heard) || lang == "ja" && static_regex!(r"(ですか|ますか|なの|でしょうか)$").is_match(&TalkBack::normalize(heard)) {
        return Ok(None);
    }
    if jack_words(lang).is_some_and(|j| j.veto.is_match(&TalkBack::normalize(heard))) {
        return Ok(None);
    }
    // The decimal point kept: Normalize makes "1.5" two numbers
    let text = TalkBack::normalize(&static_regex!(r"(\d)[.,](\d)").replace_all(heard, "${1} point ${2}"));
    let text = text.as_str();
    let Some(re) = race_regexes(lang) else {
        return Ok(None);
    };

    let mut laps: Option<i32> = None;
    let mut minutes: Option<i32> = None;
    if v.context.is_match(text) {
        if v.hour_and_half.is_match(text) {
            minutes = Some(90);
        } else if v.half_hour.is_match(text) {
            minutes = Some(30);
        } else if lang == "ko" {
            if let Some(hours) = static_regex!(r"(한|두|세|네) ?시간").captures(text) {
                let said = ["한", "두", "세", "네"].iter().position(|h| *h == &hours[1]).map_or(0, |i| i as i32 + 1);
                minutes = Some(60 * said);
            }
        }
        let weather_lap = re.weather_lap.find(text);
        for m in re.length.captures_all(text) {
            // A lap number in the weather ("rain around lap 12") is no length
            let at = m.get(0).map_or(0, |whole| whole.start());
            if weather_lap.is_some_and(|wl| at >= wl.start() && at < wl.end()) {
                continue;
            }
            let Some(n) = number_word(m.name("n").map_or("", |g| g.as_str()), lang).filter(|n| *n > 0) else {
                continue;
            };
            let unit = m.name("u").map_or("", |g| g.as_str());
            let tenths = match m.name("d") {
                Some(d) => parse_digits(d.as_str())? as f32 / 10.0,
                None => 0.0,
            };
            if re.laps_unit.is_match(unit) {
                laps = Some(n);
            } else if re.hours_unit.is_match(unit) {
                minutes = Some(round((n as f32 + tenths) * 60.0) as i32);
            } else {
                minutes = Some(n);
            }
            break;
        }
        if lang == "en" && minutes.is_none() && static_regex!(r"\ban hour\b").is_match(text) {
            minutes = Some(60);
        }
    }
    if laps.is_some_and(|l| l > 500) || minutes.is_some_and(|m| m > 1440) {
        laps = None;
        minutes = None;
    }

    let mut stops: Option<i32> = None;
    let mut tyres: Option<bool> = None;
    if v.no_stops.is_match(text) {
        stops = Some(0);
    } else if let Some(sm) = v.stops.find(text) {
        stops = Some(1);
        if v.twice.is_match(text) {
            stops = Some(2);
        } else if let Some(count) = Some(()).filter(|_| lang == "ja").and_then(|_| {
            static_regex!(r"(?:([1-4])回(?:の)?(?:義務|必須)?(?:ピットストップ|ピットイン|ピット)|(?:義務|必須)(?:ピットストップ|ピットイン|ピット)(?:は|が)?([1-4])回)").captures(text)
        }) {
            stops = Some(parse_digits(count.get(1).or(count.get(2)).map_or("", |g| g.as_str()))?);
        } else {
            let before = split_words(&text[..sm.start()]);
            for w in before.iter().rev().take(2) {
                if let Some(n) = number_word(w, lang).filter(|n| (1..=4).contains(n)) {
                    stops = Some(n);
                    break;
                }
            }
        }
    }
    if v.tyre_change.is_match(text) {
        tyres = Some(true);
    }

    let refuel = if v.no_refuel.is_match(text) {
        Some(false)
    } else if v.refuel.is_match(text) {
        Some(true)
    } else {
        None
    };

    let weather = if v.dry.is_match(text) {
        Some(WeatherForecast::Dry)
    } else if v.drying.is_match(text) {
        Some(WeatherForecast::DryingExpected)
    } else if v.rain.is_match(text) {
        Some(WeatherForecast::RainExpected)
    } else if v.wet.is_match(text) {
        Some(WeatherForecast::Wet)
    } else {
        None
    };
    let weather_lap = if matches!(weather, Some(WeatherForecast::RainExpected | WeatherForecast::DryingExpected)) {
        re.weather_lap.captures(text).and_then(|lm| number_word(lm.name("n").map_or("", |g| g.as_str()), lang))
    } else {
        None
    };

    let fuel = multiplier(text, &re.fuel_times, &re.fuel_words)?;
    let wear = multiplier(text, &re.wear_times, &re.wear_words)?;

    let facts = RaceFacts {
        laps,
        minutes,
        mandatory_stops: stops,
        tyre_change: tyres,
        refuelling: refuel,
        weather,
        weather_lap,
        fuel_multiplier: fuel,
        tyre_wear_multiplier: wear,
    };
    Ok(if facts.any() { Some(facts) } else { None })
}

/// "Double fuel" is 2, "triple tyre wear" 3, "fuel 1.5 times" 1.5; `None` when none is said.
fn multiplier(text: &str, times: &Re, words: &Re) -> Result<Option<f32>, Thrown> {
    if let Some(m) = times.captures(text) {
        let n = m.name("n").or(m.name("n2")).map_or("", |g| g.as_str());
        let tenths = match m.name("d").or(m.name("d2")) {
            Some(d) => parse_digits(d.as_str())? as f32 / 10.0,
            None => 0.0,
        };
        let value = parse_digits(n)? as f32 + tenths;
        return Ok(if value <= 7.0 { Some(value) } else { None });
    }
    if let Some(w) = words.captures(text) {
        return Ok(Some(if w.name("t").is_some() { 3.0 } else { 2.0 }));
    }
    Ok(None)
}
