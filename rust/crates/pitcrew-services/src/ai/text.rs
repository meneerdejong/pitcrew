//! Not from the C#: the bits of .NET the AI layer's texts lean on. Numbers in a custom format ("0.00", "00.000",
//! "0.#"), `Math.Round` away from zero, `Environment.NewLine`, the local date of a moment, and the names of
//! `HttpStatusCode`.

/// `Environment.NewLine`: what `StringBuilder.AppendLine` ends a line with. The questions the coaches' AI gets are
/// built with it, so on Windows they hold `\r\n`, as the C# app's do there.
pub const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// The line end inside the C#'s verbatim strings (`@"..."`): that of the source file as it was checked out where the
/// app was built, which is `\r\n` on Windows (autocrlf) and `\n` on Linux.
pub const SOURCE_NEW_LINE: &str = NEW_LINE;

/// A `float` in a custom format of zeros: `decimals` behind the point, at least `min_whole` digits before it. .NET
/// takes the seven significant digits of the float first and then rounds those, a five going up: 1.55f (1.5499999523
/// exactly) is "1.6" with one decimal (`pitcrew_core::dotnet::number`, measured on .NET 10).
pub fn fixed_f32(x: f32, decimals: usize, min_whole: usize) -> String {
    pitcrew_core::dotnet::number::custom_f32(x, min_whole, decimals, decimals)
}

/// A `double` in a custom format of zeros: fifteen significant digits first.
pub fn fixed_f64(x: f64, decimals: usize, min_whole: usize) -> String {
    pitcrew_core::dotnet::number::custom_f64(x, min_whole, decimals, decimals)
}
/// A `float` with "0.#": one decimal, left out when it is a zero.
pub fn one_optional_decimal(x: f32) -> String {
    let text = fixed_f32(x, 1, 1);
    text.strip_suffix(".0").map_or(text.clone(), str::to_string)
}

/// `Math.Round(value, digits, MidpointRounding.AwayFromZero)`.
pub fn round_away(value: f64, digits: i32) -> f64 {
    if value.abs() < 1e16 {
        let power = 10f64.powi(digits);
        (value * power).round() / power
    } else {
        value
    }
}

/// A lap time as the tools and the calm-moment questions write it: "1:29.558", or "49.320" under a minute.
pub fn lap_time(seconds: f32) -> String {
    let minutes = (seconds / 60.0) as i32;
    if minutes > 0 {
        format!("{}:{}", minutes, fixed_f32(seconds - (minutes * 60) as f32, 3, 2))
    } else {
        fixed_f32(seconds, 3, 1)
    }
}

/// `text[..Math.Min(max, text.Length)]`: the first `max` UTF-16 units. (A character outside the BMP that the C# would
/// cut in half is left out whole.)
pub fn prefix(text: &str, max: usize) -> &str {
    let mut units = 0;
    for (at, c) in text.char_indices() {
        units += c.len_utf16();
        if units > max {
            return &text[..at];
        }
    }
    text
}

/// `string.Length`: UTF-16 units.
pub fn length(text: &str) -> usize {
    text.encode_utf16().count()
}

/// `StringComparer.Ordinal`: by UTF-16 unit.
pub fn ordinal(a: &str, b: &str) -> std::cmp::Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

/// `char.IsLetter` of a UTF-16 unit: a character outside the BMP is two units, neither of them a letter.
pub fn is_letter(c: char) -> bool {
    (c as u32) <= 0xFFFF && c.is_alphabetic()
}

/// `HttpStatusCode.ToString()`: the name of a known status, the number of another.
pub fn status_name(status: u16) -> String {
    let name = match status {
        100 => "Continue",
        101 => "SwitchingProtocols",
        102 => "Processing",
        103 => "EarlyHints",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        203 => "NonAuthoritativeInformation",
        204 => "NoContent",
        205 => "ResetContent",
        206 => "PartialContent",
        207 => "MultiStatus",
        208 => "AlreadyReported",
        226 => "IMUsed",
        300 => "MultipleChoices",
        301 => "MovedPermanently",
        302 => "Found",
        303 => "SeeOther",
        304 => "NotModified",
        305 => "UseProxy",
        306 => "Unused",
        307 => "RedirectKeepVerb",
        308 => "PermanentRedirect",
        400 => "BadRequest",
        401 => "Unauthorized",
        402 => "PaymentRequired",
        403 => "Forbidden",
        404 => "NotFound",
        405 => "MethodNotAllowed",
        406 => "NotAcceptable",
        407 => "ProxyAuthenticationRequired",
        408 => "RequestTimeout",
        409 => "Conflict",
        410 => "Gone",
        411 => "LengthRequired",
        412 => "PreconditionFailed",
        413 => "RequestEntityTooLarge",
        414 => "RequestUriTooLong",
        415 => "UnsupportedMediaType",
        416 => "RequestedRangeNotSatisfiable",
        417 => "ExpectationFailed",
        421 => "MisdirectedRequest",
        422 => "UnprocessableEntity",
        423 => "Locked",
        424 => "FailedDependency",
        426 => "UpgradeRequired",
        428 => "PreconditionRequired",
        429 => "TooManyRequests",
        431 => "RequestHeaderFieldsTooLarge",
        451 => "UnavailableForLegalReasons",
        500 => "InternalServerError",
        501 => "NotImplemented",
        502 => "BadGateway",
        503 => "ServiceUnavailable",
        504 => "GatewayTimeout",
        505 => "HttpVersionNotSupported",
        506 => "VariantAlsoNegotiates",
        507 => "InsufficientStorage",
        508 => "LoopDetected",
        510 => "NotExtended",
        511 => "NetworkAuthenticationRequired",
        _ => return status.to_string(),
    };
    name.to_string()
}

// ── Local time ──────────────────────────────────────────────────────────────────────────────

/// Year, month, day and seconds into the day of a moment (seconds since 1970, UTC) on this PC's clock
/// (`DateTime.ToLocalTime()`).
pub fn local_date(unix_seconds: f64) -> (i64, i64, i64) {
    let local = unix_seconds.floor() as i64 + local_offset_seconds(unix_seconds.floor() as i64);
    civil_from_unix_days(local.div_euclid(86_400))
}

/// The moment as seconds since 1970 on this PC's clock: for differences between two local times.
pub fn local_seconds(unix_seconds: f64) -> f64 {
    unix_seconds + local_offset_seconds(unix_seconds.floor() as i64) as f64
}

/// "yyyy-MM-dd" of the local date.
pub fn local_ymd(unix_seconds: f64) -> String {
    let (y, m, d) = local_date(unix_seconds);
    format!("{y:04}-{m:02}-{d:02}")
}

fn civil_from_unix_days(days: i64) -> (i64, i64, i64) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    (yoe + era * 400 + i64::from(month <= 2), month, day)
}

#[cfg(windows)]
fn local_offset_seconds(unix: i64) -> i64 {
    // Not in the features of windows-sys this crate asks for, so declared here: both are in kernel32.
    #[repr(C)]
    #[derive(Default, Clone, Copy)]
    struct SystemTime {
        year: u16,
        month: u16,
        day_of_week: u16,
        day: u16,
        hour: u16,
        minute: u16,
        second: u16,
        milliseconds: u16,
    }
    #[repr(C)]
    struct FileTime {
        low: u32,
        high: u32,
    }
    #[link(name = "kernel32")]
    extern "system" {
        fn FileTimeToSystemTime(file_time: *const FileTime, system_time: *mut SystemTime) -> i32;
        fn SystemTimeToTzSpecificLocalTime(zone: *const core::ffi::c_void, utc: *const SystemTime, local: *mut SystemTime) -> i32;
        fn SystemTimeToFileTime(system_time: *const SystemTime, file_time: *mut FileTime) -> i32;
    }
    const TO_1601: i64 = 11_644_473_600;
    let Some(ticks) = unix.checked_add(TO_1601).filter(|s| *s >= 0).and_then(|s| s.checked_mul(10_000_000)) else {
        return 0;
    };
    let utc_file = FileTime { low: ticks as u32, high: (ticks >> 32) as u32 };
    let mut utc = SystemTime::default();
    let mut local = SystemTime::default();
    let mut local_file = FileTime { low: 0, high: 0 };
    // SAFETY: every pointer is to a value on this stack frame of the layout the functions expect; a null time zone
    // means the PC's own.
    let ok = unsafe {
        FileTimeToSystemTime(&utc_file, &mut utc) != 0
            && SystemTimeToTzSpecificLocalTime(std::ptr::null(), &utc, &mut local) != 0
            && SystemTimeToFileTime(&local, &mut local_file) != 0
    };
    if !ok {
        return 0;
    }
    let local_ticks = (i64::from(local_file.high) << 32) | i64::from(local_file.low);
    (local_ticks - ticks) / 10_000_000
}

#[cfg(not(windows))]
fn local_offset_seconds(unix: i64) -> i64 {
    // struct tm of the C library, with the two fields glibc, musl and the BSDs add at the end.
    #[repr(C)]
    struct Tm {
        sec: i32,
        min: i32,
        hour: i32,
        mday: i32,
        mon: i32,
        year: i32,
        wday: i32,
        yday: i32,
        isdst: i32,
        gmtoff: core::ffi::c_long,
        zone: *const core::ffi::c_char,
    }
    extern "C" {
        fn localtime_r(time: *const i64, result: *mut Tm) -> *mut Tm;
    }
    let mut tm = Tm { sec: 0, min: 0, hour: 0, mday: 0, mon: 0, year: 0, wday: 0, yday: 0, isdst: 0, gmtoff: 0, zone: std::ptr::null() };
    // SAFETY: both pointers are to values on this stack frame; time_t is 64 bits on the 64-bit systems PitCrew
    // builds for.
    let filled = unsafe { !localtime_r(&unix, &mut tm).is_null() };
    if filled {
        tm.gmtoff as i64
    } else {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_as_dotnet_formats_them() {
        assert_eq!(fixed_f32(1.55, 1, 1), "1.6");
        assert_eq!(fixed_f32(0.125, 2, 1), "0.13");
        assert_eq!(fixed_f32(-0.001, 2, 1), "-0.00");
        assert_eq!(fixed_f32(89.558, 3, 1), "89.558");
        assert_eq!(fixed_f32(9.9996, 3, 2), "10.000");
        assert_eq!(fixed_f32(5.25, 3, 2), "05.250");
        assert_eq!(fixed_f32(12.0, 0, 1), "12");
        assert_eq!(fixed_f32(0.5, 0, 1), "1");
        assert_eq!(fixed_f32(f32::NAN, 2, 1), "NaN");
        assert_eq!(fixed_f64(25.04, 1, 1), "25.0");
        assert_eq!(one_optional_decimal(8.0), "8");
        assert_eq!(one_optional_decimal(8.64), "8.6");
        assert_eq!(one_optional_decimal(120.94), "120.9");
        assert_eq!(lap_time(89.558), "1:29.558");
        assert_eq!(lap_time(49.32), "49.320");
        assert_eq!(lap_time(125.0), "2:05.000");
        assert_eq!(round_away(2.5, 0), 3.0);
        assert_eq!(round_away(-2.5, 0), -3.0);
        assert_eq!(round_away(89.55799865722656, 3), 89.558);
        assert_eq!(round_away(0.125, 2), 0.13);
    }

    #[test]
    fn a_local_date_is_within_a_day_of_the_utc_one() {
        // 2026-10-15 12:00 UTC: the 15th everywhere from UTC-12 to UTC+11
        let noon = 1_792_065_600.0;
        let offset = local_seconds(noon) - noon;
        assert!(offset.abs() <= 14.0 * 3600.0, "{offset}");
        let (y, m, _) = local_date(noon);
        assert_eq!((y, m), (2026, 10));
        assert_eq!(civil_from_unix_days(0), (1970, 1, 1));
        assert_eq!(civil_from_unix_days(20_741), (2026, 10, 15));
        assert_eq!(status_name(404), "NotFound");
        assert_eq!(status_name(418), "418");
    }
}
