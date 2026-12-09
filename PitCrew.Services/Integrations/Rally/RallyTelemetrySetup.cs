using System.Text;
using System.Xml.Linq;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services.Integrations.Rally;

/// <summary>
/// De telemetrie van de rallygames aanzetten en nakijken. Beide games sturen UDP als dat in hun
/// eigen instellingen staat; PitCrew schrijft daar alleen die ene instelling bij, met een reservekopie,
/// en nooit terwijl de game draait (die schrijft zijn instellingen bij het afsluiten terug).
/// </summary>
public static class RallyTelemetrySetup
{
    public static string? SelectedDr2ConfigPath { get; set; }
    public static string? SelectedRbrFolder { get; set; }
    public enum State { NotFound, Disabled, WrongFormat, Ready }

    public sealed record Status(State State, int Port, string? Path);

    // ─── DiRT Rally 2.0 ───────────────────────────────────────────────────

    public static string Dr2ConfigPath
    {
        get
        {
            if (SelectedDr2ConfigPath is { } selected && Path.IsPathRooted(selected) && File.Exists(selected)) return selected;
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(documents)) documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
            string Config(string doc) => Path.Combine(doc, "My Games", "DiRT Rally 2.0", "hardwaresettings", "hardware_settings_config.xml");
            if (!OperatingSystem.IsWindows())
            {
                var configured = ProtonPaths.Documents("690790").Select(Config).FirstOrDefault(File.Exists);
                if (configured != null) return configured;
            }
            return Config(documents);
        }
    }

    /// <summary>
    /// Staat de UDP-telemetrie van DiRT Rally 2.0 aan, in het formaat dat PitCrew leest
    /// (extradata="3"), en op welke poort? PitCrew luistert op die poort.
    /// </summary>
    public static Status ReadDirtRally2(string? configPath = null)
    {
        var path = configPath ?? Dr2ConfigPath;
        if (!File.Exists(path)) return new Status(State.NotFound, 20777, null);
        try
        {
            var udp = XDocument.Load(path).Descendants("motion_platform").Elements("udp").FirstOrDefault();
            if (udp == null) return new Status(State.Disabled, 20777, path);
            int port = int.TryParse((string?)udp.Attribute("port"), out var p) && p is > 0 and < 65536 ? p : 20777;
            bool enabled = string.Equals((string?)udp.Attribute("enabled"), "true", StringComparison.OrdinalIgnoreCase);
            if (!enabled) return new Status(State.Disabled, port, path);
            if ((string?)udp.Attribute("extradata") != "3") return new Status(State.WrongFormat, port, path);
            return new Status(State.Ready, port, path);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return new Status(State.NotFound, 20777, path);
        }
    }

    /// <summary>Zet &lt;udp enabled="true" extradata="3"&gt; (de poort blijft wat er stond, anders 20777).</summary>
    public static string? EnableDirtRally2()
    {
        if (ProcessCheck.AnyRunning(DirtRally2UdpReader.ProcessNames)) return "running";
        return EnableDirtRally2At(Dr2ConfigPath);
    }

    /// <summary>Hetzelfde op een gegeven bestand (voor de test op een kopie).</summary>
    public static string? EnableDirtRally2At(string path)
    {
        if (!File.Exists(path)) return "notfound";
        try
        {
            Backup(path);
            var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
            var motion = doc.Descendants("motion_platform").FirstOrDefault();
            if (motion == null)
            {
                motion = new XElement("motion_platform");
                doc.Root!.Add(motion);
            }
            var udp = motion.Element("udp");
            if (udp == null)
            {
                udp = new XElement("udp");
                motion.Add(udp);
            }
            udp.SetAttributeValue("enabled", "true");
            udp.SetAttributeValue("extradata", "3");
            if (udp.Attribute("ip") == null) udp.SetAttributeValue("ip", "127.0.0.1");
            if (udp.Attribute("port") == null) udp.SetAttributeValue("port", "20777");
            if (udp.Attribute("delay") == null) udp.SetAttributeValue("delay", "1");
            using var buffer = new MemoryStream();
            using (var writer = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true)) doc.Save(writer, SaveOptions.DisableFormatting);
            WriteAtomic(path, buffer.ToArray());
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    // ─── Richard Burns Rally (RallySimFans, NGP-plugin) ───────────────────

    /// <summary>Het adres waar PitCrew luistert; 6776 is de standaard die andere programma's gebruiken.</summary>
    public const string RbrEndpoint = "127.0.0.1:6777";
    public const int RbrPort = 6777;

    // De instellingen vragen de status bij elke verversing: niet elke keer alle schijven af.
    private static readonly object RbrLock = new();
    private static string? _rbrDir;
    private static DateTime _rbrScannedUtc;
    private static readonly TimeSpan RbrRescanAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// De map van RBR met de NGP-plugin (RichardBurnsRally.ini met een [NGP]-sectie). Een gevonden
    /// map wordt onthouden; niets gevonden wordt pas na een minuut opnieuw gezocht.
    /// </summary>
    public static string? FindRbrInstall()
    {
        if (SelectedRbrFolder is { } selected && File.Exists(Path.Combine(selected, "RichardBurnsRally.ini"))) return selected;
        lock (RbrLock)
        {
            if (_rbrDir != null)
            {
                if (File.Exists(Path.Combine(_rbrDir, "RichardBurnsRally.ini"))) return _rbrDir;
                _rbrDir = null;
                _rbrScannedUtc = default;
            }
            if (DateTime.UtcNow - _rbrScannedUtc < RbrRescanAfter) return null;
            _rbrScannedUtc = DateTime.UtcNow;
            _rbrDir = ScanForRbr();
            return _rbrDir;
        }
    }

    private static string? ScanForRbr()
    {
        var candidates = new List<string>();
        var explicitPath = Environment.GetEnvironmentVariable("RBR_DIR");
        if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath);
        if (!OperatingSystem.IsWindows())
        {
            candidates.AddRange(SteamLibrary.GameFolders("steamapps/common/Richard Burns Rally"));
            foreach (var prefix in ProtonPaths.AllPrefixes())
            {
                foreach (var relative in new[] { "drive_c/Richard Burns Rally", "drive_c/Games/Richard Burns Rally", "drive_c/Program Files/Richard Burns Rally", "drive_c/Program Files (x86)/Richard Burns Rally" })
                    candidates.Add(Path.Combine(prefix, relative));
            }
        }
        if (OperatingSystem.IsWindows())
        {
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    candidates.Add(Path.Combine(drive.RootDirectory.FullName, "Richard Burns Rally"));
                    candidates.Add(Path.Combine(drive.RootDirectory.FullName, "Games", "Richard Burns Rally"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Steam", "steamapps", "common", "Richard Burns Rally"));
        }
        foreach (var dir in candidates)
        {
            var ini = Path.Combine(dir, "RichardBurnsRally.ini");
            try
            {
                if (File.Exists(ini) && File.ReadLines(ini).Any(l => l.Trim().Equals("[NGP]", StringComparison.OrdinalIgnoreCase)))
                    return dir;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public static Status ReadRbr(string? chosenFolder = null)
    {
        var dir = chosenFolder ?? FindRbrInstall();
        if (dir == null) return new Status(State.NotFound, RbrPort, null);
        var ini = Path.Combine(dir, "RichardBurnsRally.ini");
        try
        {
            var ngp = ReadSection(File.ReadAllLines(ini), "NGP");
            bool enabled = ngp.TryGetValue("udpTelemetry", out var on) && on.Trim() == "1";
            bool ours = ngp.TryGetValue("udpTelemetryEndpoints", out var endpoints)
                        && endpoints.Split(',').Any(e => e.Trim() == RbrEndpoint);
            return new Status(enabled && ours ? State.Ready : State.Disabled, RbrPort, ini);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Status(State.NotFound, RbrPort, ini);
        }
    }

    /// <summary>Zet udpTelemetry=1 en voegt het adres van PitCrew toe aan udpTelemetryEndpoints.</summary>
    public static string? EnableRbr()
    {
        if (ProcessCheck.AnyRunning(RbrUdpReader.ProcessNames)) return "running";
        var dir = FindRbrInstall();
        if (dir == null) return "notfound";
        return EnableRbrAt(Path.Combine(dir, "RichardBurnsRally.ini"));
    }

    /// <summary>Hetzelfde op een gegeven RichardBurnsRally.ini (voor de test op een kopie).</summary>
    public static string? EnableRbrAt(string ini)
    {
        try
        {
            Backup(ini);
            var raw = File.ReadAllBytes(ini);
            var text = Encoding.Latin1.GetString(raw);
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            int start = lines.FindIndex(l => l.Trim().Equals("[NGP]", StringComparison.OrdinalIgnoreCase));
            if (start < 0) return "nongp";
            int end = lines.FindIndex(start + 1, l => l.TrimStart().StartsWith('['));
            if (end < 0) end = lines.Count;

            void Set(string key, Func<string?, string> value)
            {
                for (int i = start + 1; i < end; i++)
                {
                    var t = lines[i].Trim();
                    if (t.StartsWith(';') || !t.Contains('=')) continue;
                    var parts = t.Split('=', 2);
                    if (!parts[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                    lines[i] = key + "=" + value(parts[1].Trim());
                    return;
                }
                lines.Insert(end, key + "=" + value(null));
                end++;
            }
            Set("udpTelemetry", _ => "1");
            Set("udpTelemetryEndpoints", old =>
            {
                var list = (old ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (!list.Contains(RbrEndpoint)) list.Add(RbrEndpoint);
                return string.Join(",", list);
            });
            WriteAtomic(ini, Encoding.Latin1.GetBytes(string.Join(newline, lines)));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    // ─── hulp ─────────────────────────────────────────────────────────────

    private static Dictionary<string, string> ReadSection(string[] lines, string section)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inside = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inside = line.Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inside || line.StartsWith(';') || !line.Contains('=')) continue;
            var parts = line.Split('=', 2);
            result[parts[0].Trim()] = parts[1].Trim();
        }
        return result;
    }

    /// <summary>Eén reservekopie naast het bestand, van voor PitCrew er iets aan veranderde.</summary>
    private static void Backup(string path)
    {
        var backup = path + ".pitcrew.bak";
        if (!File.Exists(backup)) File.Copy(path, backup);
    }
    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + ".pitcrew-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            File.Move(temp, path, overwrite: true);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
    }
}
