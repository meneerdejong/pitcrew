//! Port of `Timing/LapTimeText.cs`.

/// A lap or race time in seconds as text: `1:36.960`, with hours when there are any, "—" for none.
///
/// Rounded to the millisecond, not cut off: 96.96 s reads 1:36.960 although the nearest double is a hair below it.
/// (The C# takes a decimal for that reason.)
pub fn format_lap_time(seconds: f64) -> String {
    if !(seconds > 0.0) {
        return "—".to_string();
    }
    let total_ms = (seconds * 1000.0).round() as i64;
    let ms = total_ms % 1000;
    let s = total_ms / 1000 % 60;
    let m = total_ms / 60_000 % 60;
    let h = total_ms / 3_600_000;
    if h >= 1 {
        format!("{h}:{m:02}:{s:02}.{ms:03}")
    } else {
        format!("{m}:{s:02}.{ms:03}")
    }
}

#[cfg(test)]
mod tests {
    use super::format_lap_time;

    #[test]
    fn formats() {
        assert_eq!(format_lap_time(96.96), "1:36.960");
        assert_eq!(format_lap_time(59.9994), "0:59.999");
        assert_eq!(format_lap_time(59.9996), "1:00.000");
        assert_eq!(format_lap_time(3723.5), "1:02:03.500");
        assert_eq!(format_lap_time(0.0), "—");
        assert_eq!(format_lap_time(-1.0), "—");
        assert_eq!(format_lap_time(f64::NAN), "—");
    }
}
