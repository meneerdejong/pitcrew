using System.Security.AccessControl;
using System.Text;

namespace PitCrewSharp.Services;

/// <summary>
/// De diagnoselogs van de app in %LocalAppData%\PitCrew, elk met één gedeelde
/// <see cref="RotatingLog"/>.
///
/// Per bestand bestaat er precies één instantie: sync.log wordt vanuit MainWindow
/// én PitCrewApiClient geschreven, vr_debug.log vanuit drie plekken. Alleen als die
/// allemaal dezelfde instantie gebruiken delen ze het slot en de bijgehouden omvang,
/// en roteren ze dus niet door elkaar heen.
///
/// Voor tests kan de map omgeleid worden met de omgevingsvariabele PITCREW_LOG_DIR,
/// gezet voordat er voor het eerst gelogd wordt. Zonder dat schrijft een tool of test
/// naar %TEMP%\pitcrew-tool-logs\&lt;programma&gt;; alleen de apps zelf schrijven in de
/// echte logs (sinds 27 oktober 2026, daarvoor ook elke vergeten testrun).
///
/// startup.log en crash.log staan hier niet in: die eerste wordt bij elke start
/// leeggemaakt, die tweede groeit alleen bij een crash.
/// </summary>
public static class AppLog
{
    public const string FolderVariable = "PITCREW_LOG_DIR";

    public static readonly string Folder = ResolveFolder();

    public static readonly RotatingLog Sync = new(Path.Combine(Folder, "sync.log"));
    public static readonly RotatingLog Coaching = new(Path.Combine(Folder, "coaching.log"));
    public static readonly RotatingLog Vr = new(Path.Combine(Folder, "vr_debug.log"));

    // Een expliciete statische constructor houdt de velden lui: zonder mag de runtime ze al vullen
    // bij het compileren van de eerste aanroeper, en dat kan vóór het zetten van PITCREW_LOG_DIR zijn.
    static AppLog() { }

    /// <summary>
    /// The programs whose logs belong in the player's folder; every other one (a tool, a test) writes to %TEMP%. A property, not
    /// a field: <see cref="Folder"/> above is set first, when a field declared down here was still null, and .NET 10 reads a
    /// null array as an empty span instead of failing. From 27 October 2026 the app itself wrote its logs to
    /// %TEMP%\pitcrew-tool-logs\PitCrew (found the next morning: the owner's sync.log had stopped).
    /// </summary>
    private static string[] AppPrograms => ["PitCrew", "PitCrew.Linux", "PitCrew.Mcp", "PaintBoothHelper"];

    private static string ResolveFolder() =>
        FolderFor(Environment.GetEnvironmentVariable(FolderVariable), System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name);

    /// <summary>The log folder for PITCREW_LOG_DIR's value and the program's name (the entry assembly).</summary>
    public static string FolderFor(string? overridden, string? program)
    {
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
        // A tool that forgot PITCREW_LOG_DIR wrote into the player's own sync.log (26 October 2026: practice-sim's
        // "Automobilista 2 / Test / Test car", 18 lines in the owner's log).
        if (program == null || !AppPrograms.Contains(program, StringComparer.OrdinalIgnoreCase))
            return Path.Combine(Path.GetTempPath(), "pitcrew-tool-logs", program ?? "unknown");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew");
    }
}

/// <summary>
/// Een logbestand dat zichzelf klein houdt.
///
/// De logs groeiden eeuwig door (sync.log was 214 MB). Nu gaat het bestand, zodra de
/// volgende regel er niet meer bij past, naar naam.1.log; wat daar al stond schuift
/// naar naam.2.log, enzovoort, en wat over de laatste generatie heen gaat verdwijnt.
/// De regel die de rotatie veroorzaakte is de eerste van het nieuwe bestand, dus er
/// gaat niets van de nieuwste regels verloren en het huidige bestand blijft onder de
/// grens. Een regel wordt nooit doormidden gesplitst: elke Append is één hele regel.
///
/// De omvang wordt in het geheugen bijgehouden (één FileInfo bij de eerste regel en
/// daarna elke <see cref="ResyncEvery"/> regels, voor als een ander proces meeschrijft),
/// niet per regel opgevraagd. Een bestand dat al veel te groot is van vóór de rotatie
/// bestond, wordt bij de eerste regel weggezet en teruggebracht tot zijn laatste
/// <c>maxBytes</c>; anders bleef zo'n klomp maanden als eerste generatie staan.
///
/// Gooit nooit. Kan het bestand niet geopend worden (vergrendeld, schijf vol, map
/// onbereikbaar) dan vervalt die ene regel, zoals bij de losse File.AppendAllText's
/// hiervoor. Kan het bestand niet hernoemd worden (iemand kijkt mee met een programma
/// dat delen-voor-verwijderen niet toestaat) dan wordt er aan het te grote bestand
/// doorgeschreven en wordt het na <see cref="ResyncEvery"/> regels opnieuw geprobeerd.
///
/// Binnen dit proces serialiseert een slot alle schrijvers en rotaties. Naar buiten
/// opent elke regel het bestand met FileShare.ReadWrite | Delete, net als de
/// bugmelding die de staart leest, en alleen met het recht om aan te vullen: een
/// tweede proces (de app heeft geen bewaking tegen dubbel starten, en de testtools
/// loggen naast een draaiende app) of een lezer blokkeert niets en overschrijft niets.
/// Twee processen die tegelijk roteren kunnen een generatie te veel opschuiven; dat
/// kost oude regels, nooit de nieuwste.
/// </summary>
public sealed class RotatingLog
{
    public const long DefaultMaxBytes = 5L * 1024 * 1024;
    public const int DefaultGenerations = 2;

    /// <summary>Na zoveel regels wordt de bijgehouden omvang weer met het bestand vergeleken.</summary>
    public const int ResyncEvery = 500;

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly int _generations;

    private long _size = -1;   // -1: nog niet gemeten
    private int _sinceSync;
    private int _backoff;      // zo veel regels niet opnieuw proberen te roteren na een mislukte rotatie

    public RotatingLog(string path, long maxBytes = DefaultMaxBytes, int generations = DefaultGenerations)
    {
        _path = path;
        _maxBytes = Math.Max(1, maxBytes);
        _generations = Math.Max(1, generations);
    }

    public string FilePath => _path;

    /// <summary>Het pad van generatie <paramref name="n"/>: sync.log wordt sync.1.log, sync.2.log, ...</summary>
    public string GenerationPath(int n)
    {
        var name = $"{Path.GetFileNameWithoutExtension(_path)}.{n}{Path.GetExtension(_path)}";
        var folder = Path.GetDirectoryName(_path);
        return string.IsNullOrEmpty(folder) ? name : Path.Combine(folder, name);
    }

    /// <summary>Voegt <paramref name="text"/> toe, inclusief regeleinde als de aanroeper dat wil. Gooit nooit.</summary>
    public void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var bytes = Utf8.GetBytes(text);
            lock (_gate)
            {
                MakeRoom(bytes.Length);

                // Alleen het recht om aan te vullen, niet om te schrijven: dan zet Windows de regel zelf
                // achteraan het bestand, atomair, ook als een tweede proces op hetzelfde moment schrijft.
                // Met FileMode.Append en FileAccess.Write raakte bij drie processen zo'n 18% van de regels
                // overschreven, en zonder FileShare.ReadWrite gaf het tweede proces een IOException.
                // Elsewhere (Linux) there is no such right: an ordinary append.
                using (var stream = OperatingSystem.IsWindows()
                           ? new FileInfo(_path).Create(FileMode.Append, FileSystemRights.AppendData,
                               FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, options: FileOptions.None, fileSecurity: null)
                           : new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1))
                {
                    stream.Write(bytes, 0, bytes.Length);
                }
                _size += bytes.Length;
            }
        }
        catch
        {
            // Loggen mag nooit een gebruikersactie, de sync of het rijden in de weg zitten.
        }
    }

    private void MakeRoom(int incoming)
    {
        if (_size < 0 || ++_sinceSync >= ResyncEvery)
        {
            if (_size < 0)
            {
                var folder = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            }
            var info = new FileInfo(_path);
            _size = info.Exists ? info.Length : 0;
            _sinceSync = 0;
        }

        if (_backoff > 0)
        {
            _backoff--;
            return;
        }

        if (_size > 0 && _size + incoming > _maxBytes)
        {
            if (Rotate()) _size = 0;
            else _backoff = ResyncEvery;
        }
    }

    /// <summary>Schuift de generaties op en zet het huidige bestand weg. False als dat niet lukte.</summary>
    private bool Rotate()
    {
        try
        {
            if (!File.Exists(_path)) return true;   // door iemand anders weggehaald: niets te roteren

            // naam.1 wordt naam.2 (en overschrijft die), zo verder; wat over de laatste heen gaat, verdwijnt.
            for (var i = _generations - 1; i >= 1; i--)
            {
                var from = GenerationPath(i);
                if (File.Exists(from)) File.Move(from, GenerationPath(i + 1), overwrite: true);
            }
            File.Move(_path, GenerationPath(1), overwrite: true);
        }
        catch
        {
            return false;
        }

        KeepTail(GenerationPath(1));
        return true;
    }

    /// <summary>
    /// Brengt een te groot bestand terug tot zijn laatste <c>maxBytes</c>, vanaf een hele regel.
    /// Mislukt dat, dan blijft het bestand zoals het was: te groot, maar heel.
    /// </summary>
    private void KeepTail(string path)
    {
        var temp = path + ".tmp";
        try
        {
            var keep = (int)Math.Min(_maxBytes, 256L * 1024 * 1024);
            byte[] buffer;
            int read;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                if (input.Length <= _maxBytes) return;
                input.Seek(input.Length - keep, SeekOrigin.Begin);
                buffer = new byte[keep];
                read = 0;
                while (read < keep)
                {
                    var n = input.Read(buffer, read, keep - read);
                    if (n == 0) break;
                    read += n;
                }
            }

            // Begonnen midden in een regel (en mogelijk midden in een teken): die eerste regel weg.
            var firstBreak = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var skip = firstBreak >= 0 ? firstBreak + 1 : 0;

            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                output.Write(buffer, skip, read - skip);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* het tijdelijke bestand is niet erg om te laten staan */ }
        }
    }
}
