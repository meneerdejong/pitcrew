using System.Text.RegularExpressions;

namespace PitCrewSharp.Core.Setup.Screen;

/// <summary>One setting read off the game's setup screen. Fixed: shown, but it cannot be changed on this car.</summary>
public sealed record SetupScreenItem(SetupParam Param, Axle Axle, string Label, string Value, bool Fixed);

/// <summary>
/// How a game shows what can be changed. Panels (AMS2): a setting the car lacks is a grey label with no value. Arrows
/// (RaceRoom): a setting that can be changed has arrows on both sides of its row, one that cannot has none.
/// </summary>
public enum SetupScreenStyle { Auto, Panels, Arrows }

/// <summary>What one picture of the setup screen showed.</summary>
public sealed record SetupScreenReading(IReadOnlyList<SetupScreenItem> Items)
{
    /// <summary>
    /// Enough different settings with a value next to them to be the setup screen, not a menu that happens to say "ABS TC".
    /// </summary>
    public bool IsSetupScreen => Adjustable >= SetupScreenReader.MinSettings;

    /// <summary>Different settings shown as adjustable.</summary>
    public int Adjustable => Items.Where(i => !i.Fixed).Select(i => i.Param).Distinct().Count();
}

/// <summary>
/// Reads the setup screen of AMS2 and RaceRoom from what the OCR saw: their setup files are encrypted (22 November 2026),
/// so the screen the driver looks at is the one place that says what the car can adjust.
///
/// Fitted to AMS2's screens as the owner opened them on 22 November 2026 (Ginetta G58, Ligier JS P217, Audi R8 LMS GT3,
/// Formula Ultimate Gen3; fixtures in tools/setup-screen-test): panels side by side, each under a heading (FRONT LEFT,
/// FRONT CENTRE, REAR RIGHT, BRAKES, CHASSIS, GEAR RATIOS, REAR DIFFERENTIAL), a label on the left of the panel and its
/// value in the middle of it. A setting the car does not have is shown greyed with no value ("Caster Angle" on the
/// Ginetta, "3rd Spring", "Boost Pressure"): a label with nothing after it in its panel is read as not adjustable, unless
/// the label is drawn white like the adjustable ones (the OCR does not read every short value, "80%" least of all).
/// Front or rear comes from the label ("Front Duct Opening", "Rear Downforce"), else from the heading of the panel the
/// label is in.
///
/// RaceRoom (seen the same day: BMW M4 GT3 DTM, KTM X-Bow GT2, Lamborghini SC63, Mazda RT24-P, Mercedes 190E, Mistral
/// M530): tabs GENERAL, FRONT, REAR, ELECTRONICS, DRIVELINE; label and value on one row ("SPRING RATE 280.0 N/mm"),
/// arrows on both sides when it can be changed, none when not ("DOWNFORCE 1", "REV LIMIT", the gear ratios of most cars).
/// The SHARED panel at the top of FRONT and REAR belongs to that axle. The help panel's headings ("BRAKE BIAS" over its
/// explanation) have neither value nor arrows and are left out. A layout with Front and Rear columns is read too.
/// English labels only.
/// </summary>
public static class SetupScreenReader
{
    public const int MinSettings = 4;

    /// <summary>Settings that are set per axle; the rest (diff, gears, brake bias, electronics) belong to the car.</summary>
    private static readonly HashSet<SetupParam> PerAxle = new()
    {
        SetupParam.TyrePressure, SetupParam.Camber, SetupParam.Toe, SetupParam.Caster, SetupParam.Springs,
        SetupParam.AntiRollBar, SetupParam.SlowBump, SetupParam.SlowRebound, SetupParam.FastBump, SetupParam.FastRebound,
        SetupParam.RideHeight, SetupParam.Packers, SetupParam.BrakeDucts, SetupParam.FrontWing, SetupParam.RearWing,
        SetupParam.ThirdSpring, SetupParam.ThirdBumpStop, SetupParam.ThirdSlowBump, SetupParam.ThirdSlowRebound,
        SetupParam.ThirdFastBump, SetupParam.ThirdFastRebound, SetupParam.TyreCompound,
    };

    /// <summary>English labels, normalised (<see cref="Norm"/>); null: a label of the screen that is none of Carlo's settings.</summary>
    private static readonly (string Label, SetupParam? Param, Axle Axle)[] Labels = Build(new (SetupParam?, Axle, string[])[]
    {
        (SetupParam.TyrePressure, Axle.Both, new[] { "tyre pressure", "tire pressure", "cold pressure", "pressure", "tyre pressures", "tire pressures" }),
        (SetupParam.Camber, Axle.Both, new[] { "camber", "camber angle", "static camber" }),
        (SetupParam.Toe, Axle.Both, new[] { "toe", "toe in", "toe out", "toe angle", "toe in angle", "toe out angle" }),
        (SetupParam.Caster, Axle.Both, new[] { "caster", "castor", "caster angle", "castor angle" }),
        (SetupParam.Springs, Axle.Both, new[] { "spring rate", "spring", "springs", "spring stiffness", "wheel rate" }),
        (SetupParam.AntiRollBar, Axle.Both, new[] { "anti roll bar", "antiroll bar", "anti rollbar", "arb", "sway bar", "anti sway bar", "roll bar", "stabiliser", "stabilizer" }),
        (SetupParam.SlowBump, Axle.Both, new[] { "slow bump", "bump slow", "slow compression", "compression slow", "bump", "compression", "low speed bump", "low speed compression" }),
        (SetupParam.SlowRebound, Axle.Both, new[] { "slow rebound", "rebound slow", "rebound", "low speed rebound" }),
        (SetupParam.FastBump, Axle.Both, new[] { "fast bump", "bump fast", "fast compression", "compression fast", "high speed bump", "high speed compression" }),
        (SetupParam.FastRebound, Axle.Both, new[] { "fast rebound", "rebound fast", "high speed rebound" }),
        (SetupParam.RideHeight, Axle.Both, new[] { "ride height", "ride heights" }),
        (SetupParam.Packers, Axle.Both, new[] { "packer", "packers", "bump stop", "bumpstop", "bump stops", "bump stop gap", "bump rubber" }),
        (SetupParam.FrontWing, Axle.Front, new[] { "front wing", "splitter", "front flap", "front wing angle", "front downforce" }),
        // RaceRoom's SHARED panel: "DOWNFORCE" on the front tab, "WING ANGLE" on the rear; the axle decides which wing.
        (SetupParam.FrontWing, Axle.Both, new[] { "downforce" }),
        (SetupParam.RearWing, Axle.Rear, new[] { "rear wing", "rear flap", "rear wing angle", "rear spoiler", "spoiler", "rear downforce" }),
        (SetupParam.RearWing, Axle.Both, new[] { "wing", "wing angle" }),
        (SetupParam.BrakeBias, Axle.Both, new[] { "brake bias", "brake balance", "brake distribution", "brake bias front" }),
        (SetupParam.BrakePressure, Axle.Both, new[] { "brake pressure", "brake force", "brake power", "max brake pressure" }),
        (SetupParam.BrakeDucts, Axle.Both, new[] { "brake duct", "brake ducts", "brake cooling", "brake duct opening", "duct opening" }),
        (SetupParam.Radiator, Axle.Both, new[] { "radiator", "radiator opening", "radiator tape", "engine cooling", "radiator size" }),
        (SetupParam.DiffPower, Axle.Both, new[] { "power lock", "accel lock", "acceleration lock", "diff power", "power ramp", "diff lock power", "differential power", "bias ratio power" }),
        (SetupParam.DiffCoast, Axle.Both, new[] { "coast lock", "diff coast", "coast ramp", "decel lock", "deceleration lock", "differential coast", "bias ratio coast" }),
        (SetupParam.DiffPreload, Axle.Both, new[] { "preload", "diff preload", "differential preload", "preload torque" }),
        (SetupParam.FinalDrive, Axle.Both, new[] { "final drive", "final ratio", "final drive ratio", "diff ratio", "final gear" }),
        (SetupParam.GearRatios, Axle.Both, new[] { "1st gear", "2nd gear", "3rd gear", "4th gear", "5th gear", "6th gear", "7th gear", "8th gear",
                                                   "gear 1", "gear 2", "gear 3", "gear 4", "gear 5", "gear 6", "first gear", "gear ratio", "gear ratios" }),
        (SetupParam.TractionControl, Axle.Both, new[] { "traction control", "tc", "tc level", "tc map" }),
        (SetupParam.Abs, Axle.Both, new[] { "abs", "abs level", "abs map", "anti lock brakes", "antilock brakes", "anti lock braking" }),
        (SetupParam.EngineBraking, Axle.Both, new[] { "engine braking", "engine brake", "engine brake map", "engine braking reduction" }),
        (SetupParam.EngineMap, Axle.Both, new[] { "engine map", "fuel map", "engine mapping", "mixture", "power map", "map" }),
        // The rest of the garage (SetupParam since 22 November): known to the car's list, never advised on by Carlo.
        (SetupParam.ThirdSpring, Axle.Both, new[] { "3rd spring", "third spring", "heave spring" }),
        (SetupParam.SteeringLock, Axle.Both, new[] { "steering lock" }),
        (SetupParam.FuelLevel, Axle.Both, new[] { "fuel", "fuel load" }),
        (SetupParam.DiffClutches, Axle.Both, new[] { "clutches", "clutch plates" }),
        (SetupParam.BoostPressure, Axle.Both, new[] { "boost pressure", "boost" }),
        (SetupParam.WeightJacker, Axle.Both, new[] { "weight jacker" }),
        (SetupParam.RevLimit, Axle.Both, new[] { "rev limit", "rev limiter" }),
        (SetupParam.FfbMultiplier, Axle.Both, new[] { "ffb multiplier", "vehicle ffb gain" }),
        (SetupParam.TyreCompound, Axle.Both, new[] { "tyre compound", "tire compound" }),
        (SetupParam.TyreCompound, Axle.Front, new[] { "front tyres", "front tyre compound", "front tires" }),
        (SetupParam.TyreCompound, Axle.Rear, new[] { "rear tyres", "rear tyre compound", "rear tires" }),
        // On the screen, not a setting: they end a label's row and keep their own value from being read as someone else's.
        (null, Axle.Both, new[] { "spool", "geared lsd", "clutch lsd", "viscous lsd", "viscous lock", "ratcheting", "automatic gears",
                                   "reaction speed", "damping", "longitudinal weight bias", "lateral weight bias",
                                   "setup name", "setup description", "symmetrical setup", "pit strategy",
                                   "car steering range", "steering wheel range" }),
    });

    /// <summary>In AMS2's centre panels these are the third spring's, not the wheels'.</summary>
    private static readonly Dictionary<SetupParam, SetupParam> ThirdElement = new()
    {
        [SetupParam.Springs] = SetupParam.ThirdSpring, [SetupParam.Packers] = SetupParam.ThirdBumpStop,
        [SetupParam.SlowBump] = SetupParam.ThirdSlowBump, [SetupParam.SlowRebound] = SetupParam.ThirdSlowRebound,
        [SetupParam.FastBump] = SetupParam.ThirdFastBump, [SetupParam.FastRebound] = SetupParam.ThirdFastRebound,
    };

    private static readonly string[] FixedWords = { "fixed", "n/a", "na", "locked", "non adjustable", "not adjustable", "-", "--", "—", "–" };
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex InWordCapitalI = new(@"(?<=[a-z])I", RegexOptions.Compiled);

    private static (string, SetupParam?, Axle)[] Build((SetupParam? P, Axle A, string[] L)[] table) =>
        table.SelectMany(t => t.L.Select(l => (l, t.P, t.A))).OrderByDescending(x => x.l.Split(' ').Length).ThenByDescending(x => x.l.Length).ToArray();

    /// <summary>
    /// Lowercase, punctuation to spaces, single spaces: "Anti-Roll Bar:" becomes "anti roll bar". The OCR reads a lowercase l
    /// after another lowercase letter as a capital I ("Anti-RoII Bar", 22 November): put back first.
    /// </summary>
    public static string Norm(string s)
    {
        string prev;
        do { prev = s; s = InWordCapitalI.Replace(s, "l"); } while (s != prev);
        s = s.ToLowerInvariant();
        foreach (var c in new[] { '-', ':', '_', '.', ',', '‐' }) s = s.Replace(c, ' ');
        return Spaces.Replace(s, " ").Trim();
    }

    private sealed class Cell
    {
        public required List<ScreenWord> Words { get; init; }
        public string Text => string.Join(" ", Words.Select(w => w.Text));
        public float X => Words[0].X;
        public float Right => Words[^1].Right;
        public float MidY => Words.Average(w => w.MidY);
        public float H => Words.Max(w => w.Height);
        public float Brightness => Words.Max(w => w.Brightness);
        // A label at the start of the cell, with what follows it in the cell.
        public (string Label, SetupParam? Param, Axle Axle)? Label;
        public string Rest = "";
        public bool Heading;
        public Axle HeadingAxle;
        // RaceRoom's arrows: a mark left of the cell's line (first cell of it) and right of it (last cell).
        public bool? LeftArrow, RightArrow;
    }

    public static SetupScreenReading Read(ScreenText text, SetupScreenStyle style = SetupScreenStyle.Auto)
    {
        var cells = Cells(text);
        foreach (var c in cells) Classify(c);
        if (style == SetupScreenStyle.Auto)
            style = cells.Count(c => c.Label != null && c.LeftArrow == true && c.RightArrow == true) >= 2 ? SetupScreenStyle.Arrows : SetupScreenStyle.Panels;
        bool arrows = style == SetupScreenStyle.Arrows;

        // A screen whose headings are all front (RaceRoom's FRONT tab: SHARED, FRONT LEFT, FRONT RIGHT) is the front's.
        bool front = cells.Any(c => c.Heading && c.HeadingAxle == Axle.Front), rear = cells.Any(c => c.Heading && c.HeadingAxle == Axle.Rear);
        Axle screenAxle = front && !rear ? Axle.Front : rear && !front ? Axle.Rear : Axle.Both;

        // Front and Rear as column heads on one row (a layout like RaceRoom's may be): their centres.
        var columns = ColumnHeads(cells);

        // White and grey labels: the lightest label sets what white is on this picture (the OCR misses short values like
        // "80%", so a white label with no value read is still a setting the car has).
        var measured = cells.Where(c => c.Label != null && c.Brightness >= 0).Select(c => c.Brightness).ToList();
        float white = measured.Count >= 4 ? measured.Max() : -1;
        bool? Lit(Cell c) => white <= 0 || c.Brightness < 0 ? null : c.Brightness >= white * 0.8f;

        var items = new List<SetupScreenItem>();
        foreach (var c in cells.Where(c => c.Label is { Param: not null }))
        {
            var (label, param, inherent) = c.Label!.Value;
            var p = param!.Value;
            // AMS2's FRONT CENTRE and REAR CENTRE panels hold the third spring and its dampers and bump stop: not the
            // corners' (the Ginetta: bump stop 10mm at the wheels, 5mm in the centre), so they are read as the third
            // spring's own settings. Toe and the anti-roll bar there are the axle's. A ride height there is neither.
            if ((ThirdElement.ContainsKey(p) || p == SetupParam.RideHeight) && PanelHeading(c, cells, text.Width) is { } middle
                && Regex.IsMatch(Norm(middle.Text), @"\bcent(re|er)\b"))
            {
                if (!ThirdElement.TryGetValue(p, out var third)) continue;
                p = third;
            }
            var rowMates = cells.Where(o => o != c && Math.Abs(o.MidY - c.MidY) < Math.Max(4, c.H * 0.6) && o.X > c.X)
                                .OrderBy(o => o.X).ToList();
            // The panel ends where the next label on the row starts.
            var nextLabel = rowMates.FirstOrDefault(o => o.Label != null || o.Heading);
            var valueCells = rowMates.TakeWhile(o => o != nextLabel).ToList();
            // And where its heading says the panel ends: the heading stands centred over it and the label at its left edge.
            // A value the OCR missed ("50%") must not take the next panel's text instead (AMS2's tyre gauge beside the
            // rear brake duct, 22 November).
            if (PanelHeading(c, cells, text.Width) is { } panel)
            {
                float centre = (panel.X + panel.Right) / 2, right = centre + (centre - c.X);
                valueCells = valueCells.Where(v => v.X < right).ToList();
            }

            if (c.Rest.Length == 0 && columns.Count >= 2 && inherent == Axle.Both && valueCells.Count > 0)
            {
                foreach (var (colAxle, colX) in columns)
                {
                    var under = valueCells.Where(v => Math.Abs((v.X + v.Right) / 2 - colX) < Math.Max(60, text.Width * 0.06)).ToList();
                    if (under.Count == 0) continue;
                    var v = Tidy(string.Join(" ", under.Select(u => u.Text)));
                    items.Add(new SetupScreenItem(p, PerAxle.Contains(p) ? colAxle : Axle.Both, label, v, IsFixedWord(v)));
                }
                continue;
            }

            var value = c.Rest.Length > 0 ? c.Rest : Tidy(string.Join(" ", valueCells.Select(v => v.Text)));
            if (value.Length > 0 && !LooksLikeValue(value)) value = "";
            bool isFixed;
            if (arrows)
            {
                // Arrows on both sides: it can be changed. The right arrow is beyond the value when that is its own cell.
                bool? right = c.Rest.Length > 0 || valueCells.Count == 0 ? c.RightArrow : valueCells[^1].RightArrow;
                // No value read: only arrows on both sides make it a setting (a heading of the help panel has none).
                if (value.Length == 0 && !(c.LeftArrow == true && right == true)) continue;
                isFixed = IsFixedWord(value) || (c.LeftArrow == false && right == false);
            }
            else isFixed = value.Length == 0 ? Lit(c) != true : IsFixedWord(value);

            Axle axle = inherent;
            if (axle == Axle.Both) axle = HeadingAbove(c, cells, text.Width);
            if (axle == Axle.Both) axle = screenAxle;
            if (p is SetupParam.FrontWing or SetupParam.RearWing && inherent == Axle.Both)
                p = axle == Axle.Front ? SetupParam.FrontWing : SetupParam.RearWing;
            if (!PerAxle.Contains(p)) axle = Axle.Both;
            items.Add(new SetupScreenItem(p, axle, label, value, isFixed));
        }

        // One item per setting and axle: shown with a value anywhere (FRONT LEFT) beats shown empty elsewhere (the greyed
        // third-spring dampers of FRONT CENTRE, the front differential of a rear-wheel-drive car).
        var merged = items.GroupBy(i => (i.Param, i.Axle))
                          .Select(g => g.FirstOrDefault(i => !i.Fixed) ?? g.First())
                          .ToList();
        return new SetupScreenReading(merged);
    }

    /// <summary>Words of an OCR line, split where a wide gap is (a label and its value can land in one line).</summary>
    private static List<Cell> Cells(ScreenText text)
    {
        var cells = new List<Cell>();
        foreach (var line in text.Lines)
        {
            var words = line.Words.Where(w => w.Text.Length > 0).OrderBy(w => w.X).ToList();
            var current = new List<ScreenWord>();
            var ofLine = new List<Cell>();
            foreach (var w in words)
            {
                if (current.Count > 0 && w.X - current[^1].Right > Math.Max(current[^1].Height, w.Height) * 2.5)
                {
                    ofLine.Add(new Cell { Words = current });
                    current = new List<ScreenWord>();
                }
                current.Add(w);
            }
            if (current.Count > 0) ofLine.Add(new Cell { Words = current });
            if (ofLine.Count == 0) continue;
            ofLine[0].LeftArrow = line.LeftMark;
            ofLine[^1].RightArrow = line.RightMark;
            cells.AddRange(ofLine);
        }
        return cells;
    }

    private static void Classify(Cell c)
    {
        var raw = c.Text;
        var norm = Norm(raw);
        var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // A label at the start, or after Front/Rear ("Front Anti-Roll Bar", "Rear Duct Opening").
        foreach (int skip in new[] { 0, 1 })
        {
            if (skip == 1 && (words.Length < 2 || AxleOf(words[0]) == null)) break;
            var match = Match(words, skip, out int used);
            if (match == null) continue;
            var (label, param, axle) = match.Value;
            if (skip == 1 && axle == Axle.Both) axle = AxleOf(words[0])!.Value;
            c.Label = (label, param, axle);
            // What follows the label in the same cell is its value: the cell's own words after the label's, less a
            // "(F/R)" the label carries ("Brake Bias (F/R)", read as "(FIR)").
            int labelWords = CountRawWords(c.Words, skip + used);
            var rest = c.Words.Skip(labelWords).Select(w => w.Text).Where(t => !(t.StartsWith('(') && !t.Any(char.IsDigit)));
            c.Rest = Tidy(string.Join(" ", rest));
            return;
        }

        // A heading: capitals only ("FRONT LEFT", "BRAKES", "ENGINE / ELECTRONICS").
        var letters = raw.Where(char.IsLetter).ToList();
        if (letters.Count >= 5 && letters.All(char.IsUpper) && !raw.Any(char.IsDigit))
        {
            c.Heading = true;
            c.HeadingAxle = words.Contains("front") ? Axle.Front : words.Contains("rear") ? Axle.Rear : Axle.Both;
        }
    }

    /// <summary>How many of the OCR's words hold the first <paramref name="normWords"/> normalised words.</summary>
    private static int CountRawWords(List<ScreenWord> raw, int normWords)
    {
        int seen = 0;
        for (int i = 0; i < raw.Count; i++)
        {
            seen += Norm(raw[i].Text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (seen >= normWords) return i + 1;
        }
        return raw.Count;
    }

    private static (string, SetupParam?, Axle)? Match(string[] words, int start, out int used)
    {
        used = 0;
        foreach (var (label, param, axle) in Labels)
        {
            var parts = label.Split(' ');
            if (start + parts.Length > words.Length) continue;
            bool ok = true;
            for (int k = 0; k < parts.Length && ok; k++) ok = words[start + k] == parts[k];
            if (!ok) continue;
            // The label must be whole: "spring" may not take "spring rate"'s place, so the longest labels go first; and
            // a word after it must not continue a longer label this table does not know ("bump stop gap" is known).
            used = parts.Length;
            return (label, param, axle);
        }
        return null;
    }

    /// <summary>The heading of the panel a label is in: the closest heading above it whose centre is right of the label's
    /// start, within a third of the screen (headings stand centred over their panel, labels at its left edge).</summary>
    private static Axle HeadingAbove(Cell c, List<Cell> cells, int width) =>
        Heading(c, cells, width, -0.02f)?.HeadingAxle ?? Axle.Both;

    /// <summary>A heading centred over the label's panel (AMS2's): its centre well right of the label's start. A heading
    /// at the left edge, over its labels, says front or rear but not where the panel ends.</summary>
    private static Cell? PanelHeading(Cell c, List<Cell> cells, int width) => Heading(c, cells, width, 0.08f);

    private static Cell? Heading(Cell c, List<Cell> cells, int width, float minOffset) =>
        cells.Where(h => h.Heading && h.MidY < c.MidY)
             .Select(h => (h, d: (h.X + h.Right) / 2 - c.X))
             .Where(x => x.d > width * minOffset && x.d < width * 0.30)
             .OrderByDescending(x => x.h.MidY).FirstOrDefault().h;

    private static List<(Axle Axle, float X)> ColumnHeads(List<Cell> cells)
    {
        foreach (var row in cells.Where(c => c.Label == null).GroupBy(c => (int)(c.MidY / Math.Max(4, c.H * 0.6))))
        {
            var heads = row.Select(c => (c, a: AxleOf(Norm(c.Text)))).Where(x => x.a != null).ToList();
            if (heads.Count >= 2 && heads.Select(x => x.a).Distinct().Count() >= 2 && row.Count() == heads.Count)
                return heads.Select(x => (x.a!.Value, (x.c.X + x.c.Right) / 2)).ToList();
        }
        return new();
    }

    private static Axle? AxleOf(string w) => w switch
    {
        "front" or "f" or "fl" or "fr" or "lf" or "rf" or "front axle" or "front left" or "front right" => Axle.Front,
        "rear" or "r" or "rl" or "rr" or "lr" or "rear axle" or "rear left" or "rear right" => Axle.Rear,
        _ => null,
    };

    private static bool IsFixedWord(string v) => FixedWords.Contains(Norm(v)) || FixedWords.Contains(v.Trim());

    /// <summary>OCR slips in values: "Omm" is 0mm, "1 OONm" 100Nm.</summary>
    private static string Tidy(string v)
    {
        v = v.Trim();
        v = Regex.Replace(v, @"(?<=\d|\s|^)O(?=[O\d]|mm|Nm|%)", "0");
        v = Regex.Replace(v, @"(?<=\d)O", "0");
        v = Regex.Replace(v, @"(?<=\d) (?=\d)", "");
        return v;
    }

    private static bool LooksLikeValue(string v) =>
        v.Any(char.IsDigit) || IsFixedWord(v)
        || Regex.IsMatch(Norm(v), @"^(on|off|open|closed|soft|medium|hard|low|high|min|max|standard|default|auto|automatic|wet|inter|intermediate|slick|super soft|ultra soft)\b");
}
