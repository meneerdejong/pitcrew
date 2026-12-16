//! Read a player's Assetto Corsa and Automobilista 2 livery libraries.
//! Model conversion writes only to the PaintBooth cache.
pub mod ac_kn5;
pub mod ac_library;
pub mod ams2_library;
pub mod ams2_meb;
pub mod host;
pub mod json;
mod util;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CarEntry {
    pub id: String,
    pub name: String,
    pub folder: String,
    pub available: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PbError {
    pub code: &'static str,
    pub message: String,
}

impl PbError {
    fn booth(message: &str, code: &'static str) -> Self {
        Self { code, message: message.to_owned() }
    }

    fn error(message: &str) -> Self {
        Self::booth(message, "ERROR")
    }
}

impl std::fmt::Display for PbError {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str(&self.message)
    }
}

impl std::error::Error for PbError {}

impl From<std::io::Error> for PbError {
    fn from(error: std::io::Error) -> Self {
        Self::error(&error.to_string())
    }
}

pub type PbResult<T> = Result<T, PbError>;

#[cfg(test)]
mod parity_tests;
