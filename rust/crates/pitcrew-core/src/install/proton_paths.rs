//! Port of `Install/ProtonPaths.cs`.
//!
//! Known Steam libraries and Wine profile folders. Never scans whole disks or creates a prefix.
//!
//! Where the C# takes an optional list (`null` = find it yourself), these take an `Option`: `None` asks Steam,
//! `Some(&[])` is an empty list.

use super::{read_text, steam_library, user_profile};
use std::collections::HashSet;
use std::path::{Component, Path, PathBuf, MAIN_SEPARATOR};

/// The path made absolute and without "." and "..", by its text alone: links are not followed (the C#
/// `Path.GetFullPath`).
fn full_path(path: &Path) -> PathBuf {
    let absolute = std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf());
    let mut full = PathBuf::new();
    for part in absolute.components() {
        match part {
            Component::CurDir => {}
            Component::ParentDir => {
                // ".." above the root stays at the root.
                if matches!(full.components().next_back(), Some(Component::Normal(_))) {
                    full.pop();
                }
            }
            other => full.push(other.as_os_str()),
        }
    }
    full
}

/// The key a path is told apart by: its full path, without case on Windows.
fn key(path: &Path) -> String {
    let full = full_path(path).to_string_lossy().into_owned();
    if cfg!(windows) {
        full.to_lowercase()
    } else {
        full
    }
}

/// The C# `Path.IsPathRooted`.
fn is_path_rooted(path: &str) -> bool {
    let bytes = path.as_bytes();
    if cfg!(windows) {
        matches!(bytes.first(), Some(b'\\' | b'/')) || (bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':')
    } else {
        bytes.first() == Some(&b'/')
    }
}

/// The folders directly in `folder`, in the order the system gives them; `None` when it cannot be read.
fn directories(folder: &Path) -> Option<Vec<PathBuf>> {
    if !folder.is_dir() {
        return Some(Vec::new());
    }
    let entries = std::fs::read_dir(folder).ok()?;
    Some(entries.flatten().map(|entry| entry.path()).filter(|path| path.is_dir()).collect())
}

/// Steam's own folders and every library its libraryfolders.vdf names, the ones that exist, each once.
pub fn library_roots(steam_roots: Option<&[PathBuf]>) -> Vec<PathBuf> {
    let found;
    let steam_roots = match steam_roots {
        Some(roots) => roots,
        None => {
            found = steam_library::install_paths();
            &found
        }
    };

    let mut seen = HashSet::new();
    let mut result = Vec::new();
    let mut add = |path: &Path| {
        if seen.insert(key(path)) {
            result.push(full_path(path));
        }
    };
    for root in steam_roots {
        if !root.is_dir() {
            continue;
        }
        add(root);
        let file = root.join("steamapps").join("libraryfolders.vdf");
        if !file.is_file() {
            continue;
        }
        // A file that cannot be read gives no libraries; Steam's own folder stays.
        let Ok(content) = read_text(&file) else { continue };
        for path in steam_library::parse_library_folder_paths(&content) {
            if is_path_rooted(&path) && Path::new(&path).is_dir() {
                add(Path::new(&path));
            }
        }
    }
    result
}

/// The Wine prefixes of the Steam game `app_id` (steamapps/compatdata/<id>/pfx in every library), and the prefix
/// WINEPREFIX names when that is set.
pub fn prefixes(app_id: &str, libraries: Option<&[PathBuf]>) -> Vec<PathBuf> {
    prefixes_with(app_id, libraries, std::env::var("WINEPREFIX").ok().as_deref())
}

fn prefixes_with(app_id: &str, libraries: Option<&[PathBuf]>, wine_prefix: Option<&str>) -> Vec<PathBuf> {
    let found_roots;
    let libraries = match libraries {
        Some(libraries) => libraries,
        None => {
            found_roots = library_roots(None);
            &found_roots
        }
    };

    let mut found = HashSet::new();
    let mut result = Vec::new();
    for root in libraries {
        let path = root.join("steamapps").join("compatdata").join(app_id).join("pfx");
        if path.is_dir() && found.insert(full_path(&path)) {
            result.push(path);
        }
    }
    if let Some(wine) = wine_prefix {
        if !wine.is_empty() && is_path_rooted(wine) && Path::new(wine).is_dir() && found.insert(full_path(Path::new(wine))) {
            result.push(PathBuf::from(wine));
        }
    }
    result
}

/// Every Wine prefix there is: of all Steam games in the libraries, WINEPREFIX and ~/.wine.
pub fn all_prefixes(libraries: Option<&[PathBuf]>) -> Vec<PathBuf> {
    all_prefixes_with(libraries, std::env::var("WINEPREFIX").ok().as_deref(), user_profile().as_deref())
}

fn all_prefixes_with(libraries: Option<&[PathBuf]>, wine_prefix: Option<&str>, home: Option<&Path>) -> Vec<PathBuf> {
    let found_roots;
    let libraries = match libraries {
        Some(libraries) => libraries,
        None => {
            found_roots = library_roots(None);
            &found_roots
        }
    };

    let mut seen = HashSet::new();
    let mut result = Vec::new();
    for root in libraries {
        let Some(folders) = directories(&root.join("steamapps").join("compatdata")) else { continue };
        for folder in folders {
            let path = folder.join("pfx");
            if path.is_dir() && seen.insert(full_path(&path)) {
                result.push(path);
            }
        }
    }
    for path in prefixes_with("rbr", Some(&[]), wine_prefix) {
        if seen.insert(full_path(&path)) {
            result.push(path);
        }
    }
    let default_wine = home.unwrap_or(Path::new("")).join(".wine");
    if default_wine.is_dir() && seen.insert(default_wine.clone()) {
        result.push(default_wine);
    }
    result
}

/// The Windows users of a prefix (drive_c/users/<name>), without the ones Windows itself makes.
pub fn user_directories(prefix: &Path) -> Vec<PathBuf> {
    let Some(folders) = directories(&prefix.join("drive_c").join("users")) else { return Vec::new() };
    folders
        .into_iter()
        .filter(|folder| {
            let name = folder.file_name().map(|name| name.to_string_lossy().into_owned()).unwrap_or_default();
            !["Public", "All Users", "Default", "Default User"].iter().any(|own| name.eq_ignore_ascii_case(own))
        })
        .collect()
}

/// The AppData\Local folders of the game `app_id`, one per Windows user of each of its prefixes.
pub fn local_app_data(app_id: &str, libraries: Option<&[PathBuf]>) -> Vec<PathBuf> {
    local_app_data_in(&prefixes(app_id, libraries))
}

fn local_app_data_in(prefixes: &[PathBuf]) -> Vec<PathBuf> {
    prefixes
        .iter()
        .flat_map(|prefix| user_directories(prefix))
        .map(|user| user.join("AppData").join("Local"))
        .filter(|path| path.is_dir())
        .collect()
}

/// The Documents folders of the game `app_id` ("Documents" and the older "My Documents"), each once.
pub fn documents(app_id: &str, libraries: Option<&[PathBuf]>) -> Vec<PathBuf> {
    documents_in(&prefixes(app_id, libraries))
}

fn documents_in(prefixes: &[PathBuf]) -> Vec<PathBuf> {
    let mut seen = HashSet::new();
    prefixes
        .iter()
        .flat_map(|prefix| user_directories(prefix))
        .flat_map(|user| [user.join("Documents"), user.join("My Documents")])
        .filter(|path| path.is_dir())
        .filter(|path| seen.insert(path.clone()))
        .collect()
}

/// A Windows path in the selected prefix, or an existing native absolute path.
pub fn resolve(path: &str, prefix: &Path) -> Option<PathBuf> {
    if path.trim().is_empty() || path.contains('\0') {
        return None;
    }
    let path = path.trim().trim_matches('"');
    let bytes = path.as_bytes();
    if bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && matches!(bytes[2], b'\\' | b'/') {
        let drive = (bytes[0] as char).to_ascii_lowercase();
        let root = if drive == 'c' { prefix.join("drive_c") } else { prefix.join("dosdevices").join(format!("{drive}:")) };
        if !root.is_dir() {
            return None;
        }
        let absolute_root = full_path(&root).to_string_lossy().trim_end_matches(MAIN_SEPARATOR).to_owned();
        let full = full_path(&Path::new(&absolute_root).join(path[3..].replace('\\', "/")));
        // The path must stay inside the drive: "C:\..\..\etc" is not a file of the prefix.
        let (inside, outer) = if cfg!(windows) {
            (full.to_string_lossy().to_lowercase(), absolute_root.to_lowercase())
        } else {
            (full.to_string_lossy().into_owned(), absolute_root)
        };
        return (inside == outer || inside.starts_with(&format!("{outer}{MAIN_SEPARATOR}"))).then_some(full);
    }
    is_path_rooted(path).then(|| full_path(Path::new(path)))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    #[test]
    fn full_paths_fold_dots_by_their_text() {
        let dir = TestDir::new("full-path");
        let base = full_path(dir.path());
        assert_eq!(full_path(&dir.path().join("a").join("..").join("b").join(".").join("c")), base.join("b").join("c"));
        // A relative path is taken from the current folder.
        assert_eq!(full_path(Path::new("some").join("..").join("file").as_path()), std::env::current_dir().unwrap().join("file"));
        assert!(full_path(Path::new("x")).is_absolute());
    }

    #[test]
    fn library_roots_are_steam_and_what_its_vdf_names() {
        let dir = TestDir::new("library-roots");
        let steam = dir.dir("Steam");
        let second = dir.dir("Second");
        let quoted = |path: &Path| path.to_string_lossy().replace('\\', "\\\\");
        dir.file(
            "Steam/steamapps/libraryfolders.vdf",
            format!(
                "\"path\" \"{}\"\n\"path\" \"{}\"\n\"path\" \"{}\"\n\"path\" \"relative/library\"\n",
                quoted(&steam),
                quoted(&second),
                quoted(&dir.path().join("Gone"))
            )
            .as_bytes(),
        );
        let roots = library_roots(Some(&[steam.clone(), dir.path().join("NoSteamHere"), steam.join(".")]));
        // Steam itself once (its own entry in the vdf and the second spelling are the same folder), the library that
        // exists, not the one that is gone and not a relative one.
        assert_eq!(roots, [full_path(&steam), full_path(&second)]);
        assert!(library_roots(Some(&[])).is_empty());
    }

    #[test]
    fn prefixes_are_found_per_game_and_all_together() {
        let dir = TestDir::new("prefixes");
        let library = dir.dir("Library");
        let other = dir.dir("Other");
        let lmu = dir.dir("Library/steamapps/compatdata/2399420/pfx");
        let ams2 = dir.dir("Other/steamapps/compatdata/1066890/pfx");
        dir.dir("Library/steamapps/compatdata/999/no-prefix-yet");
        let wine = dir.dir("wine");
        let home = dir.dir("home");
        let default_wine = dir.dir("home/.wine");
        let libraries = [library.clone(), other.clone(), library.clone()];
        let wine_text = wine.to_string_lossy().into_owned();

        assert_eq!(prefixes_with("2399420", Some(&libraries), None), [lmu.clone()]);
        assert_eq!(prefixes_with("2399420", Some(&libraries), Some(&wine_text)), [lmu.clone(), wine.clone()]);
        assert!(prefixes_with("42", Some(&libraries), Some("")).is_empty());
        // WINEPREFIX must be an absolute path to a folder that is there.
        assert!(prefixes_with("42", Some(&libraries), Some("relative/prefix")).is_empty());
        assert!(prefixes_with("42", Some(&libraries), Some(&dir.path().join("absent").to_string_lossy())).is_empty());

        let all = all_prefixes_with(Some(&libraries), Some(&wine_text), Some(&home));
        assert_eq!(all, [lmu.clone(), ams2.clone(), wine.clone(), default_wine.clone()]);
        // Without WINEPREFIX and without a ~/.wine only the games'.
        assert_eq!(all_prefixes_with(Some(&libraries), None, Some(&other)), [lmu, ams2]);
        assert!(all_prefixes_with(Some(&[]), None, Some(&other)).is_empty());
    }

    #[test]
    fn a_prefix_has_users_with_their_own_folders() {
        let dir = TestDir::new("prefix-users");
        let prefix = dir.dir("pfx");
        for user in ["steamuser", "Public", "default", "All Users", "Default User"] {
            dir.dir(&format!("pfx/drive_c/users/{user}"));
        }
        dir.file("pfx/drive_c/users/a-file.txt", b"");
        let user = prefix.join("drive_c").join("users").join("steamuser");
        assert_eq!(user_directories(&prefix), [user.clone()]);
        assert!(user_directories(&dir.path().join("no-prefix")).is_empty());

        assert!(local_app_data_in(&[prefix.clone()]).is_empty());
        let local = dir.dir("pfx/drive_c/users/steamuser/AppData/Local");
        let documents = dir.dir("pfx/drive_c/users/steamuser/Documents");
        assert_eq!(local_app_data_in(&[prefix.clone()]), [local]);
        // The same prefix twice gives its folders once.
        assert_eq!(documents_in(&[prefix.clone(), prefix.clone()]), [documents.clone()]);
        let old = dir.dir("pfx/drive_c/users/steamuser/My Documents");
        assert_eq!(documents_in(&[prefix]), [documents, old]);
    }

    #[test]
    fn windows_paths_resolve_inside_the_prefix_only() {
        let dir = TestDir::new("resolve");
        let prefix = dir.dir("pfx");
        let drive_c = full_path(&dir.dir("pfx/drive_c"));

        let expected = drive_c.join("users").join("steamuser").join("Documents").join("setup.json");
        assert_eq!(resolve(r"C:\users\steamuser\Documents\setup.json", &prefix), Some(expected.clone()));
        assert_eq!(resolve(r#"  "c:/users/steamuser/Documents/setup.json"  "#, &prefix), Some(expected));
        assert_eq!(resolve(r"C:\", &prefix), Some(drive_c.clone()));
        assert_eq!(resolve(r"C:\games\..\tools\x.exe", &prefix), Some(drive_c.join("tools").join("x.exe")));
        // Out of the drive is out of the prefix.
        assert_eq!(resolve(r"C:\..\..\etc\passwd", &prefix), None);
        assert_eq!(resolve(r"C:\..", &prefix), None);
        // A sibling folder whose name starts like the drive's is outside too.
        dir.dir("pfx/drive_c_other");
        assert_eq!(resolve(r"C:\..\drive_c_other\x", &prefix), None);
        // Another drive is a link in dosdevices; one the prefix does not have resolves to nothing. (Not on Windows,
        // where "d:" is not a folder name but the drive itself, in the C# as here: prefixes are a Linux matter.)
        if !cfg!(windows) {
            assert_eq!(resolve(r"D:\games\x.exe", &prefix), None);
            let drive_d = full_path(&dir.dir("pfx/dosdevices/d:"));
            assert_eq!(resolve(r"D:\games\x.exe", &prefix), Some(drive_d.join("games").join("x.exe")));
        }

        // Not a path at all.
        for nothing in ["", "   ", "a\0b", "relative\\file.txt", "file.txt"] {
            assert_eq!(resolve(nothing, &prefix), None, "{nothing:?}");
        }
        // A native absolute path stays what it is, made full. (On Windows a native path starts with a drive letter
        // and is taken for a path in the prefix, in the C# as here.)
        if !cfg!(windows) {
            let native = dir.path().join("pfx").join("..").join("native.txt");
            assert_eq!(resolve(&native.to_string_lossy(), &prefix), Some(full_path(dir.path()).join("native.txt")));
        }
    }

    #[test]
    fn rooted_is_what_dotnet_calls_rooted() {
        assert!(!is_path_rooted("") && !is_path_rooted("relative/path") && !is_path_rooted("file.txt"));
        if cfg!(windows) {
            assert!(is_path_rooted(r"C:\x") && is_path_rooted("C:x") && is_path_rooted(r"\x") && is_path_rooted("/x"));
        } else {
            assert!(is_path_rooted("/x") && !is_path_rooted(r"C:\x") && !is_path_rooted(r"\x"));
        }
    }
}
