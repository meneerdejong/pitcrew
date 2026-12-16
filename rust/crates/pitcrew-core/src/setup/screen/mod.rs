//! Reading a game's setup screen (port of PitCrew.Core/Setup/Screen): what the OCR saw of it ([`screen_text`]), what
//! that says of the car's settings ([`setup_screen_reader`]) and what is kept of it per car ([`setup_screen_memory`]).
//! Taking the picture and the OCR itself are the app's (PitCrew.Services); here the text is the input.

pub mod screen_text;
pub mod setup_screen_memory;
pub mod setup_screen_reader;

pub use screen_text::{ScreenLine, ScreenText, ScreenWord};
pub use setup_screen_memory::SetupScreenMemory;
pub use setup_screen_reader::{SetupScreenItem, SetupScreenReading, SetupScreenStyle};
