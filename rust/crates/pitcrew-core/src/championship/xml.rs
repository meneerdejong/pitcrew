//! Just enough XML for AMS2's custom AI files (the C# uses System.Xml.Linq): a document of elements with attributes,
//! text and comments. Written as `XDocument.Save` writes it (declaration, two spaces of indentation, the platform's
//! line ending, no byte order mark), read as `XDocument.Load` reads it (entities, CDATA, comments and processing
//! instructions skipped, white space between elements dropped). No DTD, no namespaces beyond a prefix on a name.

use super::json::NEW_LINE;

#[derive(Debug, Clone, PartialEq)]
pub enum XmlNode {
    Element(XmlElement),
    Text(String),
    Comment(String),
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct XmlElement {
    pub name: String,
    pub attributes: Vec<(String, String)>,
    pub children: Vec<XmlNode>,
}

impl XmlElement {
    pub fn new(name: &str) -> Self {
        Self { name: name.to_string(), ..Default::default() }
    }

    pub fn with_attribute(mut self, name: &str, value: &str) -> Self {
        self.attributes.push((name.to_string(), value.to_string()));
        self
    }

    /// A child element holding only text.
    pub fn add_text_element(&mut self, name: &str, text: &str) {
        let mut child = XmlElement::new(name);
        child.children.push(XmlNode::Text(text.to_string()));
        self.children.push(XmlNode::Element(child));
    }

    pub fn add(&mut self, child: XmlElement) {
        self.children.push(XmlNode::Element(child));
    }

    pub fn add_comment(&mut self, text: &str) {
        self.children.push(XmlNode::Comment(text.to_string()));
    }

    /// The name without a namespace prefix.
    pub fn local_name(&self) -> &str {
        self.name.rsplit(':').next().unwrap_or(&self.name)
    }

    pub fn attribute(&self, name: &str) -> Option<&str> {
        self.attributes.iter().find(|(n, _)| n == name).map(|(_, v)| v.as_str())
    }

    /// The first child element of this name.
    pub fn element(&self, name: &str) -> Option<&XmlElement> {
        self.children.iter().find_map(|c| match c {
            XmlNode::Element(e) if e.name == name => Some(e),
            _ => None,
        })
    }

    pub fn elements<'a>(&'a self, name: &'a str) -> impl Iterator<Item = &'a XmlElement> + 'a {
        self.children.iter().filter_map(move |c| match c {
            XmlNode::Element(e) if e.name == name => Some(e),
            _ => None,
        })
    }

    /// All the text inside, of this element and the ones in it.
    pub fn value(&self) -> String {
        let mut text = String::new();
        self.collect_text(&mut text);
        text
    }

    fn collect_text(&self, into: &mut String) {
        for child in &self.children {
            match child {
                XmlNode::Text(t) => into.push_str(t),
                XmlNode::Element(e) => e.collect_text(into),
                XmlNode::Comment(_) => {}
            }
        }
    }
}

/// The document as text: `<?xml version="1.0" encoding="utf-8"?>`, then the root, indented. An error for a character
/// XML cannot hold.
pub fn write_document(root: &XmlElement) -> Result<String, String> {
    let mut out = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
    write_element(root, 0, &mut out)?;
    Ok(out)
}

fn write_element(element: &XmlElement, depth: usize, out: &mut String) -> Result<(), String> {
    out.push_str(NEW_LINE);
    out.push_str(&"  ".repeat(depth));
    out.push('<');
    out.push_str(&element.name);
    for (name, value) in &element.attributes {
        out.push(' ');
        out.push_str(name);
        out.push_str("=\"");
        escape(value, true, out)?;
        out.push('"');
    }
    if element.children.is_empty() {
        out.push_str(" />");
        return Ok(());
    }
    out.push('>');
    // Text inside: everything on one line, as the writer does for mixed content
    let mixed = element.children.iter().any(|c| matches!(c, XmlNode::Text(_)));
    for child in &element.children {
        match child {
            XmlNode::Text(text) => escape(text, false, out)?,
            XmlNode::Element(e) if mixed => {
                let mut inner = String::new();
                write_element(e, 0, &mut inner)?;
                out.push_str(inner.trim_start_matches(['\r', '\n']));
            }
            XmlNode::Element(e) => write_element(e, depth + 1, out)?,
            XmlNode::Comment(text) => {
                if text.contains("--") || text.ends_with('-') {
                    return Err("An XML comment cannot contain '--', and '-' cannot be the last character.".into());
                }
                if !mixed {
                    out.push_str(NEW_LINE);
                    out.push_str(&"  ".repeat(depth + 1));
                }
                out.push_str("<!--");
                out.push_str(text);
                out.push_str("-->");
            }
        }
    }
    if !mixed {
        out.push_str(NEW_LINE);
        out.push_str(&"  ".repeat(depth));
    }
    out.push_str("</");
    out.push_str(&element.name);
    out.push('>');
    Ok(())
}

fn escape(text: &str, attribute: bool, out: &mut String) -> Result<(), String> {
    let mut chars = text.chars().peekable();
    while let Some(c) = chars.next() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' if attribute => out.push_str("&quot;"),
            '\t' if attribute => out.push_str("&#x9;"),
            '\n' if attribute => out.push_str("&#xA;"),
            '\r' if attribute => out.push_str("&#xD;"),
            // In text every line break becomes the writer's own
            '\r' => {
                if chars.peek() == Some(&'\n') {
                    chars.next();
                }
                out.push_str(NEW_LINE);
            }
            '\n' => out.push_str(NEW_LINE),
            '\t' => out.push(c),
            c if (c as u32) < 0x20 || c == '\u{fffe}' || c == '\u{ffff}' => {
                return Err(format!("'{}', hexadecimal value 0x{:02X}, is an invalid character.", c.escape_default(), c as u32));
            }
            c => out.push(c),
        }
    }
    Ok(())
}

/// The root element of a document. The error says what is wrong and at which character.
pub fn parse_document(text: &str) -> Result<XmlElement, String> {
    let mut parser = Parser { text: text.strip_prefix('\u{feff}').unwrap_or(text), at: 0 };
    parser.skip_misc(true)?;
    if parser.rest().is_empty() {
        return Err("Root element is missing.".into());
    }
    let root = parser.element()?;
    parser.skip_misc(false)?;
    if !parser.rest().is_empty() {
        return Err(parser.error("There are multiple root elements or text after the root element"));
    }
    Ok(root)
}

struct Parser<'a> {
    text: &'a str,
    at: usize,
}

impl<'a> Parser<'a> {
    fn rest(&self) -> &'a str {
        &self.text[self.at..]
    }

    fn error(&self, what: &str) -> String {
        let before = &self.text[..self.at];
        let line = before.matches('\n').count() + 1;
        let position = before.rsplit('\n').next().map_or(0, |l| l.chars().count()) + 1;
        format!("{what}. Line {line}, position {position}.")
    }

    fn skip_white(&mut self) {
        let rest = self.rest();
        self.at += rest.len() - rest.trim_start_matches([' ', '\t', '\r', '\n']).len();
    }

    /// Skips to just after `end`; an error when it never comes.
    fn skip_past(&mut self, end: &str, what: &str) -> Result<&'a str, String> {
        match self.rest().find(end) {
            Some(i) => {
                let inside = &self.rest()[..i];
                self.at += i + end.len();
                Ok(inside)
            }
            None => {
                self.at = self.text.len();
                Err(self.error(&format!("Unexpected end of file while parsing {what} has occurred")))
            }
        }
    }

    /// White space, comments and processing instructions around the root; the declaration only in front.
    fn skip_misc(&mut self, prolog: bool) -> Result<(), String> {
        loop {
            self.skip_white();
            let rest = self.rest();
            if rest.starts_with("<!--") {
                self.at += 4;
                self.skip_past("-->", "a comment")?;
            } else if rest.starts_with("<?") {
                self.at += 2;
                self.skip_past("?>", "a processing instruction")?;
            } else if prolog && rest.starts_with("<!DOCTYPE") {
                return Err(self.error("For security reasons DTD is prohibited in this XML document"));
            } else if rest.is_empty() || rest.starts_with('<') {
                return Ok(());
            } else {
                return Err(self.error("Data at the root level is invalid"));
            }
        }
    }

    fn name(&mut self) -> Result<String, String> {
        let rest = self.rest();
        let end = rest.find(|c: char| c.is_whitespace() || matches!(c, '/' | '>' | '=' | '<' | '"' | '\'')).unwrap_or(rest.len());
        let name = &rest[..end];
        let valid = name.chars().next().is_some_and(|c| c.is_alphabetic() || c == '_' || c == ':')
            && name.chars().all(|c| c.is_alphanumeric() || matches!(c, '_' | ':' | '-' | '.'));
        if !valid {
            return Err(self.error("A name was expected"));
        }
        self.at += end;
        Ok(name.to_string())
    }

    fn element(&mut self) -> Result<XmlElement, String> {
        if !self.rest().starts_with('<') {
            return Err(self.error("An element was expected"));
        }
        self.at += 1;
        let mut element = XmlElement::new(&self.name()?);
        loop {
            self.skip_white();
            let rest = self.rest();
            if rest.starts_with("/>") {
                self.at += 2;
                return Ok(element);
            }
            if rest.starts_with('>') {
                self.at += 1;
                break;
            }
            if rest.is_empty() {
                return Err(self.error(&format!("Unexpected end of file has occurred. The element '{}' is not closed", element.name)));
            }
            let name = self.name()?;
            self.skip_white();
            if !self.rest().starts_with('=') {
                return Err(self.error(&format!("'=' was expected after the attribute name '{name}'")));
            }
            self.at += 1;
            self.skip_white();
            let quote = match self.rest().chars().next() {
                Some(q @ ('"' | '\'')) => q,
                _ => return Err(self.error("An attribute value must be in quotes")),
            };
            self.at += 1;
            let mut end = [0u8; 4];
            let raw = self.skip_past(quote.encode_utf8(&mut end), "an attribute value")?;
            if raw.contains('<') {
                return Err(self.error("'<' is an invalid attribute character"));
            }
            if element.attributes.iter().any(|(n, _)| *n == name) {
                return Err(self.error(&format!("'{name}' is a duplicate attribute name")));
            }
            // A line break or tab typed in an attribute value reads as a space (one written as &#x9; stays)
            let value = self.unescape(&raw.replace("\r\n", " ").replace(['\t', '\n', '\r'], " "))?.0;
            element.attributes.push((name, value));
        }
        self.content(&mut element)?;
        Ok(element)
    }

    fn content(&mut self, element: &mut XmlElement) -> Result<(), String> {
        loop {
            let rest = self.rest();
            if rest.is_empty() {
                return Err(self.error(&format!(
                    "Unexpected end of file has occurred. The following elements are not closed: {}",
                    element.name
                )));
            }
            if let Some(after) = rest.strip_prefix("</") {
                self.at += 2;
                let end = after.find('>').ok_or_else(|| self.error("Unexpected end of file has occurred"))?;
                let name = after[..end].trim_end();
                if name != element.name {
                    return Err(self.error(&format!(
                        "The '{}' start tag does not match the end tag of '{name}'",
                        element.name
                    )));
                }
                self.at += end + 1;
                return Ok(());
            }
            if rest.starts_with("<!--") {
                self.at += 4;
                let text = self.skip_past("-->", "a comment")?;
                element.children.push(XmlNode::Comment(text.to_string()));
            } else if rest.starts_with("<![CDATA[") {
                self.at += 9;
                let text = self.skip_past("]]>", "CDATA")?;
                element.children.push(XmlNode::Text(text.to_string()));
            } else if rest.starts_with("<?") {
                self.at += 2;
                self.skip_past("?>", "a processing instruction")?;
            } else if rest.starts_with('<') {
                let child = self.element()?;
                element.children.push(XmlNode::Element(child));
            } else {
                let end = rest.find('<').unwrap_or(rest.len());
                let raw = &rest[..end];
                let (text, had_reference) = self.unescape(raw)?;
                self.at += end;
                // White space alone between tags is layout, not content
                if had_reference || !raw.trim_matches([' ', '\t', '\r', '\n']).is_empty() {
                    element.children.push(XmlNode::Text(text.replace("\r\n", "\n").replace('\r', "\n")));
                }
            }
        }
    }

    /// Character and entity references resolved; whether there were any.
    fn unescape(&self, raw: &str) -> Result<(String, bool), String> {
        if !raw.contains('&') {
            return Ok((raw.to_string(), false));
        }
        let mut out = String::with_capacity(raw.len());
        let mut rest = raw;
        while let Some(i) = rest.find('&') {
            out.push_str(&rest[..i]);
            rest = &rest[i + 1..];
            let end = rest.find(';').ok_or_else(|| self.error("An error occurred while parsing EntityName"))?;
            let reference = &rest[..end];
            let resolved = match reference {
                "lt" => '<',
                "gt" => '>',
                "amp" => '&',
                "quot" => '"',
                "apos" => '\'',
                _ => {
                    let code = if let Some(hex) = reference.strip_prefix("#x") {
                        u32::from_str_radix(hex, 16).ok()
                    } else if let Some(decimal) = reference.strip_prefix('#') {
                        decimal.parse::<u32>().ok()
                    } else {
                        return Err(self.error(&format!("Reference to undeclared entity '{reference}'")));
                    };
                    code.and_then(char::from_u32)
                        .ok_or_else(|| self.error(&format!("'{reference}' is an invalid character reference")))?
                }
            };
            out.push(resolved);
            rest = &rest[end + 1..];
        }
        out.push_str(rest);
        Ok((out, true))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn written_as_xdocument_writes_it() {
        let mut root = XmlElement::new("custom_ai_drivers");
        root.add_comment(" note ");
        let mut driver = XmlElement::new("driver").with_attribute("livery_name", "Liv \"1\" & <2>\t'q'");
        driver.add_text_element("name", "A & B <\"x\"> 'y'");
        driver.add_text_element("race_skill", "0.5412");
        root.add(driver);
        root.add(XmlElement::new("driver").with_attribute("livery_name", "L2"));
        let expected = [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<custom_ai_drivers>",
            "  <!-- note -->",
            "  <driver livery_name=\"Liv &quot;1&quot; &amp; &lt;2&gt;&#x9;'q'\">",
            "    <name>A &amp; B &lt;\"x\"&gt; 'y'</name>",
            "    <race_skill>0.5412</race_skill>",
            "  </driver>",
            "  <driver livery_name=\"L2\" />",
            "</custom_ai_drivers>",
        ]
        .join(NEW_LINE);
        let text = write_document(&root).unwrap();
        assert_eq!(text, expected);
        assert_eq!(parse_document(&text).unwrap(), root);
    }

    #[test]
    fn a_character_xml_cannot_hold_is_an_error() {
        let mut root = XmlElement::new("a");
        root.add_text_element("b", "x\u{1}y");
        assert!(write_document(&root).is_err());
    }

    #[test]
    fn reads_what_xdocument_reads() {
        let text = "\u{feff}<?xml version='1.0'?>\n<!-- c -->\n<CUSTOM_AI_DRIVERS>\n <driver livery_name='A&amp;B'><name><![CDATA[C <D>]]> &#65;&#x42;</name>\
                    <race_skill> 1.5 </race_skill><country/></driver>\n <other/><driver livery_name=\"Z\"><name>  </name></driver></CUSTOM_AI_DRIVERS>\n<!-- end -->";
        let root = parse_document(text).unwrap();
        assert_eq!(root.name, "CUSTOM_AI_DRIVERS");
        let drivers: Vec<_> = root.elements("driver").collect();
        assert_eq!(drivers.len(), 2);
        assert_eq!(drivers[0].attribute("livery_name"), Some("A&B"));
        assert_eq!(drivers[0].element("name").unwrap().value(), "C <D> AB");
        assert_eq!(drivers[0].element("race_skill").unwrap().value(), " 1.5 ");
        assert_eq!(drivers[0].element("country").unwrap().value(), "");
        assert_eq!(drivers[1].element("name").unwrap().value(), "");
        assert!(drivers[1].element("missing").is_none() && drivers[1].attribute("x").is_none());
        assert_eq!(parse_document("<p:root xmlns:p='u'/>").unwrap().local_name(), "root");
    }

    #[test]
    fn broken_documents_are_errors() {
        for bad in [
            "<custom_ai_drivers><driver>",
            "",
            "<a></b>",
            "<a><b></a>",
            "<a x=1/>",
            "<a x='1' x='2'/>",
            "<a>&nope;</a>",
            "<a/><b/>",
            "text",
            "<!DOCTYPE a><a/>",
            "<a><!-- never closed </a>",
            "<a",
        ] {
            assert!(parse_document(bad).is_err(), "{bad}");
        }
        assert!(parse_document("<custom_ai_drivers><driver>").unwrap_err().contains("not closed"));
    }
}
