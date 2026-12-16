//! Port of `Championship/PassCalibration.cs`.

/// How a duel goes in this game, learnt from the AI (the passing counterpart of the pace line): the log-odds of a pass
/// as B0 + B1 · advantage + B2 · (aggression - defending). A duel is a lap that one car starts within [`DUEL_GAP`]
/// behind another of its class on the same lap, passed when it ends the lap ahead (the AI lap log's duels). The
/// advantage is the defender's lap as driven minus the attacker's race pace (his median clean lap): what the laps
/// show. A duel happens on a lap the attacker caught up, so when he was quick; learnt from AI duels read the same
/// way, that is in the numbers and a player's duels can be read with them (tools/league-sim).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PassModel {
    pub b0: f64,
    pub b1: f64,
    pub b2: f64,
    pub duels: usize,
    pub passes: usize,
}

impl PassModel {
    /// Until there are duels to learn from: half the time at half a second a lap, three per second a lap, and
    /// attacking against defending worth three per 1.0 (tools/league-sim's world).
    pub const DEFAULT: PassModel = PassModel { b0: -1.5, b1: 3.0, b2: 3.0, duels: 0, passes: 0 };

    pub fn chance(&self, advantage: f64, attack: f64, defend: f64) -> f64 {
        1.0 / (1.0 + (-(self.b0 + self.b1 * advantage + self.b2 * (attack - defend))).exp())
    }
}

/// A lap started this close behind (s, at the line) is a duel.
pub const DUEL_GAP: f64 = 1.0;

/// Below this many duels the fit is not tried.
pub const MIN_DUELS: usize = 50;

/// The model through these duels (advantage s a lap, aggression minus defending, passed), by Newton's method from
/// `start` with a little ridge (a set where every pass had a bigger advantage than every failure has no finite
/// answer). `None` below [`MIN_DUELS`] or when it does not converge to numbers.
pub fn fit(duels: &[(f64, f64, bool)], start: Option<PassModel>) -> Option<PassModel> {
    if duels.len() < MIN_DUELS {
        return None;
    }
    let s = start.unwrap_or(PassModel::DEFAULT);
    let default = [PassModel::DEFAULT.b0, PassModel::DEFAULT.b1, PassModel::DEFAULT.b2];
    let mut b = [s.b0, s.b1, s.b2];
    for _iteration in 0..25 {
        let mut g = [0.0f64; 3];
        let mut h = [[0.0f64; 3]; 3];
        for &(advantage, craft, passed) in duels {
            let p = 1.0 / (1.0 + (-(b[0] + b[1] * advantage + b[2] * craft)).exp());
            let w = p * (1.0 - p);
            let y = (if passed { 1.0 } else { 0.0 }) - p;
            g[0] += y;
            g[1] += y * advantage;
            g[2] += y * craft;
            h[0][0] += w;
            h[0][1] += w * advantage;
            h[0][2] += w * craft;
            h[1][1] += w * advantage * advantage;
            h[1][2] += w * advantage * craft;
            h[2][2] += w * craft * craft;
        }
        h[1][0] = h[0][1];
        h[2][0] = h[0][2];
        h[2][1] = h[1][2];
        for k in 0..3 {
            h[k][k] += 1e-3;
            g[k] -= 1e-3 * (b[k] - default[k]);
        }
        let step = solve(&h, &g);
        if step.iter().any(|v| v.is_nan() || v.is_infinite()) {
            return None;
        }
        for k in 0..3 {
            b[k] += step[k];
        }
        if step.iter().map(|v| v.abs()).fold(f64::MIN, f64::max) < 1e-7 {
            break;
        }
    }
    Some(PassModel { b0: b[0], b1: b[1], b2: b[2], duels: duels.len(), passes: duels.iter().filter(|d| d.2).count() })
}

fn solve(a: &[[f64; 3]; 3], v: &[f64; 3]) -> [f64; 3] {
    let mut m = *a;
    let mut x = *v;
    for c in 0..3 {
        let mut pivot = c;
        for r in c + 1..3 {
            if m[r][c].abs() > m[pivot][c].abs() {
                pivot = r;
            }
        }
        if pivot != c {
            m.swap(c, pivot);
            x.swap(c, pivot);
        }
        for r in c + 1..3 {
            let f = m[r][c] / m[c][c];
            for k in c..3 {
                m[r][k] -= f * m[c][k];
            }
            x[r] -= f * x[c];
        }
    }
    for r in (0..3).rev() {
        for k in r + 1..3 {
            x[r] -= m[r][k] * x[k];
        }
        x[r] /= m[r][r];
    }
    x
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::dotnet::DotNetRandom;

    /// The 400 duels of the C# reference run: dice `new Random(11)` after the nine throws of the pace test, a world
    /// with B = (-1.0, 2.0, 1.5).
    fn duels() -> (Vec<(f64, f64, bool)>, DotNetRandom) {
        let mut rng = DotNetRandom::new(11);
        for _ in 0..9 {
            rng.next_double();
        }
        let mut duels = Vec::new();
        for _ in 0..400 {
            let advantage = rng.next_double() * 2.0 - 0.5;
            let craft = rng.next_double() - 0.5;
            let passed = rng.next_double() < 1.0 / (1.0 + (-(-1.0 + 2.0 * advantage + 1.5 * craft)).exp());
            duels.push((advantage, craft, passed));
        }
        (duels, rng)
    }

    // Expected: PassCalibration.Fit in the C# on the same duels (.NET 10)
    #[test]
    fn the_model_through_the_duels_is_the_csharp_one() {
        let (duels, mut rng) = duels();
        let m = fit(&duels, None).unwrap();
        assert_eq!((m.duels, m.passes), (400, 211));
        let near = |a: f64, b: f64| (a - b).abs() < 1e-9;
        assert!(near(m.b0, -0.9400158831490671), "{}", m.b0);
        assert!(near(m.b1, 2.0792255710886867), "{}", m.b1);
        assert!(near(m.b2, 1.7499907695771375), "{}", m.b2);
        assert!(near(m.chance(0.5, 0.9, 0.8), 0.5682208613967183));
        assert!(near(PassModel::DEFAULT.chance(0.5, 0.9, 0.8), 0.574442516811659));
        assert_eq!(rng.next(), 548353263);

        assert_eq!(fit(&duels[..49], None), None, "too few duels to learn from");
        // From another start the same answer
        let again = fit(&duels, Some(PassModel { b0: 0.0, b1: 0.0, b2: 0.0, duels: 0, passes: 0 })).unwrap();
        assert!(near(again.b0, m.b0) && near(again.b1, m.b1) && near(again.b2, m.b2));
    }

    #[test]
    fn the_default_is_half_the_time_at_half_a_second() {
        assert_eq!(PassModel::DEFAULT.chance(0.5, 0.9, 0.9), 0.5);
        assert!(PassModel::DEFAULT.chance(1.0, 0.9, 0.9) > 0.8 && PassModel::DEFAULT.chance(0.5, 0.8, 0.99) < 0.4);
    }

    #[test]
    fn a_set_that_separates_perfectly_still_gives_numbers() {
        // Every pass had a bigger advantage than every failure: only the ridge keeps the answer finite
        let duels: Vec<(f64, f64, bool)> = (0..60).map(|i| (i as f64 / 60.0, 0.0, i >= 30)).collect();
        let m = fit(&duels, None).unwrap();
        assert!(m.b0.is_finite() && m.b1.is_finite() && m.b1 > 3.0 && m.passes == 30);
        assert!(m.chance(0.9, 0.5, 0.5) > 0.9 && m.chance(0.1, 0.5, 0.5) < 0.1);
    }

    #[test]
    fn three_equations_are_solved_with_pivoting() {
        let a = [[0.0, 2.0, 1.0], [1.0, 1.0, 1.0], [2.0, 1.0, 3.0]];
        let x = solve(&a, &[5.0, 5.0, 12.0]);
        assert!((x[0] - 1.0).abs() < 1e-12 && (x[1] - 1.0).abs() < 1e-12 && (x[2] - 3.0).abs() < 1e-12, "{x:?}");
    }
}
