using System.Globalization;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What the driver tells Carlo about the race (talk-back): what is set is what was said, the rest stays as the plan has it.
/// </summary>
public sealed record RaceFacts
{
    public int? Laps { get; init; }
    public int? Minutes { get; init; }
    public int? MandatoryStops { get; init; }
    public bool? TyreChange { get; init; }
    public bool? Refuelling { get; init; }
    public WeatherForecast? Weather { get; init; }
    public int? WeatherLap { get; init; }
    public float? FuelMultiplier { get; init; }
    public float? TyreWearMultiplier { get; init; }

    public bool Any => Laps != null || Minutes != null || MandatoryStops != null || TyreChange != null || Refuelling != null
                       || Weather != null || FuelMultiplier != null || TyreWearMultiplier != null;

    /// <summary>Into Carlo's race plan (the one on his page, or the championship round's for this session).</summary>
    public void ApplyTo(RacePlan plan)
    {
        if (Laps is int laps) { plan.LengthKind = RaceLength.Laps; plan.Laps = laps; plan.Minutes = 0; }
        if (Minutes is int minutes) { plan.LengthKind = RaceLength.Minutes; plan.Minutes = minutes; plan.Laps = 0; }
        if (MandatoryStops is int stops)
        {
            plan.MandatoryStops = stops;
            if (stops == 0) plan.MandatoryTyreChange = false;   // "there is no pit stop in this race": no tyres to change in one either
        }
        if (TyreChange is bool tyres)
        {
            plan.MandatoryTyreChange = tyres;
            if (tyres && plan.MandatoryStops == 0) plan.MandatoryStops = 1;
        }
        if (Refuelling is bool refuel) plan.RefuellingAllowed = refuel;
        if (Weather is { } weather)
        {
            plan.Weather = weather;
            plan.WeatherChangeLap = weather is WeatherForecast.RainExpected or WeatherForecast.DryingExpected ? WeatherLap ?? 0 : 0;
        }
        if (FuelMultiplier is float fuel) plan.FuelMultiplier = fuel;
        if (TyreWearMultiplier is float wear) plan.TyreWearMultiplier = wear;
    }

    /// <summary>Carlo says back what he took, as phrase keys and values (CarloPhrases makes the sentence).</summary>
    public CoachMessage Confirmation()
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback", MaxDelay = 10 };
        m.Add("talk_race_got");
        if (Laps is int laps) m.Add("talk_race_laps", new LapCount(laps));
        if (Minutes is int minutes) m.Add("talk_race_minutes", new Strategy.Minutes(minutes));
        if (MandatoryStops is int stops) m.Add(stops == 0 ? "talk_race_no_stops" : "talk_race_stops", new StopCount(stops));
        if (TyreChange == true) m.Add("talk_race_tyres");
        if (Refuelling is bool refuel) m.Add(refuel ? "talk_race_refuel" : "talk_race_no_refuel");
        switch (Weather)
        {
            case WeatherForecast.RainExpected:
                if (WeatherLap is int rainLap) m.Add("talk_race_rain_lap", new LapNumber(rainLap)); else m.Add("talk_race_rain");
                break;
            case WeatherForecast.DryingExpected:
                if (WeatherLap is int dryLap) m.Add("talk_race_drying_lap", new LapNumber(dryLap)); else m.Add("talk_race_drying");
                break;
            case WeatherForecast.Wet: m.Add("talk_race_wet"); break;
            case WeatherForecast.Dry: m.Add("talk_race_dry"); break;
        }
        if (FuelMultiplier is float fuel) m.Add(fuel == 0 ? "talk_race_fuel_off" : "talk_race_fuel_mult", fuel);
        if (TyreWearMultiplier is float wear) m.Add(wear == 0 ? "talk_race_wear_off" : "talk_race_wear_mult", wear);
        return m.Add("talk_race_plan");
    }
}

/// <summary>
/// Telling Carlo about the race (the owner, 23 October 2026: "I also want to be able to tell Carlo race information like how long
/// or how many laps the race will be. What weather is expected. If there is a mandatory pitstop etc. That way he can strategise
/// accordingly"): "the race is 20 laps", "it's a 45 minute race", "rain is expected around lap 12", "there's one mandatory
/// stop", "tyre change is mandatory", "no refuelling", "double fuel usage". Several in one sentence are taken together. The
/// length needs a word that says it is the race's ("race", "long", "lasts"): "10 laps to go" is a question for Carlo.
///
/// The words as <see cref="Normalize"/> leaves them, but a decimal point is kept as " point " ("1.5 hours", "1,5x fuel").
/// </summary>
public static partial class TalkBack
{
    private sealed class RaceWords
    {
        /// <summary>The units, as alternatives: "laps?", "minutes?|mins?", "hours?".</summary>
        public required string Laps { get; init; }
        public required string Minutes { get; init; }
        public required string Hours { get; init; }
        /// <summary>A length is the race's: "race", "long", "lasts".</summary>
        public required Regex Context { get; init; }
        public Regex? HalfHour { get; init; }
        public Regex? HourAndHalf { get; init; }
        public required Regex Stops { get; init; }
        public required Regex NoStops { get; init; }
        public Regex? Twice { get; init; }
        public required Regex TyreChange { get; init; }
        public required Regex NoRefuel { get; init; }
        public required Regex Refuel { get; init; }
        public required Regex Dry { get; init; }
        public required Regex Drying { get; init; }
        public required Regex Rain { get; init; }
        public required Regex Wet { get; init; }
        /// <summary>The lap the weather turns, with "N" where the number goes.</summary>
        public required string WeatherLap { get; init; }
        public required string Double { get; init; }
        public required string Triple { get; init; }
        public required string Fuel { get; init; }
        public required string TyreWear { get; init; }
    }

    private const string TimesWords = "x|times|keer|maal|mal|fois|veces|volte|razy|vezes|раза|раз|배";

    private static readonly Dictionary<string, RaceWords> RaceVocabulary = new()
    {
        ["en"] = new RaceWords
        {
            Laps = "laps?", Minutes = "minutes?|mins?", Hours = "hours?|hrs?",
            Context = R(@"\b(race|long|lasts?|duration|distance|length|raceplan)\b"),
            HalfHour = R(@"\bhalf an hour\b|\bhalf hour\b"),
            HourAndHalf = R(@"\b(an|one) hour and a half\b|\bone and a half hours?\b"),
            Stops = R(@"\b(mandatory|compulsory|required|obligatory)( pit)? ?stops?\b|\bpit ?stops? (is |are )?(mandatory|compulsory|required)\b|\b(have|need|must) to (pit|stop|box)\b|\bmust (pit|stop|box)\b"),
            // "there is no pit stop in this race" (ACC, 11 November 2026) was not understood: any "no pit stop" counts
            NoStops = R(@"\bno (mandatory|compulsory|required)( pit)? ?stops?\b|\bno pit ?stops?\b|\b(there is|there are|theres|there will be|we have|we make|we do) no stops?\b|\bno stops? (in|for|during) (this|the) race\b|\b(dont|do not|wont|will not) have to (pit|stop|box)\b|\b(we|i) (dont|do not|wont|will not|are not going to|am not going to) (pit|box|stop for (tyres|tires|fuel))\b"),
            Twice = R(@"\btwice\b|\btwo times\b"),
            TyreChange = R(@"\b(tyre|tire) changes? (is |are )?(mandatory|compulsory|required)\b|\b(mandatory|compulsory|required) (tyre|tire) changes?\b|\b(must|have to|need to) change (the )?(tyres|tires)\b"),
            NoRefuel = R(@"\bno refuel\w*|\brefuel\w* (is |are )?(not allowed|banned|forbidden|off|disabled)\b|\b(cant|cannot|can not|not allowed to) refuel\b"),
            Refuel = R(@"\brefuel\w* (is |are )?(allowed|on|enabled|permitted)\b"),
            Dry = R(@"\b(stays?|staying|will stay|remains?|will remain|will be) dry\b|\bno rain\b|\bdry race\b|\bforecast\w* (says |is )?dry\b"),
            Drying = R(@"\bdrying\b|\bdry (out|up)\b|\brain (will )?stops?\b|\bstops? raining\b"),
            Rain = R(@"\b(rain|showers?|wet weather)( is| are)? (expected|coming|forecast|predicted|on the way|later)\b|\b(will|going to|gonna|might|could) rain\b|\bforecast\w* (says |is |shows )?(rain|wet|showers)\b"),
            Wet = R(@"\b(it is|its|the track is|track is) (wet|raining|soaked)\b|\bwet race\b|\bstarts? (in the )?wet\b"),
            WeatherLap = @"\b(around|at|on|from|after|by) lap (N)\b",
            Double = "double|twice the", Triple = "triple", Fuel = @"fuel( usage| consumption| rate)?", TyreWear = @"(tyre|tire) wear",
        },
        ["nl"] = new RaceWords
        {
            // "gronden": Whisper's "ronden", "resplan" its "raceplan" (the owner's wake-word notes, 24 October 2026)
            Laps = "ronde|rondes|ronden|rondjes|gronden", Minutes = "minuut|minuten|min", Hours = "uur|uren",
            Context = R(@"\b(race|lang|duurt|duur|afstand|lengte|raceplan|resplan|race plan)\b"),
            HalfHour = R(@"\b(een )?half uur\b"),
            HourAndHalf = R(@"\banderhalf uur\b"),
            Stops = R(@"\bverplicht\w* (pit ?)?stops?\b|\b(pit ?)?stops? (is |zijn )?verplicht\b|\bmoet(en)? (ik |we )?(naar binnen|stoppen|pitten)\b"),
            NoStops = R(@"\bgeen verplicht\w* (pit ?)?stops?\b|\bgeen pit ?stops?\b|\b(er is|er zijn|we maken|we doen) geen stops?\b|\bgeen stops? in deze (race|wedstrijd)\b|\bhoef\w* (ik |we )?niet (naar binnen|te stoppen|te pitten)\b|\b(we|ik) (gaan|ga) niet (naar binnen|pitten)\b"),
            Twice = R(@"\btwee ?keer\b|\btweemaal\b"),
            TyreChange = R(@"\b(bandenwissel|banden wissel\w*|nieuwe banden) (is )?verplicht\b|\bverplicht\w* bandenwissel\b|\bmoet(en)? (ik |we )?(van )?banden wisselen\b"),
            NoRefuel = R(@"\bgeen (bij)?tanken\b|\b(bij)?tanken (is |mag )?niet\b|\bmag niet (bij)?tanken\b"),
            Refuel = R(@"\b(bij)?tanken (mag|is toegestaan)\b"),
            Dry = R(@"\bblijft droog\b|\bgeen regen\b|\bdroge race\b|\bvoorspelling\w* (zegt |is )?droog\b"),
            Drying = R(@"\bdroogt op\b|\bopdrogen\b|\bstopt met regenen\b|\bregen stopt\b"),
            Rain = R(@"\bregen (wordt )?verwacht\b|\bgaat (het )?regenen\b|\bregen op komst\b|\bkomt regen\b|\bvoorspelling\w* (zegt |is )?regen\b|\bbuien\b"),
            Wet = R(@"\b(het is|de baan is|baan is) nat\b|\bnatte race\b|\bhet regent\b"),
            WeatherLap = @"\b(rond|vanaf|in|na|bij) (ronde|rondje) (N)\b",
            Double = "dubbel|dubbele", Triple = "driedubbel|driedubbele", Fuel = @"(brandstof|verbruik)\w*", TyreWear = @"bandenslijtage|slijtage",
        },
        ["de"] = new RaceWords
        {
            Laps = "runde|runden", Minutes = "minute|minuten|min", Hours = "stunde|stunden|std",
            Context = R(@"\b(rennen|race|lang|dauert|dauer|distanz|lange|rennplan)\b"),
            HalfHour = R(@"\bhalbe stunde\b"),
            HourAndHalf = R(@"\b(eineinhalb|anderthalb) stunden\b"),
            Stops = R(@"\bpflicht\w*stopp?\w*|\b(box(en)?stopp?s?|stopps?) (ist |sind )?pflicht\b|\bmuss (ich |man )?(an die box|reinkommen|stoppen)\b"),
            NoStops = R(@"\bkein\w* pflicht\w*|\bkein\w* (box(en)?)?stopp? (notig|pflicht)\b|\bkein\w* (boxen|pit) ?stopps?\b|\bes gibt kein\w* stopps?\b"),
            Twice = R(@"\bzwei ?mal\b"),
            TyreChange = R(@"\breifenwechsel (ist )?pflicht\b|\bpflicht\w* reifenwechsel\b|\bmuss (die )?reifen wechseln\b"),
            NoRefuel = R(@"\bkein (nach)?tanken\b|\b(nach)?tanken (ist )?(nicht erlaubt|verboten|aus)\b|\bdarf (man )?nicht (nach)?tanken\b"),
            Refuel = R(@"\b(nach)?tanken (ist )?erlaubt\b"),
            Dry = R(@"\bbleibt trocken\b|\bkein regen\b|\btrockenes rennen\b|\bvorhersage (sagt |ist )?trocken\b"),
            Drying = R(@"\btrocknet (ab|auf)\b|\babtrocknen\b|\bregen hort auf\b|\bhort auf zu regnen\b"),
            Rain = R(@"\bregen (ist |wird )?(erwartet|angesagt|vorhergesagt)\b|\b(wird|soll) (es )?regnen\b|\bregen kommt\b|\bvorhersage (sagt |ist )?regen\b|\bschauer\b"),
            Wet = R(@"\b(es ist|die strecke ist|strecke ist) nass\b|\bnasses rennen\b|\bes regnet\b"),
            WeatherLap = @"\b(um|ab|in|nach|gegen) runde (N)\b",
            Double = "doppelt|doppelter|doppelte|doppelten", Triple = "dreifach|dreifacher|dreifache|dreifachen", Fuel = @"(sprit|benzin|kraftstoff|verbrauch)\w*", TyreWear = @"reifen(verschlei(ss|ß)|abnutzung)|verschlei(ss|ß)",
        },
        ["fr"] = new RaceWords
        {
            Laps = "tour|tours", Minutes = "minute|minutes|min", Hours = "heure|heures",
            Context = R(@"\b(course|dure|duree|longue|distance)\b"),
            HalfHour = R(@"\b(une )?demi heure\b"),
            HourAndHalf = R(@"\b(une )?heure et demie\b"),
            Stops = R(@"\b(arrets?|stops?|passages? aux stands)( aux stands)? obligatoires?\b|\bfaut (sarreter|passer aux stands|rentrer)\b"),
            NoStops = R(@"\bpas d(arret|e stop|e passage)\w*|\baucun arret\b"),
            Twice = R(@"\bdeux fois\b"),
            TyreChange = R(@"\bchangement de pneus obligatoire\b|\bfaut changer (les )?pneus\b"),
            NoRefuel = R(@"\bpas de ravitaillement\b|\bravitaillement (est )?(interdit|desactive)\b|\bon ne peut pas ravitailler\b"),
            Refuel = R(@"\bravitaillement (est )?(autorise|permis)\b"),
            Dry = R(@"\breste(ra)? sec\b|\bpas de pluie\b|\bcourse seche\b|\bmeteo (annonce |dit )?(du )?sec\b"),
            Drying = R(@"\b(va )?secher\b|\bsechage\b|\barrete de pleuvoir\b|\bpluie sarrete\b"),
            Rain = R(@"\bpluie (est )?(prevue|annoncee|attendue)\b|\bva pleuvoir\b|\bmeteo (annonce |dit )?(de la )?pluie\b|\baverses?\b"),
            Wet = R(@"\b(cest|la piste est|piste est) (mouillee?|humide)\b|\bcourse sous la pluie\b|\bil pleut\b"),
            WeatherLap = @"\b(vers le|au|a partir du|apres le|au bout du) tour (N)\b",
            Double = "double", Triple = "triple", Fuel = @"(essence|carburant|consommation)", TyreWear = @"usure( des pneus)?",
        },
        ["es"] = new RaceWords
        {
            Laps = "vuelta|vueltas", Minutes = "minuto|minutos|min", Hours = "hora|horas",
            Context = R(@"\b(carrera|dura|duracion|larga|distancia)\b"),
            HalfHour = R(@"\bmedia hora\b"),
            HourAndHalf = R(@"\b(una )?hora y media\b"),
            Stops = R(@"\b(parada|paradas|pit ?stops?|entrada a boxes) obligatorias?\b|\b(hay que|tengo que|tenemos que) (parar|entrar)\b"),
            NoStops = R(@"\bno hay parada\w*|\bsin parada\w* obligatoria\w*|\bninguna parada\b"),
            Twice = R(@"\bdos veces\b"),
            TyreChange = R(@"\bcambio de neumaticos obligatorio\b|\b(hay que|tengo que) cambiar (los )?neumaticos\b"),
            NoRefuel = R(@"\bno se puede repostar\b|\bsin repostaje\b|\brepostaje (esta )?(prohibido|desactivado)\b|\bno hay repostaje\b"),
            Refuel = R(@"\brepostaje (esta )?permitido\b|\bse puede repostar\b"),
            Dry = R(@"\b(sigue|seguira|se mantiene) seco\b|\bno (va a llover|hay lluvia)\b|\bsin lluvia\b|\bcarrera en seco\b"),
            Drying = R(@"\bse (va a )?secar\b|\bsecandose\b|\b(deja|para) de llover\b"),
            Rain = R(@"\blluvia (esta )?(prevista|esperada|anunciada)\b|\bva a llover\b|\bse espera lluvia\b|\bpronostico (dice |es )?lluvia\b|\bchubascos\b"),
            Wet = R(@"\b(esta|la pista esta|pista esta) mojada\b|\bcarrera en mojado\b|\besta lloviendo\b|\bllueve\b"),
            WeatherLap = @"\b(sobre|en|desde|a partir de|hacia) la vuelta (N)\b",
            Double = "doble", Triple = "triple", Fuel = @"(combustible|gasolina|consumo)", TyreWear = @"desgaste( de (los )?neumaticos)?",
        },
        ["it"] = new RaceWords
        {
            Laps = "giro|giri", Minutes = "minuto|minuti|min", Hours = "ora|ore",
            Context = R(@"\b(gara|dura|durata|lunga|distanza)\b"),
            HalfHour = R(@"\bmezz ?ora\b"),
            HourAndHalf = R(@"\b(un ?)?ora e mezza\b"),
            Stops = R(@"\b(sosta|soste|pit ?stop) obbligatori[ae]\b|\bobbligo di (sosta|pit stop|fermarsi)\b|\bdevo (fermarmi|rientrare)\b"),
            NoStops = R(@"\bnessuna sosta\b|\bniente soste?\b|\bsenza sost[ae] obbligatori[ae]\b"),
            Twice = R(@"\bdue volte\b"),
            TyreChange = R(@"\bcambio (delle )?gomme obbligatorio\b|\bdevo cambiare (le )?gomme\b"),
            NoRefuel = R(@"\b(niente|senza) rifornimento\b|\brifornimento (e )?(vietato|disattivato|non consentito)\b|\bnon si puo fare rifornimento\b"),
            Refuel = R(@"\brifornimento (e )?(consentito|permesso)\b"),
            Dry = R(@"\b(resta|restera|rimane|rimarra) asciutt[ao]\b|\bniente pioggia\b|\bgara asciutta\b"),
            Drying = R(@"\bsi asciuga\b|\basciugando\b|\bsmette di piovere\b|\bla pioggia (si )?ferma\b"),
            Rain = R(@"\bpioggia (e )?(prevista|attesa|annunciata)\b|\bpiovera\b|\bsta per piovere\b|\bmeteo (dice |da )?pioggia\b|\bacquazzon\w*"),
            Wet = R(@"\b(e|la pista e|pista e) bagnat[ao]\b|\bgara sul bagnato\b|\bsta piovendo\b|\bpiove\b"),
            WeatherLap = @"\b(verso il|al|dal|dopo il|intorno al) giro (N)\b",
            Double = "doppio|doppia", Triple = "triplo|tripla", Fuel = @"(carburante|benzina|consumo)", TyreWear = @"usura( (delle )?gomme)?",
        },
        ["pt"] = new RaceWords
        {
            Laps = "volta|voltas", Minutes = "minuto|minutos|min", Hours = "hora|horas",
            Context = R(@"\b(corrida|dura|duracao|longa|distancia)\b"),
            HalfHour = R(@"\bmeia hora\b"),
            HourAndHalf = R(@"\b(uma )?hora e meia\b"),
            Stops = R(@"\b(parada|paradas|pit ?stops?) obrigatori[ao]s?\b|\b(tenho|temos|tem) que (parar|entrar|fazer pit)\b"),
            NoStops = R(@"\bsem parada\w* obrigatori\w*|\bnao (tem|ha) parada\w*|\bnenhuma parada\b"),
            Twice = R(@"\bduas vezes\b"),
            TyreChange = R(@"\btroca de pneus obrigatoria\b|\b(tenho|temos) que trocar (os )?pneus\b"),
            NoRefuel = R(@"\bsem reabastecimento\b|\bnao (pode|da) (para )?reabastecer\b|\breabastecimento (e )?(proibido|desligado)\b"),
            Refuel = R(@"\breabastecimento (e )?permitido\b|\bpode reabastecer\b"),
            Dry = R(@"\b(continua|vai ficar|fica) seco\b|\bsem chuva\b|\bnao vai chover\b|\bcorrida seca\b"),
            Drying = R(@"\bvai secar\b|\bsecando\b|\bpara de chover\b|\ba chuva para\b"),
            Rain = R(@"\bchuva (e )?(prevista|esperada)\b|\bvai chover\b|\bprevisao (diz |de |e )?chuva\b|\bpancadas\b"),
            Wet = R(@"\b(esta|a pista esta|pista esta) molhada\b|\bcorrida na chuva\b|\besta chovendo\b|\bchove\b"),
            WeatherLap = @"\b(perto da|na|a partir da|depois da|la pela) volta (N)\b",
            Double = "dobro|dobrado|duplo", Triple = "triplo", Fuel = @"(combustivel|gasolina|consumo)", TyreWear = @"desgaste( dos pneus)?",
        },
        // Polish as Normalize leaves it: "okrążenia" is "okrazenia", "wyścig" is "wyscig", "pół" is "pol"; ł kept.
        ["pl"] = new RaceWords
        {
            Laps = "okrazenie|okrazenia|okrazen", Minutes = "minuta|minuty|minut|min", Hours = "godzina|godziny|godzin|godzine",
            Context = R(@"\b(wyscig|wyscigu|trwa|dlugosc|dystans)\b"),
            HalfHour = R(@"\bpol godziny\b"),
            HourAndHalf = R(@"\bpoltorej godziny\b"),
            Stops = R(@"\bobowiazkow\w* (pit ?stop\w*|postoj\w*|zjazd\w*)|\b(pit ?stop\w*|postoj\w*|zjazd\w*) (jest )?obowiazkow\w*|\b(trzeba|musze) zjechac\b"),
            NoStops = R(@"\bbez obowiazkow\w*|\bnie ma obowiazkow\w*|\bnie trzeba zjezdzac\b|\b(nie ma|bez) (pit ?stop\w*|postoj\w*|zjazd\w*)"),
            Twice = R(@"\bdwa razy\b|\bdwukrotnie\b"),
            TyreChange = R(@"\bobowiazkow\w* wymian\w* opon\b|\bwymian\w* opon (jest )?obowiazkow\w*|\btrzeba (z|wy)mienic opony\b"),
            NoRefuel = R(@"\bbez tankowania\b|\btankowanie (jest )?(zabronione|wy[łl]aczone)\b|\bnie (mozna|wolno) tankowac\b"),
            Refuel = R(@"\btankowanie (jest )?dozwolone\b|\bmozna tankowac\b"),
            Dry = R(@"\b(bedzie|zostanie|pozostanie) sucho\b|\bbez deszczu\b|\bnie bedzie padac\b|\bsuchy wyscig\b"),
            Drying = R(@"\bschnie\b|\bprzesycha\b|\bprzestanie padac\b|\bdeszcz ustanie\b"),
            Rain = R(@"\b(deszcz|opady) (jest |sa )?(spodziewan\w*|przewidywan\w*|zapowiadan\w*)|\bbedzie padac\b|\bzacznie padac\b|\bprognoz\w* (mowi |zapowiada )?deszcz\b"),
            Wet = R(@"\b(jest|tor jest) mokr\w*|\bmokry wyscig\b|\bpada deszcz\b"),
            WeatherLap = @"\b(okolo|od|na|po) (okrazeni\w*|kolku) (N)\b",
            Double = @"podwojn\w*", Triple = @"potrojn\w*", Fuel = @"(paliw\w*|zuzyci\w* paliwa)", TyreWear = @"zuzyci\w* opon",
        },
        ["ru"] = new RaceWords
        {
            Laps = "круг|круга|кругов", Minutes = "минута|минуты|минут|мин", Hours = "час|часа|часов",
            Context = R(@"\b(гонка|гонки|гонку|длится|длительность|дистанция)\b"),
            HalfHour = R(@"\bполчаса\b"),
            HourAndHalf = R(@"\bполтора часа\b"),
            Stops = R(@"\bобязательн\w* (пит ?стоп\w*|остановк\w*|заезд\w*)|\b(пит ?стоп\w*|остановк\w*) обязательн\w*|\b(нужно|надо) заехать\b"),
            NoStops = R(@"\bбез обязательн\w*|\bнет обязательн\w*|\b(без|нет|не будет) (пит ?стоп\w*|остановк\w*)"),
            Twice = R(@"\bдва раза\b|\bдважды\b"),
            TyreChange = R(@"\bобязательн\w* смен\w* шин\b|\bсмен\w* шин обязательн\w*|\b(нужно|надо) (по)?менять шины\b"),
            NoRefuel = R(@"\bбез дозаправк\w*|\bдозаправк\w* (запрещен\w*|отключен\w*)|\bнельзя заправляться\b"),
            Refuel = R(@"\bдозаправк\w* разрешен\w*|\bможно заправляться\b"),
            Dry = R(@"\b(будет|останется) сухо\b|\bбез дождя\b|\bдождя не будет\b|\bсухая гонка\b"),
            Drying = R(@"\bподсыхает\b|\bвысохнет\b|\bдождь (закончится|прекратится)\b"),
            Rain = R(@"\b(ожидается|обещают|будет) дождь\b|\bдождь (ожидается|обещают)\b|\bпойд[её]т дождь\b|\bпрогноз\w* (обещает |говорит )?дождь\b|\bливн\w*|\bливень\b"),
            Wet = R(@"\bмокро\b|\bмокрая (трасса|гонка)\b|\bтрасса мокрая\b|\bид[её]т дождь\b"),
            WeatherLap = @"\b(около|на|с|после|к) (N)\w*(?: \w{1,2})? круг\w*",
            Double = @"двойн\w*", Triple = @"тройн\w*", Fuel = @"(расход\w* топлива|топлив\w*|бензин\w*)", TyreWear = @"износ\w* шин",
        },
        ["ja"] = new RaceWords
        {
            Laps = "周", Minutes = "分", Hours = "時間",
            Context = R(@"(レース|決勝|長さ|時間)") ,
            HourAndHalf = R(@"(1|一)時間半"), HalfHour = R(@"30分|半時間"),
            Stops = R(@"(義務|必須).*(ピットストップ|ピットイン|ピット)|ピットストップ.*(義務|必須)"),
            NoStops = R(@"(義務|必須).*(ピットストップ|ピットイン|ピット).*(ない|不要|なし)|(ピットストップ|ピットイン).*(不要|必要ない|なし)"),
            Twice = R(@"(2回|二回)"), TyreChange = R(@"タイヤ交換.*(?:義務|必須)(?!ではない|じゃない|ではありません)|タイヤ.*交換しなければ"),
            NoRefuel = R(@"給油.*(禁止|不可|できない|許可されていない|許可されません|許可されない)"), Refuel = R(@"給油.*(可能|許可|できる)"),
            Dry = R(@"(雨は降らない|ドライレース)"), Drying = R(@"(路面が乾|雨が止む)"),
            Rain = R(@"(雨の予報|雨が降る|雨が予想)"), Wet = R(@"(ウェットレース|路面が濡れて)"),
            WeatherLap = @"(N)周(?:目(?:ごろ|頃|から|に)?|ごろ|頃|から|に)",
            Double = "2倍|二倍", Triple = "3倍|三倍", Fuel = "燃料", TyreWear = "タイヤ摩耗",
        },
        // Korean: digits for the numbers, and parts of words (the particles stay on).
        ["ko"] = new RaceWords
        {
            Laps = "랩|바퀴", Minutes = "분", Hours = "시간",
            Context = R(@"(레이스|경기|길이|동안|진행)"),
            HourAndHalf = R(@"(한|1) ?시간 ?반"),
            Stops = R(@"(의무 ?(피트 ?스톱|피트|정차|스톱)|(피트 ?스톱|피트인|정차)(이|은|는)? ?의무|꼭 ?(피트|들어가))"),
            NoStops = R(@"(의무 ?(피트|정차|스톱)\w* ?없|피트 ?스톱 ?(안 ?해도|필요 ?없|(이|은|는)? ?없))"),
            Twice = R(@"두 ?번"),
            TyreChange = R(@"(타이어 ?교체(가|는)? ?의무|의무 ?타이어 ?교체|타이어를? ?(꼭 ?)?바꿔야)"),
            NoRefuel = R(@"((주유|급유) ?(금지|불가|안 ?돼|없))"),
            Refuel = R(@"((주유|급유) ?(가능|허용))"),
            Dry = R(@"(비 ?(안 ?와|없|안 ?올)|계속 ?건조|드라이 ?레이스)"),
            Drying = R(@"(마를|말라|건조해질|비가 ?그칠|비 ?그친)"),
            Rain = R(@"(비 ?(예보|예상|올|온대|소식)|비가 ?(올|온대|내릴))"),
            Wet = R(@"(웻 ?레이스|노면이 ?젖|비가 ?(와요|오고|내리고))"),
            WeatherLap = @"(N) ?랩(쯤|부터|에|째)",
            Double = "두 ?배|2 ?배", Triple = "세 ?배|3 ?배", Fuel = "(연료|기름)", TyreWear = "타이어 ?(마모|소모)",
        },
    };

    private static readonly Dictionary<string, (Regex Length, Regex WeatherLap, Regex FuelTimes, Regex WearTimes, Regex FuelWords, Regex WearWords)> RaceRegexes = new();

    /// <summary>The numbers of a language as an alternative: digits, then its number words (the longest first).</summary>
    private static string NumberPattern(string lang) =>
        JackVocabulary.TryGetValue(lang, out var j) && j.Numbers.Length > 0
            ? @"\d{1,3}|" + string.Join("|", j.Numbers.SelectMany(n => n.Split('|')).OrderByDescending(n => n.Length).Select(Regex.Escape))
            : @"\d{1,3}";

    private static (Regex Length, Regex WeatherLap, Regex FuelTimes, Regex WearTimes, Regex FuelWords, Regex WearWords) RaceRegexFor(string lang, RaceWords v)
    {
        lock (RaceRegexes)
        {
            if (RaceRegexes.TryGetValue(lang, out var made)) return made;
            string num = NumberPattern(lang);
            string end = lang is "ko" or "ja" ? "" : @"\b";
            string start = lang is "ko" or "ja" ? "" : @"\b";
            string dec = @"(?<n>\d)(?: point (?<d>\d))?";
            Regex Times(string what) => R($"{start}{dec} ?(?:{TimesWords}){end} ?(?:\\w+ )?(?:{what})|(?:{what})\\w*(?: \\w+)? (?:is |at |of )?(?:x ?)?{dec} ?(?:{TimesWords}){end}");
            made = (
                R($"{start}(?<n>{num})(?: point (?<d>\\d))? ?(?<u>{v.Laps}|{v.Minutes}|{v.Hours}){end}"),
                R(v.WeatherLap.Replace("(N)", $"(?<n>{num})")),
                Times(v.Fuel), Times(v.TyreWear),
                R($"(?:{v.Double}) (?:{v.Fuel})|(?:{v.Fuel}) (?:is |e |est |es |ist )?(?:{v.Double}){end}|(?<t>(?:{v.Triple})) (?:{v.Fuel})"),
                R($"(?:{v.Double}) (?:{v.TyreWear})|(?:{v.TyreWear}) (?:is |e |est |es |ist )?(?:{v.Double}){end}|(?<t>(?:{v.Triple})) (?:{v.TyreWear})"));
            RaceRegexes[lang] = made;
            return made;
        }
    }

    /// <summary>A number as said: digits, or a number word of the language ("twenty").</summary>
    private static int? NumberWord(string said, string lang)
    {
        if (int.TryParse(said, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return n;
        if (!JackVocabulary.TryGetValue(lang, out var j)) return null;
        for (int i = 0; i < j.Numbers.Length; i++)
            if (j.Numbers[i].Split('|').Contains(said)) return i + 1;
        return null;
    }

    /// <summary>What the sentence tells Carlo about the race, or null when it tells nothing (or asks, or is about a coach).</summary>
    private static RaceFacts? RaceFactsIn(string heard, int words, string lang)
    {
        lang = Base(lang);
        if (!RaceVocabulary.TryGetValue(lang, out var v) || words > MaxJackWords) return null;
        if (HasQuestionMark(heard) || lang == "ja" && Regex.IsMatch(Normalize(heard), @"(ですか|ますか|なの|でしょうか)$")) return null;
        if (JackVocabulary.TryGetValue(lang, out var j) && j.Veto.IsMatch(Normalize(heard))) return null;
        // The decimal point kept: Normalize makes "1.5" two numbers
        string text = Normalize(Regex.Replace(heard, @"(\d)[.,](\d)", "$1 point $2"));
        var (lengthRe, lapRe, fuelTimes, wearTimes, fuelWords, wearWords) = RaceRegexFor(lang, v);

        int? laps = null, minutes = null;
        if (v.Context.IsMatch(text))
        {
            if (v.HourAndHalf?.IsMatch(text) == true) minutes = 90;
            else if (v.HalfHour?.IsMatch(text) == true) minutes = 30;
            else if (lang == "ko" && Regex.Match(text, @"(한|두|세|네) ?시간") is { Success: true } koHours)
                minutes = 60 * (Array.IndexOf(new[] { "한", "두", "세", "네" }, koHours.Groups[1].Value) + 1);
            foreach (Match m in lengthRe.Matches(text))
            {
                // A lap number in the weather ("rain around lap 12") is no length
                if (lapRe.Match(text) is { Success: true } wl && m.Index >= wl.Index && m.Index < wl.Index + wl.Length) continue;
                if (NumberWord(m.Groups["n"].Value, lang) is not int n || n <= 0) continue;
                string unit = m.Groups["u"].Value;
                float tenths = m.Groups["d"].Success ? int.Parse(m.Groups["d"].Value) / 10f : 0f;
                if (Regex.IsMatch(unit, $"^({v.Laps})$")) laps = n;
                else if (Regex.IsMatch(unit, $"^({v.Hours})$")) minutes = (int)MathF.Round((n + tenths) * 60);
                else minutes = n;
                break;
            }
            if (lang == "en" && minutes == null && Regex.IsMatch(text, @"\ban hour\b")) minutes = 60;
        }
        if (laps is > 500 || minutes is > 1440) { laps = null; minutes = null; }

        int? stops = null;
        bool? tyres = null;
        if (v.NoStops.IsMatch(text)) stops = 0;
        else if (v.Stops.Match(text) is { Success: true } sm)
        {
            stops = 1;
            if (v.Twice?.IsMatch(text) == true) stops = 2;
            else if (lang == "ja" && Regex.Match(text, @"(?:([1-4])回(?:の)?(?:義務|必須)?(?:ピットストップ|ピットイン|ピット)|(?:義務|必須)(?:ピットストップ|ピットイン|ピット)(?:は|が)?([1-4])回)") is { Success: true } count)
                stops = int.Parse(count.Groups[1].Success ? count.Groups[1].Value : count.Groups[2].Value);
            else
            {
                var before = text[..sm.Index].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var w in before.TakeLast(2).Reverse())
                    if (NumberWord(w, lang) is int n and >= 1 and <= 4) { stops = n; break; }
            }
        }
        if (v.TyreChange.IsMatch(text)) tyres = true;

        bool? refuel = v.NoRefuel.IsMatch(text) ? false : v.Refuel.IsMatch(text) ? true : null;

        WeatherForecast? weather = v.Dry.IsMatch(text) ? WeatherForecast.Dry
            : v.Drying.IsMatch(text) ? WeatherForecast.DryingExpected
            : v.Rain.IsMatch(text) ? WeatherForecast.RainExpected
            : v.Wet.IsMatch(text) ? WeatherForecast.Wet
            : null;
        int? weatherLap = weather is WeatherForecast.RainExpected or WeatherForecast.DryingExpected
                          && lapRe.Match(text) is { Success: true } lm ? NumberWord(lm.Groups["n"].Value, lang) : null;

        float? fuel = Multiplier(text, fuelTimes, fuelWords), wear = Multiplier(text, wearTimes, wearWords);

        var facts = new RaceFacts
        {
            Laps = laps, Minutes = minutes, MandatoryStops = stops, TyreChange = tyres, Refuelling = refuel,
            Weather = weather, WeatherLap = weatherLap, FuelMultiplier = fuel, TyreWearMultiplier = wear,
        };
        return facts.Any ? facts : null;
    }

    /// <summary>"Double fuel" is 2, "triple tyre wear" 3, "fuel 1.5 times" 1.5; null when none is said.</summary>
    private static float? Multiplier(string text, Regex times, Regex words)
    {
        if (times.Match(text) is { Success: true } m && m.Groups["n"].Success)
        {
            float value = int.Parse(m.Groups["n"].Value) + (m.Groups["d"].Success ? int.Parse(m.Groups["d"].Value) / 10f : 0f);
            return value <= 7f ? value : null;
        }
        if (words.Match(text) is { Success: true } w) return w.Groups["t"].Success ? 3f : 2f;
        return null;
    }
}
