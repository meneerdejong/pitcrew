using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PitCrewSharp.Services;

/// <summary>De uitzondering achter een crash, zoals die in een melding meegaat.</summary>
public sealed class CrashInfo
{
    public string Type { get; set; } = "";
    public string Message { get; set; } = "";
    public string Stack { get; set; } = "";
    public string At { get; set; } = "";

    /// <summary>
    /// The PitCrew version that crashed. A crash is sent at the next start, maybe after an update: report #7 (19 October 2026)
    /// came from 0.8.5 but was a crash of 0.8.4 five days earlier, fixed in 0.8.5, and looked like a regression.
    /// </summary>
    public string Version { get; set; } = "";

    /// <summary>Waar de app het opving: "UI Thread Exception", "Fatal Exception", ...</summary>
    [JsonIgnore]
    public string Origin { get; set; } = "";
}

/// <summary>
/// Wat de gebruiker in het venster invult, plus wat de app zelf weet.
/// </summary>
public sealed class BugReportInput
{
    public string Kind { get; set; } = BugReportKinds.Bug;
    public string Area { get; set; } = BugReportAreas.Other;
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Steps { get; set; } = "";

    /// <summary>Diagnose (systeem, game, databasestatus) en de logbestanden meesturen.</summary>
    public bool IncludeDiagnostics { get; set; } = true;

    /// <summary>JPEG van het PitCrew-venster; alleen verstuurd als de gebruiker dat aanvinkt.</summary>
    public byte[]? Screenshot { get; set; }

    public CrashInfo? Crash { get; set; }

    /// <summary>Momentopname van de app: versie, Windows, game, taal, databasestatus, ...</summary>
    public Dictionary<string, object?> Context { get; set; } = new();
}

public static class BugReportKinds
{
    public const string Bug = "bug";
    public const string Crash = "crash";

    /// <summary>An idea or request rather than a problem. Must match KINDS in Server/routes/bug_report_routes.py.</summary>
    public const string Feature = "feature";
}

/// <summary>
/// De onderdelen waaruit de gebruiker kiest. De waarden moeten overeenkomen met AREAS in
/// Server/routes/bug_report_routes.py; onbekende waarden worden daar "other".
/// </summary>
public static class BugReportAreas
{
    public const string Coaching = "coaching";
    public const string Audio = "audio";
    public const string Game = "game";
    public const string Sync = "sync";
    public const string Ui = "ui";
    public const string Vr = "vr";
    public const string Translation = "translation";
    public const string Ai = "ai";
    public const string Other = "other";

    public static readonly string[] All = { Coaching, Audio, Game, Sync, Ui, Vr, Translation, Ai, Other };
}

public enum BugReportSendError
{
    None,
    NotLoggedIn,
    /// <summary>De server kent de route niet: hij is nog niet bijgewerkt.</summary>
    NotSupported,
    RateLimited,
    TooLarge,
    Network,
    Server,
    Cancelled,
}

/// <summary>Uitkomst van het versturen; het venster vertaalt de fout naar uitleg voor de gebruiker.</summary>
public sealed class BugReportSendResult
{
    public bool Success { get; private init; }
    public string Reference { get; private init; } = "";
    public BugReportSendError Error { get; private init; }
    public int StatusCode { get; private init; }

    public static BugReportSendResult Ok(string reference, int statusCode) =>
        new() { Success = true, Reference = reference, StatusCode = statusCode };

    public static BugReportSendResult Failed(BugReportSendError error, int statusCode = 0) =>
        new() { Error = error, StatusCode = statusCode };
}

/// <summary>Het JSON-lichaam van POST /api/bug-reports (snake_case, zie PitCrewApiClient).</summary>
public sealed class BugReportPayload
{
    public string Kind { get; set; } = BugReportKinds.Bug;
    public string Area { get; set; } = BugReportAreas.Other;
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Steps { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string OsInfo { get; set; } = "";
    public string Language { get; set; } = "";
    public string Game { get; set; } = "";
    public Dictionary<string, object?> Context { get; set; } = new();
    public CrashInfo? Crash { get; set; }
    public Dictionary<string, string> Logs { get; set; } = new();

    /// <summary>Wordt door System.Text.Json als base64-tekst geschreven, zoals de server verwacht.</summary>
    public byte[]? ScreenshotJpeg { get; set; }
}

/// <summary>
/// Bouwt een bugmelding: de tekst van de gebruiker, een diagnose-momentopname en de
/// laatste regels van de logbestanden, alles ontdaan van paden en sleutels.
/// </summary>
public static class BugReportBuilder
{
    /// <summary>Welke logbestanden mee mogen, en hoeveel van het eind van elk.</summary>
    public static readonly (string File, int MaxBytes)[] LogFiles =
    {
        ("sync.log", 192 * 1024),
        ("coaching.log", 48 * 1024),
        ("startup.log", 24 * 1024),
        ("crash.log", 64 * 1024),
        ("vr_debug.log", 32 * 1024),
    };

    /// <summary>Samen nooit meer dan dit aan logtekst (de server staat 1 MB toe, nginx 10).</summary>
    public const int TotalLogBudget = 400 * 1024;

    /// <summary>Een schermafbeelding boven deze grootte gaat niet mee.</summary>
    public const int MaxScreenshotBytes = 900 * 1024;

    private static readonly JsonSerializerOptions PayloadJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Het einde van een bestand als tekst. Leest gedeeld met wie het bestand nog beschrijft
    /// (de app schrijft sync.log zelf), en springt naar het eind in plaats van alles te
    /// lezen: sync.log is bij een gewone gebruiker tientallen tot honderden megabytes.
    /// Geeft null als het bestand niet bestaat of leeg is.
    /// </summary>
    public static string? ReadTail(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length == 0) return null;

            var start = Math.Max(0, length - maxBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[length - start];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (start == 0) return text;

            // Begonnen midden in een regel (en mogelijk midden in een teken): die eerste regel weg.
            var firstBreak = text.IndexOf('\n');
            text = firstBreak >= 0 ? text[(firstBreak + 1)..] : text;
            return $"[... only the last {read / 1024} KB of {length / 1024} KB shown ...]\n{text}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>De logs van <paramref name="logFolder"/>, opgeschoond en binnen het totaalbudget.</summary>
    public static Dictionary<string, string> CollectLogs(string logFolder, string? windowsUser = null, string? machineName = null)
    {
        var logs = new Dictionary<string, string>();
        var budget = TotalLogBudget;
        foreach (var (file, maxBytes) in LogFiles)
        {
            if (budget <= 0) break;
            var tail = ReadTail(Path.Combine(logFolder, file), Math.Min(maxBytes, budget));
            if (string.IsNullOrWhiteSpace(tail)) continue;

            var clean = LogRedactor.Redact(tail, windowsUser, machineName)
                        ?? "[log omitted: it could not be checked for personal data]";
            logs[file] = clean;
            budget -= Encoding.UTF8.GetByteCount(clean);
        }
        return logs;
    }

    /// <summary>
    /// Zet invoer om in het bericht dat verstuurd of opgeslagen wordt. Alle tekst die de app
    /// zelf toevoegt (context, crash, logs) wordt opgeschoond; wat de gebruiker typte niet.
    /// </summary>
    /// <summary>
    /// "NullReferenceException: Object reference not set..." als voorgestelde titel. Opgeschoond zoals het crashbericht zelf:
    /// de titel komt uit de melding van Windows, niet van de speler, en rapport #9 (25 oktober 2026) stuurde zo de
    /// Windows-gebruikersnaam mee in "Could not find file 'C:\Users\...\Documents\PitCrew\DebugLogs'".
    /// </summary>
    public static string CrashTitle(CrashInfo crash, string? windowsUser = null, string? machineName = null)
    {
        var shortType = crash.Type[(crash.Type.LastIndexOf('.') + 1)..];
        var firstLine = (LogRedactor.Redact(crash.Message, windowsUser, machineName) ?? "").Split('\n', 2)[0].Trim();
        var title = firstLine.Length > 0 ? $"{shortType}: {firstLine}" : shortType;
        return title.Length > 120 ? title[..117] + "..." : title;
    }

    public static BugReportPayload Build(BugReportInput input, string logFolder,
        string? windowsUser = null, string? machineName = null)
    {
        string Clean(string? s) => LogRedactor.Redact(s, windowsUser, machineName) ?? "";

        var payload = new BugReportPayload
        {
            Kind = input.Crash != null ? BugReportKinds.Crash : input.Kind,
            Area = input.Area,
            Title = input.Title.Trim(),
            Description = input.Description.Trim(),
            Steps = input.Steps.Trim(),
            // The version the report is about: for a crash the one that crashed, not the one sending it (CrashInfo.Version)
            AppVersion = Clean(string.IsNullOrEmpty(input.Crash?.Version) ? ContextText(input.Context, "app_version") : input.Crash.Version),
            OsInfo = Clean(ContextText(input.Context, "os")),
            Language = ContextText(input.Context, "ui_language"),
            Game = Clean(ContextText(input.Context, "game")),
        };

        if (input.Crash != null)
        {
            payload.Crash = new CrashInfo
            {
                Type = Clean(input.Crash.Type),
                Message = Clean(input.Crash.Message),
                Stack = Clean(input.Crash.Stack),
                At = input.Crash.At,
                Version = Clean(input.Crash.Version),
            };
        }

        if (input.IncludeDiagnostics)
        {
            payload.Context = CleanContext(input.Context, windowsUser, machineName);
            if (input.Crash != null && !string.IsNullOrEmpty(input.Crash.Origin))
                payload.Context["crash_origin"] = input.Crash.Origin;
            if (input.Crash != null && !string.IsNullOrEmpty(input.Crash.Version))
                payload.Context["crash_app_version"] = input.Crash.Version;
            payload.Logs = CollectLogs(logFolder, windowsUser, machineName);
        }

        if (input.Screenshot is { Length: > 0 } shot && shot.Length <= MaxScreenshotBytes)
            payload.ScreenshotJpeg = shot;

        return payload;
    }

    private static string ContextText(Dictionary<string, object?> context, string key) =>
        context.TryGetValue(key, out var value) ? value?.ToString() ?? "" : "";

    private static Dictionary<string, object?> CleanContext(Dictionary<string, object?> context,
        string? windowsUser, string? machineName)
    {
        object? Walk(object? value) => value switch
        {
            string s => LogRedactor.Redact(s, windowsUser, machineName) ?? "",
            Dictionary<string, object?> d => d.ToDictionary(p => p.Key, p => Walk(p.Value)),
            _ => value,
        };
        return context.ToDictionary(p => p.Key, p => Walk(p.Value));
    }

    // ── Wat er verstuurd wordt, leesbaar ────────────────────────────────────────────────

    /// <summary>
    /// Het rapport als platte tekst: dit is wat de gebruiker in het venster ziet voordat hij
    /// op Versturen drukt, en wat als report.txt in het zipbestand zit. Alles wat verstuurd
    /// wordt staat erin; er gaat niets mee dat hier niet te lezen is.
    /// </summary>
    public static string RenderText(BugReportPayload p)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Type:        {p.Kind}");
        sb.AppendLine($"Area:        {p.Area}");
        sb.AppendLine($"Title:       {p.Title}");
        if (p.Description.Length > 0)
            sb.AppendLine().AppendLine(p.Kind == BugReportKinds.Feature ? "The idea" : "What happened").AppendLine(p.Description);
        if (p.Steps.Length > 0) sb.AppendLine().AppendLine("Steps").AppendLine(p.Steps);

        sb.AppendLine().AppendLine("── System ──");
        sb.AppendLine($"PitCrew:     {p.AppVersion}");
        sb.AppendLine($"Windows:     {p.OsInfo}");
        sb.AppendLine($"Language:    {p.Language}");
        sb.AppendLine($"Game:        {p.Game}");

        if (p.Crash != null)
        {
            sb.AppendLine().AppendLine("── Crash ──");
            sb.AppendLine($"{p.Crash.Type}: {p.Crash.Message}");
            sb.AppendLine(p.Crash.Stack);
        }

        if (p.Context.Count > 0)
        {
            sb.AppendLine().AppendLine("── Diagnostics ──");
            Flatten(sb, p.Context, "");
        }

        foreach (var (name, text) in p.Logs)
        {
            sb.AppendLine().AppendLine($"── {name} ({Encoding.UTF8.GetByteCount(text) / 1024} KB) ──");
            sb.AppendLine(text.TrimEnd());
        }

        sb.AppendLine().AppendLine("── Screenshot ──");
        sb.AppendLine(p.ScreenshotJpeg is { } shot ? $"included ({shot.Length / 1024} KB)" : "not included");
        return sb.ToString();
    }

    private static void Flatten(StringBuilder sb, Dictionary<string, object?> values, string prefix)
    {
        foreach (var (key, value) in values)
        {
            if (value is Dictionary<string, object?> nested) Flatten(sb, nested, prefix + key + ".");
            else sb.AppendLine($"{prefix}{key}: {value}");
        }
    }

    // ── Als zipbestand opslaan ──────────────────────────────────────────────────────────

    /// <summary>
    /// Schrijft het rapport als zipbestand: voor wie niet kan inloggen, of de server niet
    /// bereikt. report.json is precies het bericht dat verstuurd zou worden.
    /// </summary>
    public static void WriteZip(BugReportPayload payload, string zipPath)
    {
        using var stream = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        AddText(zip, "report.txt", RenderText(payload));
        AddText(zip, "report.json", JsonSerializer.Serialize(payload, PayloadJson));
        foreach (var (name, text) in payload.Logs)
            AddText(zip, "logs/" + name, text);
        if (payload.ScreenshotJpeg is { } shot)
        {
            var entry = zip.CreateEntry("screenshot.jpg", CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            entryStream.Write(shot, 0, shot.Length);
        }
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}

/// <summary>
/// De crash van vorige keer, bewaard tot de app weer draait en de gebruiker gevraagd kan
/// worden of het gemeld mag worden. Tijdens de crash zelf versturen kan niet: bij een fatale
/// fout is het proces weg voordat een HTTP-verzoek klaar is.
/// </summary>
public static class PendingCrash
{
    private const string FileName = "last_crash.json";

    /// <summary>Een crash van lang geleden is geen vraag meer waard.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    /// <summary>Legt de crash vast. Gooit nooit: dit draait midden in een foutafhandeling.</summary>
    public static void Save(string folder, Exception exception, string origin)
    {
        try
        {
            var root = exception;
            while (root.InnerException != null) root = root.InnerException;

            var info = new CrashInfo
            {
                // De onderliggende oorzaak, niet de TargetInvocationException eromheen:
                // die is bij elke crash hetzelfde en zegt niets.
                Type = root.GetType().FullName ?? root.GetType().Name,
                Message = LogRedactor.RedactSecrets(root.Message),   // a socket URL carries the login token
                Stack = root.StackTrace ?? "",
                At = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                Origin = origin,
            };
            var saved = new SavedCrash
            {
                Type = info.Type, Message = info.Message, Stack = info.Stack, At = info.At, Origin = origin, Version = RunningVersion(),
            };
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(saved, Json));
        }
        catch
        {
            // Een crash melden mag nooit zelf een crash worden.
        }
    }

    /// <summary>De bewaarde crash, of null als er geen is, hij beschadigd is of te oud.</summary>
    public static CrashInfo? Load(string folder, DateTime? now = null)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return null;
            var saved = JsonSerializer.Deserialize<SavedCrash>(File.ReadAllText(path), Json);
            if (saved == null || string.IsNullOrWhiteSpace(saved.Type)) return null;
            if (DateTime.TryParse(saved.At, out var when) && (now ?? DateTime.Now) - when > MaxAge) return null;
            return new CrashInfo
            {
                Type = saved.Type, Message = saved.Message, Stack = saved.Stack, At = saved.At, Origin = saved.Origin,
                Version = saved.Version,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Major.minor.build of the running app, as the diagnostics show it ("app_version").</summary>
    internal static string RunningVersion()
    {
        try
        {
            var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "";
        }
        catch { return ""; }
    }

    public static void Clear(string folder)
    {
        try { File.Delete(Path.Combine(folder, FileName)); }
        catch { /* een achtergebleven bestand kost hooguit een tweede vraag */ }
    }

    // CrashInfo.Origin is [JsonIgnore] (de server kent het niet); in het bestand moet hij wel staan.
    private sealed class SavedCrash
    {
        public string Type { get; set; } = "";
        public string Message { get; set; } = "";
        public string Stack { get; set; } = "";
        public string At { get; set; } = "";
        public string Origin { get; set; } = "";
        public string Version { get; set; } = "";
    }
}
