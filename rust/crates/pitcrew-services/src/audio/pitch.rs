//! Pitch shifting on the speech worker. Match the WPF speech window (1024 samples,
//! four overlaps). The synthesized duration and the output device rate stay fixed.
use std::f32::consts::TAU;
use std::sync::{
    atomic::{AtomicBool, Ordering},
    LazyLock,
};

const N: usize = 1024;
const HOP: usize = N / 4;
const BINS: usize = N / 2 + 1;
const STEP: f32 = TAU * HOP as f32 / N as f32;
static WINDOW: LazyLock<[f32; N]> =
    LazyLock::new(|| std::array::from_fn(|i| 0.5 - 0.5 * (TAU * i as f32 / N as f32).cos()));
type Complex = (f32, f32);
static ROOTS: LazyLock<[Complex; N / 2]> = LazyLock::new(|| {
    std::array::from_fn(|i| {
        let (sin, cos) = (-TAU * i as f32 / N as f32).sin_cos();
        (cos, sin)
    })
});

// Fixed-size radix-2 transform. Input and output use the same scratch buffer.
// The inverse scale is included in the overlap-add normalization below.
fn transform(samples: &mut [Complex; N], inverse: bool) {
    for i in 0..N {
        let j = i.reverse_bits() >> (usize::BITS - N.ilog2());
        if j > i {
            samples.swap(i, j);
        }
    }
    let mut half = 1;
    while half < N {
        let step = N / (half * 2);
        for block in samples.chunks_exact_mut(half * 2) {
            let (left, right) = block.split_at_mut(half);
            for (k, (a, b)) in left.iter_mut().zip(right).enumerate() {
                let (re, im) = ROOTS[k * step];
                let im = if inverse { -im } else { im };
                let (x, y) = (b.0 * re - b.1 * im, b.0 * im + b.1 * re);
                *b = (a.0 - x, a.1 - y);
                *a = (a.0 + x, a.1 + y);
            }
        }
        half *= 2;
    }
}

pub(super) fn shift(samples: &mut [f32], channels: usize, ratio: f32, cancel: &AtomicBool) {
    if !ratio.is_finite() || (ratio - 1.).abs() < 0.001 || channels == 0 {
        return;
    }
    let ratio = ratio.clamp(0.5, 1.5);
    let len = samples.len() / channels;
    let mut output = vec![0.; len];
    let mut spectrum = [(0., 0.); N];
    for channel in 0..channels {
        output.fill(0.);
        let mut previous = [0.; BINS];
        let mut phases = [0.; BINS];
        // Pad either end so the first and last phonemes get a full overlap too.
        for end in (HOP..len + N).step_by(HOP) {
            if cancel.load(Ordering::Relaxed) {
                return;
            }
            for (i, s) in spectrum.iter_mut().enumerate() {
                let at = (end + i).wrapping_sub(N);
                *s = if at < len {
                    (samples[at * channels + channel] * WINDOW[i], 0.)
                } else {
                    (0., 0.)
                };
            }
            transform(&mut spectrum, false);
            let mut energy = [0.; BINS];
            let mut frequency = [0.; BINS];
            for (k, &(re, im)) in spectrum[..BINS].iter().enumerate() {
                let target = (k as f32 * ratio).round() as usize;
                if target >= BINS {
                    break;
                }
                let phase = im.atan2(re);
                let delta = phase - previous[k] - STEP * k as f32;
                previous[k] = phase;
                // Phase advance beyond the centre frequency gives the fractional bin.
                let bin = k as f32 + (delta - TAU * (delta / TAU).round()) / STEP;
                let power = re * re + im * im;
                energy[target] += power;
                frequency[target] += power * bin * ratio;
            }
            spectrum.fill((0., 0.));
            for k in 1..N / 2 {
                if energy[k] <= 1e-14 {
                    continue;
                }
                let advance = STEP * frequency[k] / energy[k];
                phases[k] = (phases[k] + advance) % TAU;
                let (sin, cos) = phases[k].sin_cos();
                let level = energy[k].sqrt();
                spectrum[k] = (level * cos, level * sin);
                spectrum[N - k] = (level * cos, -level * sin);
            }
            transform(&mut spectrum, true);
            // Four squared Hann windows sum to 1.5.
            for at in end.saturating_sub(N)..end.min(len) {
                let i = at + N - end;
                output[at] += spectrum[i].0 * WINDOW[i] / (1.5 * N as f32);
            }
        }
        for (frame, v) in samples.chunks_exact_mut(channels).zip(&output) {
            frame[channel] = v.clamp(-1., 1.);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pitch_changes_frequency_without_changing_duration_or_leaking_between_channels() {
        let original: Vec<_> = (0..24000)
            .flat_map(|i| [(TAU * 440. * i as f32 / 24000.).sin() * 0.4, 0.])
            .collect();
        for ratio in [0.5, 0.8, 1., 1.2, 1.5] {
            let mut audio = original.clone();
            shift(&mut audio, 2, ratio, &AtomicBool::new(false));
            assert_eq!(audio.len(), original.len());
            if ratio == 1. {
                assert_eq!(audio, original);
            }
            assert!(audio
                .chunks_exact(2)
                .all(|p| p[1] == 0. && p[0].is_finite()));
            let signal: Vec<_> = audio
                .chunks_exact(2)
                .map(|p| p[0])
                .skip(3000)
                .take(18000)
                .collect();
            let hz = signal
                .windows(2)
                .filter(|p| p[0] <= 0. && p[1] > 0.)
                .count() as f32
                / 0.75;
            assert!((hz - 440. * ratio).abs() < 4., "{ratio} -> {hz}");
            let rms = (signal.iter().map(|x| x * x).sum::<f32>() / signal.len() as f32).sqrt();
            assert!(rms > 0.05 && rms < 0.5, "{ratio} -> {rms}");
        }
    }
}
