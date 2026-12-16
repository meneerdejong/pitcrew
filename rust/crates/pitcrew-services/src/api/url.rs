//! The little of `System.Uri` the server connection uses: is this an absolute address, what are its scheme, host and
//! port, and what does a redirect's `Location` point at.

/// An absolute http(s)-style address taken apart.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Address {
    /// Lower case.
    pub scheme: String,
    pub user_info: String,
    /// Lower case, without the brackets of an IPv6 address.
    pub host: String,
    /// `None`: the scheme's own port.
    pub port: Option<u16>,
    /// The path with query and fragment, starting with `/` (or empty).
    pub rest: String,
}

impl Address {
    /// `Uri.TryCreate(text, UriKind.Absolute, ..)` for addresses of the form scheme://host...; anything else is
    /// `None` (the C# also takes file: and other schemes, which no saved server address or download is).
    pub fn parse(text: &str) -> Option<Address> {
        let text = text.trim();
        let (scheme, after) = text.split_once("://")?;
        let mut letters = scheme.chars();
        if !letters.next()?.is_ascii_alphabetic() || !letters.all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.')) {
            return None;
        }
        let end = after.find(['/', '?', '#']).unwrap_or(after.len());
        let (authority, rest) = after.split_at(end);
        let (user_info, host_port) = match authority.rsplit_once('@') {
            Some((user, host)) => (user, host),
            None => ("", authority),
        };
        let (host, port) = if let Some(inner) = host_port.strip_prefix('[') {
            let (host, after_host) = inner.split_once(']')?;
            (host, after_host.strip_prefix(':'))
        } else {
            match host_port.rsplit_once(':') {
                Some((host, port)) => (host, Some(port)),
                None => (host_port, None),
            }
        };
        if host.is_empty() || host.chars().any(|c| c.is_whitespace() || matches!(c, '\\' | '<' | '>' | '"')) {
            return None;
        }
        let port = match port {
            None | Some("") => None,
            Some(port) => Some(port.parse::<u16>().ok()?),
        };
        Some(Address {
            scheme: scheme.to_ascii_lowercase(),
            user_info: user_info.to_string(),
            host: host.to_ascii_lowercase(),
            port,
            rest: rest.to_string(),
        })
    }

    /// `Uri.IsDefaultPort`.
    pub fn is_default_port(&self) -> bool {
        match (self.port, self.scheme.as_str()) {
            (None, _) => true,
            (Some(443), "https") | (Some(80), "http") => true,
            _ => false,
        }
    }

    /// `Uri.IsLoopback`: localhost, 127.x.x.x or ::1.
    pub fn is_loopback(&self) -> bool {
        self.host == "localhost"
            || self.host == "::1"
            || self.host == "0:0:0:0:0:0:0:1"
            || self.host.parse::<std::net::Ipv4Addr>().is_ok_and(|ip| ip.is_loopback())
    }

    /// Scheme, host and port as text ("https://pitcrewdrive.nl").
    pub fn origin(&self) -> String {
        let host = if self.host.contains(':') { format!("[{}]", self.host) } else { self.host.clone() };
        match self.port {
            Some(port) => format!("{}://{}:{}", self.scheme, host, port),
            None => format!("{}://{}", self.scheme, host),
        }
    }
}

/// `new Uri(new Uri(base), location).AbsoluteUri`: where a redirect points. `None` when the base is no address.
pub fn resolve(base: &str, location: &str) -> Option<String> {
    let location = location.trim();
    if Address::parse(location).is_some() {
        return Some(location.to_string());
    }
    let base = Address::parse(base)?;
    if let Some(rest) = location.strip_prefix("//") {
        return Some(format!("{}://{}", base.scheme, rest));
    }
    if location.starts_with('/') {
        return Some(format!("{}{}", base.origin(), location));
    }
    let path = base.rest.split(['?', '#']).next().unwrap_or("");
    let folder = match path.rfind('/') {
        Some(at) => &path[..=at],
        None => "/",
    };
    Some(format!("{}{}{}", base.origin(), folder, location))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn addresses() {
        let a = Address::parse("https://API.pitcrewdrive.nl/x?y=1").unwrap();
        assert_eq!((a.scheme.as_str(), a.host.as_str(), a.port, a.rest.as_str()), ("https", "api.pitcrewdrive.nl", None, "/x?y=1"));
        assert!(a.is_default_port() && !a.is_loopback());
        let local = Address::parse("http://127.0.0.1:5001").unwrap();
        assert!(local.is_loopback() && !local.is_default_port());
        assert!(Address::parse("http://[::1]:80/").unwrap().is_loopback());
        assert_eq!(Address::parse("https://user:pw@pitcrewdrive.nl/").unwrap().user_info, "user:pw");
        assert!(Address::parse("pitcrewdrive.nl").is_none());
        assert!(Address::parse("https:///x").is_none());
    }

    #[test]
    fn redirects() {
        assert_eq!(resolve("https://a.nl/d/f.msi?x=1", "/g.msi").as_deref(), Some("https://a.nl/g.msi"));
        assert_eq!(resolve("https://a.nl/d/f.msi", "g.msi").as_deref(), Some("https://a.nl/d/g.msi"));
        assert_eq!(resolve("https://a.nl/d/f.msi", "http://b.nl/g").as_deref(), Some("http://b.nl/g"));
        assert_eq!(resolve("https://a.nl/d/f.msi", "//b.nl/g").as_deref(), Some("https://b.nl/g"));
    }
}
