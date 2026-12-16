//! The patterns of the phrase tables, as the C# writes them (`R(@"...")`, a .NET `Regex` with `CultureInvariant`).
//!
//! The tables keep the C# text of every pattern. The `regex` crate has no look-around, and the tables use three:
//!
//!  - `(?<=.)` before a word ("stop", but not as the first word): written as `.`, which takes the character instead
//!    of looking at it. The patterns it stands in are only ever asked "does it match?", so that is the same;
//!  - `(?<!燃)` (Japanese: 料はあと not after 燃): written as `(?:^|[^燃])`, the same for "does it match?";
//!  - a look-ahead after the match (`\bgears?\b(?! ?(ratio|box|ing))` and the Japanese tyre change): made by hand,
//!    see [`Re::not_followed`] and [`Re::custom`].
//!
//! A pattern is compiled the first time it is used: there are some fifteen hundred of them, and a driver talks in one
//! language.

use regex::{Captures, Match, Regex};
use std::borrow::Cow;
use std::sync::OnceLock;

/// A regex made once, where the C# calls `Regex.IsMatch(text, @"...")` with the pattern in place.
macro_rules! static_regex {
    ($pattern:expr) => {{
        static RE: std::sync::OnceLock<regex::Regex> = std::sync::OnceLock::new();
        RE.get_or_init(|| regex::Regex::new($pattern).expect("a talk-back pattern"))
    }};
}
pub(super) use static_regex;

#[derive(Default)]
enum Kind {
    /// No pattern (a C# `Regex?` left null): matches nothing.
    #[default]
    None,
    Plain,
    /// The pattern, and what may not follow a match of it.
    NotFollowed(String),
    /// "Does it match?" worked out by a function; the pattern is the C# text, for the record.
    Custom(fn(&str) -> bool),
}

#[derive(Default)]
pub(super) struct Re {
    pattern: String,
    kind: Kind,
    compiled: OnceLock<Regex>,
    tail: OnceLock<Regex>,
}

/// The C# `R(@"...")`.
pub(super) fn r(pattern: impl Into<String>) -> Re {
    let re = Re { pattern: pattern.into(), kind: Kind::Plain, ..Re::default() };
    // In the tests every pattern is compiled as its table is made: one the crate refuses fails there, not on the day a
    // driver says the sentence that reaches it
    #[cfg(test)]
    re.regex();
    re
}

/// The C# pattern as the `regex` crate takes it.
fn translate(pattern: &str) -> String {
    pattern.replace("(?<=.)", ".").replace("(?<!燃)", "(?:^|[^燃])")
}

impl Re {
    /// `pattern(?!tail)`: a match of the pattern that `tail` does not follow. Only for a pattern whose match at a
    /// place has one possible end (a word between `\b`s), as the look-ahead then has one place to look from.
    pub(super) fn not_followed(pattern: &str, tail: &str) -> Re {
        Re { pattern: pattern.to_string(), kind: Kind::NotFollowed(format!("^(?:{tail})")), ..Re::default() }
    }

    pub(super) fn custom(pattern: &str, is_match: fn(&str) -> bool) -> Re {
        Re { pattern: pattern.to_string(), kind: Kind::Custom(is_match), ..Re::default() }
    }

    fn regex(&self) -> &Regex {
        self.compiled.get_or_init(|| Regex::new(&translate(&self.pattern)).expect("a talk-back pattern"))
    }

    /// `Regex.IsMatch`.
    pub(super) fn is_match(&self, text: &str) -> bool {
        match &self.kind {
            Kind::None => false,
            Kind::Plain => self.regex().is_match(text),
            Kind::NotFollowed(tail) => {
                let tail = self.tail.get_or_init(|| Regex::new(tail).expect("a talk-back pattern"));
                self.regex().find_iter(text).any(|m| !tail.is_match(&text[m.end()..]))
            }
            Kind::Custom(is_match) => is_match(text),
        }
    }

    /// `Regex.Match`: the first match, or none. Only for plain patterns.
    pub(super) fn find<'t>(&self, text: &'t str) -> Option<Match<'t>> {
        match self.kind {
            Kind::Plain => self.regex().find(text),
            _ => None,
        }
    }

    /// `Regex.Match` with its groups.
    pub(super) fn captures<'t>(&self, text: &'t str) -> Option<Captures<'t>> {
        match self.kind {
            Kind::Plain => self.regex().captures(text),
            _ => None,
        }
    }

    /// `Regex.Matches` with their groups.
    pub(super) fn captures_all<'t>(&self, text: &'t str) -> Vec<Captures<'t>> {
        match self.kind {
            Kind::Plain => self.regex().captures_iter(text).collect(),
            _ => Vec::new(),
        }
    }

    /// `Regex.Replace(text, with)`: every match.
    pub(super) fn replace_all<'t>(&self, text: &'t str, with: &str) -> Cow<'t, str> {
        match self.kind {
            Kind::Plain => self.regex().replace_all(text, regex::NoExpand(with)),
            _ => Cow::Borrowed(text),
        }
    }
}

/// `Regex.Split(text, @"(?<=[.!?。])\s+")` without the empty pieces: the sentences of what was heard. The white space
/// after a full stop, an exclamation mark or a question mark ends a sentence.
pub(super) fn sentences(text: &str) -> Vec<&str> {
    let mut parts = Vec::new();
    let mut from = 0;
    let mut previous = '\0';
    let mut chars = text.char_indices().peekable();
    while let Some((at, c)) = chars.next() {
        if c.is_whitespace() && matches!(previous, '.' | '!' | '?' | '。') {
            let mut end = at + c.len_utf8();
            while let Some(&(next_at, next)) = chars.peek() {
                if !next.is_whitespace() {
                    break;
                }
                end = next_at + next.len_utf8();
                chars.next();
            }
            if at > from {
                parts.push(&text[from..at]);
            }
            from = end;
            // The last character of the white space is no full stop: the next piece starts afresh
            previous = ' ';
            continue;
        }
        previous = c;
    }
    if from < text.len() {
        parts.push(&text[from..]);
    }
    parts
}
