//! Port of `UserFolders.cs`.
//!
//! The folder name under %LocalAppData%\PitCrew\Users for an account. An ordinary name is the folder name, as it
//! always was, so existing folders are found. A name Windows cannot use as one folder (\ / : * ? " < > |, a control
//! character, ".", "..", a dot or space at the end) gets its unsafe characters replaced and a short hash of the real
//! name, so it stays inside Users and two such names do not share a folder (review PC-012, 11 Oct 2026: "..\shared"
//! pointed the account's data next to the Users folder, and the server took any name).
//!
//! An account that chose a new name keeps its folder: Users\aliases.json maps the new name to the folder it had
//! (14 Oct 2026, players renaming an account that was named after their email address). Nothing is moved, so an open
//! database in that folder is no problem.

use super::dotnet::{sha256, StoreResult};
use pitcrew_core::championship::json as dotnet_json;
use serde::de::{MapAccess, Visitor};
use serde::ser::SerializeMap;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::fmt;
use std::path::{Path, MAIN_SEPARATOR};

pub const ALIAS_FILE: &str = "aliases.json";

/// The C# `Dictionary<string, string>` of the alias file: the names in the order they were added, each once.
#[derive(Debug, Default)]
struct Aliases(Vec<(String, String)>);

impl Aliases {
    fn get(&self, name: &str) -> Option<&String> {
        self.0.iter().find(|(n, _)| n == name).map(|(_, folder)| folder)
    }

    fn set(&mut self, name: &str, folder: &str) {
        match self.0.iter_mut().find(|(n, _)| n == name) {
            Some(entry) => entry.1 = folder.to_string(),
            None => self.0.push((name.to_string(), folder.to_string())),
        }
    }
}

impl Serialize for Aliases {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(self.0.len()))?;
        for (name, folder) in &self.0 {
            map.serialize_entry(name, folder)?;
        }
        map.end()
    }
}

/// The file as it is read: every pair in the order of the file; a folder that is `null` is kept as such.
struct RawAliases(Vec<(String, Option<String>)>);

impl<'de> Deserialize<'de> for RawAliases {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Pairs;
        impl<'de> Visitor<'de> for Pairs {
            type Value = RawAliases;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("an object of names and folders")
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<RawAliases, A::Error> {
                let mut pairs = Vec::new();
                while let Some(pair) = map.next_entry::<String, Option<String>>()? {
                    pairs.push(pair);
                }
                Ok(RawAliases(pairs))
            }
        }
        deserializer.deserialize_map(Pairs)
    }
}

/// `users_root`: the Users folder; with it, a renamed account's own folder is found.
pub fn folder_name(username: &str, users_root: Option<&str>) -> String {
    if let Some(root) = users_root {
        if let Some(aliased) = read_aliases(root).get(username) {
            if Path::new(root).join(aliased).is_dir() {
                return aliased.clone();
            }
        }
    }
    safe_name(username)
}

/// From now on `new_name` uses `folder` (a folder name under Users).
pub fn add_alias(users_root: &str, new_name: &str, folder: &str) -> StoreResult<()> {
    let mut aliases = read_aliases(users_root);
    aliases.set(new_name, folder);
    std::fs::create_dir_all(users_root)?;
    std::fs::write(Path::new(users_root).join(ALIAS_FILE), dotnet_json::to_string_indented(&aliases))?;
    Ok(())
}

pub fn remove_aliases_for_folder(users_root: &str, folder: &str) -> StoreResult<()> {
    let mut aliases = read_aliases(users_root);
    // `StringComparison.OrdinalIgnoreCase`
    let wanted = folder.to_uppercase();
    aliases.0.retain(|(_, f)| f.to_uppercase() != wanted);
    std::fs::write(Path::new(users_root).join(ALIAS_FILE), dotnet_json::to_string_indented(&aliases))?;
    Ok(())
}

fn read_aliases(users_root: &str) -> Aliases {
    let path = Path::new(users_root).join(ALIAS_FILE);
    if !path.is_file() {
        return Aliases::default();
    }
    // a broken file never stops a login
    let Ok(text) = std::fs::read_to_string(&path) else { return Aliases::default() };
    // `null` in the file is a null dictionary: no aliases
    let Ok(map) = dotnet_json::from_str::<Option<RawAliases>>(&text) else { return Aliases::default() };
    let mut result = Aliases::default();
    for (name, folder) in map.map(|m| m.0).unwrap_or_default() {
        // A folder that is null throws in the C# (and the catch gives no aliases at all)
        let Some(folder) = folder else { return Aliases::default() };
        if folder == safe_name(&folder) && !folder.contains(MAIN_SEPARATOR) {
            result.set(&name, &folder);
        }
    }
    result
}

/// `Path.GetInvalidFileNameChars()`: what the platform refuses in a file name.
fn is_invalid_file_name_char(c: char) -> bool {
    if cfg!(windows) {
        (c as u32) < 32 || matches!(c, '"' | '<' | '>' | '|' | ':' | '*' | '?' | '\\' | '/')
    } else {
        matches!(c, '\0' | '/')
    }
}

fn safe_name(username: &str) -> String {
    let safe = !username.is_empty()
        && username != "."
        && username != ".."
        && !username.ends_with('.')
        && !username.ends_with(' ')
        && !username.chars().any(is_invalid_file_name_char);
    if safe {
        return username.to_string();
    }

    let mut cleaned = String::with_capacity(username.len());
    for c in username.trim_end_matches(['.', ' ']).chars() {
        cleaned.push(if is_invalid_file_name_char(c) || c == '.' && cleaned.is_empty() { '_' } else { c });
    }
    let hash: String = sha256(username.as_bytes())[..4].iter().map(|b| format!("{b:02x}")).collect();
    format!("{cleaned}_{hash}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_ordinary_name_is_its_own_folder_and_an_unsafe_one_gets_a_hash() {
        assert_eq!(folder_name("Andre", None), "Andre");
        assert_eq!(folder_name("a.b c", None), "a.b c");
        // SHA-256 of "..": e3... no: the hash is of the whole name, eight hex digits
        let dots = folder_name("..", None);
        assert_eq!(dots.len(), 9);
        assert!(dots.starts_with('_'));
        let slash = folder_name("a/b", None);
        assert!(slash.starts_with("a_b_") && slash.len() == 12, "{slash}");
        assert_eq!(folder_name("name.", None)[..5], *"name_");
        assert_ne!(folder_name("a/b", None), folder_name("a/b ", None));
    }

    #[test]
    fn a_renamed_account_keeps_its_folder() {
        let root = std::env::temp_dir().join(format!("pitcrew-userfolders-{}", super::super::dotnet::new_guid_n()));
        let root_text = root.to_string_lossy().into_owned();
        add_alias(&root_text, "new name", "old").unwrap();
        // The folder is not there yet: the alias does not count
        assert_eq!(folder_name("new name", Some(&root_text)), "new name");
        std::fs::create_dir_all(root.join("old")).unwrap();
        assert_eq!(folder_name("new name", Some(&root_text)), "old");
        add_alias(&root_text, "other", "OLD").unwrap();
        let text = std::fs::read_to_string(root.join(ALIAS_FILE)).unwrap();
        assert_eq!(text.replace("\r\n", "\n"), "{\n  \"new name\": \"old\",\n  \"other\": \"OLD\"\n}");
        remove_aliases_for_folder(&root_text, "Old").unwrap();
        assert_eq!(folder_name("new name", Some(&root_text)), "new name");
        // A broken file is no aliases
        std::fs::write(root.join(ALIAS_FILE), "{ not json").unwrap();
        assert_eq!(folder_name("other", Some(&root_text)), "other");
        std::fs::remove_dir_all(&root).unwrap();
    }
}
