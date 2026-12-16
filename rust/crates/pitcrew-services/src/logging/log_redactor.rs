//! Port of `LogRedactor.cs`.
//!
//! The C# patterns use look-behind (`(?<=C:\Users\)name`), which the `regex` crate does not have: here the text
//! before the secret is matched as a group and put back. The C# gives up when a pattern runs longer than two
//! seconds (and then returns no text rather than uncleaned text); these patterns run in linear time, so that never
//! happens here and the return types only keep the C# contract.

use regex::Regex;
use std::sync::OnceLock;

/// Takes out of a text what does not belong in a bug report before it leaves the PC.
///
/// PitCrew's log files are full of Windows paths (C:\Users\{name}\AppData\...), and error messages can hold tokens or
/// keys. The report goes to the developer, but the user's Windows account name has no business there.
///
/// The PitCrew account (the user name in "AutoLogin: OK user=...") stays: the report hangs on that account on the
/// server anyway, and it is exactly what the developer needs to find a session.
pub struct LogRedactor;

struct Patterns {
    windows_profile: Regex,
    linux_profile: Regex,
    bearer: Regex,
    jwt: Regex,
    provider_key: Regex,
    secret: Regex,
    email: Regex,
}

fn patterns() -> &'static Patterns {
    static PATTERNS: OnceLock<Patterns> = OnceLock::new();
    PATTERNS.get_or_init(|| {
        let re = |pattern: &str| Regex::new(pattern).expect("a fixed pattern");
        Patterns {
            // C:\Users\name\...  also as JSON text (C:\\Users\\name\\) or with forward slashes.
            windows_profile: re(r#"(?i)([A-Za-z]:(?:\\\\|\\|/)Users(?:\\\\|\\|/))[^\\/\r\n"'<>|:*?]+"#),
            // /home/name/... on Linux, also when the name is too short to be replaced as a word of its own.
            linux_profile: re(r#"(/home/)[^/\s"'<>|:*?]+"#),
            bearer: re(r"(?i)(\bBearer\s+)[A-Za-z0-9._~+/=\-]{12,}"),
            jwt: re(r"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{6,}"),
            // OpenAI (sk-...), Anthropic (sk-ant-...), OpenRouter (sk-or-...) and Google (AIza...).
            provider_key: re(r"\b(?:sk-[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,})"),
            // api_key=..., "token": "...", password: ... : the value goes, the name stays (that is useful).
            secret: re(
                r#"(?i)(?P<name>\b(?:api[_\-]?key|access[_\-]?token|auth[_\-]?token|refresh[_\-]?token|token|password|passwd|secret|authorization|xi-api-key)["']?\s*[:=]\s*)(?P<quote>["']?)[^\s"',;}]+"#,
            ),
            email: re(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+"),
        }
    })
}

impl LogRedactor {
    /// Only the secrets go (JWT, Bearer, API keys, token=...), paths and names stay: for the log files on the own PC.
    /// crash.log and startup.log kept the login token from the socket URL (6 October 2026). `None` gives "".
    pub fn redact_secrets(text: Option<&str>) -> String {
        let Some(text) = text.filter(|t| !t.is_empty()) else {
            return String::new();
        };
        let p = patterns();
        let result = p.bearer.replace_all(text, "${1}<redacted>");
        let result = p.jwt.replace_all(&result, "<jwt>");
        let result = p.provider_key.replace_all(&result, "<api-key>");
        p.secret.replace_all(&result, "${name}${quote}<redacted>").into_owned()
    }

    /// The text without paths, keys and e-mail addresses. `windows_user` and `machine_name` are also taken out
    /// outside paths (`None`: the current user and computer). `None` and "" come back as they are.
    pub fn redact(text: Option<&str>, windows_user: Option<&str>, machine_name: Option<&str>) -> Option<String> {
        let text = text?;
        if text.is_empty() {
            return Some(String::new());
        }
        let windows_user = windows_user.map(str::to_string).unwrap_or_else(user_name);
        let machine_name = machine_name.map(str::to_string).unwrap_or_else(machine);

        let p = patterns();
        let result = p.windows_profile.replace_all(text, "${1}<user>");
        let result = p.linux_profile.replace_all(&result, "${1}<user>");
        let result = p.bearer.replace_all(&result, "${1}<redacted>");
        let result = p.jwt.replace_all(&result, "<jwt>");
        let result = p.provider_key.replace_all(&result, "<api-key>");
        let result = p.secret.replace_all(&result, "${name}${quote}<redacted>");
        let result = p.email.replace_all(&result, "<email>");
        let result = replace_word(&result, &windows_user, "<user>");
        Some(replace_word(&result, &machine_name, "<pc>"))
    }
}

/// `[\p{L}\p{N}_]`.
fn is_word(c: char) -> bool {
    c.is_alphabetic() || c.is_numeric() || c == '_'
}

/// Replace a name as a word of its own. Short names ("Jo", "PC") stay: they would hit ordinary words in the log
/// without protecting anything.
fn replace_word(text: &str, name: &str, replacement: &str) -> String {
    let name = name.trim();
    if name.chars().count() < 4 {
        return text.to_string();
    }
    let Ok(pattern) = Regex::new(&format!("(?i){}", regex::escape(name))) else {
        return text.to_string();
    };
    let mut result = String::with_capacity(text.len());
    let (mut copied, mut from) = (0, 0);
    while from <= text.len() {
        let Some(found) = pattern.find_at(text, from) else { break };
        let before = text[..found.start()].chars().next_back();
        let after = text[found.end()..].chars().next();
        if before.is_some_and(is_word) || after.is_some_and(is_word) || found.is_empty() {
            // Not a word of its own here: look again from the next character, as the C# pattern does
            from = found.start() + text[found.start()..].chars().next().map_or(1, char::len_utf8);
            continue;
        }
        result.push_str(&text[copied..found.start()]);
        result.push_str(replacement);
        copied = found.end();
        from = found.end();
    }
    result.push_str(&text[copied..]);
    result
}

/// `Environment.UserName`.
fn user_name() -> String {
    let names: &[&str] = if cfg!(windows) { &["USERNAME"] } else { &["USER", "LOGNAME"] };
    names.iter().find_map(|name| std::env::var(name).ok().filter(|v| !v.is_empty())).unwrap_or_default()
}

/// `Environment.MachineName`.
fn machine() -> String {
    if cfg!(windows) {
        return std::env::var("COMPUTERNAME").unwrap_or_default();
    }
    std::env::var("HOSTNAME")
        .ok()
        .filter(|v| !v.is_empty())
        .or_else(|| std::fs::read_to_string("/etc/hostname").ok().map(|name| name.trim().to_string()))
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn redact(text: &str) -> String {
        LogRedactor::redact(Some(text), Some("menee"), Some("STATION")).unwrap()
    }

    #[test]
    fn the_windows_account_goes_from_paths_in_every_notation() {
        assert_eq!(redact(r"C:\Users\Jo\AppData\Local\PitCrew\sync.log"), r"C:\Users\<user>\AppData\Local\PitCrew\sync.log");
        assert_eq!(redact(r#"{"path":"c:\\users\\Jan Jansen\\x"}"#), r#"{"path":"c:\\users\\<user>\\x"}"#);
        assert_eq!(redact("D:/Users/jo/file and /home/al/file"), "D:/Users/<user>/file and /home/<user>/file");
    }

    #[test]
    fn keys_and_tokens_go_and_their_names_stay() {
        // The token goes as a Bearer token, then "Bearer" itself as the value of "Authorization:" (as in the C#)
        assert_eq!(redact("Authorization: Bearer abcdefghijkl.mnop"), "Authorization: <redacted> <redacted>");
        assert_eq!(LogRedactor::redact_secrets(Some("x Bearer abcdefghijklmnop y")), "x Bearer <redacted> y");
        assert_eq!(
            LogRedactor::redact_secrets(Some("ws?t=eyJhbGciOiJI.eyJzdWIiOiIx.SflKxwRJSM end")),
            "ws?t=<jwt> end"
        );
        // Made up here, so that no file holds anything that looks like a key
        assert_eq!(redact(&format!("key sk-{} and AIza{}", "x".repeat(20), "y".repeat(31))), "key <api-key> and <api-key>");
        assert_eq!(redact(r#"{"api_key": "abc123", "n": 1}"#), r#"{"api_key": "<redacted>", "n": 1}"#);
        assert_eq!(redact("password=hunter2; token:xyz"), "password=<redacted>; token:<redacted>");
        assert_eq!(LogRedactor::redact_secrets(None), "");
        assert_eq!(LogRedactor::redact_secrets(Some(r"C:\Users\Jo\x")), r"C:\Users\Jo\x");
    }

    #[test]
    fn mail_addresses_and_the_names_of_user_and_pc_go_as_whole_words() {
        assert_eq!(redact("mail a.b+c@example.co.uk now"), "mail <email> now");
        assert_eq!(redact("user Menee on station, not meneer or Station2"), "user <user> on <pc>, not meneer or Station2");
        assert_eq!(LogRedactor::redact(Some("Jo and PC"), Some("Jo"), Some("PC")).unwrap(), "Jo and PC");
        assert_eq!(LogRedactor::redact(None, None, None), None);
        assert_eq!(LogRedactor::redact(Some(""), None, None).unwrap(), "");
    }

    #[test]
    fn a_name_that_overlaps_itself_is_found_where_it_stands_alone() {
        assert_eq!(replace_word("xanan anan ananan", "anan", "<user>"), "xanan <user> ananan");
        assert_eq!(replace_word("a.bc a.bcx A.BC", " a.bc ", "<n>"), "<n> a.bcx <n>");
        assert_eq!(replace_word("a.b a.bx a.b", "a.b ", "<n>"), "a.b a.bx a.b");
    }
}
