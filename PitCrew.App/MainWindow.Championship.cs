using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// De bouwer in het Championship-tabblad van het dashboard: het AI-veld samenstellen,
/// custom_ai_drivers.xml wegschrijven en een kampioenschap starten. Tot 27 okt 2026 was
/// het tab 6 van de instellingenlade; het is iets wat je doet, geen instelling, dus het
/// staat nu naast de stand.
///
/// De rekenkant zit in PitCrewSharp.Core.Championship - dat is dezelfde motor
/// die vroeger in AMS2AIManager zat. Hier staat alleen scherm en bediening.
///
/// Eigen partial, want MainWindow.xaml.cs is al ruim elfduizend regels.
/// </summary>
public partial class MainWindow
{
    private ChampionshipEngine? _champEngine;
    private readonly ObservableCollection<Driver> _champDrivers = new();
    private readonly ObservableCollection<SeasonRound> _champCalendar = new();
    private bool _champTabReady;
    private string _champSeasonId = string.Empty;
    // Preserve Linux-captured pending rounds when opening and saving the shared season format.
    private List<PendingChampionshipRound> _champPendingRounds = new();
    private string _champPendingRoundsPath = "";

    /// <summary>Het id dat de server aan dit seizoen gaf; nul zolang het niet is aangemeld.</summary>
    private int _champServerSeasonId;

    /// <summary>Voorkomt dat dezelfde uitslag twee keer verwerkt wordt: AMS2 blijft
    /// na de finish tikken. Gaat terug op false bij de volgende sessiestart.</summary>
    private bool _champRoundCaptured;

    /// <summary>
    /// Waar het lopende kampioenschap bewaard wordt: naast de andere gegevens van
    /// deze gebruiker, zodat twee accounts op een pc elkaars seizoen niet overschrijven.
    /// Afgeleid van het pad van de inloggegevens, dus het volgt automatisch mee als
    /// er van gebruiker gewisseld wordt.
    /// </summary>
    private string ChampStatePath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(_credentialsPath) ?? _pitcrewFolder,
        "championship.json");

    private int ChampLevel => (int)Math.Round(ChampLevelSlider?.Value ?? 5);

    /// <summary>
    /// De banenlijst voor de keuzelijst in de kalender. Publiek omdat de
    /// bewerkcel er vanuit de XAML aan bindt; de catalogus komt uit een
    /// databestand en kan daar niet zelf staan.
    /// </summary>
    public IReadOnlyList<TrackVariation> ChampTracks { get; } = TrackDatabase.All
        .OrderBy(t => t.Display, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>Van de stand naar de bouwer; die wordt gevuld zodra hij voor het eerst open gaat.</summary>
    private void ChampSetupButton_Click(object sender, RoutedEventArgs e) => ShowChampBuilder(true);

    private void ChampStandingsButton_Click(object sender, RoutedEventArgs e) => ShowChampBuilder(false);

    private void ShowChampBuilder(bool builder)
    {
        LogAction("ChampView", builder ? "Builder" : "Standings");
        if (builder) InitChampionshipTab();
        ChampBuilderPanel.Visibility = builder ? Visibility.Visible : Visibility.Collapsed;
        ChampStandingsPanel.Visibility = builder ? Visibility.Collapsed : Visibility.Visible;
        ChampSetupButton.Visibility = builder ? Visibility.Collapsed : Visibility.Visible;
        ChampStandingsButton.Visibility = builder ? Visibility.Visible : Visibility.Collapsed;
        ChampRefreshButton.Visibility = builder ? Visibility.Collapsed : Visibility.Visible;
        DashScroll6.ScrollToTop();
        if (builder) Dispatcher.BeginInvoke(RestoreChampColumnWidths, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The calendar and field grids work out their columns while the builder is still hidden (since 27 October 2026 it sits
    /// behind a button in the dashboard), at no width, and keep them: every column was a sliver of 20 pixels ("Ro Cir La
    /// Mi", 30 October 2026). Giving each column its width again once the grid is laid out makes it measure them anew.
    /// </summary>
    private void RestoreChampColumnWidths()
    {
        foreach (var grid in new[] { ChampCalendarGrid, ChampDriverGrid })
        {
            foreach (var column in grid.Columns)
            {
                var width = column.Width;
                column.Width = 0;
                column.Width = width;
            }
            grid.UpdateLayout();
        }
    }

    /// <summary>Eenmalig vullen zodra de bouwer voor het eerst geopend wordt.</summary>
    private void InitChampionshipTab()
    {
        if (_champTabReady) return;
        _champTabReady = true;

        try
        {
            ChampDriverGrid.ItemsSource = _champDrivers;
            InitAssettoCorsaAi();

            var classes = VehicleClasses.All
                .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            ChampClassCombo.ItemsSource = classes;
            ChampClassCombo.DisplayMemberPath = nameof(VehicleClass.DisplayName);
            if (classes.Count > 0) ChampClassCombo.SelectedIndex = 0;

            ChampCalendarGrid.ItemsSource = _champCalendar;
            SyncCalendarLength();
            UpdateDriverCountHint();

            ChampLevelLabel.Text = ChampLevel.ToString(CultureInfo.InvariantCulture);

            // Een lopend kampioenschap komt terug zoals het was; pas als er geen
            // bewaard seizoen is, begin je met een leeg tabblad.
            if (TryRestoreChampState())
            {
                var done = Math.Max(_champEngine!.CurrentRound - 1, 0);
                var champion = _champEngine.IsFinished
                    ? _champEngine.Drivers.OrderByDescending(d => d.ChampionshipPoints).ThenByDescending(d => d.RaceWins).FirstOrDefault()
                    : null;
                ChampStatus(champion != null
                    ? L.Get("ui.champ.season_finished", _champCalendar.Count, champion.Name, champion.ChampionshipPoints)
                    : L.Get("ui.champ.restored", _champEngine.Drivers.Count, done, _champCalendar.Count));
                LogAction("ChampRestored", $"R{_champEngine.CurrentRound} {_champSeasonId}");
            }
            else
            {
                ChampStatus(TrackDatabase.All.Count > 0
                    ? L.Get("ui.champ.pick_class_hint")
                    : L.Get("ui.champ.catalogue_empty"));
            }
            LoadCareer();
        }
        catch (Exception ex)
        {
            LogAction("ChampInitError", ex.Message);
            ChampStatus(L.Get("ui.champ.tab_error", ex.Message));
        }
    }

    private void ChampStatus(string message)
    {
        if (ChampStatusLabel != null) ChampStatusLabel.Text = message;
    }

    private VehicleClass? SelectedChampClass => ChampClassCombo?.SelectedItem as VehicleClass;

    /// <summary>
    /// De klasse waar het lopende kampioenschap in rijdt.
    ///
    /// Uitdrukkelijk niet die van het keuzevak. Dat vak wordt pas gevuld als
    /// het tabblad in de lade een keer geopend is - en wie na een race alleen
    /// het spel heeft aangeraakt, heeft dat nooit gedaan. Bovendien kan er een
    /// andere klasse in staan omdat er net een volgend kampioenschap wordt
    /// samengesteld. Na een race telt dus alleen wat de motor draait.
    ///
    /// Het vak blijft de terugval voor het geval de klassenaam niet in de
    /// catalogus voorkomt.
    /// </summary>
    private VehicleClass? RunningChampClass =>
        (_champEngine is { } engine
            ? VehicleClasses.FindByFileName(engine.VehicleClassName)
            : null)
        ?? SelectedChampClass;

    private void ChampClass_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_champTabReady) return;
        ChampFieldHeader.Text = SelectedChampClass is { } c
            ? L.Get("ui.champ.field_header", c.DisplayName)
            : L.Get("ui.champ.field");
        UpdateDriverCountHint();
    }

    private void ChampLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ChampLevelLabel != null)
            ChampLevelLabel.Text = ChampLevel.ToString(CultureInfo.InvariantCulture);
    }

    // ─── Veld genereren ───────────────────────────────────────────────────

    private void ChampGenerate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SelectedChampClass is not { } vehicleClass)
            {
                ChampStatus(L.Get("ui.champ.pick_class_first"));
                return;
            }

            var rounds = ParseRounds();
            SyncCalendarLength();

            var wanted = ParseDriverCount();
            // The field in the player's language: 30 drivers per language, same archetypes.
            var drivers = ChampionshipEngine.GenerateField(L.Lang, wanted, ChampLevel, Random.Shared);

            // De kalender uit het raster, niet een nieuwe willekeurige: wat hier
            // gekozen is blijft staan. Dezelfde objecten, zodat een baan die
            // later uit AMS2 herkend wordt meteen in beide zichtbaar is.
            _champEngine = new ChampionshipEngine(vehicleClass.FileName, drivers)
            {
                Calendar = _champCalendar.ToList(),
            };
            _champSeasonId = Guid.NewGuid().ToString("N");
            // A new season is not on the server yet. The id of the previous one stayed here, and the first round of the
            // next career season went into the previous season (October 2026: Kart Rental R1 in GT1, Kart GX390 in Kart Rental).
            _champServerSeasonId = 0;
            _champRestoredLevel = ChampLevel;

            RefreshChampGrid();
            var planned = _champCalendar.Count(r => !string.IsNullOrWhiteSpace(r.TrackKey));
            ChampStatus(L.Get(planned < rounds ? "ui.champ.generated_pending" : "ui.champ.generated_ready",
                              drivers.Count, ChampLevel, rounds, planned));
            SaveChampState();
            LogAction("ChampGenerate", $"{vehicleClass.FileName} level {ChampLevel}");
        }
        catch (Exception ex)
        {
            LogAction("ChampGenerateError", ex.Message);
            ChampStatus(L.Get("ui.champ.generate_failed", ex.Message));
        }
    }

    private int ParseRounds()
    {
        var raw = ChampRoundsBox?.Text?.Trim() ?? "10";
        return int.TryParse(raw, out var n) && n is >= 1 and <= 40 ? n : 10;
    }

    /// <summary>Hoeveel AI-coureurs er op de grid komen. Meer dan er in de
    /// startgrid zitten kan niet, minder is prima.</summary>
    private int ParseDriverCount()
    {
        var raw = ChampDriversBox?.Text?.Trim() ?? "24";
        var wanted = int.TryParse(raw, out var n) ? n : 24;
        return Math.Clamp(wanted, 2, SeedFieldSize);
    }

    /// <summary>De startgrid van SeedData: dertig Nederlandse coureurs.</summary>
    private static readonly int SeedFieldSize = SeedData.GetInitialDrivers("nl").Count;

    private void ChampDrivers_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_champTabReady) return;
        try { UpdateDriverCountHint(); }
        catch (Exception ex) { LogAction("ChampDriverCountError", ex.Message); }
    }

    /// <summary>
    /// Zegt naast het invoervak waar de grens ligt. Die ligt bij de klasse: AMS2
    /// koppelt elke coureur aan een eigen livery, dus meer coureurs dan de klasse
    /// auto's heeft levert er alsnog maar zoveel op.
    /// </summary>
    private void UpdateDriverCountHint()
    {
        if (ChampDriversHint == null) return;

        var wanted = ParseDriverCount();
        var liveries = SelectedChampClass is { } cls
            ? LiveryDatabase.GetLiveries(cls.FileName).Count
            : 0;

        if (liveries == 0)
        {
            ChampDriversHint.Text = L.Get("ui.champ.drivers_max", SeedFieldSize);
            return;
        }

        ChampDriversHint.Text = wanted > liveries
            ? L.Get("ui.champ.class_has_cars", SelectedChampClass!.DisplayName, liveries)
            : L.Get("ui.champ.drivers_max", Math.Min(SeedFieldSize, liveries));
    }

    // ─── Kalender ─────────────────────────────────────────────────────────

    /// <summary>
    /// Laat het aantal rondes in de kalender gelijklopen met het ingevulde
    /// aantal. Bestaande rondes blijven staan met de baan die er al bij hoort -
    /// wie het aantal even ophoogt en weer verlaagt, raakt zijn keuzes niet
    /// kwijt zolang de ronde bestaat.
    /// </summary>
    private void SyncCalendarLength()
    {
        var wanted = ParseRounds();

        while (_champCalendar.Count > wanted)
            _champCalendar.RemoveAt(_champCalendar.Count - 1);

        while (_champCalendar.Count < wanted)
            _champCalendar.Add(new SeasonRound { RoundNumber = _champCalendar.Count + 1 });

        // Hernummeren, want verwijderen kan gaten laten als er ooit tussenuit gaat.
        for (var i = 0; i < _champCalendar.Count; i++)
            _champCalendar[i].RoundNumber = i + 1;

        ChampCalendarGrid?.Items.Refresh();
    }

    private void ChampRounds_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_champTabReady) return;
        try { SyncCalendarLength(); }
        catch (Exception ex) { LogAction("ChampCalendarError", ex.Message); }
    }

    private void ChampFillCalendar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SyncCalendarLength();

            // Alleen lege rondes vullen: een gekozen of herkende baan blijft staan.
            var taken = _champCalendar
                .Where(r => !string.IsNullOrWhiteSpace(r.TrackKey))
                .Select(r => r.TrackKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var pool = TrackDatabase.All
                .Select(t => t.Key)
                .Where(k => !taken.Contains(k))
                .OrderBy(_ => Random.Shared.Next())
                .ToList();

            if (pool.Count == 0)
            {
                ChampStatus(L.Get("ui.champ.no_tracks"));
                return;
            }

            var filled = 0;
            foreach (var round in _champCalendar)
            {
                if (!string.IsNullOrWhiteSpace(round.TrackKey)) continue;
                round.TrackKey = pool[filled % pool.Count];
                round.TrackSource = RoundTrackSource.Random;
                filled++;
            }

            ChampCalendarGrid.Items.Refresh();
            SaveChampState();
            ChampStatus(filled > 0
                ? L.Get("ui.champ.filled", filled)
                : L.Get("ui.champ.all_set"));
            LogAction("ChampCalendarFill", filled.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            LogAction("ChampCalendarError", ex.Message);
            ChampStatus(L.Get("ui.champ.fill_failed", ex.Message));
        }
    }

    private void ChampClearCalendar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var round in _champCalendar)
            {
                round.TrackKey = string.Empty;
                round.TrackSource = RoundTrackSource.Unset;
            }
            ChampCalendarGrid.Items.Refresh();
            SaveChampState();
            ChampStatus(L.Get("ui.champ.cleared"));
        }
        catch (Exception ex) { LogAction("ChampCalendarError", ex.Message); }
    }

    /// <summary>Herkent PitCrew dit spel als Automobilista 2?</summary>
    private static bool IsAms2(string? gameName) =>
        gameName != null
        && (gameName.Contains("Automobilista", StringComparison.OrdinalIgnoreCase)
            || gameName.Contains("AMS2", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Neemt over welk circuit AMS2 draait zodra daar een sessie begint.
    ///
    /// Dit is de andere helft van de kalender: wie in het spel zelf een
    /// kampioenschap samenstelt, hoeft hem hier niet over te tikken. Wordt de
    /// baan niet herkend - de layout is niet eenduidig, of AMS2 noemt hem
    /// anders dan de catalogus - dan blijft de ronde leeg en kiest de gebruiker
    /// zelf. Een verkeerd circuit stil invullen is erger dan een leeg vakje.
    ///
    /// Alleen voor AMS2. PitCrew leest meer spellen, en die hebben hun eigen
    /// baannamen: Assetto Corsa meldt "mugello" en "ks_brands_hatch", wat in
    /// een AMS2-catalogus niets te zoeken heeft. Een kampioenschap hoort sowieso
    /// bij AMS2, want het draait om custom_ai_drivers.xml.
    ///
    /// Een ronde die de speler zelf heeft gekozen wordt niet overschreven.
    /// </summary>
    private void ChampNoteTrackFromGame(string? trackName, string? trackVariation,
                                        string? carClass, string? gameName)
    {
        try
        {
            if (!IsAms2(gameName)) return;
            if (_champEngine == null || _champCalendar.Count == 0) return;

            var round = _champCalendar
                .FirstOrDefault(r => r.RoundNumber == _champEngine.CurrentRound);

            ChampWarnIfWrongClass(round, carClass, trackName, trackVariation);

            if (round == null || round.TrackSource == RoundTrackSource.Chosen) return;

            var match = TrackDatabase.Match(trackName, trackVariation);
            if (match == null)
            {
                LogAction("ChampTrackUnmatched", $"{trackName} / {trackVariation}");
                return;
            }
            if (round.TrackKey == match.Key) return;

            round.TrackKey = match.Key;
            round.TrackSource = RoundTrackSource.Detected;
            Dispatcher.Invoke(() =>
            {
                ChampCalendarGrid?.Items.Refresh();
                ChampStatus(L.Get("ui.champ.round_recognised", round.RoundNumber, match.Display));
            });
            SaveChampState();
            LogAction("ChampTrackDetected", $"R{round.RoundNumber} {match.Key}");
        }
        catch (Exception ex)
        {
            LogAction("ChampTrackDetectError", ex.Message);
        }
    }

    /// <summary>
    /// Zegt het als je in een andere auto zit dan waarvoor het veld is
    /// weggeschreven.
    ///
    /// custom_ai_drivers.xml hoort bij één klasse en heet ernaar. Rijd je een
    /// andere, dan leest AMS2 dat bestand niet - en dat is van binnenuit niet
    /// te zien: het spel zegt niets en PitCrew zag het tot nu toe ook niet. Dat
    /// is precies de valkuil bij klassen die op elkaar lijken, zoals Formula
    /// Vee en Formula Vee Gen2, die elk hun eigen bestand hebben.
    ///
    /// Ams2Verification lag hier al klaar sinds de overzet uit AMS2AIManager en
    /// werd door niets aangeroepen. Het waarschuwt alleen bij een DUIDELIJKE
    /// afwijking; ontbrekende informatie is geen mismatch.
    /// </summary>
    private void ChampWarnIfWrongClass(SeasonRound? round, string? carClass,
                                       string? trackName, string? trackVariation)
    {
        if (_champEngine == null) return;

        var result = Ams2Verification.Verify(
            _champEngine.VehicleClassName, round,
            carClass ?? string.Empty,
            trackName ?? string.Empty,
            trackVariation ?? string.Empty);

        if (result.LooksOk) return;

        var expected = VehicleClasses.FindByFileName(_champEngine.VehicleClassName)?.DisplayName
                       ?? _champEngine.VehicleClassName;
        Dispatcher.Invoke(() => ChampStatus(
            L.Get("ui.champ.class_mismatch", carClass, expected, _champEngine.VehicleClassName)));
        LogAction("ChampClassMismatch", result.Summary);
    }

    private void RefreshChampGrid()
    {
        _champDrivers.Clear();
        if (_champEngine == null) return;
        foreach (var d in _champEngine.Drivers) _champDrivers.Add(d);
        ChampDriverGrid.Items.Refresh();
    }

    // ─── Naar de spelmap ──────────────────────────────────────────────────

    private void ChampExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_champEngine == null || SelectedChampClass is not { } vehicleClass)
            {
                ChampStatus(L.Get("ui.champ.generate_first"));
                return;
            }

            var outcome = ExportFieldToGame(vehicleClass);
            ChampStatus(outcome.Message);
        }
        catch (Exception ex)
        {
            LogAction("ChampExportError", ex.Message);
            ChampStatus(L.Get("ui.champ.export_failed", ex.Message));
        }
    }

    /// <summary>Wat er van een export terechtkwam.</summary>
    private readonly record struct ExportOutcome(bool Ok, string Message);

    /// <summary>
    /// Schrijft het huidige veld naar custom_ai_drivers.xml in de spelmap.
    ///
    /// Apart van de knop, want dit moet ook ná elke race gebeuren. De motor past
    /// dan vorm, moraal en het niveau van het hele veld aan op hoe jij reed, en
    /// zolang dat alleen in het geheugen staat merkt het spel er niets van: je
    /// rijdt de volgende race tegen precies dezelfde AI als de vorige.
    /// </summary>
    private ExportOutcome ExportFieldToGame(VehicleClass vehicleClass)
    {
        if (_champEngine == null) return new ExportOutcome(false, L.Get("ui.champ.export_no_champ"));

        try
        {
            var dir = Ams2Install.CustomAiDriversDir();
            if (dir == null)
            {
                return new ExportOutcome(false, L.Get("ui.champ.export_no_install"));
            }

            // AMS2 koppelt een coureur aan een auto via livery_name, exact en
            // hoofdlettergevoelig. Staat daar een naam die het spel niet kent, dan
            // wordt die coureur overgeslagen - zonder melding, in het spel noch hier.
            // Dus liever niets wegschrijven dan een bestand dat genegeerd wordt.
            var liveries = LiveryDatabase.GetLiveries(vehicleClass.FileName);
            if (liveries.Count == 0)
            {
                LogAction("ChampExportNoLiveries", vehicleClass.FileName);
                return new ExportOutcome(false, L.Get("ui.champ.export_no_liveries", vehicleClass.DisplayName));
            }

            // De skills die weggeschreven worden zijn inclusief vormruis, moraal en
            // de DNF-nasleep; dat is precies wat de AI in de race krijgt. Twee
            // coureurs op dezelfde livery levert er maar een op in het spel, dus
            // het veld wordt ingekort tot wat de klasse aan auto's heeft.
            var snapshot = _champEngine.BuildGameField(RunningChampLevel, liveries, out var dropped);

            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{vehicleClass.FileName}.xml");
            XmlExporter.Export(snapshot, path);

            LogAction("ChampExport", $"{path} ({snapshot.Count} coureurs, {dropped} afgevallen)");
            return new ExportOutcome(true, dropped > 0
                ? L.Get("ui.champ.exported_dropped", snapshot.Count, path, dropped, vehicleClass.DisplayName, liveries.Count)
                : L.Get("ui.champ.exported", snapshot.Count, path));
        }
        catch (Exception ex)
        {
            LogAction("ChampExportError", ex.Message);
            return new ExportOutcome(false, L.Get("ui.champ.export_failed", ex.Message));
        }
    }

    // ─── Kampioenschap starten ────────────────────────────────────────────

    private async void ChampStart_Click(object sender, RoutedEventArgs e)
    {
        // async void: alles opvangen, anders valt het proces om.
        try
        {
            if (_champEngine == null || SelectedChampClass is not { } vehicleClass)
            {
                ChampStatus(L.Get("ui.champ.generate_first"));
                return;
            }
            if (!_apiClient.IsLoggedIn)
            {
                ChampStatus(L.Get("ui.champ.login_first"));
                return;
            }

            ChampStartButton.IsEnabled = false;
            ChampStatus(L.Get("ui.champ.registering"));

            if (await RegisterSeasonAsync(vehicleClass) is { } book)
            {
                ChampStatus(L.Get(book ? "ui.champ.registered_book" : "ui.champ.registered_nobook"));
                LogAction("ChampStart", _champSeasonId);
            }
            else
            {
                ChampStatus(L.Get("ui.champ.register_failed_local"));
            }
        }
        catch (Exception ex)
        {
            LogAction("ChampStartError", ex.Message);
            ChampStatus(L.Get("ui.champ.register_failed", ex.Message));
        }
        finally
        {
            if (ChampStartButton != null) ChampStartButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Registers the season with the server and opens its books: the Start button's work, and a career season's when it
    /// begins. Null when the season could not be registered, else whether the title book opened.
    /// </summary>
    private async Task<bool?> RegisterSeasonAsync(VehicleClass vehicleClass)
    {
        if (_champEngine == null || !await PushSeasonAsync(vehicleClass)) return null;
        var book = await PushTitleBookAsync(vehicleClass);
        await PushRaceBookAsync(vehicleClass, _champEngine.CurrentRound);
        SaveChampState();
        return book;
    }

    /// <summary>
    /// Looks up the server's id of this season by the season's own id and keeps it; 0 when the server does not have it.
    ///
    /// From 8 to 24 October 2026 the app could not read the id the server answered (see LeaderboardText in
    /// MainWindow.LeaderboardModes.cs): a season started then was registered but saved here with 0, so its rounds never
    /// went up and its books stayed at round 0 for everyone. Not found means never started, and nothing is created for it.
    /// </summary>
    private async Task<int> LookUpServerSeasonIdAsync()
    {
        var body = await _apiClient.GetJsonAsync("/api/championship/seasons");
        if (body is not { } root || !root.TryGetProperty("seasons", out var seasons)
            || seasons.ValueKind != JsonValueKind.Array)
            return 0;

        foreach (var season in seasons.EnumerateArray())
        {
            if (Str(season, "external_ref") != _champSeasonId || Int(season, "id") is not (var id and > 0)) continue;
            LogAction("ChampServerSeason", $"found {id}");
            _champServerSeasonId = id;
            SaveChampState();
            return id;
        }
        return 0;
    }

    /// <summary>
    /// Meldt het seizoen aan bij de server, of werkt het bij.
    ///
    /// Dezelfde aanroep voor beide: de server herkent het seizoen aan
    /// external_ref en vervangt de stand door wat hier staat. Na een gereden
    /// ronde gaan de echte punten mee - bij het aanmelden zijn die nul, maar
    /// die nul hoort uit de coureurs te komen en niet hard in de code te staan,
    /// anders wist een herhaalde aanmelding de stand.
    ///
    /// Onthoudt het season_id dat terugkomt: daar gaan de rondes naartoe.
    /// </summary>
    private async Task<bool> PushSeasonAsync(VehicleClass vehicleClass)
    {
        if (_champEngine == null || !_apiClient.IsLoggedIn) return false;
        try
        {
            var racesDone = Math.Max(_champEngine.CurrentRound - 1, 0);

            var veld = _champEngine.Drivers.Select(d => (object)new
            {
                driver_ref = d.Id.ToString(CultureInfo.InvariantCulture),
                name = d.Name,
                country = d.Country,
                language = SeedData.LanguageOfCountry(d.Country) ?? L.Lang,
                points = d.ChampionshipPoints,
                races = racesDone,
                wins = d.RaceWins,
                podiums = d.Podiums,
                dnfs = d.DnfCount,
                skill = d.RaceSkill,
                morale = d.CurrentMorale,
                is_player = false,
            }).ToList();

            // De speler hoort in de stand. Hij reed de races, hij pakte de
            // punten - maar er ging alleen AI naar de server, dus stond hij
            // nergens in het overzicht. De kolom is_player lag er al voor klaar.
            var ik = _champEngine.Player;
            if (ik.Races > 0 || ik.ChampionshipPoints > 0)
            {
                veld.Add(new
                {
                    driver_ref = PlayerRef,
                    name = PlayerName,
                    country = (string?)null,
                    points = ik.ChampionshipPoints,
                    races = ik.Races,
                    wins = ik.Wins,
                    podiums = ik.Podiums,
                    dnfs = ik.DnfCount,
                    skill = ik.Rating,
                    morale = 1f,
                    is_player = true,
                });
            }

            var payload = new
            {
                external_ref = _champSeasonId,
                name = vehicleClass.DisplayName,
                vehicle_class = vehicleClass.FileName,
                current_round = _champEngine.CurrentRound,
                total_rounds = _champEngine.Calendar.Count,
                difficulty_level = RunningChampLevel,
                drivers = veld,
            };

            var (ok, body) = await _apiClient.PostJsonAsync("/api/championship/seasons", payload);
            if (!ok)
            {
                LogAction("ChampSeasonPushError",
                          body is { } err ? Str(err, "error", "onbekende fout") : "geen antwoord");
                return false;
            }

            // The server knows the season by its external_ref, so its answer is the right id even when the one saved here
            // belonged to a previous season. Saved at once: the startup sync does not save the state itself.
            if (body is { } b && Int(b, "season_id") is var id and > 0 && id != _champServerSeasonId)
            {
                LogAction("ChampServerSeason", $"{_champServerSeasonId} -> {id}");
                _champServerSeasonId = id;
                SaveChampState();
            }
            return true;
        }
        catch (Exception ex)
        {
            LogAction("ChampSeasonPushError", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Waaronder de speler in de uitslag staat.
    ///
    /// De AI-coureurs gebruiken hun eigen nummer; de speler heeft er geen, dus
    /// een vaste sleutel. Nul zou kunnen - zo heet hij intern - maar dan is in
    /// de database niet te zien dat het om een mens gaat.
    /// </summary>
    private const string PlayerRef = "player";

    /// <summary>De naam waaronder de speler in de stand komt.</summary>
    private string PlayerName
    {
        get
        {
            var eigen = _champEngine?.Player.Name;
            if (!string.IsNullOrWhiteSpace(eigen) && eigen != "Speler") return eigen!;
            return string.IsNullOrWhiteSpace(_apiClient.Username) ? "Speler" : _apiClient.Username;
        }
    }

    /// <summary>
    /// Zet de speler alsnog in de uitslagen van rondes die hij wél reed.
    ///
    /// Tot kort geleden ging alleen het AI-veld naar de server. De stand is met
    /// één aanmelding recht te trekken, maar een uitslag per ronde niet: die
    /// staat er al, zonder de speler erin. Wie zijn eigen kampioenschap opent
    /// ziet dan een race die hij gewonnen heeft en zichzelf er niet in staan.
    ///
    /// Hier wordt dat nagestuurd over dezelfde weg als een gewone race - de
    /// uitslag is een upsert per coureur, dus het AI-veld blijft onaangeroerd.
    /// Wat er nog ontbreekt komt uit het seizoensbestand op deze pc: de
    /// eindklasseringen staan daar op volgorde in FinishHistory.
    ///
    /// Draait bij elke start en doet daarna niets meer: er wordt eerst gekeken
    /// welke rondes de server al met een spelerrij kent.
    /// </summary>
    private async Task RepairPlayerHistoryAsync()
    {
        if (_champEngine is null || !_apiClient.IsLoggedIn) return;
        if (_champServerSeasonId <= 0) return;

        var history = _champEngine.Player.FinishHistory;
        if (history.Count == 0) return;

        try
        {
            var body = await _apiClient.GetJsonAsync(
                $"/api/championship/seasons/{_champServerSeasonId}/rounds");
            if (body is not { } root || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return;

            var rows = results.EnumerateArray().ToList();

            // Welke rondes staan er, en welke daarvan hebben de speler al?
            var gereden = rows.Select(r => Int(r, "round_number"))
                              .Where(n => n > 0).Distinct().OrderBy(n => n).ToList();
            var metSpeler = rows.Where(r => Str(r, "driver_ref") == PlayerRef)
                                .Select(r => Int(r, "round_number")).ToHashSet();

            // De eindklasseringen staan op volgorde van rijden, en dat is hier
            // de volgorde van de rondes die uitslagen hebben.
            var ontbreekt = gereden.Select((ronde, i) => (Ronde: ronde, Index: i))
                                   .Where(x => x.Index < history.Count
                                               && !metSpeler.Contains(x.Ronde))
                                   .ToList();
            if (ontbreekt.Count == 0) return;

            var hersteld = 0;
            foreach (var (ronde, index) in ontbreekt)
            {
                var positie = history[index];
                var dnf = positie <= 0;

                var payload = new
                {
                    round_number = ronde,
                    results = new[]
                    {
                        new
                        {
                            driver_ref = PlayerRef,
                            name = PlayerName,
                            finish_position = dnf ? (int?)null : positie,
                            dnf,
                            points_awarded = dnf ? 0 : ChampionshipEngine.PointsFor(positie),
                        },
                    },
                };

                var (ok, antwoord) = await _apiClient.PostJsonAsync(
                    $"/api/championship/seasons/{_champServerSeasonId}/rounds", payload);
                if (ok) hersteld++;
                else
                    LogAction("ChampHistoryRepairError",
                              antwoord is { } a ? Str(a, "error", "onbekende fout") : "geen antwoord");
            }

            if (hersteld > 0)
                LogAction("ChampHistoryRepaired",
                          $"speler toegevoegd aan ronde "
                          + string.Join(", ", ontbreekt.Take(hersteld).Select(x => x.Ronde)));
        }
        catch (Exception ex)
        {
            LogAction("ChampHistoryRepairError", ex.Message);
        }
    }

    /// <summary>
    /// Meldt het hele coureursbestand aan, niet alleen wie nu rijdt.
    ///
    /// Een kampioenschap pakt er vierentwintig van de dertig. Die andere zes
    /// bestaan ook: ze trainen, ze werken, ze kijken naar wat de anderen doen.
    /// Zonder deze aanmelding hadden alleen de coureurs met een stoeltje een
    /// account en kwam de rest nooit in de tijdlijn voor.
    ///
    /// Rol en achtergrond gaan mee, want daar praten ze mee.
    /// </summary>
    private async Task PushRosterAsync()
    {
        if (!_apiClient.IsLoggedIn) return;

        try
        {
            // The whole roster of the language this season was made in (the drivers' country says which).
            var seasonLang = SeedData.LanguageOfCountry(_champEngine?.Drivers.FirstOrDefault()?.Country) ?? L.Lang;
            var iedereen = SeedData.GetInitialDrivers(seasonLang);
            if (iedereen.Count == 0) return;

            var payload = new
            {
                drivers = iedereen.Select(d => new
                {
                    name = d.Name,
                    country = d.Country,
                    language = SeedData.LanguageOfCountry(d.Country) ?? seasonLang,
                    title_role = d.TitleRole,
                    backstory = d.Backstory,
                }).ToList(),
            };

            var (ok, body) = await _apiClient.PostJsonAsync(
                "/api/championship/roster", payload);
            LogAction(ok ? "ChampRosterPushed" : "ChampRosterError",
                      ok ? $"{iedereen.Count} coureurs"
                         : body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
        }
        catch (Exception ex)
        {
            LogAction("ChampRosterError", ex.Message);
        }
    }

    /// <summary>Hoe een ronde als losse race heet bij de weddenschappen.</summary>
    private string RaceRef(int round) =>
        $"{_champSeasonId}-r{round.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Opent het weddenschapsboek voor één ronde, of prijst het opnieuw.
    ///
    /// Hoort meteen na het wegschrijven van custom_ai_drivers.xml: de skills
    /// die hier meegaan zijn dan precies die de AI ook echt gekregen heeft, en
    /// daar rekent de server zijn quotering op.
    ///
    /// Staan er al weddenschappen open, dan weigert de server te herprijzen.
    /// Dat is geen fout maar de bedoeling - een quotering waar geld op staat
    /// mag niet meer bewegen.
    /// </summary>
    private async Task<bool> PushRaceBookAsync(VehicleClass vehicleClass, int round)
    {
        if (_champEngine is null || !_apiClient.IsLoggedIn) return false;
        if (round <= 0) return false;
        if (_champCalendar.Count > 0 && round > _champCalendar.Count) return false;   // the season is over

        try
        {
            var plan = _champCalendar.FirstOrDefault(r => r.RoundNumber == round);
            var payload = new
            {
                external_ref = RaceRef(round),
                season_name = vehicleClass.DisplayName,
                season_ref = _champSeasonId,
                round_number = round,
                track = plan is { } p && !string.IsNullOrWhiteSpace(p.TrackKey)
                    ? p.TrackDisplay
                    : null,
                car_class = vehicleClass.FileName,
                entrants = _champEngine.Drivers.Select(d => new
                {
                    driver_ref = d.Id.ToString(CultureInfo.InvariantCulture),
                    name = d.Name,
                    skill = d.RaceSkill,
                    volatility = d.Volatility,
                    reliability = d.VehicleReliability,
                    is_player = false,
                }).ToList(),
            };

            var (ok, body) = await _apiClient.PostJsonAsync("/api/betting/races", payload);
            LogAction(ok ? "ChampRaceBookOpen" : "ChampRaceBookSkipped",
                      ok ? $"R{round}"
                         : body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
            return ok;
        }
        catch (Exception ex)
        {
            LogAction("ChampRaceBookError", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Rekent de weddenschappen op één ronde af met de uitslag.
    ///
    /// Zonder dit blijft elke inzet op open staan en komt er nooit geld terug -
    /// ook niet als de speler gewoon gelijk had.
    /// </summary>
    private async Task SettleRaceBookAsync(int round, List<RaceResult> results)
    {
        if (!_apiClient.IsLoggedIn || results.Count == 0) return;

        try
        {
            var raceId = await FindBookIdAsync("/api/betting/races?status=open", "races",
                                               RaceRef(round));
            if (raceId <= 0) return;          // geen boek voor deze ronde; niets te doen

            var payload = new
            {
                results = results.Select(r => new
                {
                    driver_ref = r.DriverId.ToString(CultureInfo.InvariantCulture),
                    finish_position = r.FinishingPosition,
                    dnf = r.Dnf,
                }).ToList(),
            };

            var (ok, body) = await _apiClient.PostJsonAsync(
                $"/api/betting/races/{raceId}/settle", payload);
            LogAction(ok ? "ChampRaceBookSettled" : "ChampRaceBookSettleError",
                      ok ? $"R{round} -> race {raceId}"
                         : body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
        }
        catch (Exception ex)
        {
            LogAction("ChampRaceBookSettleError", ex.Message);
        }
    }

    /// <summary>
    /// Rekent het titelboek af zodra de laatste ronde gereden is.
    ///
    /// Een kampioenschap dat uit is en nooit afgerekend wordt, houdt de inzet
    /// van iedereen vast. Er wordt pas afgerekend als de kalender op is, want
    /// daarvoor is de eindstand nog geen eindstand.
    /// </summary>
    private async Task SettleTitleBookIfFinishedAsync()
    {
        if (_champEngine is null || !_apiClient.IsLoggedIn) return;

        var rounds = _champEngine.Calendar.Count;
        if (rounds <= 0 || _champEngine.CurrentRound <= rounds) return;

        try
        {
            var bookId = await FindBookIdAsync("/api/betting/championships?status=open",
                                               "championships", _champSeasonId);
            if (bookId <= 0) return;

            var ranked = _champEngine.Drivers
                .OrderByDescending(d => d.ChampionshipPoints)
                .ThenByDescending(d => d.RaceWins)
                .Select((d, i) => new
                {
                    driver_ref = d.Id.ToString(CultureInfo.InvariantCulture),
                    position = i + 1,
                })
                .ToList();

            var (ok, body) = await _apiClient.PostJsonAsync(
                $"/api/betting/championships/{bookId}/settle", new { standings = ranked });
            LogAction(ok ? "ChampTitleBookSettled" : "ChampTitleBookSettleError",
                      ok ? $"boek {bookId}"
                         : body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
        }
        catch (Exception ex)
        {
            LogAction("ChampTitleBookSettleError", ex.Message);
        }
    }

    /// <summary>
    /// Closes this season's race books that can no longer be raced: a round that is driven, or one past the calendar.
    ///
    /// Up to and including 0.8.3 the app opened a book for "round 11" right after round 10 of 10. From 8 to 24 October 2026
    /// it could not find its own books (every id read as 0, see LeaderboardText in MainWindow.LeaderboardModes.cs), so a driven
    /// round's book was never settled and stayed open in everyone's Betting tab. Its results are gone by now. The server has
    /// no void call; settling with a result for nobody in the field leaves every entrant without a finish, and the server
    /// voids such bets and refunds the stake.
    /// </summary>
    private async Task VoidDrivenRaceBooksAsync()
    {
        if (_champEngine is null || !_apiClient.IsLoggedIn || string.IsNullOrEmpty(_champSeasonId)) return;
        try
        {
            var body = await _apiClient.GetJsonAsync("/api/betting/races?status=open");
            if (body is not { } root || !root.TryGetProperty("races", out var races)
                || races.ValueKind != JsonValueKind.Array)
                return;

            var prefix = _champSeasonId + "-r";   // RaceRef without the round
            foreach (var race in races.EnumerateArray())
            {
                var reference = Str(race, "external_ref");
                if (!reference.StartsWith(prefix, StringComparison.Ordinal)
                    || !int.TryParse(reference[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var round))
                    continue;

                var calendar = _champEngine.Calendar;
                var driven = calendar.Count > 0
                    ? round > calendar.Count || calendar.FirstOrDefault(r => r.RoundNumber == round) is { Completed: true }
                    : round < _champEngine.CurrentRound;
                if (!driven) continue;

                var raceId = Int(race, "id");
                if (raceId <= 0) continue;
                var (ok, answer) = await _apiClient.PostJsonAsync($"/api/betting/races/{raceId}/settle",
                    new { results = new[] { new { driver_ref = "none", finish_position = (int?)null, dnf = false } } });
                LogAction(ok ? "ChampRaceBookVoided" : "ChampRaceBookVoidError",
                          ok ? $"R{round} (boek {raceId})"
                             : answer is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
            }
        }
        catch (Exception ex)
        {
            LogAction("ChampRaceBookVoidError", ex.Message);
        }
    }

    /// <summary>Zoekt een boek op zijn external_ref; 0 als het er niet is.</summary>
    private async Task<int> FindBookIdAsync(string path, string property, string reference)
    {
        var body = await _apiClient.GetJsonAsync(path);
        if (body is not { } root || !root.TryGetProperty(property, out var list)
            || list.ValueKind != JsonValueKind.Array)
            return 0;

        foreach (var item in list.EnumerateArray())
            if (Str(item, "external_ref") == reference)
                return Int(item, "id");

        return 0;
    }

    /// <summary>
    /// Meldt het seizoen aan als weddenschapsboek, of prijst het opnieuw.
    ///
    /// Gebruikt bewust dezelfde external_ref als het kampioenschap zelf. Zo weet
    /// de server dat dit boek bij dat seizoen hoort, zonder dat de twee modules
    /// aan elkaar vastzitten.
    ///
    /// Na elke gereden ronde nogmaals aanroepen: de stand verandert en dus ook
    /// de titelkansen. Dat is veilig voor wat al ingezet is - een weddenschap
    /// draagt de koers mee waarop hij is afgesloten.
    ///
    /// De skills die meegaan zijn de geexporteerde waarden, inclusief vorm en
    /// moraal, want dat is wat de AI in de race werkelijk krijgt.
    /// </summary>
    private async Task<bool> PushTitleBookAsync(VehicleClass vehicleClass)
    {
        if (_champEngine is null) return false;
        try
        {
            var payload = new
            {
                external_ref = _champSeasonId,
                name = vehicleClass.DisplayName,
                vehicle_class = vehicleClass.FileName,
                rounds_total = _champEngine.Calendar.Count,
                rounds_done = Math.Max(_champEngine.CurrentRound - 1, 0),
                entrants = _champEngine.Drivers.Select(d => new
                {
                    driver_ref = d.Id.ToString(CultureInfo.InvariantCulture),
                    name = d.Name,
                    skill = d.RaceSkill,
                    volatility = d.Volatility,
                    reliability = d.VehicleReliability,
                    points = d.ChampionshipPoints,
                    wins = d.RaceWins,
                    is_player = false,
                }).ToList(),
            };

            var (ok, body) = await _apiClient.PostJsonAsync("/api/betting/championships", payload);
            if (!ok)
                LogAction("ChampBookError",
                          body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
            return ok;
        }
        catch (Exception ex)
        {
            LogAction("ChampBookError", ex.Message);
            return false;
        }
    }

    // ─── Bewaren en terughalen ────────────────────────────────────────────

    /// <summary>
    /// Schrijft het lopende kampioenschap naar schijf.
    ///
    /// Wordt aangeroepen na elke stap die iets verandert - genereren, aanmelden,
    /// een uitslag verwerken - want een seizoen dat alleen in het geheugen staat
    /// is weg zodra PitCrew dichtgaat. De server bewaart wel de stand, maar niet
    /// de kalender, de vorm van de coureurs of het verhaal.
    /// </summary>
    private void SaveChampState()
    {
        if (_champEngine == null) return;
        try
        {
            var path = System.IO.Path.GetFullPath(ChampStatePath);
            if (!string.Equals(path, _champPendingRoundsPath, StringComparison.OrdinalIgnoreCase))
            {
                _champPendingRounds = File.Exists(path) ? SeasonStore.Load(path).PendingRounds ?? new() : new();
                _champPendingRoundsPath = path;
            }
            var state = new SeasonState
            {
                SeasonId = _champSeasonId,
                ServerSeasonId = _champServerSeasonId,
                VehicleClassName = _champEngine.VehicleClassName,
                CurrentRound = _champEngine.CurrentRound,
                DifficultyLevel = RunningChampLevel,
                FixedLevel = _champEngine.FixedLevel,
                Drivers = _champEngine.Drivers.ToList(),
                Calendar = _champCalendar.ToList(),
                Feed = _champEngine.Feed.ToList(),
                Player = _champEngine.Player,
                PendingRounds = _champPendingRounds,
            };
            SeasonStore.Save(ChampStatePath, state);
        }
        catch (Exception ex)
        {
            // Niet fataal: het seizoen loopt door, alleen ongeschreven.
            LogAction("ChampSaveError", ex.Message);
        }
    }

    /// <summary>Het niveau waarop het lopende veld gegenereerd is.</summary>
    private int _champRestoredLevel = 5;

    /// <summary>
    /// Het niveau dat bij het lopende kampioenschap hoort.
    ///
    /// Staat het tabblad open, dan is de schuif de waarheid - daar wordt hij
    /// immers bediend. Staat het dicht, dan mag zijn standaardstand niet
    /// doorsijpelen: een veld dat op niveau 1 gegenereerd is werd bij elke
    /// bewaaractie in de achtergrond als niveau 5 weggeschreven.
    /// </summary>
    private int RunningChampLevel => _champTabReady ? ChampLevel : _champRestoredLevel;

    /// <summary>
    /// Zorgt dat het lopende kampioenschap in het geheugen staat.
    ///
    /// Dit hoort bij het opstarten en niet bij het tabblad. Het stond eerst
    /// alleen in InitChampionshipTab, en dat draait pas als je het tabblad
    /// opent - wie dat niet deed en ging rijden, kreeg zijn uitslag nergens
    /// verwerkt. Zonder melding ook, want de opvang keek naar _champEngine en
    /// die was gewoon null.
    ///
    /// Raakt geen enkel besturingselement aan, zodat het al kan draaien voordat
    /// het tabblad ooit is opgebouwd. Meermaals aanroepen kan; er gebeurt dan
    /// niets.
    /// </summary>
    private bool EnsureChampionshipLoaded()
    {
        if (_champEngine != null) return true;

        try
        {
            if (!File.Exists(ChampStatePath)) return false;

            var state = SeasonStore.Load(ChampStatePath);
            if (state.Drivers.Count == 0) return false;

            _champEngine = ChampionshipEngine.Restore(
                state.VehicleClassName, state.CurrentRound, state.Drivers,
                state.Calendar, state.Feed, state.Player);
            _champEngine.FixedLevel = state.FixedLevel;
            _champSeasonId = state.SeasonId;
            _champPendingRounds = state.PendingRounds ?? new();
            _champPendingRoundsPath = System.IO.Path.GetFullPath(ChampStatePath);
            _champServerSeasonId = state.ServerSeasonId;
            _champRestoredLevel = state.DifficultyLevel;

            _champCalendar.Clear();
            foreach (var round in state.Calendar) _champCalendar.Add(round);

            LogAction("ChampLoaded",
                      $"R{state.CurrentRound} {state.VehicleClassName} "
                      + $"{state.Drivers.Count} coureurs");
            return true;
        }
        catch (Exception ex)
        {
            // Een onleesbaar bestand mag het opstarten niet blokkeren.
            LogAction("ChampRestoreError", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Zet de stand op de server gelijk aan die hier.
    ///
    /// De server rekent zelf niets uit: championship_drivers komt uitsluitend
    /// uit deze aanmelding. Mislukt die na een race - geen netwerk, niet
    /// ingelogd, of zoals eerder gebeurde: geen klasse te vinden - dan staan de
    /// uitslagen er wel in maar blijft de stand op nul, en lijkt het tabblad
    /// bovenin alsof er niets verwerkt is. Bij het opstarten een keer opnieuw
    /// sturen haalt dat vanzelf in.
    ///
    /// Beste inspanning: lukt het niet, dan staat alles hier nog steeds goed.
    /// </summary>
    private async Task SyncChampStandingsAsync()
    {
        if (_champEngine == null) return;
        if (!_apiClient.IsLoggedIn) return;
        if (RunningChampClass is not { } vehicleClass) return;

        // Only a season that was started (registered) is synced: one that was only generated here stays off the server,
        // so no empty season or book is made for it. A started season saved without its server id is looked up.
        if (_champServerSeasonId <= 0 && await LookUpServerSeasonIdAsync() <= 0) return;

        if (!await PushSeasonAsync(vehicleClass)) return;

        LogAction("ChampStandingsSynced", $"seizoen {_champServerSeasonId}");

        // En meteen het weddenschapsboek, want dat leert nergens anders dat er
        // rondes gereden zijn. Bleef het op rounds_done = 0 staan, dan werd er
        // nooit opnieuw geprijsd en nooit afgerekend.
        await PushTitleBookAsync(vehicleClass);

        // En een boek voor de ronde die nu open staat, zodat er ook op losse
        // races te wedden valt. Zonder dit bleef dat tabblad altijd leeg.
        await PushRaceBookAsync(vehicleClass, _champEngine.CurrentRound);

        // A season that is over: the title book is settled (it was tried once, right after the last round, and a miss
        // then left it open for good), and a race book for a driven round or one past the calendar is closed with its
        // stakes returned.
        await SettleTitleBookIfFinishedAsync();
        await VoidDrivenRaceBooksAsync();

        // En de speler alsnog in de uitslagen van eerder gereden rondes.
        await RepairPlayerHistoryAsync();

        // En het hele bestand, zodat ook wie niet rijdt een stem heeft.
        await PushRosterAsync();
    }

    /// <summary>Laat in het tabblad zien wat er geladen is.</summary>
    private bool TryRestoreChampState()
    {
        if (!EnsureChampionshipLoaded()) return false;

        try
        {
            if (_champCalendar.Count > 0)
                ChampRoundsBox.Text = _champCalendar.Count.ToString(CultureInfo.InvariantCulture);

            ChampLevelSlider.Value = _champRestoredLevel;

            var cls = VehicleClasses.FindByFileName(_champEngine!.VehicleClassName);
            if (cls != null && ChampClassCombo.ItemsSource is IEnumerable<VehicleClass> items)
            {
                var match = items.FirstOrDefault(c => c.FileName == cls.FileName);
                if (match != null) ChampClassCombo.SelectedItem = match;
            }

            RefreshChampGrid();
            ChampCalendarGrid?.Items.Refresh();
            return true;
        }
        catch (Exception ex)
        {
            LogAction("ChampRestoreError", ex.Message);
            return false;
        }
    }

    // ─── Uitslag overnemen uit AMS2 ───────────────────────────────────────

    /// <summary>
    /// Verwerkt de einduitslag zodra AMS2 de race op Finished zet.
    ///
    /// Dit is wat het kampioenschap tot nu toe miste. Punten, vorm, moraal en
    /// het verhaal komen allemaal uit ProcessRaceResults, en die werd nergens
    /// aangeroepen: daardoor bleef de stand op ronde een staan en bleef de
    /// paddock leeg.
    ///
    /// De koppeling tussen de coureurs op de baan en die in het kampioenschap
    /// gaat op naam. PitCrew heeft die namen zelf in custom_ai_drivers.xml
    /// gezet, dus AMS2 meldt ze terug. Wie niet te koppelen is - de speler
    /// zelf, of een mens in een online race - telt niet mee in het AI-veld.
    /// </summary>
    /// <param name="watching">Another car on screen (the player retired and watches the race): the game's race state is
    /// that car's then, so only the wait for a retired player's round runs, not the ordinary finish.</param>
    private void ChampOnRaceFinished(TelemetryData t, string? gameName, bool watching = false)
    {
        try
        {
            if (!IsAms2(gameName)) return;
            // Mocht het opstarten het gemist hebben, dan alsnog: een uitslag
            // verliezen omdat er niets geladen was is precies wat hier misging.
            if (!EnsureChampionshipLoaded()) return;
            if (t.SessionState != SessionState.Race) return;
            if (_champRoundCaptured) return;
            if (_champEngine!.IsFinished) return;   // every round is driven: a race now is not part of this season

            var participants = t.Participants?
                .Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name))
                .ToList() ?? new List<ParticipantData>();
            if (participants.Count == 0) return;

            // The player out of the race (retired, DNF, disqualified): the round counts once every other car is home, or
            // with the order as it was when the game leaves the race first (ChampOnRaceLeft). His own state comes from the
            // participant list: the game's race state belongs to the car on screen.
            var playerState = participants.FirstOrDefault(p => p.Name == t.PlayerName)?.RaceState ?? t.RaceState;
            var classified = _champRetired.Frame(participants, t.PlayerName, playerState);
            if (classified != null || _champRetired.Waiting) _champRetiredFrame = t;
            if (classified != null)
            {
                _champRoundCaptured = true;
                LogAction("ChampRoundRetired", "the player is out, every other car is home");
                ChampProcessRound(t, classified, playerOut: true);
                return;
            }

            if (watching || t.RaceState != RaceState.Finished) return;
            _champRoundCaptured = true;
            ChampProcessRound(t, participants.Select(p => (p.Name, p.RacePosition, RetiredRaceWatch.IsOut(p.RaceState))).ToList(),
                playerOut: false);
        }
        catch (Exception ex)
        {
            LogAction("ChampRoundCaptureError", ex.Message);
        }
    }

    /// <summary>The player is out of a championship race and the round waits for the field (RetiredRaceWatch), with the
    /// last frame seen of that race.</summary>
    private readonly RetiredRaceWatch _champRetired = new();
    private TelemetryData? _champRetiredFrame;

    /// <summary>
    /// The game left the race (the session ends) while the player was out and not every car was home yet: the round counts
    /// with the order as it was, the cars still running classified where they ran. A retirement is a DNF, not a race that
    /// never happened.
    /// </summary>
    private void ChampOnRaceLeft()
    {
        try
        {
            var classified = _champRetired.Left();
            var t = _champRetiredFrame;
            _champRetiredFrame = null;
            if (classified == null || t == null || _champRoundCaptured || _champEngine == null || _champEngine.IsFinished) return;
            _champRoundCaptured = true;
            LogAction("ChampRoundRetired", "the race was left before every car was home: the order as it was");
            ChampProcessRound(t, classified, playerOut: true);
        }
        catch (Exception ex)
        {
            LogAction("ChampRoundCaptureError", ex.Message);
        }
    }

    private static string ChampNameKey(string? name) => ChampionshipEngine.NameKey(name);

    /// <param name="cars">The classification: every car with its place and whether it was out.</param>
    /// <param name="playerOut">The player retired: his result is a DNF.</param>
    private void ChampProcessRound(TelemetryData t, List<(string Name, int Position, bool Dnf)> cars, bool playerOut)
    {
        if (_champEngine == null) return;

        // Welke ronde is dit eigenlijk? De speler kiest zelf wat hij rijdt, en
        // staat het circuit in de kalender, dan hoort de uitslag daarbij - niet
        // bij de ronde waar de teller staat omdat een eerdere race gemist is.
        AlignRoundToTrack(t);

        var round = _champEngine.CurrentRound;
        var results = _champEngine.MatchResults(cars);

        if (results.Count == 0)
        {
            // Alleen een aantal in het logboek zei niet waaróm er niets paste.
            // Nu gaan de namen mee: die van de baan naast die van het veld, met
            // de sleutel waarop vergeleken wordt. Eén race is dan genoeg om te
            // zien of het spel andere namen meldt, of dat er iets met de
            // vergelijking zelf mis is.
            var onTrack = string.Join(" | ", cars.Take(6).Select(p => p.Name));
            var expected = string.Join(" | ", _champEngine.Drivers.Take(6).Select(d => d.Name));
            LogAction("ChampRoundNoMatch",
                      $"R{round}, {cars.Count} deelnemers, "
                      + $"{_champEngine.Drivers.Count} in het veld");
            LogAction("ChampRoundNoMatchTrack", onTrack);
            LogAction("ChampRoundNoMatchField", expected);
            LogAction("ChampRoundNoMatchKeys",
                      $"baan=[{string.Join(",", cars.Take(3).Select(p => ChampNameKey(p.Name)))}] "
                      + $"veld=[{string.Join(",", _champEngine.Drivers.Take(3).Select(d => ChampNameKey(d.Name)))}]");
            WriteRoundDiagnostic(round, cars);

            ChampStatus(L.Get("ui.champ.no_match", round, cars.Count, _champEngine.Drivers.Count));
            return;
        }

        // De speler staat ook in de deelnemerslijst maar niet in het AI-veld;
        // zijn positie komt rechtstreeks uit de telemetrie. Out of the race: a
        // DNF, whatever place the list gave him.
        var listed = cars.Where(c => c.Name == t.PlayerName).Select(c => c.Position).FirstOrDefault();
        RaceResult? playerResult = playerOut
            ? new RaceResult { DriverId = 0, FinishingPosition = listed > 0 ? listed : t.Position, Dnf = true }
            : t.Position > 0
                ? new RaceResult { DriverId = 0, FinishingPosition = t.Position, Dnf = false }
                : null;

        // Punten per ronde zijn het verschil, want de motor telt cumulatief op.
        var before = _champEngine.Drivers.ToDictionary(d => d.Id, d => d.ChampionshipPoints);
        var plan = _champCalendar.FirstOrDefault(r => r.RoundNumber == round);
        var trackName = plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey)
            ? TrackDatabase.Find(plan.TrackKey)?.Display ?? plan.TrackKey
            : t.TrackName;

        var playerPointsBefore = _champEngine.Player.ChampionshipPoints;

        _champEngine.ProcessRaceResults(results, playerResult);

        var newFeed = _champEngine.Feed.Where(f => f.RoundNumber == round).ToList();

        // Eerst opslaan, dan pas versturen: valt het netwerk weg, dan is de
        // uitslag hier in elk geval niet verloren.
        SaveChampState();

        // En meteen opnieuw naar de spelmap. ProcessRaceResults heeft zojuist
        // de vorm, de moraal en het niveau van het veld bijgesteld op hoe jij
        // reed; zonder deze regel blijft dat in het geheugen hangen en rijd je
        // de volgende race tegen exact dezelfde AI.
        var reExported = RunningChampClass is { } cls
            ? ExportFieldToGame(cls)
            : new ExportOutcome(false, L.Get("ui.champ.class_not_in_catalogue", _champEngine.VehicleClassName));
        LogAction("ChampReExport", reExported.Ok ? "ok" : reExported.Message);

        RefreshChampGrid();
        ChampCalendarGrid?.Items.Refresh();

        var winner = results.FirstOrDefault(r => r.FinishingPosition == 1);
        var winnerName = winner != null
            ? _champEngine.Drivers.FirstOrDefault(d => d.Id == winner.DriverId)?.Name
            : null;
        ChampStatus(L.Get("ui.champ.round_done", round, results.Count,
                          winnerName != null ? L.Get("ui.champ.won_by", winnerName) : string.Empty,
                          newFeed.Count,
                          reExported.Ok ? L.Get("ui.champ.field_updated") : L.Get("ui.champ.field_not_updated", reExported.Message)));
        LogAction("ChampRoundProcessed", $"R{round}: {results.Count} results, {newFeed.Count} feed{(playerOut ? ", player DNF" : "")}");
        CareerAfterRound();   // the last round of a career season: promotion or another year

        _ = PushRoundAsync(round, results, before, newFeed, trackName,
                           playerResult, playerPointsBefore);
    }

    /// <summary>
    /// Stuurt de uitslag en het verhaal naar de server, en daarna de nieuwe
    /// stand. Beste inspanning: lukt het niet, dan staat alles lokaal bewaard.
    /// </summary>
    private async Task PushRoundAsync(int round, List<RaceResult> results,
                                      Dictionary<int, int> pointsBefore,
                                      List<DriverFeedEntry> feed, string? trackName,
                                      RaceResult? playerResult, int playerPointsBefore)
    {
        try
        {
            if (_champEngine == null || !_apiClient.IsLoggedIn) return;
            if (_champServerSeasonId <= 0 && await LookUpServerSeasonIdAsync() <= 0)
            {
                LogAction("ChampRoundNotPushed", "seizoen is niet aangemeld bij de server");
                return;
            }

            // The standings first: the server answers with this season's id, and the round goes there. Sent after the
            // round, a wrong id saved here put the round into another season first.
            var vehicleClass = RunningChampClass;
            if (vehicleClass != null && !await PushSeasonAsync(vehicleClass)) return;

            var byId = _champEngine.Drivers.ToDictionary(d => d.Id, d => d);

            // Welke sessie hoort hierbij? Daarmee zijn de rondetijden van deze
            // race later op te zoeken. Is er nog niet gesynchroniseerd, dan
            // blijft het leeg en zoekt de server zelf op circuitnaam.
            var serverSession = _currentSessionId > 0
                ? _localStore.GetServerSessionId(_currentSessionId)
                : 0;

            var uitslag = results.Select(r => (object)new
            {
                driver_ref = r.DriverId.ToString(CultureInfo.InvariantCulture),
                name = byId.TryGetValue(r.DriverId, out var d) ? d.Name : string.Empty,
                finish_position = r.FinishingPosition,
                dnf = r.Dnf,
                points_awarded = byId.TryGetValue(r.DriverId, out var pd)
                    ? pd.ChampionshipPoints - pointsBefore.GetValueOrDefault(r.DriverId)
                    : 0,
            }).ToList();

            // En jijzelf. Je rijdt de race mee, dus je hoort in de uitslag. Dit
            // ging al die tijd alleen over het AI-veld: wie de race won stond
            // nergens, ook niet als jij het was.
            if (playerResult is { } pr)
            {
                uitslag.Add(new
                {
                    driver_ref = PlayerRef,
                    name = PlayerName,
                    finish_position = pr.FinishingPosition,
                    dnf = pr.Dnf,
                    points_awarded = _champEngine.Player.ChampionshipPoints - playerPointsBefore,
                });
            }

            var payload = new
            {
                round_number = round,
                track = trackName,
                session_id = serverSession > 0 ? serverSession : (int?)null,
                results = uitslag,
                feed = feed.Select(f => new
                {
                    round_number = f.RoundNumber,
                    driver_ref = f.IsPlayer
                        ? null
                        : f.DriverId.ToString(CultureInfo.InvariantCulture),
                    driver_name = f.DriverName,
                    body = f.Text,
                }).ToList(),
            };

            var (ok, body) = await _apiClient.PostJsonAsync(
                $"/api/championship/seasons/{_champServerSeasonId}/rounds", payload);
            if (!ok)
            {
                LogAction("ChampRoundPushError",
                          body is { } b ? Str(b, "error", "onbekende fout") : "geen antwoord");
                return;
            }

            // De stand ging hierboven al mee, met de punten van na deze race. De
            // server rekent zelf niets uit: championship_drivers komt
            // uitsluitend uit die aanmelding.
            if (vehicleClass != null)
            {
                await PushTitleBookAsync(vehicleClass);

                // De weddenschappen op deze race afrekenen, en meteen een boek
                // openen voor de ronde die nu aan de beurt is - met de skills
                // die het veld zojuist heeft meegekregen.
                await SettleRaceBookAsync(round, results);
                await PushRaceBookAsync(vehicleClass, _champEngine.CurrentRound);
                await SettleTitleBookIfFinishedAsync();
            }
            else
            {
                LogAction("ChampStandingsNotPushed",
                          $"klasse '{_champEngine.VehicleClassName}' niet in de catalogus");
            }

            LogAction("ChampRoundPushed", $"R{round} -> season {_champServerSeasonId}");
        }
        catch (Exception ex)
        {
            LogAction("ChampRoundPushError", ex.Message);
        }
    }

    // ─── Dedicated server ─────────────────────────────────────────────────

    private readonly Ams2DedicatedServer _champServer = new();

    /// <summary>Leest adres en inloggegevens uit de invoervakken.</summary>
    private void ApplyServerSettings()
    {
        var raw = (ChampServerHostBox?.Text ?? "127.0.0.1:9000").Trim();
        var parts = raw.Split(':', 2);
        _champServer.Host = parts[0].Length > 0 ? parts[0] : "127.0.0.1";
        _champServer.Port = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 9000;
        _champServer.User = ChampServerUserBox?.Text?.Trim();
        _champServer.Password = ChampServerPassBox?.Password;
    }

    private void ChampServerSays(string message)
    {
        if (ChampServerStatus != null) ChampServerStatus.Text = message;
    }

    private async void ChampServerTest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ApplyServerSettings();
            ChampServerSays(L.Get("ui.champ.connecting"));
            var result = await _champServer.PingAsync();
            ChampServerSays(result.Message);
            LogAction("ChampServerPing", result.Ok ? "ok" : result.Detail ?? "mislukt");
        }
        catch (Exception ex)
        {
            LogAction("ChampServerPingError", ex.Message);
            ChampServerSays(L.Get("ui.champ.connect_failed", ex.Message));
        }
    }

    /// <summary>
    /// Zet de ronde die nu aan de beurt is klaar op de dedicated server.
    ///
    /// Wat er gestuurd wordt komt uit de kalender: circuit, klasse, het aantal
    /// ronden en welke sessies aangevinkt staan. Training en kwalificatie gaan
    /// in minuten, de race in ronden; nul betekent dat die sessie niet gereden
    /// wordt. Het aantal AI-coureurs bepaalt de gridgrootte - de server vult de
    /// plekken boven het aantal spelers zelf met AI.
    ///
    /// Aansluiten doe je zelf, via Multiplayer in het spel. PitCrew start het
    /// spel niet en dwingt niets af op een lopende sessie.
    /// </summary>
    private async void ChampPushSession_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SelectedChampClass is not { } vehicleClass)
            {
                ChampServerSays(L.Get("ui.champ.pick_class_first"));
                return;
            }

            var roundNumber = _champEngine?.CurrentRound ?? 1;
            var round = _champCalendar.FirstOrDefault(r => r.RoundNumber == roundNumber)
                        ?? _champCalendar.FirstOrDefault();
            if (round == null)
            {
                ChampServerSays(L.Get("ui.champ.calendar_empty"));
                return;
            }
            if (string.IsNullOrWhiteSpace(round.TrackKey))
            {
                ChampServerSays(L.Get("ui.champ.round_no_circuit", round.RoundNumber));
                return;
            }

            ApplyServerSettings();
            ChampPushSessionButton.IsEnabled = false;
            ChampServerSays(L.Get("ui.champ.preparing", round.RoundNumber));

            // Via server.cfg, niet via de API: wie op een lege server inspringt
            // krijgt de sessie uit dat bestand. De API zet de volgende sessie
            // klaar, en dat is niet degene die je nu inlaadt.
            var result = await _champServer.PrepareRoundAsync(
                round.TrackKey, vehicleClass.FileName,
                aiDrivers: _champEngine?.Drivers.Count ?? ParseDriverCount(),
                raceLaps: round.HasRace ? round.Laps : 10,
                practice: round.HasPractice ? PracticeMinutes : 0,
                qualifying: round.HasQualifying ? QualifyingMinutes : 0,
                difficulty: Ams2DedicatedServer.DifficultyFromLevel(ChampLevel));
            ChampServerSays(result.Ok
                ? L.Get("ui.champ.round_ready", round.RoundNumber, round.TrackDisplay, vehicleClass.DisplayName)
                : result.Message);
            LogAction("ChampSessionPush",
                      $"R{round.RoundNumber} {round.TrackKey} -> {(result.Ok ? "ok" : result.Detail ?? "mislukt")}");
        }
        catch (Exception ex)
        {
            LogAction("ChampSessionPushError", ex.Message);
            ChampServerSays(L.Get("ui.champ.prepare_failed", ex.Message));
        }
        finally
        {
            if (ChampPushSessionButton != null) ChampPushSessionButton.IsEnabled = true;
        }
    }

    /// <summary>Standaardlengtes voor de sessies die geen eigen veld hebben. De
    /// kalender vinkt alleen aan óf ze gereden worden.</summary>
    private const int PracticeMinutes = 15;
    private const int QualifyingMinutes = 10;

    /// <summary>
    /// Schrijft weg wat er op de baan stond toen een ronde niet te koppelen was.
    ///
    /// Het logboek krijgt de eerste paar namen; hier staat de volledige lijst,
    /// met de sleutel waarop vergeleken wordt. Naast het seizoensbestand, zodat
    /// het bij elkaar blijft.
    /// </summary>
    private void WriteRoundDiagnostic(int round, List<(string Name, int Position, bool Dnf)> participants)
    {
        try
        {
            if (_champEngine == null) return;

            var path = Path.Combine(
                Path.GetDirectoryName(ChampStatePath) ?? _pitcrewFolder, "champ_nomatch.txt");

            using var writer = new StreamWriter(path, append: false);
            writer.WriteLine($"Ronde {round} kon niet gekoppeld worden - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"Klasse in PitCrew: {_champEngine.VehicleClassName}");
            writer.WriteLine();
            writer.WriteLine($"OP DE BAAN ({participants.Count}):");
            foreach (var p in participants)
                writer.WriteLine($"  pos {p.Position,3}  \"{p.Name}\"  ->  {ChampNameKey(p.Name)}");
            writer.WriteLine();
            writer.WriteLine($"IN HET VELD ({_champEngine.Drivers.Count}):");
            foreach (var d in _champEngine.Drivers)
                writer.WriteLine($"  id {d.Id,3}  \"{d.Name}\"  ->  {ChampNameKey(d.Name)}");

            LogAction("ChampRoundDiagnostic", path);
        }
        catch (Exception ex)
        {
            LogAction("ChampRoundDiagnosticError", ex.Message);
        }
    }

    /// <summary>
    /// Zoekt het circuit van deze sessie op in de kalender en zet het
    /// kampioenschap op die ronde.
    ///
    /// Staat het circuit er twee keer in, dan wint de eerste die nog niet
    /// gereden is. Komt het er niet in voor, dan blijft de teller staan en telt
    /// de uitslag gewoon voor de ronde die openstond - een losse race op een
    /// baan buiten de kalender is geen reden om niets vast te leggen.
    /// </summary>
    private void AlignRoundToTrack(TelemetryData t)
    {
        if (_champEngine == null || _champCalendar.Count == 0) return;

        var match = TrackDatabase.Match(t.TrackName, t.TrackVariation);
        if (match == null) return;

        var target = ChampionshipEngine.RoundOnTrack(_champCalendar, match.Key);
        if (target == null || target.RoundNumber == _champEngine.CurrentRound) return;

        if (_champEngine.AlignToRound(target.RoundNumber))
        {
            LogAction("ChampRoundAligned",
                      $"{match.Key} is ronde {target.RoundNumber}; teller stond op "
                      + $"{_champEngine.CurrentRound}");
        }
    }
}
