//! The track's name as the C# TrackNameFormatter (MainWindow.xaml.cs) shows it in the track picker and the session list:
//! "Spa Francorchamps (AMS2, 2022)", "Brands Hatch (AC, GP)", "Monza (LMU)".

/// "Track (Game, Variation)", "Track (Game)", "Track (Variation)" or "Track".
pub(crate) fn format(track: &str, variation: &str, game: &str) -> String {
    let clean_track = clean_track_name(track);
    let parts: Vec<String> = [short_game(game), clean_variation(variation, track)]
        .into_iter()
        .filter(|p| !p.is_empty())
        .collect();
    if parts.is_empty() {
        clean_track
    } else {
        format!("{clean_track} ({})", parts.join(", "))
    }
}

fn upper_first(text: &str) -> String {
    let mut chars = text.chars();
    match chars.next() {
        Some(c) => c.to_uppercase().chain(chars).collect(),
        None => String::new(),
    }
}

fn strip_suffix_ignore_case<'a>(text: &'a str, suffix: &str) -> &'a str {
    let n = suffix.len();
    if text.len() >= n
        && text.is_char_boundary(text.len() - n)
        && text[text.len() - n..].eq_ignore_ascii_case(suffix)
    {
        &text[..text.len() - n]
    } else {
        text
    }
}

/// Strips a trailing "_2020" (an underscore and four digits).
fn strip_year_suffix(text: &str) -> &str {
    let b = text.as_bytes();
    if b.len() >= 5 && b[b.len() - 5] == b'_' && b[b.len() - 4..].iter().all(u8::is_ascii_digit) {
        &text[..text.len() - 5]
    } else {
        text
    }
}

fn clean_track_name(raw: &str) -> String {
    if raw.is_empty() {
        return String::new();
    }
    let mut name = raw;
    if name.len() >= 3 && name.is_char_boundary(3) && name[..3].eq_ignore_ascii_case("ks_") {
        name = &name[3..];
    }
    let name = strip_suffix_ignore_case(strip_year_suffix(name), "AMS2").replace('_', " ");
    // A space between a lower-case and an upper-case letter: "SpaFrancorchamps" becomes "Spa Francorchamps".
    let mut spaced = String::with_capacity(name.len() + 4);
    let mut previous: Option<char> = None;
    for c in name.chars() {
        if previous.is_some_and(|p| p.is_lowercase()) && c.is_uppercase() {
            spaced.push(' ');
        }
        spaced.push(c);
        previous = Some(c);
    }
    upper_first(spaced.trim())
}

fn short_game(game: &str) -> String {
    if game.is_empty() {
        return String::new();
    }
    match game.to_lowercase().as_str() {
        "automobilista 2" => "AMS2".into(),
        "assetto corsa" => "AC".into(),
        "assetto corsa competizione" => "ACC".into(),
        "assetto corsa evo" => "ACE".into(),
        "assetto corsa rally" => "ACR".into(),
        "le mans ultimate" => "LMU".into(),
        "raceroom racing experience" | "raceroom" => "RaceRoom".into(),
        "richard burns rally" => "RBR".into(),
        "dirt rally 2.0" | "dirt rally 2" => "DR2".into(),
        "beamng" | "beamng.drive" => "BeamNG".into(),
        _ if game.encode_utf16().count() > 10 => {
            String::from_utf16_lossy(&game.encode_utf16().take(10).collect::<Vec<_>>())
        }
        _ => game.into(),
    }
}

fn norm(text: &str) -> String {
    text.replace(['_', ' '], "").to_lowercase()
}

/// How many characters of `text` match the track name (case-insensitive, ignoring spaces and underscores); 0 when it does
/// not start with all of it.
fn prefix_length(text: &str, track: &str) -> usize {
    let t: Vec<char> = norm(track).chars().collect();
    let v: Vec<char> = text.chars().collect();
    let (mut ti, mut vi) = (0, 0);
    while vi < v.len() && ti < t.len() {
        if v[vi] == ' ' || v[vi] == '_' {
            vi += 1;
            continue;
        }
        if v[vi].to_lowercase().eq(std::iter::once(t[ti])) {
            vi += 1;
            ti += 1;
        } else {
            break;
        }
    }
    if ti >= t.len() {
        v[..vi].iter().collect::<String>().len()
    } else {
        0
    }
}

fn clean_variation(variation: &str, track: &str) -> String {
    if variation.is_empty() {
        return String::new();
    }
    let mut v = variation.to_owned();
    let track_norm = norm(track);
    let track_norm_no_year = {
        let b = track_norm.as_bytes();
        if b.len() >= 4 && b[b.len() - 4..].iter().all(u8::is_ascii_digit) {
            track_norm[..track_norm.len() - 4].to_owned()
        } else {
            track_norm.clone()
        }
    };
    let v_norm = norm(&v);
    let strip = |v: &str, name: &str| {
        let v = v.replace('_', " ").trim().to_owned();
        let n = prefix_length(&v, name);
        if n > 0 {
            v[n..].trim_start_matches([' ', '_']).to_owned()
        } else {
            v
        }
    };
    if v_norm.starts_with(&track_norm) && v_norm.len() > track_norm.len() {
        v = strip(&v, track);
    } else if track_norm_no_year.len() > 2
        && v_norm.starts_with(&track_norm_no_year)
        && v_norm.len() > track_norm_no_year.len()
    {
        v = strip(&v, &track.replace('_', " "));
    }
    upper_first(v.replace('_', " ").trim())
}

#[cfg(test)]
mod tests {
    use super::format;
    #[test]
    fn names_read_as_in_the_windows_track_picker() {
        assert_eq!(format("SpaFrancorchamps", "SpaFrancorchamps_2022", "Automobilista 2"), "Spa Francorchamps (AMS2, 2022)");
        assert_eq!(format("ks_brands_hatch", "gp", "Assetto Corsa"), "Brands hatch (AC, Gp)");
        assert_eq!(format("BrandsHatch", "BrandsHatch_GP", "Automobilista 2"), "Brands Hatch (AMS2, GP)");
        assert_eq!(format("Adelaide", "Adelaide_Modern", ""), "Adelaide (Modern)");
        assert_eq!(format("Nurburgring2020", "Nurburgring_Nordschleife", "AMS2"), "Nurburgring2020 (AMS2, Nurburgring Nordschleife)");
        assert_eq!(format("monza", "", "Le Mans Ultimate"), "Monza (LMU)");
        assert_eq!(format("Imola_2020", "", "Some very long game"), "Imola (Some very )");
        assert_eq!(format("", "", ""), "");
    }
}
