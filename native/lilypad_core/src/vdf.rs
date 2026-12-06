//! Valve's text KeyValues format, used by Steam's `.acf` and `.vdf` files (`appmanifest_*.acf`,
//! `libraryfolders.vdf`, `localconfig.vdf`).
//!
//! A file is a list of `"key" "value"` and `"key" { ... }` pairs. Keys are looked up without regard to case, as
//! Steam does. Only the text form is read; binary `.vdf` files (`appinfo.vdf`, `shortcuts.vdf`) are a different
//! format.

/// A value: text, or a section holding more pairs.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Vdf {
    Text(String),
    /// Pairs in file order. A key can occur more than once.
    Section(Vec<(String, Vdf)>),
}

impl Vdf {
    /// The first value stored under `key` (any case) in this section.
    pub fn get(&self, key: &str) -> Option<&Vdf> {
        match self {
            Vdf::Section(pairs) => pairs
                .iter()
                .find(|(name, _)| name.eq_ignore_ascii_case(key))
                .map(|(_, value)| value),
            Vdf::Text(_) => None,
        }
    }

    /// The text stored under `key`, if there is one and it is text.
    pub fn text(&self, key: &str) -> Option<&str> {
        match self.get(key) {
            Some(Vdf::Text(value)) => Some(value),
            _ => None,
        }
    }

    /// The section stored under `key`, if there is one and it is a section.
    pub fn section(&self, key: &str) -> Option<&Vdf> {
        self.get(key)
            .filter(|value| matches!(value, Vdf::Section(_)))
    }

    /// The pairs of this section, in file order. Empty for text.
    pub fn entries(&self) -> impl Iterator<Item = (&str, &Vdf)> {
        let pairs: &[(String, Vdf)] = match self {
            Vdf::Section(pairs) => pairs,
            Vdf::Text(_) => &[],
        };
        pairs.iter().map(|(key, value)| (key.as_str(), value))
    }
}

/// Parses a text KeyValues file into its top-level section. Returns `None` when the text is not well formed.
pub fn parse(text: &str) -> Option<Vdf> {
    let mut tokens = Tokens {
        chars: text.trim_start_matches('\u{feff}').chars().peekable(),
    };
    parse_section(&mut tokens, false, 0).map(Vdf::Section)
}

/// Sections nested deeper than this are refused instead of risking the stack.
const MAX_DEPTH: usize = 64;

#[derive(Debug, PartialEq, Eq)]
enum Token {
    Text(String),
    Open,
    Close,
    End,
}

struct Tokens<'a> {
    chars: std::iter::Peekable<std::str::Chars<'a>>,
}

impl Tokens<'_> {
    /// The next token, or `None` when the text is broken (an unterminated string).
    fn next_token(&mut self) -> Option<Token> {
        loop {
            let Some(&c) = self.chars.peek() else {
                return Some(Token::End);
            };
            if c.is_whitespace() {
                self.chars.next();
            } else if c == '/' {
                self.chars.next();
                if self.chars.peek() == Some(&'/') {
                    // a `//` comment runs to the end of the line
                    for c in self.chars.by_ref() {
                        if c == '\n' {
                            break;
                        }
                    }
                } else {
                    return Some(Token::Text(self.bare('/')));
                }
            } else {
                break;
            }
        }

        match self.chars.next()? {
            '{' => Some(Token::Open),
            '}' => Some(Token::Close),
            '"' => {
                let mut value = String::new();
                loop {
                    match self.chars.next()? {
                        '"' => break,
                        '\\' => match self.chars.next()? {
                            'n' => value.push('\n'),
                            't' => value.push('\t'),
                            other => value.push(other),
                        },
                        other => value.push(other),
                    }
                }
                Some(Token::Text(value))
            }
            first => Some(Token::Text(self.bare(first))),
        }
    }

    /// An unquoted word.
    fn bare(&mut self, first: char) -> String {
        let mut value = String::from(first);
        while let Some(&c) = self.chars.peek() {
            if c.is_whitespace() || c == '{' || c == '}' || c == '"' {
                break;
            }
            value.push(c);
            self.chars.next();
        }
        value
    }
}

fn parse_section(
    tokens: &mut Tokens<'_>,
    nested: bool,
    depth: usize,
) -> Option<Vec<(String, Vdf)>> {
    if depth > MAX_DEPTH {
        return None;
    }

    let mut pairs = Vec::new();
    loop {
        let key = match tokens.next_token()? {
            Token::Text(key) => key,
            Token::Close if nested => return Some(pairs),
            Token::End if !nested => return Some(pairs),
            _ => return None,
        };

        let value = match tokens.next_token()? {
            Token::Text(value) => Vdf::Text(value),
            Token::Open => Vdf::Section(parse_section(tokens, true, depth + 1)?),
            Token::Close | Token::End => return None,
        };
        pairs.push((key, value));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_pairs_sections_escapes_comments_and_bare_words() {
        let top = parse(
            "\u{feff}// header\n\"Root\"\n{\n\tkey value\n\t\"path\" \"C:\\\\Games\\\\Cyber\" // trailing\n\t\"Nested\" { \"a\" \"1\" \"b\" \"2\" }\n\t\"quote\" \"say \\\"hi\\\"\"\n}\n",
        )
        .unwrap();
        let root = top.section("root").expect("root section");
        assert_eq!(root.text("key"), Some("value"));
        assert_eq!(root.text("PATH"), Some("C:\\Games\\Cyber"));
        assert_eq!(root.text("quote"), Some("say \"hi\""));
        assert_eq!(root.text("nested"), None);
        assert_eq!(root.section("key"), None);

        let nested: Vec<(&str, &Vdf)> = root.section("Nested").unwrap().entries().collect();
        assert_eq!(nested.len(), 2);
        assert_eq!(nested[0].0, "a");
        assert_eq!(nested[1].1, &Vdf::Text("2".to_string()));
    }

    #[test]
    fn empty_text_is_an_empty_section() {
        assert_eq!(parse(""), Some(Vdf::Section(Vec::new())));
        assert_eq!(parse("  // only a comment"), Some(Vdf::Section(Vec::new())));
    }

    #[test]
    fn broken_text_is_refused() {
        assert_eq!(parse("\"a\" {"), None);
        assert_eq!(parse("\"a\" }"), None);
        assert_eq!(parse("}"), None);
        assert_eq!(parse("\"a\""), None);
        assert_eq!(parse("\"unterminated"), None);
        assert_eq!(parse("\"a\" \"unterminated"), None);
        assert_eq!(parse(&"\"a\" {".repeat(200)), None);
    }
}
