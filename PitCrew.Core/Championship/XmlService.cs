using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>Wordt gegooid bij een ongeldig of onverwacht XML-formaat.</summary>
    public class AiXmlFormatException : Exception
    {
        public AiXmlFormatException(string message) : base(message) { }
        public AiXmlFormatException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Exporteert naar het ECHTE AMS2 custom AI-formaat, zoals gedocumenteerd door Reiza Studios
    /// zelf ("Information for Customizing AI drivers in AMS2", forum.reizastudios.com):
    ///
    /// &lt;custom_ai_drivers&gt;
    ///   &lt;driver livery_name="Ministry Motorsport #51"&gt;
    ///     &lt;name&gt;John Smith&lt;/name&gt;
    ///     &lt;country&gt;USA&lt;/country&gt;
    ///     &lt;race_skill&gt;0.75&lt;/race_skill&gt;
    ///     ...
    ///   &lt;/driver&gt;
    /// &lt;/custom_ai_drivers&gt;
    ///
    /// Belangrijk: livery_name is een ATTRIBUUT op &lt;driver&gt;; alle overige velden zijn
    /// KIND-ELEMENTEN. Het bestand moet in UserData\CustomAIDrivers\ staan en exact heten
    /// zoals de voertuigklasse (zie VehicleClasses.cs).
    /// </summary>
    public static class XmlExporter
    {
        private const string RootTag = "custom_ai_drivers";
        private const string DriverTag = "driver";

        public static void Export(IEnumerable<Driver> drivers, string filePath)
        {
            if (drivers == null) throw new ArgumentNullException(nameof(drivers));
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("Bestandspad mag niet leeg zijn.", nameof(filePath));

            try
            {
                var root = new XElement(RootTag);

                foreach (var d in drivers)
                {
                    // livery_name is een attribuut; al het overige komt uit DriverFields.GameXml.
                    var driverElement = new XElement(DriverTag,
                        new XAttribute("livery_name", d.LiveryName ?? string.Empty));

                    foreach (var f in DriverFields.GameXml)
                    {
                        switch (f.Kind)
                        {
                            case FieldKind.Text:
                                // name/country: alleen schrijven als er iets ingevuld is.
                                var text = f.GetText(d);
                                if (!string.IsNullOrWhiteSpace(text))
                                    driverElement.Add(new XElement(f.Xml!, text));
                                break;

                            case FieldKind.DecimalNullable:
                                // Geavanceerde velden: alleen schrijven als expliciet ingesteld,
                                // zodat het spel anders op de originele coureur terugvalt.
                                var opt = f.GetNullableFloat(d);
                                if (opt.HasValue)
                                    driverElement.Add(new XElement(f.Xml!, F(opt.Value)));
                                break;

                            default: // Decimal: altijd een concrete waarde.
                                driverElement.Add(new XElement(f.Xml!, F(f.GetFloat(d))));
                                break;
                        }
                    }

                    root.Add(driverElement);
                }

                var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);

                // Schrijf eerst naar een tijdelijk bestand en verplaats pas bij succes,
                // in één atomaire stap (geen venster waarin het doelbestand ontbreekt).
                var tempPath = filePath + ".tmp";

                // Zonder byte order mark. XDocument.Save(string) zet er standaard een
                // voor, en AMS2 schrijft zijn eigen bestanden zonder. Die drie bytes
                // vooraan zijn niet zichtbaar maar staan wel voor de XML-declaratie.
                var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                using (var writer = new StreamWriter(tempPath, append: false, utf8NoBom))
                {
                    doc.Save(writer);
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new AiXmlFormatException($"Onverwachte fout bij het exporteren van de XML: {ex.Message}", ex);
            }
        }

        private static string F(float value, int decimals = 4) =>
            value.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Importeert een bestaand AMS2 custom_ai_drivers.xml bestand. Velden die niet in het
    /// spelbestand voorkomen (career-statistieken, achtergrondverhaal) krijgen verse
    /// standaardwaarden — die horen niet bij het spel-formaat en kunnen dus niet worden ingelezen.
    /// </summary>
    public static class XmlImporter
    {
        private const string RootTag = "custom_ai_drivers";
        private const string DriverTag = "driver";

        public static List<Driver> Import(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Bestandspad mag niet leeg zijn.", nameof(filePath));

            if (!File.Exists(filePath))
                throw new FileNotFoundException("Het geselecteerde XML-bestand kon niet worden gevonden.", filePath);

            XDocument doc;
            try
            {
                doc = XDocument.Load(filePath);
            }
            catch (System.Xml.XmlException ex)
            {
                throw new AiXmlFormatException(
                    $"Het bestand '{Path.GetFileName(filePath)}' is geen geldig XML-bestand:\n{ex.Message}", ex);
            }

            var root = doc.Root;
            if (root == null || !string.Equals(root.Name.LocalName, RootTag, StringComparison.OrdinalIgnoreCase))
            {
                throw new AiXmlFormatException(
                    $"Onverwacht XML-formaat: root-element '<{RootTag}>' niet gevonden. " +
                    $"Gevonden root: '<{root?.Name.LocalName ?? "(geen)"}>'.\n\n" +
                    "Let op: sommige oudere/zelfgemaakte exports gebruiken per ongeluk " +
                    "'<custom_auto_input>' — dat is geen geldig AMS2-formaat.");
            }

            var result = new List<Driver>();
            var errors = new List<string>();
            var index = 0;

            // Id's worden bewust NIET hier toegekend: de aanroeper (Form1) is de enige
            // id-autoriteit en hernummert de geïmporteerde coureurs botsingsvrij.
            foreach (var element in root.Elements(DriverTag))
            {
                index++;
                try
                {
                    result.Add(ParseDriver(element));
                }
                catch (Exception ex)
                {
                    errors.Add($"Coureur #{index}: {ex.Message}");
                }
            }

            if (errors.Count > 0)
            {
                throw new AiXmlFormatException(
                    $"{errors.Count} van de {index} coureur(s) konden niet worden ingelezen:\n" +
                    string.Join("\n", errors));
            }

            return result;
        }

        private static Driver ParseDriver(XElement element)
        {
            var liveryName = element.Attribute("livery_name")?.Value;
            if (string.IsNullOrWhiteSpace(liveryName))
                throw new AiXmlFormatException("Verplicht attribuut 'livery_name' ontbreekt of is leeg.");

            var driver = new Driver { LiveryName = liveryName };

            foreach (var f in DriverFields.GameXml)
            {
                switch (f.Kind)
                {
                    case FieldKind.Text:
                        f.SetText(driver, GetChildText(element, f.Xml!, f.ImportText));
                        break;
                    case FieldKind.DecimalNullable:
                        f.SetNullableFloat(driver, GetChildFloatOrNull(element, f.Xml!));
                        break;
                    default: // Decimal
                        f.SetFloat(driver, GetChildFloat(element, f.Xml!, f.ImportDefault, f.ImportClamp));
                        break;
                }
            }

            // Career-velden bestaan niet in het spelformaat: verse standaardwaarden.
            driver.BaseSkillLevel = driver.RaceSkill;
            driver.Volatility = 0.03f;
            return driver;
        }

        private static string GetChildText(XElement element, string tagName, string defaultValue)
        {
            var child = element.Element(tagName);
            return child == null || string.IsNullOrWhiteSpace(child.Value) ? defaultValue : child.Value;
        }

        private static float GetChildFloat(XElement element, string tagName, float defaultValue, bool clamp = true)
        {
            var child = element.Element(tagName);
            if (child == null) return defaultValue;

            if (!float.TryParse(child.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new AiXmlFormatException($"Element '<{tagName}>' bevat geen geldig getal ('{child.Value}').");

            return clamp ? Math.Clamp(value, 0.00f, 1.00f) : value;
        }

        private static float? GetChildFloatOrNull(XElement element, string tagName)
        {
            var child = element.Element(tagName);
            if (child == null) return null;

            if (!float.TryParse(child.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new AiXmlFormatException($"Element '<{tagName}>' bevat geen geldig getal ('{child.Value}').");

            return value;
        }
    }
}
