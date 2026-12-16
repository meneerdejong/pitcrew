//! Port of `Setup/Screen/SetupScreenReader.cs`.
//!
//! Reads the setup screen of AMS2 and RaceRoom from what the OCR saw: their setup files are encrypted (22 November
//! 2026), so the screen the driver looks at is the one place that says what the car can adjust.
//!
//! Fitted to AMS2's screens as the owner opened them on 22 November 2026 (Ginetta G58, Ligier JS P217, Audi R8 LMS
//! GT3, Formula Ultimate Gen3; fixtures in tools/setup-screen-test): panels side by side, each under a heading (FRONT
//! LEFT, FRONT CENTRE, REAR RIGHT, BRAKES, CHASSIS, GEAR RATIOS, REAR DIFFERENTIAL), a label on the left of the panel
//! and its value in the middle of it. A setting the car does not have is shown greyed with no value ("Caster Angle"
//! on the Ginetta, "3rd Spring", "Boost Pressure"): a label with nothing after it in its panel is read as not
//! adjustable, unless the label is drawn white like the adjustable ones (the OCR does not read every short value,
//! "80%" least of all). Front or rear comes from the label ("Front Duct Opening", "Rear Downforce"), else from the
//! heading of the panel the label is in.
//!
//! RaceRoom (seen the same day: BMW M4 GT3 DTM, KTM X-Bow GT2, Lamborghini SC63, Mazda RT24-P, Mercedes 190E, Mistral
//! M530): tabs GENERAL, FRONT, REAR, ELECTRONICS, DRIVELINE; label and value on one row ("SPRING RATE 280.0 N/mm"),
//! arrows on both sides when it can be changed, none when not ("DOWNFORCE 1", "REV LIMIT", the gear ratios of most
//! cars). The SHARED panel at the top of FRONT and REAR belongs to that axle. The help panel's headings ("BRAKE BIAS"
//! over its explanation) have neither value nor arrows and are left out. A layout with Front and Rear columns is read
//! too. English labels only.

use super::screen_text::{average, ScreenText, ScreenWord};
use crate::championship::dotnet::{is_letter, to_lower_invariant};
use crate::setup::setup_model::{named_enum, Axle, SetupParam};
use crate::setup::text::{is_digit, is_upper};
use regex::Regex;
use std::sync::LazyLock;

/// One setting read off the game's setup screen. Fixed: shown, but it cannot be changed on this car.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupScreenItem {
    pub param: SetupParam,
    pub axle: Axle,
    pub label: String,
    pub value: String,
    pub fixed: bool,
}

impl SetupScreenItem {
    pub fn new(param: SetupParam, axle: Axle, label: &str, value: &str, fixed: bool) -> Self {
        Self { param, axle, label: label.to_owned(), value: value.to_owned(), fixed }
    }
}

named_enum! {
    /// How a game shows what can be changed. Panels (AMS2): a setting the car lacks is a grey label with no value.
    /// Arrows (RaceRoom): a setting that can be changed has arrows on both sides of its row, one that cannot has
    /// none.
    pub enum SetupScreenStyle { Auto, Panels, Arrows }
}

/// What one picture of the setup screen showed.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct SetupScreenReading {
    pub items: Vec<SetupScreenItem>,
}

impl SetupScreenReading {
    /// Enough different settings with a value next to them to be the setup screen, not a menu that happens to say
    /// "ABS TC".
    pub fn is_setup_screen(&self) -> bool {
        self.adjustable() >= MIN_SETTINGS
    }

    /// Different settings shown as adjustable.
    pub fn adjustable(&self) -> usize {
        let mut params: Vec<SetupParam> = Vec::new();
        for item in self.items.iter().filter(|i| !i.fixed) {
            if !params.contains(&item.param) {
                params.push(item.param);
            }
        }
        params.len()
    }
}

pub const MIN_SETTINGS: usize = 4;

/// Settings that are set per axle; the rest (diff, gears, brake bias, electronics) belong to the car.
fn per_axle(p: SetupParam) -> bool {
    use SetupParam::*;
    matches!(
        p,
        TyrePressure
            | Camber
            | Toe
            | Caster
            | Springs
            | AntiRollBar
            | SlowBump
            | SlowRebound
            | FastBump
            | FastRebound
            | RideHeight
            | Packers
            | BrakeDucts
            | FrontWing
            | RearWing
            | ThirdSpring
            | ThirdBumpStop
            | ThirdSlowBump
            | ThirdSlowRebound
            | ThirdFastBump
            | ThirdFastRebound
            | TyreCompound
    )
}

type Label = (&'static str, Option<SetupParam>, Axle);

/// English labels, normalised ([`norm`]); `None`: a label of the screen that is none of Carlo's settings. The longest
/// labels (most words, then most letters) first.
static LABELS: LazyLock<Vec<Label>> = LazyLock::new(|| {
    use Axle::{Both, Front, Rear};
    use SetupParam::*;
    let table: &[(Option<SetupParam>, Axle, &[&'static str])] = &[
        (Some(TyrePressure), Both, &["tyre pressure", "tire pressure", "cold pressure", "pressure", "tyre pressures", "tire pressures"]),
        (Some(Camber), Both, &["camber", "camber angle", "static camber"]),
        (Some(Toe), Both, &["toe", "toe in", "toe out", "toe angle", "toe in angle", "toe out angle"]),
        (Some(Caster), Both, &["caster", "castor", "caster angle", "castor angle"]),
        (Some(Springs), Both, &["spring rate", "spring", "springs", "spring stiffness", "wheel rate"]),
        (Some(AntiRollBar), Both, &["anti roll bar", "antiroll bar", "anti rollbar", "arb", "sway bar", "anti sway bar", "roll bar", "stabiliser", "stabilizer"]),
        (Some(SlowBump), Both, &["slow bump", "bump slow", "slow compression", "compression slow", "bump", "compression", "low speed bump", "low speed compression"]),
        (Some(SlowRebound), Both, &["slow rebound", "rebound slow", "rebound", "low speed rebound"]),
        (Some(FastBump), Both, &["fast bump", "bump fast", "fast compression", "compression fast", "high speed bump", "high speed compression"]),
        (Some(FastRebound), Both, &["fast rebound", "rebound fast", "high speed rebound"]),
        (Some(RideHeight), Both, &["ride height", "ride heights"]),
        (Some(Packers), Both, &["packer", "packers", "bump stop", "bumpstop", "bump stops", "bump stop gap", "bump rubber"]),
        (Some(FrontWing), Front, &["front wing", "splitter", "front flap", "front wing angle", "front downforce"]),
        // RaceRoom's SHARED panel: "DOWNFORCE" on the front tab, "WING ANGLE" on the rear; the axle decides which wing.
        (Some(FrontWing), Both, &["downforce"]),
        (Some(RearWing), Rear, &["rear wing", "rear flap", "rear wing angle", "rear spoiler", "spoiler", "rear downforce"]),
        (Some(RearWing), Both, &["wing", "wing angle"]),
        (Some(BrakeBias), Both, &["brake bias", "brake balance", "brake distribution", "brake bias front"]),
        (Some(BrakePressure), Both, &["brake pressure", "brake force", "brake power", "max brake pressure"]),
        (Some(BrakeDucts), Both, &["brake duct", "brake ducts", "brake cooling", "brake duct opening", "duct opening"]),
        (Some(Radiator), Both, &["radiator", "radiator opening", "radiator tape", "engine cooling", "radiator size"]),
        (Some(DiffPower), Both, &["power lock", "accel lock", "acceleration lock", "diff power", "power ramp", "diff lock power", "differential power", "bias ratio power"]),
        (Some(DiffCoast), Both, &["coast lock", "diff coast", "coast ramp", "decel lock", "deceleration lock", "differential coast", "bias ratio coast"]),
        (Some(DiffPreload), Both, &["preload", "diff preload", "differential preload", "preload torque"]),
        (Some(FinalDrive), Both, &["final drive", "final ratio", "final drive ratio", "diff ratio", "final gear"]),
        (Some(GearRatios), Both, &["1st gear", "2nd gear", "3rd gear", "4th gear", "5th gear", "6th gear", "7th gear", "8th gear",
            "gear 1", "gear 2", "gear 3", "gear 4", "gear 5", "gear 6", "first gear", "gear ratio", "gear ratios"]),
        (Some(TractionControl), Both, &["traction control", "tc", "tc level", "tc map"]),
        (Some(Abs), Both, &["abs", "abs level", "abs map", "anti lock brakes", "antilock brakes", "anti lock braking"]),
        (Some(EngineBraking), Both, &["engine braking", "engine brake", "engine brake map", "engine braking reduction"]),
        (Some(EngineMap), Both, &["engine map", "fuel map", "engine mapping", "mixture", "power map", "map"]),
        // The rest of the garage (SetupParam since 22 November): known to the car's list, never advised on by Carlo.
        (Some(ThirdSpring), Both, &["3rd spring", "third spring", "heave spring"]),
        (Some(SteeringLock), Both, &["steering lock"]),
        (Some(FuelLevel), Both, &["fuel", "fuel load"]),
        (Some(DiffClutches), Both, &["clutches", "clutch plates"]),
        (Some(BoostPressure), Both, &["boost pressure", "boost"]),
        (Some(WeightJacker), Both, &["weight jacker"]),
        (Some(RevLimit), Both, &["rev limit", "rev limiter"]),
        (Some(FfbMultiplier), Both, &["ffb multiplier", "vehicle ffb gain"]),
        (Some(TyreCompound), Both, &["tyre compound", "tire compound"]),
        (Some(TyreCompound), Front, &["front tyres", "front tyre compound", "front tires"]),
        (Some(TyreCompound), Rear, &["rear tyres", "rear tyre compound", "rear tires"]),
        // On the screen, not a setting: they end a label's row and keep their own value from being read as someone
        // else's.
        (None, Both, &["spool", "geared lsd", "clutch lsd", "viscous lsd", "viscous lock", "ratcheting", "automatic gears",
            "reaction speed", "damping", "longitudinal weight bias", "lateral weight bias",
            "setup name", "setup description", "symmetrical setup", "pit strategy",
            "car steering range", "steering wheel range"]),
    ];
    let mut labels: Vec<Label> = Vec::new();
    for (param, axle, names) in table {
        for name in *names {
            labels.push((name, *param, *axle));
        }
    }
    labels.sort_by(|a, b| {
        let words = |l: &Label| l.0.split(' ').count();
        words(b).cmp(&words(a)).then(b.0.len().cmp(&a.0.len()))
    });
    labels
});

/// In AMS2's centre panels these are the third spring's, not the wheels'.
fn third_element(p: SetupParam) -> Option<SetupParam> {
    use SetupParam::*;
    match p {
        Springs => Some(ThirdSpring),
        Packers => Some(ThirdBumpStop),
        SlowBump => Some(ThirdSlowBump),
        SlowRebound => Some(ThirdSlowRebound),
        FastBump => Some(ThirdFastBump),
        FastRebound => Some(ThirdFastRebound),
        _ => None,
    }
}

const FIXED_WORDS: [&str; 10] =
    ["fixed", "n/a", "na", "locked", "non adjustable", "not adjustable", "-", "--", "\u{2014}", "\u{2013}"];

/// Lowercase, punctuation to spaces, single spaces: "Anti-Roll Bar:" becomes "anti roll bar". The OCR reads a
/// lowercase l after another lowercase letter as a capital I ("Anti-RoII Bar", 22 November): put back first.
pub fn norm(s: &str) -> String {
    let mut chars: Vec<char> = s.chars().collect();
    loop {
        // One pass looks at the text as it was before the pass, as a regular expression's replace does.
        let before = chars.clone();
        for i in 1..chars.len() {
            if before[i] == 'I' && before[i - 1].is_ascii_lowercase() {
                chars[i] = 'l';
            }
        }
        if chars == before {
            break;
        }
    }
    let lower = to_lower_invariant(&chars.into_iter().collect::<String>());
    let spaced: String =
        lower.chars().map(|c| if matches!(c, '-' | ':' | '_' | '.' | ',' | '\u{2010}') { ' ' } else { c }).collect();
    spaced.split_whitespace().collect::<Vec<_>>().join(" ")
}

struct Cell {
    words: Vec<ScreenWord>,
    x: f32,
    right: f32,
    mid_y: f32,
    h: f32,
    brightness: f32,
    // A label at the start of the cell, with what follows it in the cell.
    label: Option<Label>,
    rest: String,
    heading: bool,
    heading_axle: Axle,
    // RaceRoom's arrows: a mark left of the cell's line (first cell of it) and right of it (last cell).
    left_arrow: Option<bool>,
    right_arrow: Option<bool>,
}

impl Cell {
    fn new(words: Vec<ScreenWord>) -> Self {
        Self {
            x: words[0].x,
            right: words[words.len() - 1].right(),
            mid_y: average(words.iter().map(ScreenWord::mid_y)),
            h: words.iter().map(|w| w.height).reduce(f32::max).unwrap_or(0.0),
            brightness: words.iter().map(|w| w.brightness).reduce(f32::max).unwrap_or(-1.0),
            words,
            label: None,
            rest: String::new(),
            heading: false,
            heading_axle: Axle::Both,
            left_arrow: None,
            right_arrow: None,
        }
    }

    fn text(&self) -> String {
        join(self.words.iter().map(|w| w.text.as_str()))
    }

    /// How close in height another cell has to be to stand on this one's row.
    fn row_height(&self) -> f64 {
        4f64.max(f64::from(self.h) * 0.6)
    }
}

fn join<'a>(texts: impl Iterator<Item = &'a str>) -> String {
    texts.collect::<Vec<_>>().join(" ")
}

pub fn read(text: &ScreenText, style: SetupScreenStyle) -> SetupScreenReading {
    static CENTRE: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\bcent(re|er)\b").expect("centre pattern"));
    let mut cells = cells(text);
    for c in &mut cells {
        classify(c);
    }
    let cells = cells;
    let style = if style == SetupScreenStyle::Auto {
        let with_arrows =
            cells.iter().filter(|c| c.label.is_some() && c.left_arrow == Some(true) && c.right_arrow == Some(true)).count();
        if with_arrows >= 2 {
            SetupScreenStyle::Arrows
        } else {
            SetupScreenStyle::Panels
        }
    } else {
        style
    };
    let arrows = style == SetupScreenStyle::Arrows;

    // A screen whose headings are all front (RaceRoom's FRONT tab: SHARED, FRONT LEFT, FRONT RIGHT) is the front's.
    let front = cells.iter().any(|c| c.heading && c.heading_axle == Axle::Front);
    let rear = cells.iter().any(|c| c.heading && c.heading_axle == Axle::Rear);
    let screen_axle = if front && !rear {
        Axle::Front
    } else if rear && !front {
        Axle::Rear
    } else {
        Axle::Both
    };

    // Front and Rear as column heads on one row (a layout like RaceRoom's may be): their centres.
    let columns = column_heads(&cells);

    // White and grey labels: the lightest label sets what white is on this picture (the OCR misses short values like
    // "80%", so a white label with no value read is still a setting the car has).
    let measured: Vec<f32> = cells.iter().filter(|c| c.label.is_some() && c.brightness >= 0.0).map(|c| c.brightness).collect();
    let white = if measured.len() >= 4 { measured.iter().copied().reduce(f32::max).unwrap_or(-1.0) } else { -1.0 };
    let lit = |c: &Cell| if white <= 0.0 || c.brightness < 0.0 { None } else { Some(c.brightness >= white * 0.8) };

    let mut items: Vec<SetupScreenItem> = Vec::new();
    for (index, c) in cells.iter().enumerate() {
        let Some((label, Some(param), inherent)) = c.label else { continue };
        let mut p = param;
        // AMS2's FRONT CENTRE and REAR CENTRE panels hold the third spring and its dampers and bump stop: not the
        // corners' (the Ginetta: bump stop 10mm at the wheels, 5mm in the centre), so they are read as the third
        // spring's own settings. Toe and the anti-roll bar there are the axle's. A ride height there is neither.
        let panel = panel_heading(c, &cells, text.width);
        if (third_element(p).is_some() || p == SetupParam::RideHeight)
            && panel.is_some_and(|middle| CENTRE.is_match(&norm(&middle.text())))
        {
            match third_element(p) {
                Some(third) => p = third,
                None => continue,
            }
        }
        let mut row_mates: Vec<(usize, &Cell)> = cells
            .iter()
            .enumerate()
            .filter(|(o_index, o)| *o_index != index && f64::from((o.mid_y - c.mid_y).abs()) < c.row_height() && o.x > c.x)
            .collect();
        row_mates.sort_by(|a, b| a.1.x.total_cmp(&b.1.x));
        // The panel ends where the next label on the row starts.
        let mut value_cells: Vec<&Cell> =
            row_mates.iter().map(|(_, o)| *o).take_while(|o| o.label.is_none() && !o.heading).collect();
        // And where its heading says the panel ends: the heading stands centred over it and the label at its left
        // edge. A value the OCR missed ("50%") must not take the next panel's text instead (AMS2's tyre gauge beside
        // the rear brake duct, 22 November).
        if let Some(panel) = panel {
            let centre = (panel.x + panel.right) / 2.0;
            let right = centre + (centre - c.x);
            value_cells.retain(|v| v.x < right);
        }

        if c.rest.is_empty() && columns.len() >= 2 && inherent == Axle::Both && !value_cells.is_empty() {
            for (col_axle, col_x) in &columns {
                let reach = 60f64.max(f64::from(text.width) * 0.06);
                let under: Vec<&&Cell> =
                    value_cells.iter().filter(|v| f64::from(((v.x + v.right) / 2.0 - col_x).abs()) < reach).collect();
                if under.is_empty() {
                    continue;
                }
                let v = tidy(&under.iter().map(|u| u.text()).collect::<Vec<_>>().join(" "));
                let fixed = is_fixed_word(&v);
                items.push(SetupScreenItem { param: p, axle: if per_axle(p) { *col_axle } else { Axle::Both }, label: label.to_owned(), value: v, fixed });
            }
            continue;
        }

        let mut value = if !c.rest.is_empty() {
            c.rest.clone()
        } else {
            tidy(&value_cells.iter().map(|v| v.text()).collect::<Vec<_>>().join(" "))
        };
        if !value.is_empty() && !looks_like_value(&value) {
            value = String::new();
        }
        let is_fixed = if arrows {
            // Arrows on both sides: it can be changed. The right arrow is beyond the value when that is its own cell.
            let right = match value_cells.last() {
                Some(last) if c.rest.is_empty() => last.right_arrow,
                _ => c.right_arrow,
            };
            // No value read: only arrows on both sides make it a setting (a heading of the help panel has none).
            if value.is_empty() && !(c.left_arrow == Some(true) && right == Some(true)) {
                continue;
            }
            is_fixed_word(&value) || (c.left_arrow == Some(false) && right == Some(false))
        } else if value.is_empty() {
            lit(c) != Some(true)
        } else {
            is_fixed_word(&value)
        };

        let mut axle = inherent;
        if axle == Axle::Both {
            axle = heading(c, &cells, text.width, -0.02).map_or(Axle::Both, |h| h.heading_axle);
        }
        if axle == Axle::Both {
            axle = screen_axle;
        }
        if matches!(p, SetupParam::FrontWing | SetupParam::RearWing) && inherent == Axle::Both {
            p = if axle == Axle::Front { SetupParam::FrontWing } else { SetupParam::RearWing };
        }
        if !per_axle(p) {
            axle = Axle::Both;
        }
        items.push(SetupScreenItem { param: p, axle, label: label.to_owned(), value, fixed: is_fixed });
    }

    // One item per setting and axle: shown with a value anywhere (FRONT LEFT) beats shown empty elsewhere (the greyed
    // third-spring dampers of FRONT CENTRE, the front differential of a rear-wheel-drive car).
    let mut merged: Vec<SetupScreenItem> = Vec::new();
    let mut slots: Vec<(SetupParam, Axle)> = Vec::new();
    for item in &items {
        if !slots.contains(&(item.param, item.axle)) {
            slots.push((item.param, item.axle));
        }
    }
    for slot in slots {
        let mut group = items.iter().filter(|i| (i.param, i.axle) == slot);
        let first = group.clone().next().expect("a slot has an item");
        merged.push(group.find(|i| !i.fixed).unwrap_or(first).clone());
    }
    SetupScreenReading { items: merged }
}

/// Words of an OCR line, split where a wide gap is (a label and its value can land in one line).
fn cells(text: &ScreenText) -> Vec<Cell> {
    let mut cells = Vec::new();
    for line in &text.lines {
        let mut words: Vec<&ScreenWord> = line.words.iter().filter(|w| !w.text.is_empty()).collect();
        words.sort_by(|a, b| a.x.total_cmp(&b.x));
        let mut current: Vec<ScreenWord> = Vec::new();
        let mut of_line: Vec<Cell> = Vec::new();
        for w in words {
            if let Some(last) = current.last() {
                if f64::from(w.x - last.right()) > f64::from(last.height.max(w.height)) * 2.5 {
                    of_line.push(Cell::new(std::mem::take(&mut current)));
                }
            }
            current.push(w.clone());
        }
        if !current.is_empty() {
            of_line.push(Cell::new(current));
        }
        if of_line.is_empty() {
            continue;
        }
        of_line[0].left_arrow = line.left_mark;
        let last = of_line.len() - 1;
        of_line[last].right_arrow = line.right_mark;
        cells.extend(of_line);
    }
    cells
}

fn classify(c: &mut Cell) {
    let raw = c.text();
    let normal = norm(&raw);
    let words: Vec<&str> = normal.split(' ').filter(|w| !w.is_empty()).collect();
    // A label at the start, or after Front/Rear ("Front Anti-Roll Bar", "Rear Duct Opening").
    for skip in [0usize, 1] {
        if skip == 1 && (words.len() < 2 || axle_of(words[0]).is_none()) {
            break;
        }
        let Some(((label, param, mut axle), used)) = match_label(&words, skip) else { continue };
        if skip == 1 && axle == Axle::Both {
            axle = axle_of(words[0]).unwrap_or(Axle::Both);
        }
        c.label = Some((label, param, axle));
        // What follows the label in the same cell is its value: the cell's own words after the label's, less a
        // "(F/R)" the label carries ("Brake Bias (F/R)", read as "(FIR)").
        let label_words = count_raw_words(&c.words, skip + used);
        let rest = c
            .words
            .iter()
            .skip(label_words)
            .map(|w| w.text.as_str())
            .filter(|t| !(t.starts_with('(') && !t.chars().any(is_digit)));
        c.rest = tidy(&join(rest));
        return;
    }

    // A heading: capitals only ("FRONT LEFT", "BRAKES", "ENGINE / ELECTRONICS").
    let letters: Vec<char> = raw.chars().filter(|c| is_letter(*c)).collect();
    if letters.len() >= 5 && letters.iter().all(|c| is_upper(*c)) && !raw.chars().any(is_digit) {
        c.heading = true;
        c.heading_axle = if words.contains(&"front") {
            Axle::Front
        } else if words.contains(&"rear") {
            Axle::Rear
        } else {
            Axle::Both
        };
    }
}

/// How many of the OCR's words hold the first `norm_words` normalised words.
fn count_raw_words(raw: &[ScreenWord], norm_words: usize) -> usize {
    let mut seen = 0;
    for (i, word) in raw.iter().enumerate() {
        seen += norm(&word.text).split(' ').filter(|w| !w.is_empty()).count();
        if seen >= norm_words {
            return i + 1;
        }
    }
    raw.len()
}

/// The label that starts at `start`, with how many words it takes.
fn match_label(words: &[&str], start: usize) -> Option<(Label, usize)> {
    for label in LABELS.iter() {
        let parts: Vec<&str> = label.0.split(' ').collect();
        if start + parts.len() > words.len() {
            continue;
        }
        if !parts.iter().enumerate().all(|(k, part)| words[start + k] == *part) {
            continue;
        }
        // The label must be whole: "spring" may not take "spring rate"'s place, so the longest labels go first; and a
        // word after it must not continue a longer label this table does not know ("bump stop gap" is known).
        return Some((*label, parts.len()));
    }
    None
}

/// The heading of the panel a label is in: the closest heading above it whose centre is right of the label's start
/// (by at least `min_offset` of the screen), within a third of the screen (headings stand centred over their panel,
/// labels at its left edge). `-0.02`: any heading over the label, which says front or rear.
fn heading<'a>(c: &Cell, cells: &'a [Cell], width: i32, min_offset: f32) -> Option<&'a Cell> {
    let mut best: Option<&Cell> = None;
    for h in cells.iter().filter(|h| h.heading && h.mid_y < c.mid_y) {
        let d = (h.x + h.right) / 2.0 - c.x;
        if d > width as f32 * min_offset && f64::from(d) < f64::from(width) * 0.30 && best.map_or(true, |b| h.mid_y > b.mid_y) {
            best = Some(h);
        }
    }
    best
}

/// A heading centred over the label's panel (AMS2's): its centre well right of the label's start. A heading at the
/// left edge, over its labels, says front or rear but not where the panel ends.
fn panel_heading<'a>(c: &Cell, cells: &'a [Cell], width: i32) -> Option<&'a Cell> {
    heading(c, cells, width, 0.08)
}

fn column_heads(cells: &[Cell]) -> Vec<(Axle, f32)> {
    // The cells that are no label, row by row, the rows in the order they first come by.
    let row_of = |c: &Cell| (f64::from(c.mid_y) / c.row_height()) as i32;
    let mut rows: Vec<i32> = Vec::new();
    for c in cells.iter().filter(|c| c.label.is_none()) {
        if !rows.contains(&row_of(c)) {
            rows.push(row_of(c));
        }
    }
    for row in rows {
        let in_row: Vec<&Cell> = cells.iter().filter(|c| c.label.is_none() && row_of(c) == row).collect();
        let heads: Vec<(&Cell, Axle)> =
            in_row.iter().filter_map(|c| axle_of(&norm(&c.text())).map(|a| (*c, a))).collect();
        let both_axles = heads.iter().any(|h| h.1 != heads[0].1);
        if heads.len() >= 2 && both_axles && in_row.len() == heads.len() {
            return heads.iter().map(|(c, a)| (*a, (c.x + c.right) / 2.0)).collect();
        }
    }
    Vec::new()
}

fn axle_of(w: &str) -> Option<Axle> {
    match w {
        "front" | "f" | "fl" | "fr" | "lf" | "rf" | "front axle" | "front left" | "front right" => Some(Axle::Front),
        "rear" | "r" | "rl" | "rr" | "lr" | "rear axle" | "rear left" | "rear right" => Some(Axle::Rear),
        _ => None,
    }
}

fn is_fixed_word(v: &str) -> bool {
    FIXED_WORDS.contains(&norm(v).as_str()) || FIXED_WORDS.contains(&v.trim())
}

/// OCR slips in values: "Omm" is 0mm, "1 OONm" 100Nm.
fn tidy(v: &str) -> String {
    let chars: Vec<char> = v.trim().chars().collect();
    // An O after a digit, a space or the start and before another O, a digit or a unit: a zero.
    let follows = |i: usize, text: &str| chars[i..].iter().copied().take(text.chars().count()).eq(text.chars());
    let first: Vec<char> = (0..chars.len())
        .map(|i| {
            let before = i == 0 || is_digit(chars[i - 1]) || chars[i - 1].is_whitespace();
            let after = chars.get(i + 1).is_some_and(|n| *n == 'O' || is_digit(*n))
                || follows(i + 1, "mm")
                || follows(i + 1, "Nm")
                || follows(i + 1, "%");
            if chars[i] == 'O' && before && after {
                '0'
            } else {
                chars[i]
            }
        })
        .collect();
    // An O after a digit: a zero.
    let second: Vec<char> = (0..first.len())
        .map(|i| if first[i] == 'O' && i > 0 && is_digit(first[i - 1]) { '0' } else { first[i] })
        .collect();
    // A space between two digits: gone.
    (0..second.len())
        .filter(|i| !(second[*i] == ' ' && *i > 0 && is_digit(second[*i - 1]) && second.get(*i + 1).is_some_and(|n| is_digit(*n))))
        .map(|i| second[i])
        .collect()
}

fn looks_like_value(v: &str) -> bool {
    static WORD: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^(on|off|open|closed|soft|medium|hard|low|high|min|max|standard|default|auto|automatic|wet|inter|intermediate|slick|super soft|ultra soft)\b")
            .expect("value pattern")
    });
    v.chars().any(is_digit) || is_fixed_word(v) || WORD.is_match(&norm(v))
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;
    use SetupParam::*;

    macro_rules! fixture {
        ($name:literal) => {
            ($name, include_str!(concat!("../../../../../../tools/setup-screen-test/fixtures/", $name, ".json")))
        };
    }

    /// AMS2's and RaceRoom's real setup screens, as the owner opened them on 22 November 2026 (what the OCR read).
    pub(crate) const FIXTURES: [(&str, &str); 14] = [
        fixture!("ams2-fultimate-drivetrain"),
        fixture!("ams2-fultimate-suspension"),
        fixture!("ams2-garage-menu"),
        fixture!("ams2-ginetta-drivetrain"),
        fixture!("ams2-ginetta-quick"),
        fixture!("ams2-ginetta-suspension"),
        fixture!("ams2-ginetta-tyres"),
        fixture!("ams2-ligier-suspension"),
        fixture!("ams2-session-settings"),
        fixture!("r3e-bmw-driveline"),
        fixture!("r3e-bmw-electronics"),
        fixture!("r3e-bmw-front"),
        fixture!("r3e-bmw-rear"),
        fixture!("r3e-ktm-general"),
    ];

    pub(crate) fn screen(name: &str) -> ScreenText {
        let json = FIXTURES.iter().find(|f| f.0 == name).unwrap_or_else(|| panic!("no fixture {name}")).1;
        serde_json::from_str(json.trim_start_matches('\u{feff}')).unwrap()
    }

    pub(crate) fn reading(name: &str) -> SetupScreenReading {
        read(&screen(name), SetupScreenStyle::Auto)
    }

    fn item(r: &SetupScreenReading, p: SetupParam, a: Axle) -> Option<&SetupScreenItem> {
        r.items.iter().find(|i| i.param == p && i.axle == a)
    }

    fn is(r: &SetupScreenReading, p: SetupParam, a: Axle, value: &str, fixed: bool) -> bool {
        item(r, p, a).is_some_and(|i| i.value == value && i.fixed == fixed)
    }

    /// Every fixture read in every style, item for item as the C# reads it.
    #[test]
    fn the_real_screens_read_as_in_the_csharp() {
        let mut ours = Vec::new();
        for (name, _) in FIXTURES {
            let text = screen(name);
            for style in SetupScreenStyle::ALL {
                let r = read(&text, *style);
                ours.push(format!("{name} {style}: setup screen {} adjustable {}", r.is_setup_screen(), r.adjustable()));
                for i in &r.items {
                    ours.push(format!("  {}/{} = {} fixed {} [{}]", i.param, i.axle, i.value, i.fixed, i.label));
                }
            }
        }
        ours.extend(screen("r3e-ktm-general").to_string().lines().take(12).map(str::to_owned));
        assert_lines(&ours, "screen readings");
    }

    // tools/setup-screen-test, check 6
    #[test]
    fn ams2s_panels() {
        let susp = reading("ams2-ginetta-suspension");
        assert!(susp.is_setup_screen());
        assert!(item(&susp, Caster, Axle::Front).is_some_and(|i| i.fixed), "caster greyed, not adjustable");
        assert!(is(&susp, Camber, Axle::Front, "-2.6 deg", false));
        assert!(item(&susp, Packers, Axle::Front).is_some_and(|i| i.value == "10mm"), "bump stop at the wheel, not the third spring's 5mm");
        assert!(item(&susp, SlowRebound, Axle::Rear).is_some_and(|i| i.value == "30"));
        assert!(item(&susp, RideHeight, Axle::Rear).is_some_and(|i| i.value == "63mm"));
        assert!(item(&susp, AntiRollBar, Axle::Front).is_some_and(|i| i.value == "11"));
        assert!(item(&susp, Toe, Axle::Rear).is_some_and(|i| !i.fixed), "bar and toe from the centre panels");

        let drive = reading("ams2-ginetta-drivetrain");
        assert!(item(&drive, Radiator, Axle::Both).is_some_and(|i| !i.fixed), "radiator white, adjustable (its 80% not read)");
        assert!(item(&drive, DiffPreload, Axle::Both).is_some_and(|i| i.value == "60Nm"));
        assert!(item(&drive, TractionControl, Axle::Both).is_some_and(|i| i.value == "8"));
        assert!(item(&drive, FinalDrive, Axle::Both).is_some_and(|i| i.value == "2.818"));

        let tyres = reading("ams2-ginetta-tyres");
        assert!(item(&tyres, TyrePressure, Axle::Front).is_some_and(|i| i.value == "1.70 bar"));
        assert!(item(&tyres, TyrePressure, Axle::Rear).is_some_and(|i| i.value == "1.68 bar"));
        assert!(item(&tyres, BrakePressure, Axle::Both).is_some_and(|i| !i.fixed));
        assert!(item(&tyres, BrakeDucts, Axle::Front).is_some_and(|i| !i.fixed));
        assert!(
            item(&tyres, BrakeDucts, Axle::Rear).is_some_and(|i| !i.fixed && !i.value.contains("bar")),
            "the rear duct not given the tyre gauge's text"
        );
        assert!(item(&tyres, FrontWing, Axle::Front).is_some_and(|i| i.value == "2.00"));

        let quick = reading("ams2-ginetta-quick");
        assert!(quick.is_setup_screen() && item(&quick, BrakeBias, Axle::Both).is_some_and(|i| i.value == "55.0 / 45.0"));
        assert!(item(&quick, AntiRollBar, Axle::Rear).is_some_and(|i| i.value == "11"));

        assert!(item(&reading("ams2-fultimate-drivetrain"), TractionControl, Axle::Both).is_some_and(|i| i.fixed), "no TC (greyed)");
        assert!(is(&reading("ams2-ligier-suspension"), Caster, Axle::Front, "7.0 deg", false));
        assert!(!reading("ams2-session-settings").is_setup_screen() && !reading("ams2-garage-menu").is_setup_screen());
    }

    #[test]
    fn race_rooms_arrows() {
        let front = reading("r3e-bmw-front");
        assert!(front.is_setup_screen() && is(&front, Springs, Axle::Front, "280.0 N/mm", false));
        assert!(item(&front, AntiRollBar, Axle::Front).is_some_and(|i| !i.fixed), "the SHARED bar on the FRONT tab is the front's");
        assert!(is(&front, FrontWing, Axle::Front, "1", true), "DOWNFORCE 1 without arrows is fixed");
        assert!(!front.items.iter().any(|i| i.param == BrakeBias), "the help panel's heading is not a setting");
        let rear = reading("r3e-bmw-rear");
        assert!(is(&rear, RearWing, Axle::Rear, "7 deg", false) && item(&rear, AntiRollBar, Axle::Rear).is_some_and(|i| !i.fixed));
        let drive = reading("r3e-bmw-driveline");
        assert!(item(&drive, GearRatios, Axle::Both).is_some_and(|i| i.fixed), "gear ratios without arrows are fixed");
        assert!(item(&drive, EngineMap, Axle::Both).is_some_and(|i| !i.fixed) && item(&drive, DiffPreload, Axle::Both).is_some_and(|i| !i.fixed));
        assert!(item(&reading("r3e-ktm-general"), BrakePressure, Axle::Both).is_some_and(|i| !i.fixed), "adjustable though its value was not read");
        assert!(item(&reading("r3e-bmw-electronics"), TractionControl, Axle::Both).is_some_and(|i| !i.fixed));
    }

    /// A screen made of rows of (x, y, text): each text one OCR line of words 12 px a letter, 24 px high.
    fn drawn(rows: &[(f32, f32, &str)]) -> ScreenText {
        let lines = rows
            .iter()
            .map(|(x, y, text)| {
                let mut at = *x;
                let words = text
                    .split(' ')
                    .map(|w| {
                        let word = ScreenWord::new(w, at, *y, w.chars().count() as f32 * 12.0, 24.0);
                        at = word.right() + 8.0;
                        word
                    })
                    .collect();
                super::super::screen_text::ScreenLine { words, left_mark: None, right_mark: None }
            })
            .collect();
        ScreenText { width: 1920, height: 1080, lines }
    }

    // tools/setup-screen-test, checks 1-3: the layouts drawn there, as the words the OCR gives of them.
    #[test]
    fn a_list_with_headings_columns_and_a_menu_that_is_no_setup_screen() {
        let list = read(
            &drawn(&[
                (80.0, 60.0, "SUSPENSION"),
                (80.0, 140.0, "Front Spring Rate"), (700.0, 140.0, "120 N/mm"),
                (80.0, 190.0, "Rear Spring Rate"), (700.0, 190.0, "95 N/mm"),
                (80.0, 240.0, "Front Anti-RoII Bar"), (700.0, 240.0, "5"),
                (80.0, 290.0, "Rear Anti-Roll Bar"), (700.0, 290.0, "Fixed"),
                (80.0, 380.0, "FRONT"),
                (80.0, 430.0, "Camber"), (700.0, 430.0, "-3.2\u{b0}"),
                (80.0, 480.0, "Toe In"), (700.0, 480.0, "O.1O\u{b0}"),
                (80.0, 560.0, "Brake Bias (FIR)"), (700.0, 560.0, "56.0 %"),
                (80.0, 610.0, "Traction Control"), (700.0, 610.0, "N/A"),
            ]),
            SetupScreenStyle::Auto,
        );
        assert!(list.is_setup_screen());
        assert!(item(&list, Springs, Axle::Front).is_some_and(|i| i.value.contains("120")));
        assert!(item(&list, Springs, Axle::Rear).is_some());
        assert!(is(&list, AntiRollBar, Axle::Front, "5", false));
        assert!(item(&list, AntiRollBar, Axle::Rear).is_some_and(|i| i.fixed));
        assert!(item(&list, Camber, Axle::Front).is_some(), "camber under the FRONT heading");
        assert!(item(&list, BrakeBias, Axle::Both).is_some_and(|i| i.value.contains("56")));
        assert!(item(&list, TractionControl, Axle::Both).is_some_and(|i| i.fixed), "TC N/A is fixed");

        let columns = read(
            &drawn(&[
                (600.0, 100.0, "Front"), (1000.0, 100.0, "Rear"),
                (80.0, 160.0, "Tyre Pressure"), (600.0, 160.0, "27.5 psi"), (1000.0, 160.0, "26.0 psi"),
                (80.0, 210.0, "Ride Height"), (600.0, 210.0, "55 mm"), (1000.0, 210.0, "70 mm"),
                (80.0, 260.0, "Slow Bump"), (600.0, 260.0, "6"), (1000.0, 260.0, "4"),
                (80.0, 310.0, "Slow Rebound"), (600.0, 310.0, "8"), (1000.0, 310.0, "7"),
                (80.0, 360.0, "Wing"), (1000.0, 360.0, "4"),
            ]),
            SetupScreenStyle::Auto,
        );
        assert!(columns.is_setup_screen());
        assert!(item(&columns, TyrePressure, Axle::Front).is_some_and(|i| i.value.contains("27.5")));
        assert!(item(&columns, TyrePressure, Axle::Rear).is_some_and(|i| i.value.contains("26")));
        assert_eq!(columns.items.iter().filter(|i| i.param == RideHeight).count(), 2);
        assert!(is(&columns, SlowRebound, Axle::Rear, "7", false));

        let menu = read(
            &drawn(&[
                (80.0, 100.0, "DRIVING AIDS"),
                (80.0, 160.0, "ABS"), (600.0, 160.0, "On"),
                (80.0, 210.0, "Traction Control"), (600.0, 210.0, "Off"),
                (80.0, 260.0, "Field of View"), (600.0, 260.0, "62"),
                (80.0, 310.0, "Volume"), (600.0, 310.0, "80"),
            ]),
            SetupScreenStyle::Auto,
        );
        assert!(!menu.is_setup_screen(), "driving aids are not the setup screen");
    }

    #[test]
    fn labels_and_values_are_tidied_as_the_ocr_needs() {
        assert_eq!(norm("Anti-RoII Bar:"), "anti roll bar");
        assert_eq!(norm("  Brake_Bias,  (F/R) "), "brake bias (f/r)");
        assert_eq!(norm("FRONT LEFT"), "front left", "capitals after capitals stay as they are");
        assert_eq!(norm("fuII"), "full");
        assert_eq!(tidy(" Omm "), "0mm");
        assert_eq!(tidy("1 OONm"), "100Nm");
        assert_eq!(tidy("5O%"), "50%");
        assert_eq!(tidy("O%"), "0%");
        assert_eq!(tidy("1 2 3 bar"), "123 bar");
        assert_eq!(tidy("Open"), "Open");
        assert_eq!(tidy("2.OO"), "2.OO", "an O after a point is left alone");
        assert!(is_fixed_word("N/A") && is_fixed_word("Fixed") && is_fixed_word(" \u{2014} ") && is_fixed_word("Non-Adjustable"));
        assert!(!is_fixed_word("5"));
        assert!(looks_like_value("Soft") && looks_like_value("on") && looks_like_value("3 clicks") && looks_like_value("--"));
        assert!(!looks_like_value("online") && !looks_like_value("Help"));
        assert_eq!(LABELS[0].0.split(' ').count(), 3, "the longest labels go first");
        assert_eq!(match_label(&["spring", "rate", "280"], 0).map(|m| (m.0 .0, m.1)), Some(("spring rate", 2)));
        assert_eq!(match_label(&["front", "bump", "stop", "gap"], 1).map(|m| (m.0 .0, m.1)), Some(("bump stop gap", 3)));
        assert_eq!(match_label(&["help"], 0).map(|m| m.1), None);
    }
}
