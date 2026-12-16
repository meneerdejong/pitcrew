//! Port of `Coaching/TalkBack.Chat.cs`.
//!
//! The coaches as people you can talk to (the owner, 23 October 2026: "make the coaches chatbots that can react on any
//! race related input"): questions about the car, the weather, the laps, the race and the driving, and the things a
//! driver says on the radio (thanks, a radio check, "I'm tired", "my bad"). Each gets an answer from the live data,
//! in the language of the app. What none of these knows stays a note, as before.
//!
//! Checked after the setup and race facts and before Jack's corner requests and the note veto: "how was that lap?"
//! says "was", and "where do I brake for turn 5?" has a practice verb and a corner. Carlo's existing questions (fuel,
//! laps, the next stop, gaps, position) win: "when do we box for tyres?" asks for the stop, not the tyres.

use super::answer::{TalkMessage, TalkValue};
use super::jack::{corner_in, jack_words};
use super::re::{r, sentences, Re};
use super::{base, by_lang, max, round, round1, split_words, strip_greetings, take_name, words, LangWords, TalkBack, TalkBackAsk, TalkBackFacts, TalkBackRequest, Thrown, NAMES};
use crate::coaching::car_power::ShiftPlanKind;
use crate::strategy::tyre_compounds;
use std::collections::HashMap;
use std::sync::OnceLock;

/// In order: the first that matches. The more particular first ("where do I brake" before the brakes, "how was that
/// lap" before the last lap, the pace before "how is my...").
fn chat_vocabulary(lang: &str) -> Option<&'static Vec<(TalkBackAsk, Re)>> {
    static ALL: OnceLock<HashMap<&'static str, Vec<(TalkBackAsk, Re)>>> = OnceLock::new();
    by_lang(&ALL, lang_chat, lang)
}

fn lang_chat(lang: &str) -> Option<Vec<(TalkBackAsk, Re)>> {
    Some(match lang {
        "en" => vec![
            (TalkBackAsk::MuteThat, r(r"^(stops? (saying|telling me|pulling me) (that|this|it)( again)?|(i|yeah i|ok i) know( that)?|you (said|told me) that( already| before)?|you already (said|told me) that|(i )?heard you( the first time)?|no more of that|drop it)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(where|how|what|which)\b.*\btrack limits?\b|^track limits( here)?$|\bwhere (does|do|did|will|would) (the game|it|they) (take|invalidate|delete|scrap|cut)s?( away)? (the|my|a|your) (laps?|time)\b|\bwhere (do|did|will) i lose (the|my|a) lap\b|\bwhere (do|does) (the|my) laps? (get|gets|go|goes) (invalid|invalidated|deleted|taken|taken away)\b|\bwhere is (the game|it) strict\b")),   // where this game takes the lap on this track (TrackVerdicts): before "where do I lose", which it also says
            (TalkBackAsk::PushOrSave, r(r"\b(should|can|could|shall|do) (i|we) (push|attack|go for it|go faster|send it)\b|\bpush (or|her) (save|conserve|manage|cruise)\b|\b(should|do) (i|we) (need to )?(save|conserve|manage) (fuel|the fuel|tyres|tires|the tyres|the tires)\b|\bam i (ok|okay|alright|good|clear) to push\b")),
            (TalkBackAsk::FastestLap, r(r"\bwho (has|is|set|did|got|is on)( the)? (fastest|quickest|best) (lap|time|life)\b|\bwhos (got |on )?(the )?(fastest|quickest) (lap|time)\b|\b(fastest|quickest|best) lap (of|in) the (race|session|field)\b|\bwhats the (fastest|quickest) lap\b|\boverall (fastest|best) lap\b|\b(fastest|quickest|best) (lap|time|type) (on|of|at|around|for) (the|this) (track|circuit|strike)\b|\b(track|lap|circuit) record\b")),
            (TalkBackAsk::CarLimits, r(r"\bwhat can (this|the|my) car do\b|\bhow much (grip|downforce) (does|has) (this|the|my) car\b|\b(does|has) (this|the|my) car (have|got) (any |much |a lot of )?downforce\b|\b(what is|whats|how is|hows) (this|the|my) car like\b|\blimits? of (this|the|my) car\b|\btell me about (this|the|my) car\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bwhen (do|should|must|can) i (shift|change up|change gears?|up ?shift)\b|\bwhere (do|should) i (shift|change gears?)\b|\b(at )?what (rpm|revs|engine speed) (do|should) i (shift|change)\b|\bshift ?points?\b|\bwhen to shift\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(wets|slicks|slix|inters|intermediates)\b|\b(wet|rain|dry) (tyres?|tires?)\b|\bwet weather (tyres?|tires?)\b|\b(go|switch|change) (to|on|onto) (wet|slick|inter)\b|\bbox for (wet|flix|flicks)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bwhere (do|should|can|must) i (start )?(brak(e|ing)|break(ing)?)\b|\bwhen (do|should) i (brake|break)\b|\bbrake (point|marker|reference)s?\b|\bbraking (point|marker|reference)s?\b|\bwhere to (brake|break)\b")),
            (TalkBackAsk::TyrePressures, r(r"\bpressures?\b")),
            (TalkBackAsk::Tyres, r(r"\b(tyres?|tires?|rubber)\b|\btear temps?\b")),
            (TalkBackAsk::Brakes, r(r"\bbrakes\b|\bbrake (temps?|temperatures?)\b")),
            (TalkBackAsk::Weather, r(r"\b(weather|rain|raining|rainy|forecast|drizzle|storm|clouds?)\b|\b(track|air) temp\w*\b|\bis it (wet|dry|drying)\b|\bgoing to (rain|be wet|dry)\b")),
            (TalkBackAsk::Damage, r(r"\b(damage|damaged)\b|\b(is|was) the car (ok|okay|alright|fine|hurt)\b|\bcar (ok|okay|alright)\b|\bdid (i|we) (break|damage|hurt) (it|anything|the car)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bhow was (that|the|my|this) (last )?(lap|wrap)\b|\bhow did (that|the) lap (go|feel|look)\b|\bwhat about that lap\b")),
            (TalkBackAsk::LastLap, r(r"\b(last|previous) lap( time)?\b|\blap ?time\b|\bwhat(s| is| was) my time\b|\bwhat time did i (do|set|get)\b")),
            (TalkBackAsk::BestLap, r(r"\b(best|fastest|quickest) (lap|time|type)\b|\bpersonal best\b|\bmy pb\b")),   // "type": what the recogniser makes of "time"
            (TalkBackAsk::Pace, r(r"\bpace\b|\b(am i|are we) (quicker|faster|slower|catching|gaining)\b|\bcatching (him|her|them)\b")),
            (TalkBackAsk::Leader, r(r"\bwhos (leading|in the lead|first|in first|winning)\b|\bwho is (leading|in the lead|first|in first|winning)\b|\bwho leads\b|\bthe leader\b")),
            (TalkBackAsk::SetupAdvice, r(r"\bset ?up\b|\b(should|can|could) (i|we) change (anything|something)\b|\bwhat (should|can|could|do) (i|we) change\b|\bany changes\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bhow (am i|are we) (doing|getting on|going)\b|\bhow is it going\b|\bhows it going\b|\bhow did i do\b|\bhow is my (driving|session|race)\b|\bam i (doing )?(ok|okay|alright|good|better)\b")),
            (TalkBackAsk::WhereLosing, r(r"\bwhere (am i|are we|do i) (losing|lose|lost)\b|\bwhere (can|could|do) i (find|gain|pick up|make up) (time|speed|tenths)\b|\b(weakest|worst|slowest) (corner|turn|part|bit)\b|\bwhere is the time\b|\bwhere am i slow\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bwhat (should|shall|can|do) (i|we) (work on|focus on|practi[cs]e|improve|do next)\b|\bwhat next\b|\bany (tips?|advice)\b|\bgive me (a tip|some advice|something to work on)\b|\bwhat do i (need|have) to (do|improve)\b")),
            (TalkBackAsk::Thanks, r(r"^(thanks|thank you|thank you very much|thanks a lot|cheers|ta|nice one|good call|great call|appreciate it|much appreciated|good job|well done|nice work)$")),
            (TalkBackAsk::RadioCheck, r(r"^(radio (check|kick|chick)|can you hear me|do you hear me|are you there|you there|anyone there|hello|testing|test|testing testing|check check|comms check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustrat\w*|\b(annoying|i hate this)\b|\bthis is (so |really )?(hard|impossible|terrible|horrible|rubbish|awful)\b|\bi keep (crashing|spinning|going off|messing (it )?up|making mistakes)\b|\b(im|i am) (so |too |just )(slow|bad|rubbish|useless|terrible)\b|\bi suck\b")),
            (TalkBackAsk::Tired, r(r"\b(im|i am|getting|feeling) (really |very |so |a bit )?(tired|exhausted|knackered|sleepy)\b|\bneed a (break|rest)\b")),
            (TalkBackAsk::Happy, r(r"^(yes+|yeah+|woo+hoo+|get in|lets go+|awesome|amazing|brilliant|fantastic|wow)$|\b(that was|what a) (great|good|awesome|amazing|brilliant|fantastic|fun|beautiful) (lap|corner|race|pass|overtake|move)\b|\b(nailed it|love it|loved that|great lap|what a lap|what a pass)\b")),
            (TalkBackAsk::Sorry, r(r"^(my bad|my mistake|my fault|that was my fault|oops|whoops|apologies)$")),
            (TalkBackAsk::RaceStatus, r(r"\bhow is the race( going)?\b|\bhows the race\b|\bwhats (happening|going on)\b|\bwhats the order\b|\bwhat do you see\b")),
        ],
        "nl" => vec![
            (TalkBackAsk::MuteThat, r(r"^(h(ou|au) op met dat( te zeggen)?|stop met dat( te zeggen)?|dat weet ik( al)?|ik weet het( al)?|dat zei je al|dat heb je al gezegd|ik hoorde je( al)?|zeg dat niet meer)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(waar|hoe|wat|welke)\b.*\b(baan ?limiet(en)?|track ?limits?)\b|^(baanlimieten|track limits)$|\bwaar keurt (het spel|hij|ie|de game) (de|mijn|je) rondes? af\b|\bwaar (raak|verlies|ben) ik (de|mijn) ronde\b|\bwaar (pakt|neemt) (het spel|hij|de game) (de|mijn|je) ronde( af)?\b|\bwaar is (het spel|de game) streng\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(moet|mag|kan|zal) ik( nu)? (pushen|aanvallen|vol gas|gas geven|alles geven|knallen)\b|\bpushen of sparen\b|\bmoet ik (brandstof|benzine|banden|de banden) sparen\b|\bmoet ik sparen\b")),
            (TalkBackAsk::FastestLap, r(r"\b(wie|we) (heeft|reed|rijdt|zet) de snelste (ronde|tijd)\b|\bsnelste ronde van de (race|sessie|wedstrijd)\b|\bwat is de snelste ronde\b")),
            (TalkBackAsk::CarLimits, r(r"\bwat kan (deze|de|mijn) auto\b|\bhoeveel (grip|downforce) heeft (deze|de|mijn) auto\b|\bheeft (deze|de|mijn) auto (veel )?downforce\b|\bhoe is (deze|de|mijn) auto\b|\bgrens(en)? van (deze|de|mijn) auto\b|\bvertel (me )?(iets |eens )?over (deze|de|mijn) auto\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bwanneer (moet|kan|ga|zal) ik (op)?schakelen\b|\bwanneer schakel ik( op)?\b|\bwaar (moet|kan) ik (op)?schakelen\b|\bschakelpunt(en)?\b|\b(bij|op) (welk|hoeveel|wat voor) toeren(tal)? (moet ik |schakel ik|schakelen)\w*")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(regen ?banden|slicks|intermediates|inters|natte banden|droge banden|wets)\b")),   // Whisper splits the compound
            (TalkBackAsk::BrakePoint, r(r"\bwaar (moet|kan|zal) ik( \w+){0,4} remmen\b|\bwanneer (moet|kan) ik( \w+){0,4} remmen\b|\brempunt\w*|\bremmarker\w*|\bwaar remmen\b")),
            (TalkBackAsk::TyrePressures, r(r"\bbandenspanning\w*|\bspanning(en)?\b|\bbanden ?druk\b")),
            (TalkBackAsk::Tyres, r(r"\bbanden\b|\bband\b|\bbandentemp\w*")),
            (TalkBackAsk::Brakes, r(r"\bremtemp\w*|\b(de|mijn) remmen\b")),
            (TalkBackAsk::Weather, r(r"\b(weer|regen|regent|regenen|regenachtig|nat|droog|opdrogen|voorspelling|buien?|bewolk\w*)\b|\b(baan|lucht)temp\w*|\btemperatuur\b")),
            (TalkBackAsk::Damage, r(r"\b(schade|beschadigd)\b|\bis de auto (ok|oke|goed|heel)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bhoe was (die|de|mijn|deze) (laatste )?(ronde|ron)\b|\bhoe ging (die|de) ronde\b")),
            (TalkBackAsk::LastLap, r(r"\b(laatste|vorige) ronde(tijd)?\b|\brondetijd\b|\bwat (is|was) mijn tijd\b")),
            (TalkBackAsk::BestLap, r(r"\b(beste|snelste) (ronde|tijd|rondetijd)\b|\bpersoonlijk record\b|\bmijn pr\b")),
            (TalkBackAsk::Pace, r(r"\b(tempo|pace)\b|\bben ik (sneller|langzamer|trager)\b|\bloop ik (in|uit)\b")),
            (TalkBackAsk::Leader, r(r"\bwie (leidt|ligt (er )?(aan de leiding|voorop|eerste)|is (er )?(eerste|de leider)|wint)\b|\bde leider\b|\bkoploper\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(setup|afstelling)\b|\bwat (moet|kan|zou) ik (veranderen|aanpassen)\b|\bnog (wijzigingen|aanpassingen)\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bhoe (doe|rij) ik( het)?\b|\bhoe gaat (het|ie)\b|\bgaat het (goed|een beetje)\b|\bhoe deed ik het\b|\bdoe ik het (goed|beter)\b")),
            (TalkBackAsk::WhereLosing, r(r"\bwaar (verlies|verloor) ik\b|\bwaar (kan ik|zit) (nog )?(tijd|winst)\b|\b(zwakste|slechtste|langzaamste) (bocht|stuk|deel)\b|\bwaar zit de tijd\b|\bwaar ben ik (traag|langzaam)\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bwaar (moet|kan) ik aan werken\b|\bwat (moet|kan|zal) ik (oefenen|verbeteren)\b|\bwat nu\b|\b(heb je|geef me|nog) (een )?(tips?|advies)\b|\bwat moet ik (beter )?doen\b")),
            (TalkBackAsk::Thanks, r(r"^(bedankt|dank je|dankjewel|dank je wel|dank u|thanks|top|mooi zo|goed gezien|goeie|goed gedaan)$")),
            (TalkBackAsk::RadioCheck, r(r"^(radio check|radiocheck|hoor je me|kun je me horen|ben je daar|ben je er|hallo|test|testen|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustre\w*|\birritant\b|\bik baal\b|\bdit is (zo |echt )?(moeilijk|lastig|onmogelijk|vreselijk|waardeloos)\b|\bik (blijf|ga steeds) (spinnen|crashen|eraf|van de baan)\b|\bik ben (zo |te |echt )(traag|langzaam|slecht|waardeloos)\b")),
            (TalkBackAsk::Tired, r(r"\bik (ben|word) (zo |echt |een beetje )?(moe|kapot|uitgeput)\b|\b(pauze|rust) nodig\b")),
            (TalkBackAsk::Happy, r(r"^(jaa+|yes+|wauw|wow|super|geweldig|fantastisch)$|\b(mooie|goede|geweldige|wat een) (ronde|bocht|race|inhaalactie|actie)\b|\b(gelukt|heerlijk)\b")),
            (TalkBackAsk::Sorry, r(r"^(mijn fout|foutje|oeps|excuus|mijn schuld)$")),
            (TalkBackAsk::RaceStatus, r(r"\bhoe (gaat|staat) de race\b|\bwat gebeurt er\b|\bhoe is de stand\b|\bwat is de volgorde\b")),
        ],
        "de" => vec![
            (TalkBackAsk::MuteThat, r(r"^(hor auf (das|damit)( zu sagen)?|das wei(ß|ss) ich( schon)?|ich wei(ß|ss)( schon)?|das hast du schon gesagt|sag das nicht mehr)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(wo|wie|was|welche)\b.*\b(streckenlimits?|track ?limits?|streckenbegrenzung(en)?)\b|^(streckenlimits|track limits)$|\bwo (streicht|nimmt|loscht|annulliert) (das spiel|es) (mir )?(die|meine) runden?\b|\bwo (verliere|verlier) ich (die|meine) runde\b|\bwo wird (die|meine) runde (ungultig|gestrichen|geloscht)\b|\bwo ist das spiel streng\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(soll|kann|darf) ich( jetzt)? (pushen|angreifen|attackieren|vollgas geben|gas geben|alles geben)\b|\bpushen oder sparen\b|\b(muss|soll) ich (sprit|benzin|reifen|die reifen) sparen\b|\bmuss ich sparen\b")),
            (TalkBackAsk::FastestLap, r(r"\bwer hat die schnellste (runde|zeit)\b|\bwer fahrt die schnellste runde\b|\bschnellste runde (im|des) rennen\w*\b|\bwas ist die schnellste runde\b")),
            (TalkBackAsk::CarLimits, r(r"\bwas kann (dieses|das|mein) auto\b|\bwie ?viel (grip|abtrieb) hat (dieses|das|mein) auto\b|\bhat (dieses|das|mein) auto (viel )?abtrieb\b|\bwie ist (dieses|das|mein) auto\b|\b(grenzen|limit) (von diesem|von dem|vom|von meinem) auto\b|\berzahl mir (etwas )?(uber|von) (dieses|das|mein|diesem|dem|meinem) auto\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bwann (soll|muss|kann) ich (hoch)?schalten\b|\bwann schalte ich( hoch)?\b|\bwo (soll|muss) ich (hoch)?schalten\b|\bschaltpunkte?\b|\bbei welcher drehzahl (soll ich |muss ich |schalte ich|schalten)\w*")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(regenreifen|slicks|intermediates|inters|intermediate|trockenreifen)\b|\bnasse reifen\b")),
            (TalkBackAsk::BrakePoint, r(r"\bwo (soll|muss|kann) ich( \w+){0,4} bremsen\b|\bwann (soll|muss) ich( \w+){0,4} bremsen\b|\bbremspunkt\w*|\bbremsmarke\w*|\bwo bremsen\b")),
            (TalkBackAsk::TyrePressures, r(r"\breifendruck\w*|\bluftdruck\b|\bdruck\b")),
            (TalkBackAsk::Tyres, r(r"\breifen\w*|\bpneus\b")),
            (TalkBackAsk::Brakes, r(r"\bbremstemp\w*|\b(die|meine) bremsen\b")),
            (TalkBackAsk::Weather, r(r"\b(wetter|regen|regnet|regnen|nass|trocken|trocknet|vorhersage|schauer|wolken|bewolk\w*)\b|\b(strecken|luft)temp\w*|\btemperatur\b")),
            (TalkBackAsk::Damage, r(r"\b(schaden|beschadigt)\b|\bist das auto (ok|okay|in ordnung|heil)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bwie war (die|meine|diese) (letzte )?runde\b|\bwie lief (die|meine) runde\b")),
            (TalkBackAsk::LastLap, r(r"\b(letzte|vorige) runde(nzeit)?\b|\brundenzeit\b|\b(was|wie) (ist|war) meine zeit\b")),
            (TalkBackAsk::BestLap, r(r"\b(beste|schnellste) (runde|zeit|rundenzeit)\b|\bbestzeit\b")),
            (TalkBackAsk::Pace, r(r"\b(pace|tempo)\b|\bbin ich (schneller|langsamer)\b|\bhole ich auf\b")),
            (TalkBackAsk::Leader, r(r"\bwer (fuhrt|liegt vorne|ist (erster|vorne|in fuhrung)|gewinnt)\b|\bder fuhrende\b|\bspitzenreiter\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(setup|abstimmung)\b|\bwas (soll|kann|sollte) ich (andern|verstellen|anpassen)\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bwie (mache|schlage) ich mich\b|\bwie lauft (es|s)\b|\bwie war ich\b|\bmache ich (es|das) (gut|besser)\b|\bwie fahre ich\b")),
            (TalkBackAsk::WhereLosing, r(r"\bwo verliere ich\b|\bwo (kann|hole) ich (noch )?(zeit|was)\b|\b(schwachste|schlechteste|langsamste) (kurve|stelle|teil)\b|\bwo ist die zeit\b|\bwo bin ich langsam\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bworan (soll|muss|kann) ich arbeiten\b|\bwas (soll|kann|muss) ich (uben|verbessern)\b|\bwas jetzt\b|\b(hast du|gib mir|noch) (einen |ein paar )?(tipps?|rat|ratschlag)\b")),
            (TalkBackAsk::Thanks, r(r"^(danke|danke schon|dankeschon|vielen dank|danke dir|merci|gut gemacht|stark|klasse)$")),
            (TalkBackAsk::RadioCheck, r(r"^(funkcheck|funk check|radio check|horst du mich|hort ihr mich|bist du da|seid ihr da|test|testen|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrust\w*|\bnervig\b|\b(das ist|es ist) (so |echt |total )?(schwer|unmoglich|schrecklich|mist|furchtbar)\b|\bich (drehe mich|crashe|fliege ab) (standig|immer wieder|dauernd)\b|\bich bin (so |zu |echt )(langsam|schlecht|mies)\b")),
            (TalkBackAsk::Tired, r(r"\bich bin (so |echt |total |etwas )?(mude|erschopft)\b|\bbrauche (eine )?pause\b")),
            (TalkBackAsk::Happy, r(r"^(jawohl|yes+|wow|super|genial|geil|wahnsinn)$|\b(tolle|gute|geile|was fur eine) (runde|kurve|rennen|aktion)\b|\b(geschafft|herrlich)\b")),
            (TalkBackAsk::Sorry, r(r"^(mein fehler|meine schuld|ups|hoppla|tut mir leid)$")),
            (TalkBackAsk::RaceStatus, r(r"\bwie (lauft|steht) das rennen\b|\bwas (passiert|ist los)\b|\bwie ist der stand\b|\bwie ist die reihenfolge\b")),
        ],
        "fr" => vec![
            (TalkBackAsk::MuteThat, r(r"^(arrete de (dire|repeter) (ca|cela)|je (le )?sais( deja)?|tu (las|me las) deja dit|ne dis plus (ca|cela))$")),
            (TalkBackAsk::TrackLimits, r(r"\b(ou|comment|quelles?)\b.*\blimites? de (la )?piste\b|^limites de piste$|\bou (est ce que )?(le jeu|il) (annule|supprime|retire|enleve|invalide) (le|mon|les|mes) tours?\b|\bou (est ce que )?je perds (le|mon) tour\b|\bou (le|mon) tour est (annule|invalide|supprime)\b|\bou (est ce que )?le jeu est (strict|severe)\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(je peux|est ce que je peux|puis je|dois je|je dois|faut il) (attaquer|pousser|accelerer|y aller)\b|\battaquer ou (economiser|gerer)\b|\b(je dois|dois je|faut il|est ce que je dois) (economiser|gerer) (lessence|le carburant|les pneus|le carbu)\b|\b(je dois|dois je|faut il) economiser\b")),
            (TalkBackAsk::FastestLap, r(r"\bqui a (fait )?le (meilleur|plus rapide) tour\b|\bqui a le tour le plus rapide\b|\bmeilleur tour (de|en) (la )?course\b|\bquel est le meilleur tour\b")),
            (TalkBackAsk::CarLimits, r(r"\bque peut faire (cette|la|ma) voiture\b|\bquest ce que (cette|la|ma) voiture peut faire\b|\b(cette|la|ma) voiture a (t elle )?(beaucoup )?dappui\b|\bcombien d(e |)(grip|adherence|appui) a (cette|la|ma) voiture\b|\bcomment est (cette|la|ma) voiture\b|\blimites? de (cette|la|ma) voiture\b|\bparle moi de (cette|la|ma) voiture\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bquand (est ce que )?(je passe|je dois passer|dois je passer|je monte|je dois monter|dois je monter|passer) (la vitesse|le rapport|les vitesses|les rapports|un rapport|une vitesse)\b|\bquand (est ce que )?je (change|dois changer) de (vitesse|rapport)\b|\ba quel regime (je passe|je change|je monte|passer|changer|dois je passer|dois je changer)\w*|\bpoints? de (passage|changement)( de (vitesses?|rapports?))?\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(slicks|intermediaires|inters)\b|\bpneus (de )?pluie\b|\bpneus (mouilles|secs)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bou (est ce que je dois|dois je|je dois|faut il|je) freiner\b|\bquand (dois je|je dois|faut il) freiner\b|\bpoints? de freinage\b|\breperes? de freinage\b|\bou freiner\b")),
            (TalkBackAsk::TyrePressures, r(r"\bpressions?\b")),
            (TalkBackAsk::Tyres, r(r"\b(pneus?|gommes?)\b")),
            (TalkBackAsk::Brakes, r(r"\bfreins\b")),
            (TalkBackAsk::Weather, r(r"\b(meteo|pluie|pleut|pleuvoir|mouille|seche|previsions?|averses?|nuages?)\b|\btemperature\b")),
            (TalkBackAsk::Damage, r(r"\b(degats?|dommages?|endommage\w*)\b|\bla voiture (va bien|est ok|est intacte)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bcomment (etait|cetait|sest passe) (ce|le|mon) (dernier )?tour\b|\bil etait comment ce tour\b")),
            (TalkBackAsk::LastLap, r(r"\b(dernier|precedent) tour\b|\btemps (au|du) tour\b|\bquel (est|etait) mon temps\b|\bcest quoi mon temps\b")),
            (TalkBackAsk::BestLap, r(r"\bmeilleur (tour|temps)\b|\btour le plus rapide\b|\brecord personnel\b")),
            (TalkBackAsk::Pace, r(r"\b(rythme|cadence)\b|\b(je suis|suis je) plus (rapide|lent)\b|\best ce que je (reviens|rattrape)\b")),
            (TalkBackAsk::Leader, r(r"\bqui (mene|est en tete|est premier|gagne)\b|\ble leader\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(reglages?|setup)\b|\bque (dois je|faut il|je dois) changer\b|\bquest ce que je change\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bcomment (je men sors|ca se passe|je roule|je me debrouille)\b|\bje suis bien\b|\bca va bien\b")),
            (TalkBackAsk::WhereLosing, r(r"\bou (est ce que je perds|je perds|perds je)\b|\bou (je peux|puis je) (gagner|trouver) du temps\b|\b(virage|partie) (le|la) plus (lent|lente|faible)\b|\bou est le temps\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bsur quoi (dois je|je dois|travailler)\b|\bque (dois je|je dois|faut il) (travailler|ameliorer)\b|\b(as tu|tu as|donne moi|un|des) (conseils?|astuces?)\b|\bet maintenant\b")),
            (TalkBackAsk::Thanks, r(r"^(merci|merci beaucoup|merci bien|bien vu|bien joue|top|parfait|nickel)$")),
            (TalkBackAsk::RadioCheck, r(r"^(test radio|essai radio|tu mentends|vous mentendez|tu es la|vous etes la|test|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustr\w*|\b(enervant|agacant|ca menerve)\b|\bcest (trop |tellement )?(dur|difficile|impossible|nul|horrible)\b|\bje (narrete pas de|continue de) (partir|tourner|sortir|crasher)\b|\bje suis (trop |tellement |vraiment )(lent|nul|mauvais)\b")),
            (TalkBackAsk::Tired, r(r"\bje suis (tres |un peu )?(fatigue|creve|epuise|naze)\b|\bbesoin dune pause\b")),
            (TalkBackAsk::Happy, r(r"^(youpi|wow|genial|super|magnifique|excellent|trop bien)$|\b(quel|beau|super|bon) (tour|virage|depassement)\b|\b(jai reussi|cest parfait)\b")),
            (TalkBackAsk::Sorry, r(r"^(ma faute|cest ma faute|oups|mea culpa)$")),
            (TalkBackAsk::RaceStatus, r(r"\bcomment (se passe|va) la course\b|\bquest ce qui se passe\b|\bquel est (le classement|lordre)\b")),
        ],
        "es" => vec![
            (TalkBackAsk::MuteThat, r(r"^(deja de decir(me)? eso|ya lo se|lo se|ya me lo dijiste|eso ya lo dijiste|no lo digas mas)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(donde|como|cuales?)\b.*\blimites? de (la )?pista\b|^limites de pista$|\bdonde (el juego |me )?(anula|invalida|quita|borra)n?( el juego)? (la|mi|las|mis) vueltas?\b|\bdonde pierdo (la|mi) vuelta\b|\bdonde se (anula|invalida) (la|mi) vuelta\b|\bdonde es estricto el juego\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(puedo|debo|tengo que) (apretar|atacar|empujar|ir a fondo|darle)\b|\bapretar o (ahorrar|cuidar)\b|\b(debo|tengo que) (ahorrar|cuidar) (combustible|gasolina|los neumaticos|neumaticos|las gomas)\b|\b(debo|tengo que) ahorrar\b")),
            (TalkBackAsk::FastestLap, r(r"\bquien (tiene|hizo|lleva|marco) la vuelta (mas )?rapida\b|\bvuelta (mas )?rapida de la carrera\b|\bcual es la vuelta (mas )?rapida\b")),
            (TalkBackAsk::CarLimits, r(r"\bque puede hacer ((este|el|mi) )?coche\b|\bcuanto (agarre|grip) tiene ((este|el|mi) )?coche\b|\b((este|el|mi) )?coche tiene (mucha )?carga( aerodinamica)?\b|\bcomo es ((este|el|mi) )?coche\b|\blimites? de(l| este| mi)? coche\b|\bhablame de(l| este| mi)? coche\b")),   // what this car can do (CarLimits); "este" is a filler word in Spanish and is gone by now
            (TalkBackAsk::ShiftPoints, r(r"\bcuando (cambio|debo cambiar|tengo que cambiar|subo|debo subir|tengo que subir)( de)? marchas?\b|\ba (que|cuantas) (revoluciones|vueltas|rpm) (cambio|debo cambiar|subo|tengo que cambiar)\b|\bpuntos? de cambio\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(neumaticos|gomas|ruedas) de (lluvia|agua|seco)\b|\b(slicks|intermedios|lisos)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bdonde (tengo que|debo|hay que) frenar\b|\bdonde( \w+){0,4} (tengo que|debo|hay que) frenar\b|\bcuando (tengo que|debo) frenar\b|\bpunto de frenada\b|\breferencia de frenada\b|\bdonde freno\b")),
            (TalkBackAsk::TyrePressures, r(r"\bpresion(es)?\b")),
            (TalkBackAsk::Tyres, r(r"\b(neumaticos?|ruedas|gomas|llantas|cubiertas)\b")),
            (TalkBackAsk::Brakes, r(r"\bfrenos\b")),
            (TalkBackAsk::Weather, r(r"\b(clima|lluvia|llueve|llover|mojad[oa]|pronostico|chubascos?|nubes?)\b|\bque tiempo hace\b|\btemperatura\b")),
            (TalkBackAsk::Damage, r(r"\b(danos|dano|danad[oa])\b|\bel coche (esta bien|esta ok)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bque tal (esa|la|mi) (ultima )?vuelta\b|\bcomo (fue|ha ido|estuvo) (esa|la|mi) vuelta\b")),
            (TalkBackAsk::LastLap, r(r"\b(ultima|anterior) vuelta\b|\btiempo de (la )?vuelta\b|\bcual (es|fue) mi tiempo\b|\bque tiempo (he hecho|hice|llevo)\b")),
            (TalkBackAsk::BestLap, r(r"\bmejor (vuelta|tiempo)\b|\bvuelta mas rapida\b|\brecord personal\b")),
            (TalkBackAsk::Pace, r(r"\britmo\b|\b(soy|voy) mas (rapido|lento)\b|\b(le|lo|la) (alcanzo|pillo)\b")),
            (TalkBackAsk::Leader, r(r"\bquien (lidera|va primero|va lider|esta primero|gana|va ganando)\b|\bel lider\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(reglajes?|setup|puesta a punto)\b|\bque (debo|puedo|hay que) cambiar\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bcomo (lo estoy haciendo|voy|me va)\b|\bque tal (voy|lo hago)\b|\blo hago bien\b")),
            (TalkBackAsk::WhereLosing, r(r"\bdonde (pierdo|estoy perdiendo|perdi)\b|\bdonde (puedo|podria) (ganar|encontrar) tiempo\b|\b(curva|parte) mas (lenta|debil)\b|\bdonde esta el tiempo\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\ben que (debo|tengo que|puedo) (trabajar|mejorar|centrarme)\b|\bque (debo|tengo que|puedo) (practicar|mejorar)\b|\b(tienes|dame|algun|un) (consejos?|trucos?)\b|\by ahora que\b")),
            (TalkBackAsk::Thanks, r(r"^(gracias|muchas gracias|mil gracias|bien visto|buen trabajo|perfecto)$")),
            (TalkBackAsk::RadioCheck, r(r"^(prueba de radio|me oyes|me escuchas|estas ahi|prueba|probando|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustr\w*|\b(que rabia|me molesta|odio esto)\b|\bes (muy |demasiado )?(dificil|imposible|horrible)\b|\b(sigo|no paro de) (trompeando|saliendome|chocando|saliendo)\b|\bsoy (muy |tan )(lento|malo)\b")),
            (TalkBackAsk::Tired, r(r"\bestoy (muy |un poco )?(cansad[oa]|agotad[oa]|reventad[oa])\b|\bnecesito (un )?descanso\b")),
            (TalkBackAsk::Happy, r(r"^(vamos+|wow|genial|increible|espectacular|toma)$|\b(que|buena|gran) (vuelta|curva|carrera|adelantamiento|maniobra)\b|\b(lo consegui|me encanta)\b")),
            (TalkBackAsk::Sorry, r(r"^(mi culpa|culpa mia|ups|lo siento)$")),
            (TalkBackAsk::RaceStatus, r(r"\bcomo va la carrera\b|\bque (pasa|esta pasando)\b|\bcomo esta la clasificacion\b")),
        ],
        "it" => vec![
            (TalkBackAsk::MuteThat, r(r"^(smetti di dir(lo|e questo)|lo so( gia)?|me lo hai gia detto|(me )?lhai gia detto|non dirlo piu)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(dove|come|quali)\b.*\b(limiti (della |di )?pista|track ?limits?)\b|^(limiti della pista|limiti di pista|track limits)$|\bdove (il gioco |mi )?(annulla|toglie|cancella|invalida)( il gioco)? (il|un|i) gir[oi]\b|\bdove perdo il giro\b|\bdove (mi )?viene (annullato|tolto|cancellato) il giro\b|\bdove e severo il gioco\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(posso|devo) (spingere|attaccare|andare forte|dare tutto|tirare)\b|\bspingere o (risparmiare|gestire)\b|\bdevo (risparmiare|gestire) (benzina|carburante|le gomme|gomme)\b|\bdevo risparmiare\b")),
            (TalkBackAsk::FastestLap, r(r"\bchi ha (fatto )?il (miglior )?giro\b|\bgiro piu( veloce)? della gara\b|\bqual e il giro piu( veloce)?$")),   // "veloce" is a filler ("quickly"): gone by now
            (TalkBackAsk::CarLimits, r(r"\bcosa puo fare (questa|la|la mia) macchina\b|\bquanto (grip|carico) ha (questa|la|la mia) macchina\b|\b(questa|la|la mia) macchina ha (molto )?carico\b|\bcome( e)? (questa|la|la mia) macchina\b|\blimit[ei] d(i questa|ella|ella mia) macchina\b|\bparlami d(i questa|ella|ella mia) macchina\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bquando (cambio|devo cambiare|salgo|devo salire)( di)? marci[ae]\b|\ba (che|quanti) giri (cambio|devo cambiare|salgo)\b|\bpunt[oi] di cambiata\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\bgomme (da )?(pioggia|rain|bagnato|asciutto)\b|\b(slick|intermedie)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bdove( \w+){0,4} (devo|dovrei) frenare\b|\bquando (devo|dovrei) frenare\b|\bpunto di frenata\b|\briferimento (di|per la) frenata\b|\bdove freno\b")),
            (TalkBackAsk::TyrePressures, r(r"\bpression[ei]\b")),
            (TalkBackAsk::Tyres, r(r"\b(gomme|gomma|pneumatici|pneumatico)\b")),
            (TalkBackAsk::Brakes, r(r"\bfreni\b")),
            (TalkBackAsk::Weather, r(r"\b(meteo|pioggia|piove|piovera|bagnat[oa]|asciutt[oa]|previsioni|acquazzone|nuvole)\b|\btemperatura\b")),
            (TalkBackAsk::Damage, r(r"\b(danni|danno|danneggiat[ao])\b|\bla macchina (va bene|e ok|sta bene)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bcome (era|e andato|e stato) (quel|il|questo|lultimo) giro\b|\bcom ?era (quel|il|questo|lultimo) giro\b")),
            (TalkBackAsk::LastLap, r(r"\b(ultimo|precedente) giro\b|\btempo (sul|del) giro\b|\bqual e (il )?mio tempo\b|\bche tempo ho fatto\b")),
            (TalkBackAsk::BestLap, r(r"\bmiglior (giro|tempo)\b|\bgiro piu( veloce)?$|\bmio giro piu\b|\brecord personale\b")),
            (TalkBackAsk::Pace, r(r"\b(passo|ritmo)\b|\bsono piu (veloce|lento)\b|\blo (sto prendendo|prendo)\b")),
            (TalkBackAsk::Leader, r(r"\bchi (e in testa|e primo|guida|comanda|vince|sta vincendo)\b|\bil leader\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(setup|assetto)\b|\bcosa (devo|posso|dovrei) cambiare\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bcome (sto andando|vado|me la cavo)\b|\bsto andando bene\b|\bcome guido\b")),
            (TalkBackAsk::WhereLosing, r(r"\bdove (perdo|sto perdendo|ho perso)\b|\bdove (posso|potrei) (guadagnare|trovare) tempo\b|\b(curva|parte) piu (lenta|debole)\b|\bdove e il tempo\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bsu cosa (devo|dovrei) lavorare\b|\bcosa (devo|dovrei|posso) (migliorare|allenare)\b|\b(hai|dammi|qualche|un) (consigli[oi]?|suggeriment[oi])\b|\be adesso\b")),
            (TalkBackAsk::Thanks, r(r"^(grazie|grazie mille|grazie tante|perfetto|ottimo|ben fatto|bravo|top)$")),
            (TalkBackAsk::RadioCheck, r(r"^(prova radio|mi senti|mi sentite|ci sei|ci siete|pronto|prova|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustr\w*|\b(che rabbia|mi da fastidio|odio questo)\b|\be (troppo |cosi |davvero )?(difficile|impossibile|orribile)\b|\bcontinuo a (girarmi|uscire|sbattere|fare errori)\b|\bsono (troppo |cosi )(lento|scarso)\b")),
            (TalkBackAsk::Tired, r(r"\bsono (molto |un po )?(stanc[oa]|esaust[oa]|distrutt[oa])\b|\bho bisogno di una pausa\b")),
            (TalkBackAsk::Happy, r(r"^(evvai|vai+|wow|grande|fantastico|bellissimo|stupendo)$|\b(che|bel|gran) (giro|curva|gara|sorpasso)\b|\bce lho fatta\b")),
            (TalkBackAsk::Sorry, r(r"^(colpa mia|errore mio|ops|mi dispiace)$")),
            (TalkBackAsk::RaceStatus, r(r"\bcome (va|sta andando) la gara\b|\bcosa (succede|sta succedendo)\b|\bcom e la classifica\b")),
        ],
        "pt" => vec![
            (TalkBackAsk::MuteThat, r(r"^(para de (falar|dizer) isso|pare de (falar|dizer) isso|eu sei( disso)?|ja sei|voce ja (disse|falou)( isso)?|nao fala mais isso)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(onde|como|quais)\b.*\b(limites? d[ae] pista|track ?limits?)\b|^(limites da pista|limites de pista|track limits)$|\bonde (o jogo |ele )?(anula|invalida|tira|apaga|cancela)( o jogo)? (a|minha|as) voltas?\b|\bonde (eu )?perco a volta\b|\bonde a volta e (anulada|invalidada)\b|\bonde o jogo e (rigido|rigoroso|severo)\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(posso|devo) (acelerar|atacar|forcar|ir com tudo|empurrar|apertar)\b|\bacelerar ou (economizar|poupar)\b|\b(devo|preciso) (economizar|poupar) (combustivel|gasolina|os pneus|pneus)\b|\b(devo|preciso) economizar\b")),
            (TalkBackAsk::FastestLap, r(r"\bquem (tem|fez|esta com) a volta mais rapida\b|\bvolta mais rapida da corrida\b|\bqual (e|eh) a volta mais rapida\b")),
            (TalkBackAsk::CarLimits, r(r"\bo que (este|esse|o|meu) carro (consegue|pode) fazer\b|\bquanta (aderencia|downforce) (tem )?(este|esse|o|meu) carro( tem)?\b|\b(este|esse|o|meu) carro tem (muito )?downforce\b|\bcomo e (este|esse|o|meu) carro\b|\blimites? d(este|esse|o|o meu) carro\b|\bme fal[ea] d(este|esse|o|o meu) carro\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bquando (troco|devo trocar|mudo|devo mudar|subo|devo subir)( de| a)? marchas?\b|\b(a|em|com) (que|quantos?|quanta) (giros?|rotacao|rotacoes|rpm) (troco|devo trocar|mudo|devo mudar)\b|\bpontos? de troca\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\bpneus? (de )?chuva\b|\b(slicks?|intermediarios?)\b|\bpneus? (lisos?|secos?)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bonde( \w+){0,4} (devo|tenho que) frear\b|\bquando (eu )?(devo|tenho que) frear\b|\bponto de freada\b|\breferencia de freada\b|\bonde freio\b")),
            (TalkBackAsk::TyrePressures, r(r"\bpress(ao|oes)\b")),
            (TalkBackAsk::Tyres, r(r"\b(pneus?|borrachas?)\b")),
            (TalkBackAsk::Brakes, r(r"\bfreios\b")),
            (TalkBackAsk::Weather, r(r"\b(clima|chuva|chovendo|chover|molhad[oa]|previsao|pancadas?|nuvens?)\b|\btemperatura\b")),
            (TalkBackAsk::Damage, r(r"\b(dano|danos|danificad[oa])\b|\bo carro (esta|ta) (bem|ok)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bcomo foi (essa|a|minha|esta) (ultima )?volta\b")),
            (TalkBackAsk::LastLap, r(r"\bultima volta\b|\bvolta anterior\b|\btempo (de|da) volta\b|\bqual (e|foi) (o )?meu tempo\b|\bque tempo (eu )?fiz\b")),
            (TalkBackAsk::BestLap, r(r"\bmelhor (volta|tempo)\b|\bvolta mais rapida\b|\brecorde pessoal\b")),
            (TalkBackAsk::Pace, r(r"\britmo\b|\b(estou|to) mais (rapido|lento)\b|\bestou (alcancando|chegando)\b")),
            (TalkBackAsk::Leader, r(r"\bquem (lidera|esta (liderando|em primeiro|na frente)|ta (liderando|em primeiro)|vence|esta ganhando)\b|\bo lider\b")),
            (TalkBackAsk::SetupAdvice, r(r"\b(acerto|setup)\b|\bo que (devo|posso|tenho que) mudar\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bcomo (estou indo|to indo|estou me saindo)\b|\bestou indo bem\b|\bto indo bem\b")),
            (TalkBackAsk::WhereLosing, r(r"\bonde (estou perdendo|perco|perdi)\b|\bonde (posso|consigo) (ganhar|achar) tempo\b|\b(curva|parte) mais (lenta|fraca)\b|\bonde esta o tempo\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bno que (devo|tenho que|posso) (trabalhar|melhorar|focar)\b|\bo que (devo|tenho que|posso) (treinar|melhorar)\b|\b(tem|me de|me da|alguma|uma) (dicas?|conselhos?)\b|\be agora\b")),
            (TalkBackAsk::Thanks, r(r"^(obrigad[oa]|muito obrigad[oa]|valeu|vlw|show|perfeito|bem visto|mandou bem)$")),
            (TalkBackAsk::RadioCheck, r(r"^(teste de radio|teste radio|esta me ouvindo|ta me ouvindo|voce esta ai|ta ai|alo|teste|testando|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustr\w*|\b(que raiva|que saco|odeio isso)\b|\b(isso e|e) (muito |tao )?(dificil|impossivel|horrivel)\b|\b(continuo|fico) (rodando|saindo|batendo|errando)\b|\b(sou|estou) (muito |tao )(lento|ruim)\b")),
            (TalkBackAsk::Tired, r(r"\b(estou|to) (muito |meio |um pouco )?(cansad[oa]|exaust[oa])\b|\bpreciso de (uma )?pausa\b")),
            (TalkBackAsk::Happy, r(r"^(isso+|uhu+|vamos+|uau|wow|incrivel|sensacional|demais)$|\b(que|bela|otima|grande) (volta|curva|corrida|ultrapassagem)\b|\b(consegui|adorei)\b")),
            (TalkBackAsk::Sorry, r(r"^(minha culpa|culpa minha|foi mal|ops)$")),
            (TalkBackAsk::RaceStatus, r(r"\bcomo (esta|ta) a corrida\b|\bo que (esta|ta) acontecendo\b|\bcomo esta a classificacao\b")),
        ],
        "pl" => vec![
            (TalkBackAsk::MuteThat, r(r"^(przestan to mowic|wiem( o tym)?|juz wiem|juz to mowi[łl]es|juz to mowi[łl]as|nie mow juz tego)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(gdzie|jak|jakie)\b.*\b(limit\w* toru|track ?limits?)\b|^(limity toru|track limits)$|\bgdzie (gra |mi )?(anuluje|kasuje|zabiera|uniewaznia|odbiera)( gra)?( mi)? okrazeni[ea]\b|\bgdzie trace okrazenie\b|\bgdzie gra jest (surowa|ostra)\b")),
            (TalkBackAsk::PushOrSave, r(r"\b(czy )?(moge|mam|powinienem|powinnam|musze) (cisnac|atakowac|dociskac|przyspieszyc|jechac na maksa|jechac szybciej)\b|\bcisnac czy oszczedzac\b|\b(czy )?(mam|musze|powinienem|powinnam) oszczedzac( (paliwo|opony))?\b")),
            (TalkBackAsk::FastestLap, r(r"\bkto ma najszybsze okrazenie\b|\bkto (zrobi[łl]|pojecha[łl]) najszybsze okrazenie\b|\bnajszybsze okrazenie wyscigu\b|\bjakie jest najszybsze okrazenie\b")),
            (TalkBackAsk::CarLimits, r(r"\bco potrafi (to|ten|moje|moj) (auto|samochod)\b|\bile (przyczepnosci|docisku) ma (to|ten|moje|moj) (auto|samochod)\b|\bczy (to|ten|moje|moj) (auto|samochod) ma (duzy |duzo )?docisk\w*\b|\bjakie jest (to|moje) auto\b|\blimit\w* (tego|mojego) (auta|samochodu)\b|\bopowiedz( mi)? o (tym|moim) (aucie|samochodzie)\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bkiedy (mam |powinienem |powinnam |trzeba )?(zmieni\w+|wrzuc\w+) bieg\w*\b|\bprzy (jakich|ilu) obrotach (mam |powinienem |powinnam )?(zmieni\w+|wrzuc\w+)\b|\bpunkt\w* zmiany bieg\w*\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\bopony (deszczowe|na deszcz|przejsciowe|suche)\b|\b(deszczowki|slicki|slicks)\b")),
            (TalkBackAsk::BrakePoint, r(r"\bgdzie (mam|powinienem|musze)( \w+){0,4} hamowac\b|\bgdzie( \w+){0,4} (mam|powinienem|musze) hamowac\b|\bkiedy (mam|powinienem) hamowac\b|\bpunkt hamowania\b|\bgdzie hamowac\b|\bgdzie hamuje\b")),
            (TalkBackAsk::TyrePressures, r(r"\bcisnieni\w*")),
            (TalkBackAsk::Tyres, r(r"\bopon\w*")),
            (TalkBackAsk::Brakes, r(r"\bhamulc\w*")),
            (TalkBackAsk::Weather, r(r"\b(pogod\w*|deszcz\w*|pada|padac|prognoz\w*|chmur\w*)\b|\btemperatur\w*")),
            (TalkBackAsk::Damage, r(r"\b(uszkodz\w*|szkod\w*)\b|\bczy (auto|samochod) jest (ok|ca[łl]\w*|sprawn\w*)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bjak (by[łl]o|posz[łl]o)( to| ostatnie)? okrazenie\b|\bjakie by[łl]o (to )?okrazenie\b")),
            (TalkBackAsk::LastLap, r(r"\bostatni\w* okrazeni\w*|\bpoprzedni\w* okrazeni\w*|\bczas okrazenia\b|\bjaki (jest |byl |mam )?(moj )?czas\b")),
            (TalkBackAsk::BestLap, r(r"\bnajlepsz\w* (okrazeni\w*|czas)\b|\bnajszybsz\w* okrazeni\w*|\brekord\w*")),
            (TalkBackAsk::Pace, r(r"\btempo\b|\b(jestem|jade) (szybsz\w*|wolniej\w*)\b|\bczy (go|ich|ja) doganiam\b")),
            (TalkBackAsk::Leader, r(r"\bkto (prowadzi|jest (pierwszy|liderem|na prowadzeniu)|wygrywa)\b|\blider\w*")),
            (TalkBackAsk::SetupAdvice, r(r"\b(setup\w*|ustawieni\w*)\b|\bco (mam|powinienem|moge) zmienic\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bjak (mi idzie|sobie radze|jade)\b|\bczy dobrze (mi idzie|jade)\b")),
            (TalkBackAsk::WhereLosing, r(r"\bgdzie (trace|stracilem|tracilem)\b|\bgdzie (moge|mozna) (zyskac|znalezc) czas\b|\bnajslabsz\w* (zakret|czesc)\b|\bgdzie jest czas\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bnad czym (mam|powinienem) (pracowac|popracowac)\b|\bco (mam|powinienem|moge) (poprawic|cwiczyc)\b|\b(masz|daj mi|jakas|jakies) (rad\w*|wskazowk\w*|porad\w*)\b")),
            (TalkBackAsk::Thanks, r(r"^(dzieki|dziekuje|dzieki wielkie|wielkie dzieki|swietnie|dobra robota|spoko)$")),
            (TalkBackAsk::RadioCheck, r(r"^(test radia|test radiowy|s[łl]yszysz mnie|jestes tam|test|testuje|check)$")),
            (TalkBackAsk::Frustrated, r(r"\bfrustr\w*|\b(denerwuj\w*|wkurza\w*|nienawidze tego)\b|\bto jest (za |bardzo |strasznie )?(trudne|niemozliwe|okropne)\b|\bciagle (sie obracam|wypadam|sie rozbijam|sie myle)\b|\bjestem (za |bardzo |taki )(wolny|s[łl]aby|beznadziejny)\b")),
            (TalkBackAsk::Tired, r(r"\bjestem (bardzo |troche |strasznie )?(zmeczon\w*|wykonczon\w*|padniet\w*)\b|\bpotrzebuje przerwy\b")),
            (TalkBackAsk::Happy, r(r"^(super|wow|swietnie|ekstra|niesamowite|rewelacja)$|\b(ale|swietne|piekne|dobre) (okrazenie|wyprzedzanie|zakret)\b|\b(uda[łl]o sie|uwielbiam)\b")),
            (TalkBackAsk::Sorry, r(r"^(moja wina|moj b[łl]ad|ups)$")),
            (TalkBackAsk::RaceStatus, r(r"\bjak (idzie|wyglada) wyscig\b|\bco sie dzieje\b|\bjaka jest kolejnosc\b")),
        ],
        "ru" => vec![
            (TalkBackAsk::MuteThat, r(r"^((хватит|перестань) это говорить|я знаю|знаю|я уже знаю|ты уже (говорил|сказал)( это)?|ты уже это (говорил|сказал)|не говори больше этого)$")),
            (TalkBackAsk::TrackLimits, r(r"\b(где|как|какие)\b.*\b(границ\w* трассы|лимит\w* трассы|трек ?лимит\w*)\b|^(границы трассы|лимиты трассы|трек лимиты)$|\bгде (игра |мне )?(аннулиру\w*|отменя\w*|снима\w*|забира\w*|не засчитыва\w*)( игра)? круг\w*|\bгде (я )?теряю круг\b|\bгде игра строг\w*")),
            (TalkBackAsk::PushOrSave, r(r"\b(можно|могу|мне|стоит|надо) (атаковать|прибавить|давить|поднажать|ехать быстрее)\b|\bатаковать или (экономить|беречь)\b|\b(нужно|надо|мне) (экономить|беречь)( (топливо|шины|резину))?\b")),
            (TalkBackAsk::FastestLap, r(r"\bу кого (лучший|быстрейший|самый быстрый) круг\b|\bкто (проехал|показал|поставил) (лучший|быстрейший|самый быстрый) круг\b|\b(лучший|быстрейший) круг (гонки|заезда)\b")),
            (TalkBackAsk::CarLimits, r(r"\bчто (может|умеет) (эта|моя) машина\b|\bсколько (сцепления|прижима|прижимной силы) у (этой|моей) машины\b|\bу (этой|моей) машины (есть|много) прижим\w*\b|\bкакая (эта|у меня) машина\b|\bпредел\w* (этой|моей) машины\b|\bрасскажи (мне )?(про|об?) (эту|этой|мою|моей) машин[уе]\b")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"\bкогда (мне )?(надо |нужно |стоит )?переключ\w+\b|\bна каких оборотах (мне )?(надо |нужно |стоит )?переключ\w+\b|\bточк\w+ переключени\w+\b")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"\b(дождевые|дождевую|дождевых|промежуточные|слики|сликах|слик)\b|\b(шины|резина) для дождя\b|\bдождевая резина\b")),
            (TalkBackAsk::BrakePoint, r(r"\bгде( \w+){0,4} (тормозить|начинать тормозить)\b|\bкогда (мне )?(тормозить|начинать тормозить)\b|\bточк\w* торможени\w*|\bгде торможение\b")),
            (TalkBackAsk::TyrePressures, r(r"\bдавлени\w*")),
            (TalkBackAsk::Tyres, r(r"\b(шин\w*|резин\w*|покрышк\w*)")),
            (TalkBackAsk::Brakes, r(r"\bтормоза\b|\bтормозов\b")),
            (TalkBackAsk::Weather, r(r"\b(погод\w*|дожд\w*|ливень|ливн\w*|прогноз\w*|облач\w*|туч\w*)\b|\bтемпература\b")),
            (TalkBackAsk::Damage, r(r"\b(повреждени\w*|поврежд\w*|урон\w*)\b|\bмашина (в порядке|цела)\b")),
            (TalkBackAsk::HowWasLap, r(r"\bкак (был|прош[её]л) (этот |последний )?круг\b|\bкакой был круг\b")),
            (TalkBackAsk::LastLap, r(r"\bпоследн\w* круг\w*|\bпредыдущ\w* круг\w*|\bвремя круга\b|\bкакое (у меня|мое|было мое) время\b")),
            (TalkBackAsk::BestLap, r(r"\bлучш\w* (круг|время)\b|\bсамый быстрый круг\b|\bрекорд\w*")),
            (TalkBackAsk::Pace, r(r"\bтемп(е|ом|а)?\b|\bя (быстрее|медленнее)\b|\bдогоняю\b")),
            (TalkBackAsk::Leader, r(r"\bкто (лидирует|первый|ведет|ведёт|выигрывает|побеждает)\b|\bлидер\w*")),
            (TalkBackAsk::SetupAdvice, r(r"\b(настройк\w*|сетап\w*)\b|\bчто (мне )?(поменять|изменить)\b")),
            (TalkBackAsk::HowAmIDoing, r(r"\bкак (у меня дела|я (еду|справляюсь)|дела)\b|\bя (хорошо|нормально) еду\b")),
            (TalkBackAsk::WhereLosing, r(r"\bгде (я )?(теряю|потерял|проигрываю)\b|\bгде (можно|мне) (выиграть|найти) время\b|\bсамый (слабый|медленный) (поворот|участок)\b|\bгде время\b")),
            (TalkBackAsk::WhatToWorkOn, r(r"\bнад чем (мне )?(работать|поработать)\b|\bчто (мне )?(улучшить|тренировать)\b|\b(есть|дай|какой нибудь|какие нибудь) (совет\w*|подсказ\w*)\b")),
            (TalkBackAsk::Thanks, r(r"^(спасибо|спасибо большое|благодарю|спс|отлично|супер|молодец)$")),
            (TalkBackAsk::RadioCheck, r(r"^(проверка связи|проверка радио|слышишь меня|ты слышишь|ты тут|ты здесь|ты на связи|при[её]м|тест|проверка)$")),
            (TalkBackAsk::Frustrated, r(r"\b(бесит|раздражает|достало|надоело)\b|\bэто (так |слишком |очень )?(сложно|трудно|невозможно|ужасно)\b|\bя (постоянно|вс[её] время) (вылетаю|разворачиваюсь|ошибаюсь|разбиваюсь)\b|\bя (такой |слишком |очень )(медленный|плохой)\b")),
            (TalkBackAsk::Tired, r(r"\bя (очень |немного |так )?(устал\w*|вымотал\w*|выдохся)\b|\bнужен перерыв\b")),
            (TalkBackAsk::Happy, r(r"^(ура+|вау|класс|круто|шикарно)$|\b(какой|отличный|классный|крутой) (круг|поворот|обгон)\b|\b(получилось|кайф)\b")),
            (TalkBackAsk::Sorry, r(r"^(моя ошибка|моя вина|виноват|упс)$")),
            (TalkBackAsk::RaceStatus, r(r"\bкак (идет|идёт) гонка\b|\bчто происходит\b|\bкакой порядок\b|\bкакая расстановка\b")),
        ],
        "ja" => vec![
            (TalkBackAsk::MuteThat, r(r"^(もう言わないで|それはもう言わないで|それはもう聞いた|もう分かった|分かってる)$")),
            (TalkBackAsk::TrackLimits, r(r"(トラックリミット|コース外).*(どこ|厳し)|どこ.*(トラックリミット|ラップ.*(無効|取り消|抹消))|ラップ.*(無効|取り消|抹消).*どこ")),
            // Observed Whisper homophone; an exact question avoids matching remarks about a suspension bush.
            (TalkBackAsk::PushOrSave, r(r"(プッシュ|燃料を節約|タイヤを温存).*(いい|べき|する|した方)|^ブッシュした方がいい$")),
            (TalkBackAsk::FastestLap, r(r"(ファステストラップ|最速ラップ).*(誰|だれ|誰が)")),
            (TalkBackAsk::ShiftPoints, r(r"(いつ|何回転).*(シフト|ギアを上げ)|^イッツシフトすればいい$|^いつチフトすればいい$")),
            (TalkBackAsk::TyreChoice, r(r"(ウェット|スリック|インターミディエイト).*(どれ|どっち|使う|履く)")),
            (TalkBackAsk::BrakePoint, r(r"(どこ|いつ).*(ブレーキ|ブレーキング)|ブレーキポイント")),
            (TalkBackAsk::TyrePressures, r(r"(空気圧|タイヤの圧力)|^タイヤの空気は$")),
            (TalkBackAsk::Tyres, r(r"タイヤ.*(温度|状態|摩耗|どう)")),
            (TalkBackAsk::Brakes, r(r"ブレーキ.*(温度|状態|どう)")),
            (TalkBackAsk::Weather, r(r"(天気|天候|雨|気温|路面温度|予報).*(どう|何|ある|降)")),
            (TalkBackAsk::Damage, r(r"(ダメージ|損傷|車の状態).*(どう|ある|大丈夫)")),
            (TalkBackAsk::HowWasLap, r(r"(今|さっき|前)の?(ラップ|周).*(どうだった|どうでした)")),
            (TalkBackAsk::LastLap, r(r"(前|直前|最後|さっき)の?(ラップ|周).*(タイム|何秒)|ラップタイム.*(何|どう)")),
            (TalkBackAsk::BestLap, r(r"(ベストラップ|ベストタイム|自己ベスト).*(何|どう)")),
            (TalkBackAsk::Pace, r(r"ペース.*(どう|どれくらい)")),
            (TalkBackAsk::Leader, r(r"(誰|だれ).*(先頭|トップ)|(先頭|トップ).*(誰|だれ)")),
            (TalkBackAsk::SetupAdvice, r(r"(セットアップ|セッティング).*(どう|何を|アドバイス)")),
            (TalkBackAsk::HowAmIDoing, r(r"(調子|走り).*(どう|どうかな)")),
            (TalkBackAsk::WhereLosing, r(r"どこ.*(タイム|時間).*(失|遅)")),
            (TalkBackAsk::WhatToWorkOn, r(r"(何を|どこを).*(練習|改善)|アドバイス.*(ください|お願い)")),
            (TalkBackAsk::Thanks, r(r"^(ありがとう|ありがとうございます|助かった)$")),
            (TalkBackAsk::RadioCheck, r(r"^(無線チェック|聞こえる|聞こえますか)$")),
            (TalkBackAsk::Tired, r(r"(疲れた|休憩が必要)")),
            (TalkBackAsk::Sorry, r(r"^(ごめん|ごめんなさい|私のミス)$")),
            (TalkBackAsk::RaceStatus, r(r"レース.*(状況|どうなって)|^レースの況は$")),
        ],
        // Korean: stems without word boundaries, an optional space between the parts (as in TalkBack.cs).
        "ko" => vec![
            (TalkBackAsk::MuteThat, r(r"^(그만 ?말해|그 ?말 ?그만|알아|알아요|알고 ?있어|이미 ?알아|이미 ?말했잖아)$")),
            (TalkBackAsk::TrackLimits, r(r"(트랙 ?리밋|트랙 ?리미트).*(어디|엄격|심해)|어디.*랩.*(무효|삭제|취소)|랩.*(무효|삭제|취소).*어디")),
            (TalkBackAsk::PushOrSave, r(r"((푸시|밀어|공격|어택) ?(해도 ?(돼|될까)|할까|해야 ?(해|돼))|달려도 ?(돼|될까)|아껴야 ?(해|돼|할까)|연료 ?(아껴|세이브)|타이어 ?아껴)")),
            (TalkBackAsk::FastestLap, r(r"((누가|누구) ?(가장 ?빠른|패스티스트|최고) ?랩|레이스 ?(최고|가장 ?빠른|패스티스트) ?랩|패스티스트 ?랩)")),
            (TalkBackAsk::CarLimits, r(r"(이|내) ?차(는|가)? ?(뭘|무엇을|뭐) ?할 ?수 ?있|(이|내) ?차 ?(그립|다운포스)(이|가|는)? ?(얼마나|어때|있어|있나)|(이|내) ?차(는|가)? ?어때|(이|내) ?차 ?한계")),   // what this car can do (CarLimits)
            (TalkBackAsk::ShiftPoints, r(r"언제 ?(변속|기어 ?(올려|바꿔|변속))|변속 ?(시점|타이밍|포인트)|몇 ?(rpm|알피엠)에서? ?(변속|기어)")),   // where to shift up (CarPower)
            (TalkBackAsk::TyreChoice, r(r"((웻|우천|레인|빗길|드라이) ?타이어|슬릭|인터미디어트)")),
            (TalkBackAsk::BrakePoint, r(r"(어디서 ?브레이크|어디서 ?제동|언제 ?브레이크|언제 ?제동|제동 ?지점|브레이킹 ?포인트)")),
            (TalkBackAsk::TyrePressures, r(r"(공기압|타이어 ?압력)")),
            (TalkBackAsk::Tyres, r(r"타이어")),
            (TalkBackAsk::Brakes, r(r"(브레이크 ?온도|브레이크 ?상태|브레이크는 ?어때)")),
            (TalkBackAsk::Weather, r(r"(날씨|비가|비 ?와|비 ?올|예보|구름|노면 ?온도|트랙 ?온도|기온)")),
            (TalkBackAsk::Damage, r(r"(데미지|손상|파손|차 ?괜찮|차는 ?괜찮)")),
            (TalkBackAsk::HowWasLap, r(r"((방금|그|이번) ?랩 ?어땠|랩 ?어땠)")),
            (TalkBackAsk::LastLap, r(r"(지난 ?랩|마지막 ?랩|랩 ?타임|이전 ?랩|내 ?(기록|시간|타임)(이|은|는)? ?(뭐|몇|어때|얼마))")),
            (TalkBackAsk::BestLap, r(r"(베스트 ?랩|최고 ?기록|가장 ?빠른 ?랩|개인 ?기록)")),
            (TalkBackAsk::Pace, r(r"(페이스|따라잡)")),
            (TalkBackAsk::Leader, r(r"(누가 ?(선두|일등|1등|1위|이기)|선두는|선두가|리더)")),
            (TalkBackAsk::SetupAdvice, r(r"(세팅|셋업|뭘 ?바꿔|뭐 ?바꿔)")),
            (TalkBackAsk::HowAmIDoing, r(r"(나 ?어때|잘 ?하고 ?있|어떻게 ?하고 ?있|잘 ?가고 ?있)")),
            (TalkBackAsk::WhereLosing, r(r"(어디서 ?시간을? ?잃|어디서 ?느려|어디서 ?손해|어디가 ?느려|약한 ?코너|가장 ?느린 ?코너)")),
            (TalkBackAsk::WhatToWorkOn, r(r"(뭘 ?연습|무엇을 ?연습|뭘 ?개선|팁 ?(줘|좀)|조언)")),
            (TalkBackAsk::Thanks, r(r"^(고마워|고마워요|감사|감사해요|감사합니다|땡큐|잘했어|굿)$")),
            (TalkBackAsk::RadioCheck, r(r"^(무전 ?체크|들려|들려요|내 ?말 ?들려|거기 ?있어|여보세요|테스트|체크)$")),
            (TalkBackAsk::Frustrated, r(r"(짜증|답답|화나|미치겠|너무 ?어려|계속 ?(스핀|돌아|나가|박아|실수))")),
            (TalkBackAsk::Tired, r(r"(피곤|지쳤|졸려|휴식이 ?필요)")),
            (TalkBackAsk::Happy, r(r"^(예스|좋았어|우와|대박|최고|멋지다|해냈다)$|(멋진 ?(랩|코너|추월)|완벽했)")),
            (TalkBackAsk::Sorry, r(r"^(내 ?실수|제 ?실수|미안|미안해|죄송|죄송합니다)$")),
            (TalkBackAsk::RaceStatus, r(r"(레이스 ?어때|레이스 ?상황|순위가 ?어때)")),
        ],
        _ => return None,
    })
}

/// A question or remark for a coach (TalkBack.Chat), or `None`. A sentence about what a coach said or did stays a
/// note.
pub(super) fn chat_in(
    rest: &str,
    words: &[String],
    coach: &str,
    everyone: bool,
    heard: &str,
    lang: &str,
    w: &LangWords,
) -> Result<Option<TalkBackRequest>, Thrown> {
    let Some(chat) = chat_vocabulary(&base(lang)) else {
        return Ok(None);
    };
    if words.len() > TalkBack::MAX_CHAT_WORDS {
        return Ok(None);
    }
    // About what a coach said or did ("why did Carlo call me in for tyres?"): a note, asked or not. Not the fixed reactions:
    // "mijn fout" says "fout".
    let vetoed = jack_words(&base(lang)).is_some_and(|v| v.veto.is_match(rest)) || base(lang) == "ja" && w.note.is_match(rest);
    let carlo_question = w.questions.iter().any(|q| q.1.is_match(rest));
    for (ask, re) in chat {
        if !re.is_match(rest) {
            continue;
        }
        if vetoed && !matches!(ask, TalkBackAsk::Thanks | TalkBackAsk::RadioCheck | TalkBackAsk::Sorry | TalkBackAsk::MuteThat) {
            return Ok(None);
        }
        // Carlo's questions first ("when do we box for tyres?"), but a brake point for a corner is never a stop question, and
        // "should I box for wets?" is about the tyres
        if carlo_question && !matches!(ask, TalkBackAsk::BrakePoint | TalkBackAsk::TyreChoice) {
            return Ok(None);
        }
        // Long remarks only for the feelings: "the tyres were cold after the safety car and I lost the rear in turn three"
        // is a note, not a question about the tyres
        if words.len() > TalkBack::MAX_QUESTION_WORDS && !is_feeling(*ask) {
            return Ok(None);
        }
        let mut corner = None;
        if *ask == TalkBackAsk::BrakePoint {
            if let Some(jw) = jack_words(&base(lang)) {
                corner = corner_in(rest, words, jw, lang)?;
            }
        }
        return Ok(Some(TalkBackRequest { corner, ..TalkBackRequest::new(*ask, coach, everyone, heard.trim()) }));
    }
    Ok(None)
}

/// The coach thanked (or "" for nobody named) when the whole sentence is a thank-you, before the fillers go.
pub(super) fn thanked_coach(words: &[String], w: &LangWords, lang: &str, fuzzy: bool) -> Option<&'static str> {
    let chat = chat_vocabulary(&base(lang))?;
    if words.is_empty() || words.len() > 5 {
        return None;
    }
    let mut rest = words.to_vec();
    strip_greetings(&mut rest, w);
    let mut coach = "";
    if !rest.is_empty() {
        if let Some(first) = take_name(&mut rest, 0, fuzzy, w) {
            coach = first;
        } else if !rest.is_empty() {
            let at = rest.len() as isize - 1;
            coach = take_name(&mut rest, at, fuzzy, w).unwrap_or("");
        }
    }
    if rest.is_empty() {
        return None;
    }
    let thanks = &chat.iter().find(|x| x.0 == TalkBackAsk::Thanks)?.1;
    if thanks.is_match(&rest.join(" ")) {
        Some(coach)
    } else {
        None
    }
}

// Tyres cold or hot (degrees, the middle of the tread) get a word on what to do: TalkBackFacts.tyres_cold and tyres_hot,
// 60 and 110 unless the car has its own numbers.
/// Damage below this is no damage to talk about (0..1); from DAMAGE_CAREFUL Carlo says to bring the car home.
const DAMAGE_WORTH: f32 = 0.05;
const DAMAGE_CAREFUL: f32 = 0.25;
/// "Should I push?": a car this close behind (s) is defended; one this close ahead (s), slower by PACE_EDGE a lap, attacked.
const DEFEND_WITHIN: f32 = 1.0;
const ATTACK_WITHIN: f32 = 1.5;
const PACE_EDGE: f32 = 0.1;
/// The last laps: everything to the flag.
const FINAL_LAPS: f32 = 3.0;

impl TalkBack {
    /// A remark to a coach ("I keep spinning in turn 3, this is so frustrating") may be this long.
    pub const MAX_CHAT_WORDS: usize = 14;

    /// What the AI gets is at most this long: a longer ramble (or Whisper running on) stays only a note.
    pub const MAX_AI_WORDS: usize = 40;

    /// Anything said on the button that no rule answers, for the AI (MainWindow.TalkBack, when a provider is set). The
    /// owner, 24 October 2026: "it went straight to voice note; this should only happen when there is no AI provider".
    /// So no question mark is needed (Whisper often leaves it off: "Fred, hoef hij is vijf, gevijf."), and a remark
    /// about a coach gets that coach's answer ("why did Carlo call me in?" goes to Carlo, who can look it up). The
    /// note is kept either way. `None` only for a single word or a ramble. Returns the coach spoken to or about ("" for
    /// nobody).
    pub fn ai_question(heard: &str, lang: &str) -> Option<&'static str> {
        if heard.trim().is_empty() {
            return None;
        }
        let w = words(&base(lang))?;
        let heard = Self::without_repeats(heard);
        let heard = heard.trim();
        let mut words = split_words(&Self::normalize(heard));
        strip_greetings(&mut words, w);
        let mut coach = "";
        if let Some(first) = take_name(&mut words, 0, false, w) {
            coach = first;
        } else {
            let at = words.len() as isize - 1;
            if let Some(last) = take_name(&mut words, at, false, w) {
                coach = last;
            }
        }
        // "Carlos, Carlos, ...": the name said twice is one coach spoken to, not another one talked about
        while !coach.is_empty() && !words.is_empty() && NAMES.iter().any(|n| n.0 == coach && n.1.contains(&words[0].as_str())) {
            words.remove(0);
        }
        if words.len() < 2 || words.len() > Self::MAX_AI_WORDS {
            return None;
        }
        // A coach talked about rather than to: that coach answers (not a form that is an everyday word here, Polish "jak")
        if coach.is_empty() {
            if let Some(about) =
                NAMES.iter().find(|n| words.iter().any(|word| n.1.contains(&word.as_str()) && !w.not_names.contains(&word.as_str())))
            {
                coach = about.0;
            }
        }
        Some(coach)
    }

    /// The first sentences of an answer (an AI that says more than the radio needs), without quotation marks around
    /// the whole of it (Codex as Fred wrapped his line in them, 24 October 2026).
    pub fn first_sentences(text: &str, count: usize) -> String {
        let mut text = text.trim();
        let first = text.chars().next();
        let last = text.chars().next_back();
        if text.chars().count() > 1 && first.is_some_and(|c| "\"“„«".contains(c)) && last.is_some_and(|c| "\"”“»".contains(c)) {
            let (from, to) = (first.map_or(0, char::len_utf8), text.len() - last.map_or(0, char::len_utf8));
            text = text[from..to].trim();
        }
        let flat = text.replace('\r', " ").replace('\n', " ");
        sentences(&flat).into_iter().take(count).collect::<Vec<_>>().join(" ").trim().to_string()
    }

    /// Something said to whoever spoke (thanks, a radio check, a feeling, "my bad"): the coach named, else the last one
    /// heard.
    pub fn is_reaction(ask: TalkBackAsk) -> bool {
        matches!(
            ask,
            TalkBackAsk::Thanks | TalkBackAsk::RadioCheck | TalkBackAsk::Frustrated | TalkBackAsk::Tired | TalkBackAsk::Happy | TalkBackAsk::Sorry
        )
    }

    /// Questions about the driving: Jack answers.
    pub fn for_jack(ask: TalkBackAsk) -> bool {
        matches!(
            ask,
            TalkBackAsk::HowAmIDoing
                | TalkBackAsk::WhereLosing
                | TalkBackAsk::BrakePoint
                | TalkBackAsk::HowWasLap
                | TalkBackAsk::WhatToWorkOn
                | TalkBackAsk::Gear
                | TalkBackAsk::TrackLimits
        )
    }
}

fn is_feeling(ask: TalkBackAsk) -> bool {
    matches!(ask, TalkBackAsk::Frustrated | TalkBackAsk::Tired | TalkBackAsk::Happy)
}

/// What the car itself can do is said in g, to one decimal ("1.8").
fn g(value: f32) -> f32 {
    round1(value)
}

/// A pressure as a driver reads it: kPa (over 60) whole, psi to a tenth.
fn spoken(pressure: f32) -> f32 {
    if pressure > 60.0 {
        round(pressure)
    } else {
        round1(pressure)
    }
}

// ── Carlo's answers ──

/// Carlo's answer to a question of TalkBack.Chat, from what he knows now.
pub(super) fn carlo_chat(ask: TalkBackAsk, f: &TalkBackFacts, mut m: TalkMessage) -> TalkMessage {
    let none = Vec::new;
    match ask {
        TalkBackAsk::Tyres => {
            if f.tyre_front.is_nan() || f.tyre_rear.is_nan() || f.tyre_front <= 0.0 {
                return m.add("talk_no_data", none());
            }
            let front = round(f.tyre_front) as i32;
            let rear = round(f.tyre_rear) as i32;
            let key = if max(f.tyre_front, f.tyre_rear) < f.tyres_cold {
                "talk_tyres_cold"
            } else if max(f.tyre_front, f.tyre_rear) > f.tyres_hot {
                "talk_tyres_hot"
            } else {
                "talk_tyres"
            };
            m.push(key, vec![front.into(), rear.into()]);
            // Where this car's tyres work, measured over everyone who drove it: the number that says whether 52 degrees is cold
            if !f.tyre_work_low.is_nan() && f.tyre_work_high > f.tyre_work_low {
                m.push("talk_tyres_working", vec![(round(f.tyre_work_low) as i32).into(), (round(f.tyre_work_high) as i32).into()]);
            }
            if !f.tyre_wear.is_nan() && f.tyre_wear >= 0.02 {
                m.push("talk_tyres_wear", vec![TalkValue::Percent(f.tyre_wear * 100.0)]);
            }
            m
        }
        TalkBackAsk::TyrePressures => {
            if f.pressure_front.is_nan() || f.pressure_front <= 0.0 {
                return m.add("talk_no_data", none());
            }
            m.push("talk_pressures", vec![spoken(f.pressure_front).into(), spoken(f.pressure_rear).into()]);
            // What the car runs on the laps its tyres work best, when it is in the unit the game gives now (kPa or psi)
            if f.pressure_work_front_low > 0.0 && f.pressure_work_rear_low > 0.0 && (f.pressure_work_front_low > 60.0) == (f.pressure_front > 60.0) {
                m.push(
                    "talk_pressures_working",
                    vec![
                        spoken(f.pressure_work_front_low).into(),
                        spoken(f.pressure_work_front_high).into(),
                        spoken(f.pressure_work_rear_low).into(),
                        spoken(f.pressure_work_rear_high).into(),
                    ],
                );
            }
            m
        }
        TalkBackAsk::CarLimits => {
            // What the car itself can do, measured over every PitCrew driver who drove it: grip, what the air adds, the brakes,
            // and where its tyres work. In g, to one decimal ("1.8").
            if f.car_grip_slow.is_nan() {
                return m.add("talk_car_none", none());
            }
            if f.car_downforce == Some(true) && !f.car_grip_fast.is_nan() {
                m.push("talk_car_aero", vec![g(f.car_grip_slow).into(), g(f.car_grip_fast).into()]);
            } else {
                m.push("talk_car_grip", vec![g(f.car_grip_slow).into()]);
                if f.car_downforce == Some(false) {
                    m.push("talk_car_no_aero", none());
                }
            }
            if !f.car_brake_slow.is_nan() {
                if !f.car_brake_fast.is_nan() && g(f.car_brake_fast) - g(f.car_brake_slow) >= 0.2 {
                    m.push("talk_car_brakes_aero", vec![g(f.car_brake_slow).into(), g(f.car_brake_fast).into()]);
                } else {
                    m.push("talk_car_brakes", vec![g(f.car_brake_slow).into()]);
                }
            }
            if !f.tyre_work_low.is_nan() && f.tyre_work_high > f.tyre_work_low {
                m.push("talk_tyres_working", vec![(round(f.tyre_work_low) as i32).into(), (round(f.tyre_work_high) as i32).into()]);
            }
            // And on this track: the lap those limits allow, next to what the quick laps do here
            if f.car_track_lap > 0.0 && f.car_track_quick > f.car_track_lap {
                m.push("talk_car_track", vec![TalkValue::LapTimeValue(f.car_track_lap), TalkValue::LapTimeValue(f.car_track_quick)]);
            }
            m
        }
        TalkBackAsk::ShiftPoints => {
            // Where to shift up, from the engine's measured power and the ratios driven: the engine speed, to the hundred.
            // The gear as a figure ("from gear 4"): an ordinal needs a case in half the languages.
            match f.shift.kind {
                ShiftPlanKind::Limiter => m.add("talk_shift_limiter", none()),
                ShiftPlanKind::One => m.add("talk_shift_all", vec![f.shift.rpm.into()]),
                ShiftPlanKind::FromGear => m.add("talk_shift_from", vec![TalkValue::Text(f.shift.from_gear.to_string()), f.shift.rpm.into()]),
                ShiftPlanKind::Spread => m.add("talk_shift_spread", vec![f.shift.rpm.into(), f.shift.rpm_high.into()]),
                _ => m.add("talk_shift_none", none()),
            }
        }
        TalkBackAsk::Brakes => {
            if f.brake_front.is_nan() || f.brake_front <= 0.0 {
                return m.add("talk_no_data", none());
            }
            let bf = (round(f.brake_front / 10.0) * 10.0) as i32;
            let br = (round(f.brake_rear / 10.0) * 10.0) as i32;
            let key = if max(f.brake_front, f.brake_rear) >= f.brake_hot {
                "talk_brakes_hot"
            } else if f.brake_front < f.brake_cold {
                "talk_brakes_cold"
            } else {
                "talk_brakes"
            };
            m.add(key, vec![bf.into(), br.into()])
        }
        TalkBackAsk::Weather => {
            if f.rain.is_nan() {
                return m.add("talk_no_data", none());
            }
            m.push(
                if f.rain < 0.02 {
                    "talk_weather_dry"
                } else if f.rain < 0.15 {
                    "talk_weather_light"
                } else if f.rain < 0.45 {
                    "talk_weather_rain"
                } else {
                    "talk_weather_heavy"
                },
                none(),
            );
            if f.rain_trend > 0 && f.rain >= 0.02 {
                m.push("talk_weather_rising", none());
            } else if f.rain_trend < 0 && f.rain >= 0.02 {
                m.push("talk_weather_easing", none());
            }
            if !f.track_temp.is_nan() && f.track_temp > 0.0 && !f.air_temp.is_nan() {
                m.push("talk_weather_temps", vec![(round(f.track_temp) as i32).into(), (round(f.air_temp) as i32).into()]);
            }
            if f.forecast_rain_lap > f.lap_in_progress && f.rain < 0.02 {
                m.push("talk_weather_forecast", vec![TalkValue::LapNumber(f.forecast_rain_lap)]);
            }
            m
        }
        TalkBackAsk::Damage => {
            let parts = [
                ("talk_damage_suspension", f.damage_suspension),
                ("talk_damage_aero", f.damage_aero),
                ("talk_damage_engine", f.damage_engine),
                ("talk_damage_brakes", f.damage_brakes),
            ];
            if parts.iter().all(|x| x.1.is_nan()) {
                return m.add("talk_no_data", none());
            }
            let mut hurt: Vec<(&str, f32)> = parts.iter().copied().filter(|x| !x.1.is_nan() && x.1 >= DAMAGE_WORTH).collect();
            // The worst first; of two as bad, the one named first
            hurt.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
            hurt.truncate(2);
            if hurt.is_empty() {
                return m.add("talk_damage_none", none());
            }
            for (key, value) in hurt {
                m.push(key, vec![TalkValue::Percent(round(value * 20.0) * 5.0)]);
            }
            m
        }
        TalkBackAsk::LastLap => {
            if f.last_lap <= 0.0 {
                return m.add("talk_no_lap", none());
            }
            if f.best_lap <= 0.0 || f.last_lap <= f.best_lap + 0.005 {
                return m.add("talk_last_lap_best", vec![TalkValue::LapTimeValue(f.last_lap)]);
            }
            m.add("talk_last_lap_off", vec![TalkValue::LapTimeValue(f.last_lap), TalkValue::Seconds(f.last_lap - f.best_lap)])
        }
        TalkBackAsk::BestLap => {
            if f.best_lap > 0.0 {
                m.add("talk_best_lap", vec![TalkValue::LapTimeValue(f.best_lap)])
            } else {
                m.add("talk_no_lap", none())
            }
        }
        TalkBackAsk::Pace => {
            if f.recent_average <= 0.0 {
                return m.add("talk_no_lap", none());
            }
            if f.race && f.ahead_last_lap > 0.0 && !f.name_ahead.is_empty() && f.last_lap > 0.0 {
                let d = f.ahead_last_lap - f.last_lap;
                let name = TalkValue::DriverName(f.name_ahead.clone());
                return if d.abs() < 0.15 {
                    m.add("talk_pace_same", vec![name])
                } else if d > 0.0 {
                    m.add("talk_pace_quicker", vec![TalkValue::Seconds(d), name])
                } else {
                    m.add("talk_pace_slower", vec![TalkValue::Seconds(-d), name])
                };
            }
            if f.best_lap > 0.0 && f.recent_average - f.best_lap >= 0.1 {
                m.add("talk_pace_self", vec![TalkValue::LapTimeValue(f.recent_average), TalkValue::Seconds(f.recent_average - f.best_lap)])
            } else {
                m.add("talk_pace_self_best", vec![TalkValue::LapTimeValue(f.recent_average)])
            }
        }
        TalkBackAsk::Leader => {
            if !f.race {
                return m.add("talk_gap_not_race", none());
            }
            if f.position == 1 {
                return m.add("talk_leader_you", none());
            }
            if !f.leader.is_empty() && f.position > 0 {
                m.add("talk_leader", vec![TalkValue::DriverName(f.leader.clone()), TalkValue::RacePosition(f.position)])
            } else {
                m.add("talk_no_data", none())
            }
        }
        TalkBackAsk::SetupAdvice => {
            if let Some(change) = &f.setup_change {
                return m.add("talk_setup_change", vec![TalkValue::Change(change.clone())]);
            }
            m.add(if f.setup_advice_ready { "talk_setup_fine" } else { "talk_setup_wait" }, none())
        }
        TalkBackAsk::PushOrSave => push_or_save(f, m),
        TalkBackAsk::FastestLap => {
            if f.fastest_time <= 0.0 {
                return m.add(if f.lap_in_progress <= 2 { "talk_fastest_none" } else { "talk_no_data" }, none());
            }
            if f.fastest_is_you {
                return m.add("talk_fastest_you", vec![TalkValue::LapTimeValue(f.fastest_time)]);
            }
            m.push("talk_fastest", vec![TalkValue::DriverName(f.fastest_name.clone()), TalkValue::LapTimeValue(f.fastest_time)]);
            if f.best_lap > f.fastest_time {
                m.push("talk_fastest_yours", vec![TalkValue::LapTimeValue(f.best_lap), TalkValue::Seconds(f.best_lap - f.fastest_time)]);
            }
            m
        }
        TalkBackAsk::TyreChoice => {
            if f.rain.is_nan() {
                return m.add("talk_no_data", none());
            }
            let rain = f.rain_limits;
            if tyre_compounds::is_wet(f.compound) {
                return m.add(if f.rain < rain.dry { "talk_choice_slicks_soon" } else { "talk_choice_stay_wets" }, none());
            }
            if f.rain >= rain.heavy {
                return m.add("talk_choice_wets_now", none());
            }
            if f.rain >= rain.front || f.rain >= rain.damp && f.rain_trend > 0 {
                return m.add("talk_choice_wets_soon", none());
            }
            if f.rain >= rain.dry {
                return m.add("talk_choice_damp", none());
            }
            if f.forecast_rain_lap > f.lap_in_progress {
                m.add("talk_choice_dry_forecast", vec![TalkValue::LapNumber(f.forecast_rain_lap)])
            } else {
                m.add("talk_choice_dry", none())
            }
        }
        _ => m.add("talk_no_data", none()),
    }
}

/// "Should I push?": no when the fuel does not reach the flag (and none goes in at the next stop), the tyres are too
/// hot or the car is badly damaged; heat in cold tyres first; then attack a slower car close ahead, defend against one
/// close behind; the last laps all out. On the in-lap: push to the box. Without a measured usage and tyre
/// temperatures he does not say they are fine.
fn push_or_save(f: &TalkBackFacts, m: TalkMessage) -> TalkMessage {
    let none = Vec::new;
    if !f.race {
        return m.add("talk_push_practice", none());
    }
    if f.next_stop.as_ref().is_some_and(|stop| stop.lap <= f.lap_in_progress) {
        return m.add("talk_push_in_lap", none());
    }
    let fuel_known = f.fuel_litres >= 0.0 && f.litres_per_lap > 0.0 && f.laps_to_go >= 0.0;
    if fuel_known && !f.next_stop.as_ref().is_some_and(|stop| stop.fuel_to_add > 0.0) && f.fuel_litres / f.litres_per_lap < f.laps_to_go {
        return m.add("talk_push_save_fuel", vec![TalkValue::Litres(f.laps_to_go * f.litres_per_lap - f.fuel_litres)]);
    }
    let tyres = max(f.tyre_front, f.tyre_rear);
    if tyres > f.tyres_hot {
        return m.add("talk_push_tyres_hot", none());
    }
    if [f.damage_aero, f.damage_engine, f.damage_suspension, f.damage_brakes].iter().any(|d| *d >= DAMAGE_CAREFUL) {
        return m.add("talk_push_damage", none());
    }
    if tyres < f.tyres_cold {
        return m.add("talk_push_tyres_cold", none());
    }
    if f.position > 1
        && f.gap_ahead < ATTACK_WITHIN
        && !f.name_ahead.is_empty()
        && f.ahead_last_lap > 0.0
        && f.last_lap > 0.0
        && f.ahead_last_lap - f.last_lap >= PACE_EDGE
    {
        return m.add("talk_push_attack", vec![TalkValue::DriverName(f.name_ahead.clone())]);
    }
    if f.gap_behind < DEFEND_WITHIN && !f.name_behind.is_empty() {
        return m.add("talk_push_defend", vec![TalkValue::DriverName(f.name_behind.clone())]);
    }
    if f.laps_to_go >= 0.0 && f.laps_to_go <= FINAL_LAPS {
        return m.add("talk_push_final", none());
    }
    m.add(if fuel_known && !tyres.is_nan() { "talk_push_yes" } else { "talk_push_yes_unknown" }, none())
}
