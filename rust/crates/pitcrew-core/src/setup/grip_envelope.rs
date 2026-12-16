//! Port of `Setup/GripEnvelope.cs`.

use super::setup_model::named_enum;
use crate::strategy::maxf;

named_enum! {
    /// Where on the lap the grip is measured: corners by speed, and braking.
    pub enum GripBand { Slow, Medium, Fast, Braking }
}

/// The C# enum's zero value, for a verdict that names no band.
impl Default for GripBand {
    fn default() -> Self {
        GripBand::Slow
    }
}

/// A difference in grip between two stints that is bigger than their noise.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct GripShift {
    pub band: GripBand,
    /// More (positive) or less grip after, in percent of before.
    pub percent: f32,
    /// What the two stints' spread and the change between stints allow (percent): the difference is at least twice
    /// this.
    pub noise: f32,
}

const BANDS: usize = 4;
/// Below this much cornering (m/s²) the car is not in a corner.
const CORNERING_FROM: f32 = 4.0;
/// More than this (m/s², 6 g) is a crash or a broken frame.
const MAX_ACCEL: f32 = 60.0;
/// A lap's value needs this many samples in the band.
const MIN_SAMPLES: usize = 20;

/// How much grip the car shows over a stint: per lap the 90th percentile of the cornering force in slow (under
/// 100 km/h), medium and fast (over 160 km/h) corners and of the deceleration under braking, from the car's own
/// accelerations (the g-g diagram). The car at its limit as it is driven, lap by lap, so two stints can be compared
/// with their own noise.
///
/// Measured on recorded laps (26 October 2026): from lap to lap this moves 1-2% in ACC and RaceRoom, 2-4% in AMS2 and
/// LMU (fast corners in AMS2 7%), braking 2-8%. Between two stints it also moves by itself ([`Self::stint_floor`]). A
/// setup step that changes the grip by less than that cannot be seen in a stint or two, so a stint comparison only
/// names what is clearly bigger ([`Self::compare`]).
#[derive(Debug, Clone, PartialEq)]
pub struct GripEnvelope {
    lap: [Vec<f32>; BANDS],
    laps: [Vec<f32>; BANDS],
    lap_no: i32,
}

impl Default for GripEnvelope {
    fn default() -> Self {
        Self { lap: Default::default(), laps: Default::default(), lap_no: i32::MIN }
    }
}

impl GripEnvelope {
    /// A stint needs this many laps with a value to be compared.
    pub const MIN_LAPS: usize = 4;

    pub fn new() -> Self {
        Self::default()
    }

    /// What the grip moves between two stints by itself (percent, one standard deviation), on top of the lap-to-lap
    /// noise: tyres, fuel, track temperature, the driver warming up and learning. Measured on 30 October 2026 with
    /// tools/experiment-sim on 43 AMS2 sessions split where nothing on the car changed (halves; the middle third
    /// against the outer thirds): 2.1-2.3% in the corners, 2.0% braking. Over those splits and half a session against
    /// the next 4 or 6 laps (136 in all), the lap-to-lap noise alone called a clear shift in 23% (corners) and 35%
    /// (with braking); with this floor in 3% and 7%. Braking gets more because its outliers are bigger (with 2% it
    /// was 10%): it is mostly how hard the driver dares to brake, and that climbs lap after lap (16.5 to 21.8 m/s²
    /// over a ten-lap stint). Only AMS2 has enough recordings with the car's accelerations to measure it; the other
    /// games get the same floor until they do (experiment-sim prints it).
    pub fn stint_floor(band: GripBand) -> f32 {
        if band == GripBand::Braking {
            3.0
        } else {
            2.0
        }
    }

    /// `lap`: laps completed (a new number closes the lap before). `speed`: m/s. `lateral`: m/s² across the car
    /// (either sign). `longitudinal`: m/s² along the car, positive braking.
    pub fn add(&mut self, lap: i32, speed: f32, lateral: f32, longitudinal: f32, brake: f32) {
        if lap != self.lap_no {
            self.close_lap();
            self.lap_no = lap;
        }
        if lateral.is_nan() || longitudinal.is_nan() || lateral.abs() > MAX_ACCEL || longitudinal.abs() > MAX_ACCEL {
            return;
        }
        let lat = lateral.abs();
        if lat >= CORNERING_FROM {
            self.lap[Self::cornering_band(speed) as usize].push(lat);
        }
        if brake > 0.3 && longitudinal >= CORNERING_FROM {
            self.lap[GripBand::Braking as usize].push(longitudinal);
        }
    }

    /// The corner band at this speed (m/s): slow under 100 km/h, fast over 160.
    pub fn cornering_band(speed: f32) -> GripBand {
        let kph = speed * 3.6;
        if kph < 100.0 {
            GripBand::Slow
        } else if kph < 160.0 {
            GripBand::Medium
        } else {
            GripBand::Fast
        }
    }

    fn close_lap(&mut self) {
        for b in 0..BANDS {
            let v = &mut self.lap[b];
            if v.len() >= MIN_SAMPLES {
                v.sort_by(f32::total_cmp);
                let at = (v.len() - 1).min((v.len() as f32 * 0.9) as usize);
                self.laps[b].push(v[at]);
            }
            v.clear();
        }
    }

    /// Finished laps with a value in this band.
    pub fn laps(&self, band: GripBand) -> usize {
        self.laps[band as usize].len()
    }

    /// The median over the finished laps (m/s²), NaN without any.
    pub fn value(&self, band: GripBand) -> f32 {
        median(&self.laps[band as usize])
    }

    /// The lap-to-lap spread: the median distance from the median (m/s²), NaN without laps.
    pub fn spread(&self, band: GripBand) -> f32 {
        let v = &self.laps[band as usize];
        if v.is_empty() {
            return f32::NAN;
        }
        let m = median(v);
        let distances: Vec<f32> = v.iter().map(|x| (x - m).abs()).collect();
        median(&distances)
    }

    /// What changed from `before` to `after`, band by band, biggest first: only differences of at least twice the
    /// noise, which is the noise of the two stints' laps ([`Self::difference`]) together with what stints change by
    /// themselves ([`Self::stint_floor`]). The second value, `unclear`, is the largest noise (percent) over the bands
    /// that could be compared, or NaN when none could. `bands`: only these (all by default).
    pub fn compare(before: &GripEnvelope, after: &GripEnvelope, bands: Option<&[GripBand]>) -> (Vec<GripShift>, f32) {
        let mut shifts = Vec::new();
        let mut unclear = f32::NAN;
        for band in bands.unwrap_or(GripBand::ALL) {
            let (percent, lap_noise) = Self::difference(before, after, *band);
            if percent.is_nan() {
                continue;
            }
            let floor = Self::stint_floor(*band);
            let noise = (lap_noise * lap_noise + floor * floor).sqrt();
            unclear = if unclear.is_nan() { noise } else { maxf(unclear, noise) };
            if percent.abs() >= 2.0 * noise {
                shifts.push(GripShift { band: *band, percent, noise });
            }
        }
        // Biggest first; equal ones stay in the order of the bands.
        shifts.sort_by(|a, b| b.percent.abs().total_cmp(&a.percent.abs()));
        (shifts, unclear)
    }

    /// The difference in one band (percent of before), NaN when a stint has fewer than [`Self::MIN_LAPS`] laps in it.
    /// The second value, `lap_noise`: what the laps of the two stints allow (percent), the standard error of two
    /// medians from their spread, without what changes between stints.
    pub fn difference(before: &GripEnvelope, after: &GripEnvelope, band: GripBand) -> (f32, f32) {
        let (na, nb) = (before.laps(band), after.laps(band));
        if na < Self::MIN_LAPS || nb < Self::MIN_LAPS {
            return (f32::NAN, f32::NAN);
        }
        let (a, b) = (before.value(band), after.value(band));
        if !(a > 0.0) {
            return (f32::NAN, f32::NAN);
        }
        // Median of n laps: about 1.25 x the standard deviation / sqrt(n); the spread (MAD) x 1.48 is that deviation.
        let se = |e: &GripEnvelope, n: usize| 1.25 * 1.4826 * e.spread(band) / (n as f32).sqrt();
        let (sa, sb) = (se(before, na), se(after, nb));
        let lap_noise = (sa * sa + sb * sb).sqrt() / a * 100.0;
        ((b - a) / a * 100.0, lap_noise)
    }
}

fn median(values: &[f32]) -> f32 {
    if values.is_empty() {
        return f32::NAN;
    }
    let mut v = values.to_vec();
    v.sort_by(f32::total_cmp);
    if v.len() % 2 == 1 {
        v[v.len() / 2]
    } else {
        (v[v.len() / 2 - 1] + v[v.len() / 2]) / 2.0
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::setup::text::round_trip_f32 as r;
    use crate::setup::text::tests::assert_lines;

    /// The same numbers as the C# generator draws: 15 bits of a linear congruential generator, as a float in 0..1.
    pub(crate) struct Lcg(pub u32);

    impl Lcg {
        pub(crate) fn next(&mut self) -> f32 {
            self.0 = self.0.wrapping_mul(1103515245).wrapping_add(12345);
            ((self.0 >> 16) & 0x7fff) as f32 / 32768.0
        }
    }

    /// The stint of tools/grip-test: every lap a spread of cornering up to the lap's limit; the last lap stays open,
    /// like the lap the driver is on.
    fn stint(rng: &mut Lcg, laps: i32, medium: f32, fast: f32, braking: f32, noise: f32) -> GripEnvelope {
        let mut e = GripEnvelope::new();
        for lap in 1..=laps + 1 {
            let k = 1.0 + noise * (rng.next() * 2.0 - 1.0);
            for i in 0..200 {
                let f = 0.6 + 0.4 * i as f32 / 199.0;
                e.add(lap, 130.0 / 3.6, medium * k * f, 0.0, 0.0);
                e.add(lap, 200.0 / 3.6, -fast * k * f, 0.0, 0.0);
                e.add(lap, 150.0 / 3.6, 1.0, braking * k * f, 0.8);
            }
        }
        e
    }

    fn show(name: &str, e: &GripEnvelope) -> String {
        let bands: Vec<String> =
            GripBand::ALL.iter().map(|b| format!("{b} {} {} {}", e.laps(*b), r(e.value(*b)), r(e.spread(*b)))).collect();
        format!("{name}: {}", bands.join(" | "))
    }

    fn show_compare(name: &str, a: &GripEnvelope, b: &GripEnvelope, bands: Option<&[GripBand]>) -> String {
        let (shifts, unclear) = GripEnvelope::compare(a, b, bands);
        let items: Vec<String> = shifts.iter().map(|s| format!("{} {} {}", s.band, r(s.percent), r(s.noise))).collect();
        format!("{name}: unclear {} [{}]", r(unclear), items.join("; "))
    }

    #[test]
    fn stints_compare_as_in_the_csharp() {
        let mut rng = Lcg(7);
        let a = stint(&mut rng, 6, 18.0, 17.0, 15.0, 0.005);
        let more = stint(&mut rng, 6, 18.0 * 1.05, 17.0, 15.0, 0.005);
        let little = stint(&mut rng, 6, 18.0 * 1.03, 17.0, 15.0, 0.005);
        let same = stint(&mut rng, 6, 18.0, 17.0, 15.0, 0.005);
        let noisy_a = stint(&mut rng, 6, 18.0, 17.0, 15.0, 0.08);
        let noisy_b = stint(&mut rng, 6, 18.0 * 1.04, 17.0, 15.0, 0.08);
        let brakes = stint(&mut rng, 6, 18.0, 17.0, 15.0 * 1.1, 0.005);
        let short = stint(&mut rng, 3, 18.0, 17.0, 15.0, 0.005);
        let all_better = stint(&mut rng, 8, 18.0 * 1.2, 17.0 * 1.1, 15.0 * 1.3, 0.01);
        let corners = [GripBand::Slow, GripBand::Medium, GripBand::Fast];
        let ours = vec![
            show("a", &a),
            show("more", &more),
            show("noisy a", &noisy_a),
            show("short", &short),
            show_compare("more", &a, &more, None),
            show_compare("little", &a, &little, None),
            show_compare("same", &a, &same, None),
            show_compare("noisy", &noisy_a, &noisy_b, None),
            show_compare("brakes, corners only", &a, &brakes, Some(&corners)),
            show_compare("brakes", &a, &brakes, None),
            show_compare("short", &short, &more, None),
            show_compare("all better", &a, &all_better, None),
            show_compare("all worse", &all_better, &a, None),
        ];
        assert_lines(&ours, "grip envelope");

        // The checks of tools/grip-test on the same stints.
        assert!(a.laps(GripBand::Medium) == 6 && a.laps(GripBand::Slow) == 0, "finished laps, not the one in progress");
        assert!(a.laps(GripBand::Fast) == 6 && (a.value(GripBand::Fast) - 17.0 * 0.96).abs() < 0.4, "either sign counts");
        let (shifts, quiet) = GripEnvelope::compare(&a, &more, None);
        assert!(shifts.len() == 1 && shifts[0].band == GripBand::Medium && shifts[0].percent > 4.0 && shifts[0].percent < 6.0);
        assert!((shifts[0].noise - 2.0).abs() < 0.3 && (quiet - 3.0).abs() < 0.3);
        assert!(GripEnvelope::compare(&a, &little, None).0.is_empty(), "three percent is not named");
        assert!(GripEnvelope::compare(&a, &same, None).0.is_empty());
        assert!(GripEnvelope::compare(&a, &brakes, Some(&corners)).0.is_empty());
        assert!(GripEnvelope::compare(&a, &brakes, None).0.iter().any(|s| s.band == GripBand::Braking));
        let (none, nan) = GripEnvelope::compare(&short, &more, None);
        assert!(none.is_empty() && nan.is_nan(), "too few laps: nothing to compare");
    }

    #[test]
    fn bands_by_speed_and_what_is_left_out() {
        assert_eq!(GripEnvelope::cornering_band(99.0 / 3.6), GripBand::Slow);
        assert_eq!(GripEnvelope::cornering_band(130.0 / 3.6), GripBand::Medium);
        assert_eq!(GripEnvelope::cornering_band(161.0 / 3.6), GripBand::Fast);
        let mut e = GripEnvelope::new();
        for lap in 0..2 {
            for _ in 0..30 {
                e.add(lap, 20.0, 3.9, 0.0, 0.0); // not in a corner
                e.add(lap, 20.0, 61.0, 0.0, 0.0); // a crash
                e.add(lap, 20.0, f32::NAN, 0.0, 0.0);
                e.add(lap, 20.0, 10.0, 12.0, 0.2); // too little brake to count as braking
            }
        }
        assert_eq!((e.laps(GripBand::Slow), e.laps(GripBand::Braking)), (1, 0));
        assert_eq!(e.value(GripBand::Slow), 10.0);
        assert_eq!(e.spread(GripBand::Slow), 0.0);
        assert!(e.value(GripBand::Fast).is_nan() && e.spread(GripBand::Fast).is_nan());
    }
}
