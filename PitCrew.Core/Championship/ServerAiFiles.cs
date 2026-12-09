using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// The AI drivers of the PitCrew AMS2 server as custom AI files (18 October 2026: "add these AI drivers to the online
    /// races"). The dedicated server only fills the grid with AI and knows no names or skills; AMS2 takes those from
    /// UserData\CustomAIDrivers\&lt;class&gt;.xml in the game folder, per livery. The admin page decides who drives which
    /// livery in which class (server: routes/server_ai_routes.py), the app writes the files here.
    ///
    /// A file this class did not write (a championship's, the player's own) is never touched: ours start with
    /// <see cref="Marker"/>. A class that left the server's list loses its file again, but only ours.
    /// </summary>
    public static class ServerAiFiles
    {
        public const string Marker = "PitCrew server AI";

        /// <summary>One driver in one livery: the name, the country, the livery and the skills by their XML name.</summary>
        public sealed record Entry(string Name, string Country, string LiveryName, IReadOnlyDictionary<string, double> Skills);

        public sealed record Result(List<string> Written, List<string> Unchanged, List<string> KeptOwn, List<string> Removed);

        /// <summary>The XML AMS2 reads, with the marker comment first.</summary>
        public static string Xml(IEnumerable<Entry> entries)
        {
            var root = new XElement("custom_ai_drivers",
                new XComment($" {Marker}: written by the PitCrew app from the PitCrew AMS2 server's list. Edited by hand? It is "
                             + "written again at the next start of PitCrew; remove this comment to keep your own file. "));
            foreach (var e in entries)
            {
                var d = new XElement("driver", new XAttribute("livery_name", e.LiveryName));
                if (!string.IsNullOrWhiteSpace(e.Name)) d.Add(new XElement("name", e.Name));
                if (!string.IsNullOrWhiteSpace(e.Country)) d.Add(new XElement("country", e.Country));
                foreach (var f in DriverFields.GameXml.Where(f => f.Kind == FieldKind.Decimal))
                    if (e.Skills.TryGetValue(f.Xml!, out var v))
                        d.Add(new XElement(f.Xml!, v.ToString("F4", CultureInfo.InvariantCulture)));
                root.Add(d);
            }
            var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
            using var w = new Utf8StringWriter();
            doc.Save(w);
            return w.ToString();
        }

        /// <summary>
        /// Writes one file per class into <paramref name="dir"/> (CustomAIDrivers). A class name must be a plain file name.
        /// </summary>
        public static Result Write(string dir, IReadOnlyDictionary<string, List<Entry>> classes)
        {
            var result = new Result(new(), new(), new(), new());
            Directory.CreateDirectory(dir);
            foreach (var (cls, entries) in classes)
            {
                if (entries.Count == 0 || !SafeName(cls)) continue;
                string path = Path.Combine(dir, cls + ".xml");
                string xml = Xml(entries);
                if (File.Exists(path))
                {
                    string old = File.ReadAllText(path);
                    if (!old.Contains(Marker)) { result.KeptOwn.Add(cls); continue; }
                    if (old == xml) { result.Unchanged.Add(cls); continue; }
                }
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, path, overwrite: true);
                result.Written.Add(cls);
            }
            // Ours, for a class the server no longer has: gone
            foreach (var file in Directory.GetFiles(dir, "*.xml"))
            {
                string cls = Path.GetFileNameWithoutExtension(file);
                if (classes.ContainsKey(cls) && classes[cls].Count > 0) continue;
                try
                {
                    if (File.ReadAllText(file).Contains(Marker)) { File.Delete(file); result.Removed.Add(cls); }
                }
                catch (IOException) { }
            }
            return result;
        }

        private static bool SafeName(string cls) =>
            cls.Length is > 0 and <= 64 && cls.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && cls.Trim() == cls && cls != "." && cls != "..";

        private sealed class Utf8StringWriter : StringWriter
        {
            public override Encoding Encoding => new UTF8Encoding(false);
        }
    }
}
