//! Port of `Setup/Screen/ScreenText.cs`: what the OCR made of one picture of a game's screen. The OCR itself lives
//! with the app; this is its result, also as the JSON the C# tools keep of real screens
//! (tools/setup-screen-test/fixtures).

use crate::championship::dotnet::custom_fixed_f32;
use serde::{Deserialize, Serialize};

fn not_measured() -> f32 {
    -1.0
}

/// A word the OCR read, with where it is on the picture (pixels of the picture it read).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ScreenWord {
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub x: f32,
    #[serde(default)]
    pub y: f32,
    #[serde(default)]
    pub width: f32,
    #[serde(default)]
    pub height: f32,

    /// How light the text of the word is, 0..255 (the brightest tenth of its pixels); -1 when not measured. AMS2
    /// draws a setting the car does not have in grey and one it has in white (22 November 2026).
    #[serde(default = "not_measured")]
    pub brightness: f32,
}

impl ScreenWord {
    pub fn new(text: &str, x: f32, y: f32, width: f32, height: f32) -> Self {
        Self { text: text.to_owned(), x, y, width, height, brightness: -1.0 }
    }

    pub fn right(&self) -> f32 {
        self.x + self.width
    }
    pub fn bottom(&self) -> f32 {
        self.y + self.height
    }
    pub fn mid_y(&self) -> f32 {
        self.y + self.height / 2.0
    }
}

/// The average as the C# `Average` of floats gives it: summed as doubles.
pub(crate) fn average(values: impl Iterator<Item = f32>) -> f32 {
    let (mut sum, mut count) = (0f64, 0usize);
    for v in values {
        sum += f64::from(v);
        count += 1;
    }
    (sum / count as f64) as f32
}

/// A line of words the OCR read together.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ScreenLine {
    #[serde(default)]
    pub words: Vec<ScreenWord>,

    /// A small light mark just left of the line, and just right of it: RaceRoom draws arrows (< >) on each side of a
    /// setting that can be changed and none beside one that cannot (22 November 2026). `None` when not measured.
    #[serde(default)]
    pub left_mark: Option<bool>,
    #[serde(default)]
    pub right_mark: Option<bool>,
}

impl ScreenLine {
    pub fn text(&self) -> String {
        self.words.iter().map(|w| w.text.as_str()).collect::<Vec<_>>().join(" ")
    }
    pub fn x(&self) -> f32 {
        self.words.iter().map(|w| w.x).reduce(f32::min).unwrap_or(0.0)
    }
    pub fn right(&self) -> f32 {
        self.words.iter().map(ScreenWord::right).reduce(f32::max).unwrap_or(0.0)
    }
    pub fn y(&self) -> f32 {
        self.words.iter().map(|w| w.y).reduce(f32::min).unwrap_or(0.0)
    }
    pub fn mid_y(&self) -> f32 {
        if self.words.is_empty() {
            0.0
        } else {
            average(self.words.iter().map(ScreenWord::mid_y))
        }
    }
    pub fn height(&self) -> f32 {
        self.words.iter().map(|w| w.height).reduce(f32::max).unwrap_or(0.0)
    }
}

/// What the OCR made of one picture.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ScreenText {
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub lines: Vec<ScreenLine>,
}

impl std::fmt::Display for ScreenText {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let lines: Vec<String> = self
            .lines
            .iter()
            .map(|l| format!("[{},{}] {}", custom_fixed_f32(l.x(), 0), custom_fixed_f32(l.y(), 0), l.text()))
            .collect();
        f.write_str(&lines.join("\n"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn words_and_lines_know_where_they_are() {
        let word = ScreenWord::new("Camber", 80.0, 430.0, 70.0, 21.0);
        assert_eq!((word.right(), word.bottom(), word.mid_y(), word.brightness), (150.0, 451.0, 440.5, -1.0));
        let line = ScreenLine {
            words: vec![word, ScreenWord::new("-3.2", 700.5, 428.0, 40.0, 25.0)],
            left_mark: None,
            right_mark: Some(true),
        };
        assert_eq!(line.text(), "Camber -3.2");
        assert_eq!((line.x(), line.right(), line.y(), line.height(), line.mid_y()), (80.0, 740.5, 428.0, 25.0, 440.5));
        let empty = ScreenLine::default();
        assert_eq!((empty.x(), empty.right(), empty.y(), empty.height(), empty.mid_y()), (0.0, 0.0, 0.0, 0.0, 0.0));
        let text = ScreenText { width: 1920, height: 1080, lines: vec![line, empty] };
        assert_eq!(text.to_string(), "[80,428] Camber -3.2\n[0,0] ");
    }

    #[test]
    fn a_picture_reads_from_the_json_the_csharp_tool_keeps() {
        let json = r#"{"Width":3840,"Height":2160,"Lines":[{"Words":[{"Text":"FRONT","X":1342,"Y":94,"Width":120,"Height":24,"Brightness":248,"Right":1462,"Bottom":118,"MidY":106}],"Text":"FRONT","X":1342,"LeftMark":false,"RightMark":true},{"Words":[{"Text":"x","X":1.5,"Y":2,"Width":3,"Height":4}],"LeftMark":null}]}"#;
        let text: ScreenText = serde_json::from_str(json).unwrap();
        assert_eq!((text.width, text.height, text.lines.len()), (3840, 2160, 2));
        assert_eq!((text.lines[0].left_mark, text.lines[0].right_mark), (Some(false), Some(true)));
        assert_eq!(text.lines[0].words[0].brightness, 248.0);
        assert_eq!((text.lines[1].left_mark, text.lines[1].right_mark), (None, None));
        assert_eq!((text.lines[1].words[0].x, text.lines[1].words[0].brightness), (1.5, -1.0));
    }
}
