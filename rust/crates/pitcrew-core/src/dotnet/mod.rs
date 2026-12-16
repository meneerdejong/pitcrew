//! Not from the C#: how .NET writes numbers and JSON, in one place for both crates.
//!
//! Every rule here was measured on .NET 10 with `testdata/NumberProbe.cs` (a console program, run outside the
//! repository); what it printed is `testdata/numbers.tsv`, and the tests of [`number`] and [`json`] go through that
//! file line by line.
//!
//! | What the C# does | Here | The measured rule |
//! |---|---|---|
//! | `JsonSerializer.Serialize(float/double)`, `ToString()`, `ToString("R")`, `ToString("G")`, `$"{value}"` (all five print the same) | [`number::f32_to_string`], [`number::f64_to_string`], and [`json`]'s writer | the shortest digits that read back as the same number; scientific (`1E+09`, `1E-05`) from ten digits before the point for a `float` (eighteen for a `double`) and below 0.0001; a whole number has no `.0`; minus zero is `-0` |
//! | a custom format of zeros and hashes (`"0.0"`, `"00.000"`, `"0.#"`) | [`number::custom_f32`], [`number::custom_f64`] | first the seven (`float`) or fifteen (`double`) significant digits, then those rounded with a five going up; a negative number that rounds to zero keeps its minus (`-0.0`), and so does minus zero |
//! | `"F0"`..`"F4"` | [`number::fixed`] | the exact value rounded at that decimal, an exact half to the even digit (`2.5` is `2`, `0.125` is `0.12`); the minus stays here too (`-0.0`) |
//!
//! Still separate, with the reason:
//! - `pitcrew-services::phrases::dotnet` is a port of .NET's whole `NumberToStringFormat` (sections, grouping,
//!   cultures) for templates that come from language packs; the functions here are the fixed cases the code itself
//!   uses. A services test runs it through the same `numbers.tsv`.
//! - The text helpers (`char.IsLetterOrDigit`, `ToLowerInvariant`, ...) of `championship::dotnet`, `setup::text`,
//!   `coaching::text` and the services modules were each written against their own golden files and differ in what
//!   they cover (`coaching::text::is_letter_or_digit` leans on Rust's tables, `championship::dotnet`'s on the Unicode
//!   classes); they are not joined.

pub mod current_culture;
pub mod json;
pub mod number;
