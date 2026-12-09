using System.Text.RegularExpressions;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The coaches as people you can talk to (the owner, 23 October 2026: "make the coaches chatbots that can react on any race
/// related input"): questions about the car, the weather, the laps, the race and the driving, and the things a driver says
/// on the radio (thanks, a radio check, "I'm tired", "my bad"). Each gets an answer from the live data, in the language of
/// the app. What none of these knows stays a note, as before.
///
/// Checked after the setup and race facts and before Jack's corner requests and the note veto: "how was that lap?" says
/// "was", and "where do I brake for turn 5?" has a practice verb and a corner. Carlo's existing questions (fuel, laps, the
/// next stop, gaps, position) win: "when do we box for tyres?" asks for the stop, not the tyres.
/// </summary>
public static partial class TalkBack
{
    /// <summary>A remark to a coach ("I keep spinning in turn 3, this is so frustrating") may be this long.</summary>
    public const int MaxChatWords = 14;

    /// <summary>In order: the first that matches. The more particular first ("where do I brake" before the brakes, "how was
    /// that lap" before the last lap, the pace before "how is my...").</summary>
    private static readonly Dictionary<string, (TalkBackAsk Ask, Regex Re)[]> ChatVocabulary = new()
    {
        ["en"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(stops? (saying|telling me|pulling me) (that|this|it)( again)?|(i|yeah i|ok i) know( that)?|you (said|told me) that( already| before)?|you already (said|told me) that|(i )?heard you( the first time)?|no more of that|drop it)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(where|how|what|which)\b.*\btrack limits?\b|^track limits( here)?$|\bwhere (does|do|did|will|would) (the game|it|they) (take|invalidate|delete|scrap|cut)s?( away)? (the|my|a|your) (laps?|time)\b|\bwhere (do|did|will) i lose (the|my|a) lap\b|\bwhere (do|does) (the|my) laps? (get|gets|go|goes) (invalid|invalidated|deleted|taken|taken away)\b|\bwhere is (the game|it) strict\b")),   // where this game takes the lap on this track (TrackVerdicts): before "where do I lose", which it also says
            (TalkBackAsk.PushOrSave, R(@"\b(should|can|could|shall|do) (i|we) (push|attack|go for it|go faster|send it)\b|\bpush (or|her) (save|conserve|manage|cruise)\b|\b(should|do) (i|we) (need to )?(save|conserve|manage) (fuel|the fuel|tyres|tires|the tyres|the tires)\b|\bam i (ok|okay|alright|good|clear) to push\b")),
            (TalkBackAsk.FastestLap, R(@"\bwho (has|is|set|did|got|is on)( the)? (fastest|quickest|best) (lap|time|life)\b|\bwhos (got |on )?(the )?(fastest|quickest) (lap|time)\b|\b(fastest|quickest|best) lap (of|in) the (race|session|field)\b|\bwhats the (fastest|quickest) lap\b|\boverall (fastest|best) lap\b|\b(fastest|quickest|best) (lap|time|type) (on|of|at|around|for) (the|this) (track|circuit|strike)\b|\b(track|lap|circuit) record\b")),
            (TalkBackAsk.CarLimits, R(@"\bwhat can (this|the|my) car do\b|\bhow much (grip|downforce) (does|has) (this|the|my) car\b|\b(does|has) (this|the|my) car (have|got) (any |much |a lot of )?downforce\b|\b(what is|whats|how is|hows) (this|the|my) car like\b|\blimits? of (this|the|my) car\b|\btell me about (this|the|my) car\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bwhen (do|should|must|can) i (shift|change up|change gears?|up ?shift)\b|\bwhere (do|should) i (shift|change gears?)\b|\b(at )?what (rpm|revs|engine speed) (do|should) i (shift|change)\b|\bshift ?points?\b|\bwhen to shift\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(wets|slicks|slix|inters|intermediates)\b|\b(wet|rain|dry) (tyres?|tires?)\b|\bwet weather (tyres?|tires?)\b|\b(go|switch|change) (to|on|onto) (wet|slick|inter)\b|\bbox for (wet|flix|flicks)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bwhere (do|should|can|must) i (start )?(brak(e|ing)|break(ing)?)\b|\bwhen (do|should) i (brake|break)\b|\bbrake (point|marker|reference)s?\b|\bbraking (point|marker|reference)s?\b|\bwhere to (brake|break)\b")),
            (TalkBackAsk.TyrePressures, R(@"\bpressures?\b")),
            (TalkBackAsk.Tyres, R(@"\b(tyres?|tires?|rubber)\b|\btear temps?\b")),
            (TalkBackAsk.Brakes, R(@"\bbrakes\b|\bbrake (temps?|temperatures?)\b")),
            (TalkBackAsk.Weather, R(@"\b(weather|rain|raining|rainy|forecast|drizzle|storm|clouds?)\b|\b(track|air) temp\w*\b|\bis it (wet|dry|drying)\b|\bgoing to (rain|be wet|dry)\b")),
            (TalkBackAsk.Damage, R(@"\b(damage|damaged)\b|\b(is|was) the car (ok|okay|alright|fine|hurt)\b|\bcar (ok|okay|alright)\b|\bdid (i|we) (break|damage|hurt) (it|anything|the car)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bhow was (that|the|my|this) (last )?(lap|wrap)\b|\bhow did (that|the) lap (go|feel|look)\b|\bwhat about that lap\b")),
            (TalkBackAsk.LastLap, R(@"\b(last|previous) lap( time)?\b|\blap ?time\b|\bwhat(s| is| was) my time\b|\bwhat time did i (do|set|get)\b")),
            (TalkBackAsk.BestLap, R(@"\b(best|fastest|quickest) (lap|time|type)\b|\bpersonal best\b|\bmy pb\b")),   // "type": what the recogniser makes of "time"
            (TalkBackAsk.Pace, R(@"\bpace\b|\b(am i|are we) (quicker|faster|slower|catching|gaining)\b|\bcatching (him|her|them)\b")),
            (TalkBackAsk.Leader, R(@"\bwhos (leading|in the lead|first|in first|winning)\b|\bwho is (leading|in the lead|first|in first|winning)\b|\bwho leads\b|\bthe leader\b")),
            (TalkBackAsk.SetupAdvice, R(@"\bset ?up\b|\b(should|can|could) (i|we) change (anything|something)\b|\bwhat (should|can|could|do) (i|we) change\b|\bany changes\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bhow (am i|are we) (doing|getting on|going)\b|\bhow is it going\b|\bhows it going\b|\bhow did i do\b|\bhow is my (driving|session|race)\b|\bam i (doing )?(ok|okay|alright|good|better)\b")),
            (TalkBackAsk.WhereLosing, R(@"\bwhere (am i|are we|do i) (losing|lose|lost)\b|\bwhere (can|could|do) i (find|gain|pick up|make up) (time|speed|tenths)\b|\b(weakest|worst|slowest) (corner|turn|part|bit)\b|\bwhere is the time\b|\bwhere am i slow\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bwhat (should|shall|can|do) (i|we) (work on|focus on|practi[cs]e|improve|do next)\b|\bwhat next\b|\bany (tips?|advice)\b|\bgive me (a tip|some advice|something to work on)\b|\bwhat do i (need|have) to (do|improve)\b")),
            (TalkBackAsk.Thanks, R(@"^(thanks|thank you|thank you very much|thanks a lot|cheers|ta|nice one|good call|great call|appreciate it|much appreciated|good job|well done|nice work)$")),
            (TalkBackAsk.RadioCheck, R(@"^(radio (check|kick|chick)|can you hear me|do you hear me|are you there|you there|anyone there|hello|testing|test|testing testing|check check|comms check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustrat\w*|\b(annoying|i hate this)\b|\bthis is (so |really )?(hard|impossible|terrible|horrible|rubbish|awful)\b|\bi keep (crashing|spinning|going off|messing (it )?up|making mistakes)\b|\b(im|i am) (so |too |just )(slow|bad|rubbish|useless|terrible)\b|\bi suck\b")),
            (TalkBackAsk.Tired, R(@"\b(im|i am|getting|feeling) (really |very |so |a bit )?(tired|exhausted|knackered|sleepy)\b|\bneed a (break|rest)\b")),
            (TalkBackAsk.Happy, R(@"^(yes+|yeah+|woo+hoo+|get in|lets go+|awesome|amazing|brilliant|fantastic|wow)$|\b(that was|what a) (great|good|awesome|amazing|brilliant|fantastic|fun|beautiful) (lap|corner|race|pass|overtake|move)\b|\b(nailed it|love it|loved that|great lap|what a lap|what a pass)\b")),
            (TalkBackAsk.Sorry, R(@"^(my bad|my mistake|my fault|that was my fault|oops|whoops|apologies)$")),
            (TalkBackAsk.RaceStatus, R(@"\bhow is the race( going)?\b|\bhows the race\b|\bwhats (happening|going on)\b|\bwhats the order\b|\bwhat do you see\b")),
        },
        ["nl"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(h(ou|au) op met dat( te zeggen)?|stop met dat( te zeggen)?|dat weet ik( al)?|ik weet het( al)?|dat zei je al|dat heb je al gezegd|ik hoorde je( al)?|zeg dat niet meer)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(waar|hoe|wat|welke)\b.*\b(baan ?limiet(en)?|track ?limits?)\b|^(baanlimieten|track limits)$|\bwaar keurt (het spel|hij|ie|de game) (de|mijn|je) rondes? af\b|\bwaar (raak|verlies|ben) ik (de|mijn) ronde\b|\bwaar (pakt|neemt) (het spel|hij|de game) (de|mijn|je) ronde( af)?\b|\bwaar is (het spel|de game) streng\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(moet|mag|kan|zal) ik( nu)? (pushen|aanvallen|vol gas|gas geven|alles geven|knallen)\b|\bpushen of sparen\b|\bmoet ik (brandstof|benzine|banden|de banden) sparen\b|\bmoet ik sparen\b")),
            (TalkBackAsk.FastestLap, R(@"\b(wie|we) (heeft|reed|rijdt|zet) de snelste (ronde|tijd)\b|\bsnelste ronde van de (race|sessie|wedstrijd)\b|\bwat is de snelste ronde\b")),
            (TalkBackAsk.CarLimits, R(@"\bwat kan (deze|de|mijn) auto\b|\bhoeveel (grip|downforce) heeft (deze|de|mijn) auto\b|\bheeft (deze|de|mijn) auto (veel )?downforce\b|\bhoe is (deze|de|mijn) auto\b|\bgrens(en)? van (deze|de|mijn) auto\b|\bvertel (me )?(iets |eens )?over (deze|de|mijn) auto\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bwanneer (moet|kan|ga|zal) ik (op)?schakelen\b|\bwanneer schakel ik( op)?\b|\bwaar (moet|kan) ik (op)?schakelen\b|\bschakelpunt(en)?\b|\b(bij|op) (welk|hoeveel|wat voor) toeren(tal)? (moet ik |schakel ik|schakelen)\w*")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(regen ?banden|slicks|intermediates|inters|natte banden|droge banden|wets)\b")),   // Whisper splits the compound
            (TalkBackAsk.BrakePoint, R(@"\bwaar (moet|kan|zal) ik( \w+){0,4} remmen\b|\bwanneer (moet|kan) ik( \w+){0,4} remmen\b|\brempunt\w*|\bremmarker\w*|\bwaar remmen\b")),
            (TalkBackAsk.TyrePressures, R(@"\bbandenspanning\w*|\bspanning(en)?\b|\bbanden ?druk\b")),
            (TalkBackAsk.Tyres, R(@"\bbanden\b|\bband\b|\bbandentemp\w*")),
            (TalkBackAsk.Brakes, R(@"\bremtemp\w*|\b(de|mijn) remmen\b")),
            (TalkBackAsk.Weather, R(@"\b(weer|regen|regent|regenen|regenachtig|nat|droog|opdrogen|voorspelling|buien?|bewolk\w*)\b|\b(baan|lucht)temp\w*|\btemperatuur\b")),
            (TalkBackAsk.Damage, R(@"\b(schade|beschadigd)\b|\bis de auto (ok|oke|goed|heel)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bhoe was (die|de|mijn|deze) (laatste )?(ronde|ron)\b|\bhoe ging (die|de) ronde\b")),
            (TalkBackAsk.LastLap, R(@"\b(laatste|vorige) ronde(tijd)?\b|\brondetijd\b|\bwat (is|was) mijn tijd\b")),
            (TalkBackAsk.BestLap, R(@"\b(beste|snelste) (ronde|tijd|rondetijd)\b|\bpersoonlijk record\b|\bmijn pr\b")),
            (TalkBackAsk.Pace, R(@"\b(tempo|pace)\b|\bben ik (sneller|langzamer|trager)\b|\bloop ik (in|uit)\b")),
            (TalkBackAsk.Leader, R(@"\bwie (leidt|ligt (er )?(aan de leiding|voorop|eerste)|is (er )?(eerste|de leider)|wint)\b|\bde leider\b|\bkoploper\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(setup|afstelling)\b|\bwat (moet|kan|zou) ik (veranderen|aanpassen)\b|\bnog (wijzigingen|aanpassingen)\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bhoe (doe|rij) ik( het)?\b|\bhoe gaat (het|ie)\b|\bgaat het (goed|een beetje)\b|\bhoe deed ik het\b|\bdoe ik het (goed|beter)\b")),
            (TalkBackAsk.WhereLosing, R(@"\bwaar (verlies|verloor) ik\b|\bwaar (kan ik|zit) (nog )?(tijd|winst)\b|\b(zwakste|slechtste|langzaamste) (bocht|stuk|deel)\b|\bwaar zit de tijd\b|\bwaar ben ik (traag|langzaam)\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bwaar (moet|kan) ik aan werken\b|\bwat (moet|kan|zal) ik (oefenen|verbeteren)\b|\bwat nu\b|\b(heb je|geef me|nog) (een )?(tips?|advies)\b|\bwat moet ik (beter )?doen\b")),
            (TalkBackAsk.Thanks, R(@"^(bedankt|dank je|dankjewel|dank je wel|dank u|thanks|top|mooi zo|goed gezien|goeie|goed gedaan)$")),
            (TalkBackAsk.RadioCheck, R(@"^(radio check|radiocheck|hoor je me|kun je me horen|ben je daar|ben je er|hallo|test|testen|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustre\w*|\birritant\b|\bik baal\b|\bdit is (zo |echt )?(moeilijk|lastig|onmogelijk|vreselijk|waardeloos)\b|\bik (blijf|ga steeds) (spinnen|crashen|eraf|van de baan)\b|\bik ben (zo |te |echt )(traag|langzaam|slecht|waardeloos)\b")),
            (TalkBackAsk.Tired, R(@"\bik (ben|word) (zo |echt |een beetje )?(moe|kapot|uitgeput)\b|\b(pauze|rust) nodig\b")),
            (TalkBackAsk.Happy, R(@"^(jaa+|yes+|wauw|wow|super|geweldig|fantastisch)$|\b(mooie|goede|geweldige|wat een) (ronde|bocht|race|inhaalactie|actie)\b|\b(gelukt|heerlijk)\b")),
            (TalkBackAsk.Sorry, R(@"^(mijn fout|foutje|oeps|excuus|mijn schuld)$")),
            (TalkBackAsk.RaceStatus, R(@"\bhoe (gaat|staat) de race\b|\bwat gebeurt er\b|\bhoe is de stand\b|\bwat is de volgorde\b")),
        },
        ["de"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(hor auf (das|damit)( zu sagen)?|das wei(ß|ss) ich( schon)?|ich wei(ß|ss)( schon)?|das hast du schon gesagt|sag das nicht mehr)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(wo|wie|was|welche)\b.*\b(streckenlimits?|track ?limits?|streckenbegrenzung(en)?)\b|^(streckenlimits|track limits)$|\bwo (streicht|nimmt|loscht|annulliert) (das spiel|es) (mir )?(die|meine) runden?\b|\bwo (verliere|verlier) ich (die|meine) runde\b|\bwo wird (die|meine) runde (ungultig|gestrichen|geloscht)\b|\bwo ist das spiel streng\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(soll|kann|darf) ich( jetzt)? (pushen|angreifen|attackieren|vollgas geben|gas geben|alles geben)\b|\bpushen oder sparen\b|\b(muss|soll) ich (sprit|benzin|reifen|die reifen) sparen\b|\bmuss ich sparen\b")),
            (TalkBackAsk.FastestLap, R(@"\bwer hat die schnellste (runde|zeit)\b|\bwer fahrt die schnellste runde\b|\bschnellste runde (im|des) rennen\w*\b|\bwas ist die schnellste runde\b")),
            (TalkBackAsk.CarLimits, R(@"\bwas kann (dieses|das|mein) auto\b|\bwie ?viel (grip|abtrieb) hat (dieses|das|mein) auto\b|\bhat (dieses|das|mein) auto (viel )?abtrieb\b|\bwie ist (dieses|das|mein) auto\b|\b(grenzen|limit) (von diesem|von dem|vom|von meinem) auto\b|\berzahl mir (etwas )?(uber|von) (dieses|das|mein|diesem|dem|meinem) auto\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bwann (soll|muss|kann) ich (hoch)?schalten\b|\bwann schalte ich( hoch)?\b|\bwo (soll|muss) ich (hoch)?schalten\b|\bschaltpunkte?\b|\bbei welcher drehzahl (soll ich |muss ich |schalte ich|schalten)\w*")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(regenreifen|slicks|intermediates|inters|intermediate|trockenreifen)\b|\bnasse reifen\b")),
            (TalkBackAsk.BrakePoint, R(@"\bwo (soll|muss|kann) ich( \w+){0,4} bremsen\b|\bwann (soll|muss) ich( \w+){0,4} bremsen\b|\bbremspunkt\w*|\bbremsmarke\w*|\bwo bremsen\b")),
            (TalkBackAsk.TyrePressures, R(@"\breifendruck\w*|\bluftdruck\b|\bdruck\b")),
            (TalkBackAsk.Tyres, R(@"\breifen\w*|\bpneus\b")),
            (TalkBackAsk.Brakes, R(@"\bbremstemp\w*|\b(die|meine) bremsen\b")),
            (TalkBackAsk.Weather, R(@"\b(wetter|regen|regnet|regnen|nass|trocken|trocknet|vorhersage|schauer|wolken|bewolk\w*)\b|\b(strecken|luft)temp\w*|\btemperatur\b")),
            (TalkBackAsk.Damage, R(@"\b(schaden|beschadigt)\b|\bist das auto (ok|okay|in ordnung|heil)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bwie war (die|meine|diese) (letzte )?runde\b|\bwie lief (die|meine) runde\b")),
            (TalkBackAsk.LastLap, R(@"\b(letzte|vorige) runde(nzeit)?\b|\brundenzeit\b|\b(was|wie) (ist|war) meine zeit\b")),
            (TalkBackAsk.BestLap, R(@"\b(beste|schnellste) (runde|zeit|rundenzeit)\b|\bbestzeit\b")),
            (TalkBackAsk.Pace, R(@"\b(pace|tempo)\b|\bbin ich (schneller|langsamer)\b|\bhole ich auf\b")),
            (TalkBackAsk.Leader, R(@"\bwer (fuhrt|liegt vorne|ist (erster|vorne|in fuhrung)|gewinnt)\b|\bder fuhrende\b|\bspitzenreiter\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(setup|abstimmung)\b|\bwas (soll|kann|sollte) ich (andern|verstellen|anpassen)\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bwie (mache|schlage) ich mich\b|\bwie lauft (es|s)\b|\bwie war ich\b|\bmache ich (es|das) (gut|besser)\b|\bwie fahre ich\b")),
            (TalkBackAsk.WhereLosing, R(@"\bwo verliere ich\b|\bwo (kann|hole) ich (noch )?(zeit|was)\b|\b(schwachste|schlechteste|langsamste) (kurve|stelle|teil)\b|\bwo ist die zeit\b|\bwo bin ich langsam\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bworan (soll|muss|kann) ich arbeiten\b|\bwas (soll|kann|muss) ich (uben|verbessern)\b|\bwas jetzt\b|\b(hast du|gib mir|noch) (einen |ein paar )?(tipps?|rat|ratschlag)\b")),
            (TalkBackAsk.Thanks, R(@"^(danke|danke schon|dankeschon|vielen dank|danke dir|merci|gut gemacht|stark|klasse)$")),
            (TalkBackAsk.RadioCheck, R(@"^(funkcheck|funk check|radio check|horst du mich|hort ihr mich|bist du da|seid ihr da|test|testen|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrust\w*|\bnervig\b|\b(das ist|es ist) (so |echt |total )?(schwer|unmoglich|schrecklich|mist|furchtbar)\b|\bich (drehe mich|crashe|fliege ab) (standig|immer wieder|dauernd)\b|\bich bin (so |zu |echt )(langsam|schlecht|mies)\b")),
            (TalkBackAsk.Tired, R(@"\bich bin (so |echt |total |etwas )?(mude|erschopft)\b|\bbrauche (eine )?pause\b")),
            (TalkBackAsk.Happy, R(@"^(jawohl|yes+|wow|super|genial|geil|wahnsinn)$|\b(tolle|gute|geile|was fur eine) (runde|kurve|rennen|aktion)\b|\b(geschafft|herrlich)\b")),
            (TalkBackAsk.Sorry, R(@"^(mein fehler|meine schuld|ups|hoppla|tut mir leid)$")),
            (TalkBackAsk.RaceStatus, R(@"\bwie (lauft|steht) das rennen\b|\bwas (passiert|ist los)\b|\bwie ist der stand\b|\bwie ist die reihenfolge\b")),
        },
        ["fr"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(arrete de (dire|repeter) (ca|cela)|je (le )?sais( deja)?|tu (las|me las) deja dit|ne dis plus (ca|cela))$")),
            (TalkBackAsk.TrackLimits, R(@"\b(ou|comment|quelles?)\b.*\blimites? de (la )?piste\b|^limites de piste$|\bou (est ce que )?(le jeu|il) (annule|supprime|retire|enleve|invalide) (le|mon|les|mes) tours?\b|\bou (est ce que )?je perds (le|mon) tour\b|\bou (le|mon) tour est (annule|invalide|supprime)\b|\bou (est ce que )?le jeu est (strict|severe)\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(je peux|est ce que je peux|puis je|dois je|je dois|faut il) (attaquer|pousser|accelerer|y aller)\b|\battaquer ou (economiser|gerer)\b|\b(je dois|dois je|faut il|est ce que je dois) (economiser|gerer) (lessence|le carburant|les pneus|le carbu)\b|\b(je dois|dois je|faut il) economiser\b")),
            (TalkBackAsk.FastestLap, R(@"\bqui a (fait )?le (meilleur|plus rapide) tour\b|\bqui a le tour le plus rapide\b|\bmeilleur tour (de|en) (la )?course\b|\bquel est le meilleur tour\b")),
            (TalkBackAsk.CarLimits, R(@"\bque peut faire (cette|la|ma) voiture\b|\bquest ce que (cette|la|ma) voiture peut faire\b|\b(cette|la|ma) voiture a (t elle )?(beaucoup )?dappui\b|\bcombien d(e |)(grip|adherence|appui) a (cette|la|ma) voiture\b|\bcomment est (cette|la|ma) voiture\b|\blimites? de (cette|la|ma) voiture\b|\bparle moi de (cette|la|ma) voiture\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bquand (est ce que )?(je passe|je dois passer|dois je passer|je monte|je dois monter|dois je monter|passer) (la vitesse|le rapport|les vitesses|les rapports|un rapport|une vitesse)\b|\bquand (est ce que )?je (change|dois changer) de (vitesse|rapport)\b|\ba quel regime (je passe|je change|je monte|passer|changer|dois je passer|dois je changer)\w*|\bpoints? de (passage|changement)( de (vitesses?|rapports?))?\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(slicks|intermediaires|inters)\b|\bpneus (de )?pluie\b|\bpneus (mouilles|secs)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bou (est ce que je dois|dois je|je dois|faut il|je) freiner\b|\bquand (dois je|je dois|faut il) freiner\b|\bpoints? de freinage\b|\breperes? de freinage\b|\bou freiner\b")),
            (TalkBackAsk.TyrePressures, R(@"\bpressions?\b")),
            (TalkBackAsk.Tyres, R(@"\b(pneus?|gommes?)\b")),
            (TalkBackAsk.Brakes, R(@"\bfreins\b")),
            (TalkBackAsk.Weather, R(@"\b(meteo|pluie|pleut|pleuvoir|mouille|seche|previsions?|averses?|nuages?)\b|\btemperature\b")),
            (TalkBackAsk.Damage, R(@"\b(degats?|dommages?|endommage\w*)\b|\bla voiture (va bien|est ok|est intacte)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bcomment (etait|cetait|sest passe) (ce|le|mon) (dernier )?tour\b|\bil etait comment ce tour\b")),
            (TalkBackAsk.LastLap, R(@"\b(dernier|precedent) tour\b|\btemps (au|du) tour\b|\bquel (est|etait) mon temps\b|\bcest quoi mon temps\b")),
            (TalkBackAsk.BestLap, R(@"\bmeilleur (tour|temps)\b|\btour le plus rapide\b|\brecord personnel\b")),
            (TalkBackAsk.Pace, R(@"\b(rythme|cadence)\b|\b(je suis|suis je) plus (rapide|lent)\b|\best ce que je (reviens|rattrape)\b")),
            (TalkBackAsk.Leader, R(@"\bqui (mene|est en tete|est premier|gagne)\b|\ble leader\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(reglages?|setup)\b|\bque (dois je|faut il|je dois) changer\b|\bquest ce que je change\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bcomment (je men sors|ca se passe|je roule|je me debrouille)\b|\bje suis bien\b|\bca va bien\b")),
            (TalkBackAsk.WhereLosing, R(@"\bou (est ce que je perds|je perds|perds je)\b|\bou (je peux|puis je) (gagner|trouver) du temps\b|\b(virage|partie) (le|la) plus (lent|lente|faible)\b|\bou est le temps\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bsur quoi (dois je|je dois|travailler)\b|\bque (dois je|je dois|faut il) (travailler|ameliorer)\b|\b(as tu|tu as|donne moi|un|des) (conseils?|astuces?)\b|\bet maintenant\b")),
            (TalkBackAsk.Thanks, R(@"^(merci|merci beaucoup|merci bien|bien vu|bien joue|top|parfait|nickel)$")),
            (TalkBackAsk.RadioCheck, R(@"^(test radio|essai radio|tu mentends|vous mentendez|tu es la|vous etes la|test|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustr\w*|\b(enervant|agacant|ca menerve)\b|\bcest (trop |tellement )?(dur|difficile|impossible|nul|horrible)\b|\bje (narrete pas de|continue de) (partir|tourner|sortir|crasher)\b|\bje suis (trop |tellement |vraiment )(lent|nul|mauvais)\b")),
            (TalkBackAsk.Tired, R(@"\bje suis (tres |un peu )?(fatigue|creve|epuise|naze)\b|\bbesoin dune pause\b")),
            (TalkBackAsk.Happy, R(@"^(youpi|wow|genial|super|magnifique|excellent|trop bien)$|\b(quel|beau|super|bon) (tour|virage|depassement)\b|\b(jai reussi|cest parfait)\b")),
            (TalkBackAsk.Sorry, R(@"^(ma faute|cest ma faute|oups|mea culpa)$")),
            (TalkBackAsk.RaceStatus, R(@"\bcomment (se passe|va) la course\b|\bquest ce qui se passe\b|\bquel est (le classement|lordre)\b")),
        },
        ["es"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(deja de decir(me)? eso|ya lo se|lo se|ya me lo dijiste|eso ya lo dijiste|no lo digas mas)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(donde|como|cuales?)\b.*\blimites? de (la )?pista\b|^limites de pista$|\bdonde (el juego |me )?(anula|invalida|quita|borra)n?( el juego)? (la|mi|las|mis) vueltas?\b|\bdonde pierdo (la|mi) vuelta\b|\bdonde se (anula|invalida) (la|mi) vuelta\b|\bdonde es estricto el juego\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(puedo|debo|tengo que) (apretar|atacar|empujar|ir a fondo|darle)\b|\bapretar o (ahorrar|cuidar)\b|\b(debo|tengo que) (ahorrar|cuidar) (combustible|gasolina|los neumaticos|neumaticos|las gomas)\b|\b(debo|tengo que) ahorrar\b")),
            (TalkBackAsk.FastestLap, R(@"\bquien (tiene|hizo|lleva|marco) la vuelta (mas )?rapida\b|\bvuelta (mas )?rapida de la carrera\b|\bcual es la vuelta (mas )?rapida\b")),
            (TalkBackAsk.CarLimits, R(@"\bque puede hacer ((este|el|mi) )?coche\b|\bcuanto (agarre|grip) tiene ((este|el|mi) )?coche\b|\b((este|el|mi) )?coche tiene (mucha )?carga( aerodinamica)?\b|\bcomo es ((este|el|mi) )?coche\b|\blimites? de(l| este| mi)? coche\b|\bhablame de(l| este| mi)? coche\b")),   // what this car can do (CarLimits); "este" is a filler word in Spanish and is gone by now
            (TalkBackAsk.ShiftPoints, R(@"\bcuando (cambio|debo cambiar|tengo que cambiar|subo|debo subir|tengo que subir)( de)? marchas?\b|\ba (que|cuantas) (revoluciones|vueltas|rpm) (cambio|debo cambiar|subo|tengo que cambiar)\b|\bpuntos? de cambio\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(neumaticos|gomas|ruedas) de (lluvia|agua|seco)\b|\b(slicks|intermedios|lisos)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bdonde (tengo que|debo|hay que) frenar\b|\bdonde( \w+){0,4} (tengo que|debo|hay que) frenar\b|\bcuando (tengo que|debo) frenar\b|\bpunto de frenada\b|\breferencia de frenada\b|\bdonde freno\b")),
            (TalkBackAsk.TyrePressures, R(@"\bpresion(es)?\b")),
            (TalkBackAsk.Tyres, R(@"\b(neumaticos?|ruedas|gomas|llantas|cubiertas)\b")),
            (TalkBackAsk.Brakes, R(@"\bfrenos\b")),
            (TalkBackAsk.Weather, R(@"\b(clima|lluvia|llueve|llover|mojad[oa]|pronostico|chubascos?|nubes?)\b|\bque tiempo hace\b|\btemperatura\b")),
            (TalkBackAsk.Damage, R(@"\b(danos|dano|danad[oa])\b|\bel coche (esta bien|esta ok)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bque tal (esa|la|mi) (ultima )?vuelta\b|\bcomo (fue|ha ido|estuvo) (esa|la|mi) vuelta\b")),
            (TalkBackAsk.LastLap, R(@"\b(ultima|anterior) vuelta\b|\btiempo de (la )?vuelta\b|\bcual (es|fue) mi tiempo\b|\bque tiempo (he hecho|hice|llevo)\b")),
            (TalkBackAsk.BestLap, R(@"\bmejor (vuelta|tiempo)\b|\bvuelta mas rapida\b|\brecord personal\b")),
            (TalkBackAsk.Pace, R(@"\britmo\b|\b(soy|voy) mas (rapido|lento)\b|\b(le|lo|la) (alcanzo|pillo)\b")),
            (TalkBackAsk.Leader, R(@"\bquien (lidera|va primero|va lider|esta primero|gana|va ganando)\b|\bel lider\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(reglajes?|setup|puesta a punto)\b|\bque (debo|puedo|hay que) cambiar\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bcomo (lo estoy haciendo|voy|me va)\b|\bque tal (voy|lo hago)\b|\blo hago bien\b")),
            (TalkBackAsk.WhereLosing, R(@"\bdonde (pierdo|estoy perdiendo|perdi)\b|\bdonde (puedo|podria) (ganar|encontrar) tiempo\b|\b(curva|parte) mas (lenta|debil)\b|\bdonde esta el tiempo\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\ben que (debo|tengo que|puedo) (trabajar|mejorar|centrarme)\b|\bque (debo|tengo que|puedo) (practicar|mejorar)\b|\b(tienes|dame|algun|un) (consejos?|trucos?)\b|\by ahora que\b")),
            (TalkBackAsk.Thanks, R(@"^(gracias|muchas gracias|mil gracias|bien visto|buen trabajo|perfecto)$")),
            (TalkBackAsk.RadioCheck, R(@"^(prueba de radio|me oyes|me escuchas|estas ahi|prueba|probando|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustr\w*|\b(que rabia|me molesta|odio esto)\b|\bes (muy |demasiado )?(dificil|imposible|horrible)\b|\b(sigo|no paro de) (trompeando|saliendome|chocando|saliendo)\b|\bsoy (muy |tan )(lento|malo)\b")),
            (TalkBackAsk.Tired, R(@"\bestoy (muy |un poco )?(cansad[oa]|agotad[oa]|reventad[oa])\b|\bnecesito (un )?descanso\b")),
            (TalkBackAsk.Happy, R(@"^(vamos+|wow|genial|increible|espectacular|toma)$|\b(que|buena|gran) (vuelta|curva|carrera|adelantamiento|maniobra)\b|\b(lo consegui|me encanta)\b")),
            (TalkBackAsk.Sorry, R(@"^(mi culpa|culpa mia|ups|lo siento)$")),
            (TalkBackAsk.RaceStatus, R(@"\bcomo va la carrera\b|\bque (pasa|esta pasando)\b|\bcomo esta la clasificacion\b")),
        },
        ["it"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(smetti di dir(lo|e questo)|lo so( gia)?|me lo hai gia detto|(me )?lhai gia detto|non dirlo piu)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(dove|come|quali)\b.*\b(limiti (della |di )?pista|track ?limits?)\b|^(limiti della pista|limiti di pista|track limits)$|\bdove (il gioco |mi )?(annulla|toglie|cancella|invalida)( il gioco)? (il|un|i) gir[oi]\b|\bdove perdo il giro\b|\bdove (mi )?viene (annullato|tolto|cancellato) il giro\b|\bdove e severo il gioco\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(posso|devo) (spingere|attaccare|andare forte|dare tutto|tirare)\b|\bspingere o (risparmiare|gestire)\b|\bdevo (risparmiare|gestire) (benzina|carburante|le gomme|gomme)\b|\bdevo risparmiare\b")),
            (TalkBackAsk.FastestLap, R(@"\bchi ha (fatto )?il (miglior )?giro\b|\bgiro piu( veloce)? della gara\b|\bqual e il giro piu( veloce)?$")),   // "veloce" is a filler ("quickly"): gone by now
            (TalkBackAsk.CarLimits, R(@"\bcosa puo fare (questa|la|la mia) macchina\b|\bquanto (grip|carico) ha (questa|la|la mia) macchina\b|\b(questa|la|la mia) macchina ha (molto )?carico\b|\bcome( e)? (questa|la|la mia) macchina\b|\blimit[ei] d(i questa|ella|ella mia) macchina\b|\bparlami d(i questa|ella|ella mia) macchina\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bquando (cambio|devo cambiare|salgo|devo salire)( di)? marci[ae]\b|\ba (che|quanti) giri (cambio|devo cambiare|salgo)\b|\bpunt[oi] di cambiata\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\bgomme (da )?(pioggia|rain|bagnato|asciutto)\b|\b(slick|intermedie)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bdove( \w+){0,4} (devo|dovrei) frenare\b|\bquando (devo|dovrei) frenare\b|\bpunto di frenata\b|\briferimento (di|per la) frenata\b|\bdove freno\b")),
            (TalkBackAsk.TyrePressures, R(@"\bpression[ei]\b")),
            (TalkBackAsk.Tyres, R(@"\b(gomme|gomma|pneumatici|pneumatico)\b")),
            (TalkBackAsk.Brakes, R(@"\bfreni\b")),
            (TalkBackAsk.Weather, R(@"\b(meteo|pioggia|piove|piovera|bagnat[oa]|asciutt[oa]|previsioni|acquazzone|nuvole)\b|\btemperatura\b")),
            (TalkBackAsk.Damage, R(@"\b(danni|danno|danneggiat[ao])\b|\bla macchina (va bene|e ok|sta bene)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bcome (era|e andato|e stato) (quel|il|questo|lultimo) giro\b|\bcom ?era (quel|il|questo|lultimo) giro\b")),
            (TalkBackAsk.LastLap, R(@"\b(ultimo|precedente) giro\b|\btempo (sul|del) giro\b|\bqual e (il )?mio tempo\b|\bche tempo ho fatto\b")),
            (TalkBackAsk.BestLap, R(@"\bmiglior (giro|tempo)\b|\bgiro piu( veloce)?$|\bmio giro piu\b|\brecord personale\b")),
            (TalkBackAsk.Pace, R(@"\b(passo|ritmo)\b|\bsono piu (veloce|lento)\b|\blo (sto prendendo|prendo)\b")),
            (TalkBackAsk.Leader, R(@"\bchi (e in testa|e primo|guida|comanda|vince|sta vincendo)\b|\bil leader\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(setup|assetto)\b|\bcosa (devo|posso|dovrei) cambiare\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bcome (sto andando|vado|me la cavo)\b|\bsto andando bene\b|\bcome guido\b")),
            (TalkBackAsk.WhereLosing, R(@"\bdove (perdo|sto perdendo|ho perso)\b|\bdove (posso|potrei) (guadagnare|trovare) tempo\b|\b(curva|parte) piu (lenta|debole)\b|\bdove e il tempo\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bsu cosa (devo|dovrei) lavorare\b|\bcosa (devo|dovrei|posso) (migliorare|allenare)\b|\b(hai|dammi|qualche|un) (consigli[oi]?|suggeriment[oi])\b|\be adesso\b")),
            (TalkBackAsk.Thanks, R(@"^(grazie|grazie mille|grazie tante|perfetto|ottimo|ben fatto|bravo|top)$")),
            (TalkBackAsk.RadioCheck, R(@"^(prova radio|mi senti|mi sentite|ci sei|ci siete|pronto|prova|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustr\w*|\b(che rabbia|mi da fastidio|odio questo)\b|\be (troppo |cosi |davvero )?(difficile|impossibile|orribile)\b|\bcontinuo a (girarmi|uscire|sbattere|fare errori)\b|\bsono (troppo |cosi )(lento|scarso)\b")),
            (TalkBackAsk.Tired, R(@"\bsono (molto |un po )?(stanc[oa]|esaust[oa]|distrutt[oa])\b|\bho bisogno di una pausa\b")),
            (TalkBackAsk.Happy, R(@"^(evvai|vai+|wow|grande|fantastico|bellissimo|stupendo)$|\b(che|bel|gran) (giro|curva|gara|sorpasso)\b|\bce lho fatta\b")),
            (TalkBackAsk.Sorry, R(@"^(colpa mia|errore mio|ops|mi dispiace)$")),
            (TalkBackAsk.RaceStatus, R(@"\bcome (va|sta andando) la gara\b|\bcosa (succede|sta succedendo)\b|\bcom e la classifica\b")),
        },
        ["pt"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(para de (falar|dizer) isso|pare de (falar|dizer) isso|eu sei( disso)?|ja sei|voce ja (disse|falou)( isso)?|nao fala mais isso)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(onde|como|quais)\b.*\b(limites? d[ae] pista|track ?limits?)\b|^(limites da pista|limites de pista|track limits)$|\bonde (o jogo |ele )?(anula|invalida|tira|apaga|cancela)( o jogo)? (a|minha|as) voltas?\b|\bonde (eu )?perco a volta\b|\bonde a volta e (anulada|invalidada)\b|\bonde o jogo e (rigido|rigoroso|severo)\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(posso|devo) (acelerar|atacar|forcar|ir com tudo|empurrar|apertar)\b|\bacelerar ou (economizar|poupar)\b|\b(devo|preciso) (economizar|poupar) (combustivel|gasolina|os pneus|pneus)\b|\b(devo|preciso) economizar\b")),
            (TalkBackAsk.FastestLap, R(@"\bquem (tem|fez|esta com) a volta mais rapida\b|\bvolta mais rapida da corrida\b|\bqual (e|eh) a volta mais rapida\b")),
            (TalkBackAsk.CarLimits, R(@"\bo que (este|esse|o|meu) carro (consegue|pode) fazer\b|\bquanta (aderencia|downforce) (tem )?(este|esse|o|meu) carro( tem)?\b|\b(este|esse|o|meu) carro tem (muito )?downforce\b|\bcomo e (este|esse|o|meu) carro\b|\blimites? d(este|esse|o|o meu) carro\b|\bme fal[ea] d(este|esse|o|o meu) carro\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bquando (troco|devo trocar|mudo|devo mudar|subo|devo subir)( de| a)? marchas?\b|\b(a|em|com) (que|quantos?|quanta) (giros?|rotacao|rotacoes|rpm) (troco|devo trocar|mudo|devo mudar)\b|\bpontos? de troca\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\bpneus? (de )?chuva\b|\b(slicks?|intermediarios?)\b|\bpneus? (lisos?|secos?)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bonde( \w+){0,4} (devo|tenho que) frear\b|\bquando (eu )?(devo|tenho que) frear\b|\bponto de freada\b|\breferencia de freada\b|\bonde freio\b")),
            (TalkBackAsk.TyrePressures, R(@"\bpress(ao|oes)\b")),
            (TalkBackAsk.Tyres, R(@"\b(pneus?|borrachas?)\b")),
            (TalkBackAsk.Brakes, R(@"\bfreios\b")),
            (TalkBackAsk.Weather, R(@"\b(clima|chuva|chovendo|chover|molhad[oa]|previsao|pancadas?|nuvens?)\b|\btemperatura\b")),
            (TalkBackAsk.Damage, R(@"\b(dano|danos|danificad[oa])\b|\bo carro (esta|ta) (bem|ok)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bcomo foi (essa|a|minha|esta) (ultima )?volta\b")),
            (TalkBackAsk.LastLap, R(@"\bultima volta\b|\bvolta anterior\b|\btempo (de|da) volta\b|\bqual (e|foi) (o )?meu tempo\b|\bque tempo (eu )?fiz\b")),
            (TalkBackAsk.BestLap, R(@"\bmelhor (volta|tempo)\b|\bvolta mais rapida\b|\brecorde pessoal\b")),
            (TalkBackAsk.Pace, R(@"\britmo\b|\b(estou|to) mais (rapido|lento)\b|\bestou (alcancando|chegando)\b")),
            (TalkBackAsk.Leader, R(@"\bquem (lidera|esta (liderando|em primeiro|na frente)|ta (liderando|em primeiro)|vence|esta ganhando)\b|\bo lider\b")),
            (TalkBackAsk.SetupAdvice, R(@"\b(acerto|setup)\b|\bo que (devo|posso|tenho que) mudar\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bcomo (estou indo|to indo|estou me saindo)\b|\bestou indo bem\b|\bto indo bem\b")),
            (TalkBackAsk.WhereLosing, R(@"\bonde (estou perdendo|perco|perdi)\b|\bonde (posso|consigo) (ganhar|achar) tempo\b|\b(curva|parte) mais (lenta|fraca)\b|\bonde esta o tempo\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bno que (devo|tenho que|posso) (trabalhar|melhorar|focar)\b|\bo que (devo|tenho que|posso) (treinar|melhorar)\b|\b(tem|me de|me da|alguma|uma) (dicas?|conselhos?)\b|\be agora\b")),
            (TalkBackAsk.Thanks, R(@"^(obrigad[oa]|muito obrigad[oa]|valeu|vlw|show|perfeito|bem visto|mandou bem)$")),
            (TalkBackAsk.RadioCheck, R(@"^(teste de radio|teste radio|esta me ouvindo|ta me ouvindo|voce esta ai|ta ai|alo|teste|testando|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustr\w*|\b(que raiva|que saco|odeio isso)\b|\b(isso e|e) (muito |tao )?(dificil|impossivel|horrivel)\b|\b(continuo|fico) (rodando|saindo|batendo|errando)\b|\b(sou|estou) (muito |tao )(lento|ruim)\b")),
            (TalkBackAsk.Tired, R(@"\b(estou|to) (muito |meio |um pouco )?(cansad[oa]|exaust[oa])\b|\bpreciso de (uma )?pausa\b")),
            (TalkBackAsk.Happy, R(@"^(isso+|uhu+|vamos+|uau|wow|incrivel|sensacional|demais)$|\b(que|bela|otima|grande) (volta|curva|corrida|ultrapassagem)\b|\b(consegui|adorei)\b")),
            (TalkBackAsk.Sorry, R(@"^(minha culpa|culpa minha|foi mal|ops)$")),
            (TalkBackAsk.RaceStatus, R(@"\bcomo (esta|ta) a corrida\b|\bo que (esta|ta) acontecendo\b|\bcomo esta a classificacao\b")),
        },
        ["pl"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(przestan to mowic|wiem( o tym)?|juz wiem|juz to mowi[łl]es|juz to mowi[łl]as|nie mow juz tego)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(gdzie|jak|jakie)\b.*\b(limit\w* toru|track ?limits?)\b|^(limity toru|track limits)$|\bgdzie (gra |mi )?(anuluje|kasuje|zabiera|uniewaznia|odbiera)( gra)?( mi)? okrazeni[ea]\b|\bgdzie trace okrazenie\b|\bgdzie gra jest (surowa|ostra)\b")),
            (TalkBackAsk.PushOrSave, R(@"\b(czy )?(moge|mam|powinienem|powinnam|musze) (cisnac|atakowac|dociskac|przyspieszyc|jechac na maksa|jechac szybciej)\b|\bcisnac czy oszczedzac\b|\b(czy )?(mam|musze|powinienem|powinnam) oszczedzac( (paliwo|opony))?\b")),
            (TalkBackAsk.FastestLap, R(@"\bkto ma najszybsze okrazenie\b|\bkto (zrobi[łl]|pojecha[łl]) najszybsze okrazenie\b|\bnajszybsze okrazenie wyscigu\b|\bjakie jest najszybsze okrazenie\b")),
            (TalkBackAsk.CarLimits, R(@"\bco potrafi (to|ten|moje|moj) (auto|samochod)\b|\bile (przyczepnosci|docisku) ma (to|ten|moje|moj) (auto|samochod)\b|\bczy (to|ten|moje|moj) (auto|samochod) ma (duzy |duzo )?docisk\w*\b|\bjakie jest (to|moje) auto\b|\blimit\w* (tego|mojego) (auta|samochodu)\b|\bopowiedz( mi)? o (tym|moim) (aucie|samochodzie)\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bkiedy (mam |powinienem |powinnam |trzeba )?(zmieni\w+|wrzuc\w+) bieg\w*\b|\bprzy (jakich|ilu) obrotach (mam |powinienem |powinnam )?(zmieni\w+|wrzuc\w+)\b|\bpunkt\w* zmiany bieg\w*\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\bopony (deszczowe|na deszcz|przejsciowe|suche)\b|\b(deszczowki|slicki|slicks)\b")),
            (TalkBackAsk.BrakePoint, R(@"\bgdzie (mam|powinienem|musze)( \w+){0,4} hamowac\b|\bgdzie( \w+){0,4} (mam|powinienem|musze) hamowac\b|\bkiedy (mam|powinienem) hamowac\b|\bpunkt hamowania\b|\bgdzie hamowac\b|\bgdzie hamuje\b")),
            (TalkBackAsk.TyrePressures, R(@"\bcisnieni\w*")),
            (TalkBackAsk.Tyres, R(@"\bopon\w*")),
            (TalkBackAsk.Brakes, R(@"\bhamulc\w*")),
            (TalkBackAsk.Weather, R(@"\b(pogod\w*|deszcz\w*|pada|padac|prognoz\w*|chmur\w*)\b|\btemperatur\w*")),
            (TalkBackAsk.Damage, R(@"\b(uszkodz\w*|szkod\w*)\b|\bczy (auto|samochod) jest (ok|ca[łl]\w*|sprawn\w*)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bjak (by[łl]o|posz[łl]o)( to| ostatnie)? okrazenie\b|\bjakie by[łl]o (to )?okrazenie\b")),
            (TalkBackAsk.LastLap, R(@"\bostatni\w* okrazeni\w*|\bpoprzedni\w* okrazeni\w*|\bczas okrazenia\b|\bjaki (jest |byl |mam )?(moj )?czas\b")),
            (TalkBackAsk.BestLap, R(@"\bnajlepsz\w* (okrazeni\w*|czas)\b|\bnajszybsz\w* okrazeni\w*|\brekord\w*")),
            (TalkBackAsk.Pace, R(@"\btempo\b|\b(jestem|jade) (szybsz\w*|wolniej\w*)\b|\bczy (go|ich|ja) doganiam\b")),
            (TalkBackAsk.Leader, R(@"\bkto (prowadzi|jest (pierwszy|liderem|na prowadzeniu)|wygrywa)\b|\blider\w*")),
            (TalkBackAsk.SetupAdvice, R(@"\b(setup\w*|ustawieni\w*)\b|\bco (mam|powinienem|moge) zmienic\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bjak (mi idzie|sobie radze|jade)\b|\bczy dobrze (mi idzie|jade)\b")),
            (TalkBackAsk.WhereLosing, R(@"\bgdzie (trace|stracilem|tracilem)\b|\bgdzie (moge|mozna) (zyskac|znalezc) czas\b|\bnajslabsz\w* (zakret|czesc)\b|\bgdzie jest czas\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bnad czym (mam|powinienem) (pracowac|popracowac)\b|\bco (mam|powinienem|moge) (poprawic|cwiczyc)\b|\b(masz|daj mi|jakas|jakies) (rad\w*|wskazowk\w*|porad\w*)\b")),
            (TalkBackAsk.Thanks, R(@"^(dzieki|dziekuje|dzieki wielkie|wielkie dzieki|swietnie|dobra robota|spoko)$")),
            (TalkBackAsk.RadioCheck, R(@"^(test radia|test radiowy|s[łl]yszysz mnie|jestes tam|test|testuje|check)$")),
            (TalkBackAsk.Frustrated, R(@"\bfrustr\w*|\b(denerwuj\w*|wkurza\w*|nienawidze tego)\b|\bto jest (za |bardzo |strasznie )?(trudne|niemozliwe|okropne)\b|\bciagle (sie obracam|wypadam|sie rozbijam|sie myle)\b|\bjestem (za |bardzo |taki )(wolny|s[łl]aby|beznadziejny)\b")),
            (TalkBackAsk.Tired, R(@"\bjestem (bardzo |troche |strasznie )?(zmeczon\w*|wykonczon\w*|padniet\w*)\b|\bpotrzebuje przerwy\b")),
            (TalkBackAsk.Happy, R(@"^(super|wow|swietnie|ekstra|niesamowite|rewelacja)$|\b(ale|swietne|piekne|dobre) (okrazenie|wyprzedzanie|zakret)\b|\b(uda[łl]o sie|uwielbiam)\b")),
            (TalkBackAsk.Sorry, R(@"^(moja wina|moj b[łl]ad|ups)$")),
            (TalkBackAsk.RaceStatus, R(@"\bjak (idzie|wyglada) wyscig\b|\bco sie dzieje\b|\bjaka jest kolejnosc\b")),
        },
        ["ru"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^((хватит|перестань) это говорить|я знаю|знаю|я уже знаю|ты уже (говорил|сказал)( это)?|ты уже это (говорил|сказал)|не говори больше этого)$")),
            (TalkBackAsk.TrackLimits, R(@"\b(где|как|какие)\b.*\b(границ\w* трассы|лимит\w* трассы|трек ?лимит\w*)\b|^(границы трассы|лимиты трассы|трек лимиты)$|\bгде (игра |мне )?(аннулиру\w*|отменя\w*|снима\w*|забира\w*|не засчитыва\w*)( игра)? круг\w*|\bгде (я )?теряю круг\b|\bгде игра строг\w*")),
            (TalkBackAsk.PushOrSave, R(@"\b(можно|могу|мне|стоит|надо) (атаковать|прибавить|давить|поднажать|ехать быстрее)\b|\bатаковать или (экономить|беречь)\b|\b(нужно|надо|мне) (экономить|беречь)( (топливо|шины|резину))?\b")),
            (TalkBackAsk.FastestLap, R(@"\bу кого (лучший|быстрейший|самый быстрый) круг\b|\bкто (проехал|показал|поставил) (лучший|быстрейший|самый быстрый) круг\b|\b(лучший|быстрейший) круг (гонки|заезда)\b")),
            (TalkBackAsk.CarLimits, R(@"\bчто (может|умеет) (эта|моя) машина\b|\bсколько (сцепления|прижима|прижимной силы) у (этой|моей) машины\b|\bу (этой|моей) машины (есть|много) прижим\w*\b|\bкакая (эта|у меня) машина\b|\bпредел\w* (этой|моей) машины\b|\bрасскажи (мне )?(про|об?) (эту|этой|мою|моей) машин[уе]\b")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"\bкогда (мне )?(надо |нужно |стоит )?переключ\w+\b|\bна каких оборотах (мне )?(надо |нужно |стоит )?переключ\w+\b|\bточк\w+ переключени\w+\b")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"\b(дождевые|дождевую|дождевых|промежуточные|слики|сликах|слик)\b|\b(шины|резина) для дождя\b|\bдождевая резина\b")),
            (TalkBackAsk.BrakePoint, R(@"\bгде( \w+){0,4} (тормозить|начинать тормозить)\b|\bкогда (мне )?(тормозить|начинать тормозить)\b|\bточк\w* торможени\w*|\bгде торможение\b")),
            (TalkBackAsk.TyrePressures, R(@"\bдавлени\w*")),
            (TalkBackAsk.Tyres, R(@"\b(шин\w*|резин\w*|покрышк\w*)")),
            (TalkBackAsk.Brakes, R(@"\bтормоза\b|\bтормозов\b")),
            (TalkBackAsk.Weather, R(@"\b(погод\w*|дожд\w*|ливень|ливн\w*|прогноз\w*|облач\w*|туч\w*)\b|\bтемпература\b")),
            (TalkBackAsk.Damage, R(@"\b(повреждени\w*|поврежд\w*|урон\w*)\b|\bмашина (в порядке|цела)\b")),
            (TalkBackAsk.HowWasLap, R(@"\bкак (был|прош[её]л) (этот |последний )?круг\b|\bкакой был круг\b")),
            (TalkBackAsk.LastLap, R(@"\bпоследн\w* круг\w*|\bпредыдущ\w* круг\w*|\bвремя круга\b|\bкакое (у меня|мое|было мое) время\b")),
            (TalkBackAsk.BestLap, R(@"\bлучш\w* (круг|время)\b|\bсамый быстрый круг\b|\bрекорд\w*")),
            (TalkBackAsk.Pace, R(@"\bтемп(е|ом|а)?\b|\bя (быстрее|медленнее)\b|\bдогоняю\b")),
            (TalkBackAsk.Leader, R(@"\bкто (лидирует|первый|ведет|ведёт|выигрывает|побеждает)\b|\bлидер\w*")),
            (TalkBackAsk.SetupAdvice, R(@"\b(настройк\w*|сетап\w*)\b|\bчто (мне )?(поменять|изменить)\b")),
            (TalkBackAsk.HowAmIDoing, R(@"\bкак (у меня дела|я (еду|справляюсь)|дела)\b|\bя (хорошо|нормально) еду\b")),
            (TalkBackAsk.WhereLosing, R(@"\bгде (я )?(теряю|потерял|проигрываю)\b|\bгде (можно|мне) (выиграть|найти) время\b|\bсамый (слабый|медленный) (поворот|участок)\b|\bгде время\b")),
            (TalkBackAsk.WhatToWorkOn, R(@"\bнад чем (мне )?(работать|поработать)\b|\bчто (мне )?(улучшить|тренировать)\b|\b(есть|дай|какой нибудь|какие нибудь) (совет\w*|подсказ\w*)\b")),
            (TalkBackAsk.Thanks, R(@"^(спасибо|спасибо большое|благодарю|спс|отлично|супер|молодец)$")),
            (TalkBackAsk.RadioCheck, R(@"^(проверка связи|проверка радио|слышишь меня|ты слышишь|ты тут|ты здесь|ты на связи|при[её]м|тест|проверка)$")),
            (TalkBackAsk.Frustrated, R(@"\b(бесит|раздражает|достало|надоело)\b|\bэто (так |слишком |очень )?(сложно|трудно|невозможно|ужасно)\b|\bя (постоянно|вс[её] время) (вылетаю|разворачиваюсь|ошибаюсь|разбиваюсь)\b|\bя (такой |слишком |очень )(медленный|плохой)\b")),
            (TalkBackAsk.Tired, R(@"\bя (очень |немного |так )?(устал\w*|вымотал\w*|выдохся)\b|\bнужен перерыв\b")),
            (TalkBackAsk.Happy, R(@"^(ура+|вау|класс|круто|шикарно)$|\b(какой|отличный|классный|крутой) (круг|поворот|обгон)\b|\b(получилось|кайф)\b")),
            (TalkBackAsk.Sorry, R(@"^(моя ошибка|моя вина|виноват|упс)$")),
            (TalkBackAsk.RaceStatus, R(@"\bкак (идет|идёт) гонка\b|\bчто происходит\b|\bкакой порядок\b|\bкакая расстановка\b")),
        },
        ["ja"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(もう言わないで|それはもう言わないで|それはもう聞いた|もう分かった|分かってる)$")),
            (TalkBackAsk.TrackLimits, R(@"(トラックリミット|コース外).*(どこ|厳し)|どこ.*(トラックリミット|ラップ.*(無効|取り消|抹消))|ラップ.*(無効|取り消|抹消).*どこ")),
            // Observed Whisper homophone; an exact question avoids matching remarks about a suspension bush.
            (TalkBackAsk.PushOrSave, R(@"(プッシュ|燃料を節約|タイヤを温存).*(いい|べき|する|した方)|^ブッシュした方がいい$")),
            (TalkBackAsk.FastestLap, R(@"(ファステストラップ|最速ラップ).*(誰|だれ|誰が)")),
            (TalkBackAsk.ShiftPoints, R(@"(いつ|何回転).*(シフト|ギアを上げ)|^イッツシフトすればいい$|^いつチフトすればいい$")),
            (TalkBackAsk.TyreChoice, R(@"(ウェット|スリック|インターミディエイト).*(どれ|どっち|使う|履く)")),
            (TalkBackAsk.BrakePoint, R(@"(どこ|いつ).*(ブレーキ|ブレーキング)|ブレーキポイント")),
            (TalkBackAsk.TyrePressures, R(@"(空気圧|タイヤの圧力)|^タイヤの空気は$")),
            (TalkBackAsk.Tyres, R(@"タイヤ.*(温度|状態|摩耗|どう)")),
            (TalkBackAsk.Brakes, R(@"ブレーキ.*(温度|状態|どう)")),
            (TalkBackAsk.Weather, R(@"(天気|天候|雨|気温|路面温度|予報).*(どう|何|ある|降)")),
            (TalkBackAsk.Damage, R(@"(ダメージ|損傷|車の状態).*(どう|ある|大丈夫)")),
            (TalkBackAsk.HowWasLap, R(@"(今|さっき|前)の?(ラップ|周).*(どうだった|どうでした)")),
            (TalkBackAsk.LastLap, R(@"(前|直前|最後|さっき)の?(ラップ|周).*(タイム|何秒)|ラップタイム.*(何|どう)")),
            (TalkBackAsk.BestLap, R(@"(ベストラップ|ベストタイム|自己ベスト).*(何|どう)")),
            (TalkBackAsk.Pace, R(@"ペース.*(どう|どれくらい)")),
            (TalkBackAsk.Leader, R(@"(誰|だれ).*(先頭|トップ)|(先頭|トップ).*(誰|だれ)")),
            (TalkBackAsk.SetupAdvice, R(@"(セットアップ|セッティング).*(どう|何を|アドバイス)")),
            (TalkBackAsk.HowAmIDoing, R(@"(調子|走り).*(どう|どうかな)")),
            (TalkBackAsk.WhereLosing, R(@"どこ.*(タイム|時間).*(失|遅)")),
            (TalkBackAsk.WhatToWorkOn, R(@"(何を|どこを).*(練習|改善)|アドバイス.*(ください|お願い)")),
            (TalkBackAsk.Thanks, R(@"^(ありがとう|ありがとうございます|助かった)$")),
            (TalkBackAsk.RadioCheck, R(@"^(無線チェック|聞こえる|聞こえますか)$")),
            (TalkBackAsk.Tired, R(@"(疲れた|休憩が必要)")),
            (TalkBackAsk.Sorry, R(@"^(ごめん|ごめんなさい|私のミス)$")),
            (TalkBackAsk.RaceStatus, R(@"レース.*(状況|どうなって)|^レースの況は$")),
        },
        // Korean: stems without word boundaries, an optional space between the parts (as in TalkBack.cs).
        ["ko"] = new[]
        {
            (TalkBackAsk.MuteThat, R(@"^(그만 ?말해|그 ?말 ?그만|알아|알아요|알고 ?있어|이미 ?알아|이미 ?말했잖아)$")),
            (TalkBackAsk.TrackLimits, R(@"(트랙 ?리밋|트랙 ?리미트).*(어디|엄격|심해)|어디.*랩.*(무효|삭제|취소)|랩.*(무효|삭제|취소).*어디")),
            (TalkBackAsk.PushOrSave, R(@"((푸시|밀어|공격|어택) ?(해도 ?(돼|될까)|할까|해야 ?(해|돼))|달려도 ?(돼|될까)|아껴야 ?(해|돼|할까)|연료 ?(아껴|세이브)|타이어 ?아껴)")),
            (TalkBackAsk.FastestLap, R(@"((누가|누구) ?(가장 ?빠른|패스티스트|최고) ?랩|레이스 ?(최고|가장 ?빠른|패스티스트) ?랩|패스티스트 ?랩)")),
            (TalkBackAsk.CarLimits, R(@"(이|내) ?차(는|가)? ?(뭘|무엇을|뭐) ?할 ?수 ?있|(이|내) ?차 ?(그립|다운포스)(이|가|는)? ?(얼마나|어때|있어|있나)|(이|내) ?차(는|가)? ?어때|(이|내) ?차 ?한계")),   // what this car can do (CarLimits)
            (TalkBackAsk.ShiftPoints, R(@"언제 ?(변속|기어 ?(올려|바꿔|변속))|변속 ?(시점|타이밍|포인트)|몇 ?(rpm|알피엠)에서? ?(변속|기어)")),   // where to shift up (CarPower)
            (TalkBackAsk.TyreChoice, R(@"((웻|우천|레인|빗길|드라이) ?타이어|슬릭|인터미디어트)")),
            (TalkBackAsk.BrakePoint, R(@"(어디서 ?브레이크|어디서 ?제동|언제 ?브레이크|언제 ?제동|제동 ?지점|브레이킹 ?포인트)")),
            (TalkBackAsk.TyrePressures, R(@"(공기압|타이어 ?압력)")),
            (TalkBackAsk.Tyres, R(@"타이어")),
            (TalkBackAsk.Brakes, R(@"(브레이크 ?온도|브레이크 ?상태|브레이크는 ?어때)")),
            (TalkBackAsk.Weather, R(@"(날씨|비가|비 ?와|비 ?올|예보|구름|노면 ?온도|트랙 ?온도|기온)")),
            (TalkBackAsk.Damage, R(@"(데미지|손상|파손|차 ?괜찮|차는 ?괜찮)")),
            (TalkBackAsk.HowWasLap, R(@"((방금|그|이번) ?랩 ?어땠|랩 ?어땠)")),
            (TalkBackAsk.LastLap, R(@"(지난 ?랩|마지막 ?랩|랩 ?타임|이전 ?랩|내 ?(기록|시간|타임)(이|은|는)? ?(뭐|몇|어때|얼마))")),
            (TalkBackAsk.BestLap, R(@"(베스트 ?랩|최고 ?기록|가장 ?빠른 ?랩|개인 ?기록)")),
            (TalkBackAsk.Pace, R(@"(페이스|따라잡)")),
            (TalkBackAsk.Leader, R(@"(누가 ?(선두|일등|1등|1위|이기)|선두는|선두가|리더)")),
            (TalkBackAsk.SetupAdvice, R(@"(세팅|셋업|뭘 ?바꿔|뭐 ?바꿔)")),
            (TalkBackAsk.HowAmIDoing, R(@"(나 ?어때|잘 ?하고 ?있|어떻게 ?하고 ?있|잘 ?가고 ?있)")),
            (TalkBackAsk.WhereLosing, R(@"(어디서 ?시간을? ?잃|어디서 ?느려|어디서 ?손해|어디가 ?느려|약한 ?코너|가장 ?느린 ?코너)")),
            (TalkBackAsk.WhatToWorkOn, R(@"(뭘 ?연습|무엇을 ?연습|뭘 ?개선|팁 ?(줘|좀)|조언)")),
            (TalkBackAsk.Thanks, R(@"^(고마워|고마워요|감사|감사해요|감사합니다|땡큐|잘했어|굿)$")),
            (TalkBackAsk.RadioCheck, R(@"^(무전 ?체크|들려|들려요|내 ?말 ?들려|거기 ?있어|여보세요|테스트|체크)$")),
            (TalkBackAsk.Frustrated, R(@"(짜증|답답|화나|미치겠|너무 ?어려|계속 ?(스핀|돌아|나가|박아|실수))")),
            (TalkBackAsk.Tired, R(@"(피곤|지쳤|졸려|휴식이 ?필요)")),
            (TalkBackAsk.Happy, R(@"^(예스|좋았어|우와|대박|최고|멋지다|해냈다)$|(멋진 ?(랩|코너|추월)|완벽했)")),
            (TalkBackAsk.Sorry, R(@"^(내 ?실수|제 ?실수|미안|미안해|죄송|죄송합니다)$")),
            (TalkBackAsk.RaceStatus, R(@"(레이스 ?어때|레이스 ?상황|순위가 ?어때)")),
        },
    };

    /// <summary>A question or remark for a coach (TalkBack.Chat), or null. A sentence about what a coach said or did stays a
    /// note.</summary>
    private static TalkBackRequest? ChatIn(string rest, List<string> words, string coach, bool everyone, string heard, string lang, LangWords w)
    {
        if (!ChatVocabulary.TryGetValue(Base(lang), out var chat) || words.Count > MaxChatWords) return null;
        // About what a coach said or did ("why did Carlo call me in for tyres?"): a note, asked or not. Not the fixed reactions:
        // "mijn fout" says "fout".
        bool vetoed = JackVocabulary.TryGetValue(Base(lang), out var v) && v.Veto.IsMatch(rest)
            || Base(lang) == "ja" && w.Note.IsMatch(rest);
        bool carloQuestion = w.Questions.Any(q => q.Re.IsMatch(rest));
        foreach (var (ask, re) in chat)
        {
            if (!re.IsMatch(rest)) continue;
            if (vetoed && ask is not (TalkBackAsk.Thanks or TalkBackAsk.RadioCheck or TalkBackAsk.Sorry or TalkBackAsk.MuteThat)) return null;
            // Carlo's questions first ("when do we box for tyres?"), but a brake point for a corner is never a stop question, and
            // "should I box for wets?" is about the tyres
            if (carloQuestion && ask is not (TalkBackAsk.BrakePoint or TalkBackAsk.TyreChoice)) return null;
            // Long remarks only for the feelings: "the tyres were cold after the safety car and I lost the rear in turn three"
            // is a note, not a question about the tyres
            if (words.Count > MaxQuestionWords && !IsFeeling(ask)) return null;
            CornerAsk? corner = null;
            if (ask == TalkBackAsk.BrakePoint && JackVocabulary.TryGetValue(Base(lang), out var jw)) corner = CornerIn(rest, words, jw, lang);
            return new TalkBackRequest(ask, coach, everyone, heard.Trim(), Corner: corner);
        }
        return null;
    }

    /// <summary>The coach thanked (or "" for nobody named) when the whole sentence is a thank-you, before the fillers go.</summary>
    private static string? ThankedCoach(List<string> words, LangWords w, string lang, bool fuzzy)
    {
        if (!ChatVocabulary.TryGetValue(Base(lang), out var chat) || words.Count == 0 || words.Count > 5) return null;
        var rest = new List<string>(words);
        while (rest.Count > 0 && w.Greetings.Contains(rest[0])) rest.RemoveAt(0);
        string coach = rest.Count > 0 ? TakeName(rest, 0, fuzzy, w) ?? (rest.Count > 0 ? TakeName(rest, rest.Count - 1, fuzzy, w) : null) ?? "" : "";
        if (rest.Count == 0) return null;
        var thanks = chat.First(x => x.Ask == TalkBackAsk.Thanks).Re;
        return thanks.IsMatch(string.Join(' ', rest)) ? coach : null;
    }

    /// <summary>What the AI gets is at most this long: a longer ramble (or Whisper running on) stays only a note.</summary>
    public const int MaxAiWords = 40;

    /// <summary>
    /// Anything said on the button that no rule answers, for the AI (MainWindow.TalkBack, when a provider is set). The owner,
    /// 24 October 2026: "it went straight to voice note; this should only happen when there is no AI provider". So no question
    /// mark is needed (Whisper often leaves it off: "Fred, hoef hij is vijf, gevijf."), and a remark about a coach gets that
    /// coach's answer ("why did Carlo call me in?" goes to Carlo, who can look it up). The note is kept either way. Null only for
    /// a single word or a ramble. Returns the coach spoken to or about ("" for nobody).
    /// </summary>
    public static string? AiQuestion(string heard, string lang)
    {
        if (string.IsNullOrWhiteSpace(heard) || !Words.TryGetValue(Base(lang), out var w)) return null;
        heard = WithoutRepeats(heard).Trim();
        var words = Normalize(heard).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && w.Greetings.Contains(words[0])) words.RemoveAt(0);
        string coach = TakeName(words, 0, false, w) ?? TakeName(words, words.Count - 1, false, w) ?? "";
        // "Carlos, Carlos, ...": the name said twice is one coach spoken to, not another one talked about
        while (coach.Length > 0 && words.Count > 0 && Names.Any(n => n.Coach == coach && n.Forms.Contains(words[0]))) words.RemoveAt(0);
        if (words.Count < 2 || words.Count > MaxAiWords) return null;
        // A coach talked about rather than to: that coach answers (not a form that is an everyday word here, Polish "jak")
        if (coach.Length == 0 && Names.FirstOrDefault(n => words.Any(word => n.Forms.Contains(word) && !w.NotNames.Contains(word))) is { Coach: { } about })
            coach = about;
        return coach;
    }

    /// <summary>The first sentences of an answer (an AI that says more than the radio needs), without quotation marks around
    /// the whole of it (Codex as Fred wrapped his line in them, 24 October 2026).</summary>
    public static string FirstSentences(string text, int count)
    {
        text = text.Trim();
        if (text.Length > 1 && "\"“„«".Contains(text[0]) && "\"”“»".Contains(text[^1])) text = text[1..^1].Trim();
        var parts = Regex.Split(text.Replace("\r", " ").Replace("\n", " "), @"(?<=[.!?。])\s+").Where(x => x.Length > 0).ToList();
        return string.Join(' ', parts.Take(count)).Trim();
    }

    // ── Carlo's answers ──

    // Tyres cold or hot (degrees, the middle of the tread) get a word on what to do: TalkBackFacts.TyresCold and TyresHot,
    // 60 and 110 unless the car has its own numbers.
    /// <summary>Damage below this is no damage to talk about (0..1); from DamageCareful Carlo says to bring the car home.</summary>
    private const float DamageWorth = 0.05f, DamageCareful = 0.25f;
    /// <summary>"Should I push?": a car this close behind (s) is defended; one this close ahead (s), slower by PaceEdge a lap, attacked.</summary>
    private const float DefendWithin = 1.0f, AttackWithin = 1.5f, PaceEdge = 0.1f;
    /// <summary>The last laps: everything to the flag.</summary>
    private const float FinalLaps = 3f;

    /// <summary>Carlo's answer to a question of TalkBack.Chat, from what he knows now.</summary>
    private static CoachMessage CarloChat(TalkBackAsk ask, TalkBackFacts f, CoachMessage m)
    {
        switch (ask)
        {
            case TalkBackAsk.Tyres:
                if (float.IsNaN(f.TyreFront) || float.IsNaN(f.TyreRear) || f.TyreFront <= 0) return m.Add("talk_no_data");
                int front = (int)MathF.Round(f.TyreFront), rear = (int)MathF.Round(f.TyreRear);
                m.Add(MathF.Max(f.TyreFront, f.TyreRear) < f.TyresCold ? "talk_tyres_cold"
                      : MathF.Max(f.TyreFront, f.TyreRear) > f.TyresHot ? "talk_tyres_hot" : "talk_tyres", front, rear);
                // Where this car's tyres work, measured over everyone who drove it: the number that says whether 52 degrees is cold
                if (!float.IsNaN(f.TyreWorkLow) && f.TyreWorkHigh > f.TyreWorkLow)
                    m.Add("talk_tyres_working", (int)MathF.Round(f.TyreWorkLow), (int)MathF.Round(f.TyreWorkHigh));
                if (!float.IsNaN(f.TyreWear) && f.TyreWear >= 0.02f) m.Add("talk_tyres_wear", new Percent(f.TyreWear * 100f));
                return m;
            case TalkBackAsk.TyrePressures:
                if (float.IsNaN(f.PressureFront) || f.PressureFront <= 0) return m.Add("talk_no_data");
                m.Add("talk_pressures", Spoken(f.PressureFront), Spoken(f.PressureRear));
                // What the car runs on the laps its tyres work best, when it is in the unit the game gives now (kPa or psi)
                if (f.PressureWorkFrontLow > 0 && f.PressureWorkRearLow > 0 && f.PressureWorkFrontLow > 60f == f.PressureFront > 60f)
                    m.Add("talk_pressures_working", Spoken(f.PressureWorkFrontLow), Spoken(f.PressureWorkFrontHigh),
                        Spoken(f.PressureWorkRearLow), Spoken(f.PressureWorkRearHigh));
                return m;
            case TalkBackAsk.CarLimits:
                // What the car itself can do, measured over every PitCrew driver who drove it: grip, what the air adds, the brakes,
                // and where its tyres work. In g, to one decimal ("1.8").
                if (float.IsNaN(f.CarGripSlow)) return m.Add("talk_car_none");
                float G(float value) => MathF.Round(value, 1);
                if (f.CarDownforce == true && !float.IsNaN(f.CarGripFast)) m.Add("talk_car_aero", G(f.CarGripSlow), G(f.CarGripFast));
                else
                {
                    m.Add("talk_car_grip", G(f.CarGripSlow));
                    if (f.CarDownforce == false) m.Add("talk_car_no_aero");
                }
                if (!float.IsNaN(f.CarBrakeSlow))
                {
                    if (!float.IsNaN(f.CarBrakeFast) && G(f.CarBrakeFast) - G(f.CarBrakeSlow) >= 0.2f)
                        m.Add("talk_car_brakes_aero", G(f.CarBrakeSlow), G(f.CarBrakeFast));
                    else m.Add("talk_car_brakes", G(f.CarBrakeSlow));
                }
                if (!float.IsNaN(f.TyreWorkLow) && f.TyreWorkHigh > f.TyreWorkLow)
                    m.Add("talk_tyres_working", (int)MathF.Round(f.TyreWorkLow), (int)MathF.Round(f.TyreWorkHigh));
                // And on this track: the lap those limits allow, next to what the quick laps do here
                if (f.CarTrackLap > 0 && f.CarTrackQuick > f.CarTrackLap)
                    m.Add("talk_car_track", new LapTimeValue(f.CarTrackLap), new LapTimeValue(f.CarTrackQuick));
                return m;
            case TalkBackAsk.ShiftPoints:
                // Where to shift up, from the engine's measured power and the ratios driven: the engine speed, to the hundred.
                // The gear as a figure ("from gear 4"): an ordinal needs a case in half the languages.
                return f.Shift.Kind switch
                {
                    ShiftPlanKind.Limiter => m.Add("talk_shift_limiter"),
                    ShiftPlanKind.One => m.Add("talk_shift_all", f.Shift.Rpm),
                    ShiftPlanKind.FromGear => m.Add("talk_shift_from", f.Shift.FromGear.ToString(System.Globalization.CultureInfo.InvariantCulture), f.Shift.Rpm),
                    ShiftPlanKind.Spread => m.Add("talk_shift_spread", f.Shift.Rpm, f.Shift.RpmHigh),
                    _ => m.Add("talk_shift_none"),
                };
            case TalkBackAsk.Brakes:
                if (float.IsNaN(f.BrakeFront) || f.BrakeFront <= 0) return m.Add("talk_no_data");
                int bf = (int)(MathF.Round(f.BrakeFront / 10f) * 10), br = (int)(MathF.Round(f.BrakeRear / 10f) * 10);
                return m.Add(MathF.Max(f.BrakeFront, f.BrakeRear) >= f.BrakeHot ? "talk_brakes_hot"
                             : f.BrakeFront < f.BrakeCold ? "talk_brakes_cold" : "talk_brakes", bf, br);
            case TalkBackAsk.Weather:
                if (float.IsNaN(f.Rain)) return m.Add("talk_no_data");
                m.Add(f.Rain < 0.02f ? "talk_weather_dry" : f.Rain < 0.15f ? "talk_weather_light" : f.Rain < 0.45f ? "talk_weather_rain" : "talk_weather_heavy");
                if (f.RainTrend > 0 && f.Rain >= 0.02f) m.Add("talk_weather_rising");
                else if (f.RainTrend < 0 && f.Rain >= 0.02f) m.Add("talk_weather_easing");
                if (!float.IsNaN(f.TrackTemp) && f.TrackTemp > 0 && !float.IsNaN(f.AirTemp))
                    m.Add("talk_weather_temps", (int)MathF.Round(f.TrackTemp), (int)MathF.Round(f.AirTemp));
                if (f.ForecastRainLap > f.LapInProgress && f.Rain < 0.02f) m.Add("talk_weather_forecast", new LapNumber(f.ForecastRainLap));
                return m;
            case TalkBackAsk.Damage:
                var parts = new (string Key, float Value)[]
                {
                    ("talk_damage_suspension", f.DamageSuspension), ("talk_damage_aero", f.DamageAero),
                    ("talk_damage_engine", f.DamageEngine), ("talk_damage_brakes", f.DamageBrakes),
                };
                if (parts.All(x => float.IsNaN(x.Value))) return m.Add("talk_no_data");
                var hurt = parts.Where(x => !float.IsNaN(x.Value) && x.Value >= DamageWorth).OrderByDescending(x => x.Value).Take(2).ToList();
                if (hurt.Count == 0) return m.Add("talk_damage_none");
                foreach (var (key, value) in hurt) m.Add(key, new Percent(MathF.Round(value * 20f) * 5f));
                return m;
            case TalkBackAsk.LastLap:
                if (f.LastLap <= 0) return m.Add("talk_no_lap");
                if (f.BestLap <= 0 || f.LastLap <= f.BestLap + 0.005f) return m.Add("talk_last_lap_best", new LapTimeValue(f.LastLap));
                return m.Add("talk_last_lap_off", new LapTimeValue(f.LastLap), new Seconds(f.LastLap - f.BestLap));
            case TalkBackAsk.BestLap:
                return f.BestLap > 0 ? m.Add("talk_best_lap", new LapTimeValue(f.BestLap)) : m.Add("talk_no_lap");
            case TalkBackAsk.Pace:
                if (f.RecentAverage <= 0) return m.Add("talk_no_lap");
                if (f.Race && f.AheadLastLap > 0 && f.NameAhead.Length > 0 && f.LastLap > 0)
                {
                    float d = f.AheadLastLap - f.LastLap;
                    var name = new DriverName(f.NameAhead);
                    return MathF.Abs(d) < 0.15f ? m.Add("talk_pace_same", name)
                         : d > 0 ? m.Add("talk_pace_quicker", new Seconds(d), name)
                         : m.Add("talk_pace_slower", new Seconds(-d), name);
                }
                return f.BestLap > 0 && f.RecentAverage - f.BestLap >= 0.1f
                    ? m.Add("talk_pace_self", new LapTimeValue(f.RecentAverage), new Seconds(f.RecentAverage - f.BestLap))
                    : m.Add("talk_pace_self_best", new LapTimeValue(f.RecentAverage));
            case TalkBackAsk.Leader:
                if (!f.Race) return m.Add("talk_gap_not_race");
                if (f.Position == 1) return m.Add("talk_leader_you");
                return f.Leader.Length > 0 && f.Position > 0 ? m.Add("talk_leader", new DriverName(f.Leader), new RacePosition(f.Position)) : m.Add("talk_no_data");
            case TalkBackAsk.SetupAdvice:
                if (f.SetupChange is { } change) return m.Add("talk_setup_change", new ChangeRef(change));
                return m.Add(f.SetupAdviceReady ? "talk_setup_fine" : "talk_setup_wait");
            case TalkBackAsk.PushOrSave:
                return PushOrSave(f, m);
            case TalkBackAsk.FastestLap:
                if (f.FastestTime <= 0) return m.Add(f.LapInProgress <= 2 ? "talk_fastest_none" : "talk_no_data");
                if (f.FastestIsYou) return m.Add("talk_fastest_you", new LapTimeValue(f.FastestTime));
                m.Add("talk_fastest", new DriverName(f.FastestName), new LapTimeValue(f.FastestTime));
                if (f.BestLap > f.FastestTime) m.Add("talk_fastest_yours", new LapTimeValue(f.BestLap), new Seconds(f.BestLap - f.FastestTime));
                return m;
            case TalkBackAsk.TyreChoice:
                if (float.IsNaN(f.Rain)) return m.Add("talk_no_data");
                var rain = f.RainLimits;
                if (TyreCompounds.IsWet(f.Compound)) return m.Add(f.Rain < rain.Dry ? "talk_choice_slicks_soon" : "talk_choice_stay_wets");
                if (f.Rain >= rain.Heavy) return m.Add("talk_choice_wets_now");
                if (f.Rain >= rain.Front || f.Rain >= rain.Damp && f.RainTrend > 0) return m.Add("talk_choice_wets_soon");
                if (f.Rain >= rain.Dry) return m.Add("talk_choice_damp");
                return f.ForecastRainLap > f.LapInProgress ? m.Add("talk_choice_dry_forecast", new LapNumber(f.ForecastRainLap)) : m.Add("talk_choice_dry");
            default:
                return m.Add("talk_no_data");
        }
    }

    /// <summary>
    /// "Should I push?": no when the fuel does not reach the flag (and none goes in at the next stop), the tyres are too hot or
    /// the car is badly damaged; heat in cold tyres first; then attack a slower car close ahead, defend against one close behind;
    /// the last laps all out. On the in-lap: push to the box. Without a measured usage and tyre temperatures he does not say
    /// they are fine.
    /// </summary>
    private static CoachMessage PushOrSave(TalkBackFacts f, CoachMessage m)
    {
        if (!f.Race) return m.Add("talk_push_practice");
        if (f.NextStop is { } stop && stop.Lap <= f.LapInProgress) return m.Add("talk_push_in_lap");
        bool fuelKnown = f.FuelLitres >= 0 && f.LitresPerLap > 0 && f.LapsToGo >= 0;
        if (fuelKnown && f.NextStop is not { FuelToAdd: > 0 } && f.FuelLitres / f.LitresPerLap < f.LapsToGo)
            return m.Add("talk_push_save_fuel", new Litres(f.LapsToGo * f.LitresPerLap - f.FuelLitres));
        float tyres = MathF.Max(f.TyreFront, f.TyreRear);
        if (tyres > f.TyresHot) return m.Add("talk_push_tyres_hot");
        if (new[] { f.DamageAero, f.DamageEngine, f.DamageSuspension, f.DamageBrakes }.Any(d => d >= DamageCareful)) return m.Add("talk_push_damage");
        if (tyres < f.TyresCold) return m.Add("talk_push_tyres_cold");
        if (f.Position > 1 && f.GapAhead < AttackWithin && f.NameAhead.Length > 0 && f.AheadLastLap > 0 && f.LastLap > 0
            && f.AheadLastLap - f.LastLap >= PaceEdge)
            return m.Add("talk_push_attack", new DriverName(f.NameAhead));
        if (f.GapBehind < DefendWithin && f.NameBehind.Length > 0) return m.Add("talk_push_defend", new DriverName(f.NameBehind));
        if (f.LapsToGo >= 0 && f.LapsToGo <= FinalLaps) return m.Add("talk_push_final");
        return m.Add(fuelKnown && !float.IsNaN(tyres) ? "talk_push_yes" : "talk_push_yes_unknown");
    }

    /// <summary>A pressure as a driver reads it: kPa (over 60) whole, psi to a tenth.</summary>
    private static float Spoken(float pressure) => pressure > 60f ? MathF.Round(pressure) : MathF.Round(pressure, 1);

    private static bool IsFeeling(TalkBackAsk ask) => ask is TalkBackAsk.Frustrated or TalkBackAsk.Tired or TalkBackAsk.Happy;

    /// <summary>Something said to whoever spoke (thanks, a radio check, a feeling, "my bad"): the coach named, else the last one heard.</summary>
    public static bool IsReaction(TalkBackAsk ask) => ask is TalkBackAsk.Thanks or TalkBackAsk.RadioCheck or TalkBackAsk.Frustrated
        or TalkBackAsk.Tired or TalkBackAsk.Happy or TalkBackAsk.Sorry;

    /// <summary>Questions about the driving: Jack answers.</summary>
    public static bool ForJack(TalkBackAsk ask) => ask is TalkBackAsk.HowAmIDoing or TalkBackAsk.WhereLosing or TalkBackAsk.BrakePoint
        or TalkBackAsk.HowWasLap or TalkBackAsk.WhatToWorkOn or TalkBackAsk.Gear or TalkBackAsk.TrackLimits;
}
