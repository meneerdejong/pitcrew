//! Port of `KnowledgeBase.cs`: loads and caches the knowledge JSON files for persona-specific domain knowledge.
//!
//! Knowledge files next to the application win:
//!   `{base}/knowledge_base/analyzed/{persona}_knowledge.json`
//!   `{base}/knowledge_base/analyzed/{persona}_personality.json`
//! Else the copy the app ships. The C# has that copy built in (resources `PitCrew.Knowledge.{persona}_knowledge.json`,
//! the files of `PitCrew.Services/Resources/knowledge`); here it is a folder given with
//! [`KnowledgeBase::set_built_in_dir`].
//!
//! Where the C# throws on a file of another shape (a root or topic that is not an object, a concept that is not a
//! text) this reads it as empty.

use super::dotnet::{self, NEW_LINE};
use super::json::Json;
use super::l::L;
use std::path::{Path, PathBuf};

const PERSONAS: [&str; 4] = ["jack", "carlo", "fred", "ed"];
const META_KEYS: [&str; 6] = ["persona_name", "based_on", "source", "persona_role", "description", "videos_analyzed"];

#[derive(Debug, Default)]
pub struct KnowledgeBase {
    knowledge_cache: Vec<(String, Json)>,
    personality_cache: Vec<(String, Json)>,
    knowledge_dir: PathBuf,
    built_in_dir: Option<PathBuf>,
    include_bundled: bool,
    loaded: bool,
}

impl KnowledgeBase {
    pub fn new() -> Self {
        Self::default()
    }

    /// Knowledge files should be at `{base_dir}/knowledge_base/analyzed/`.
    pub fn initialize(&mut self, base_dir: &Path) {
        self.knowledge_dir = base_dir.join("knowledge_base").join("analyzed");
    }

    /// Where the knowledge the app ships lies (`{persona}_knowledge.json`).
    pub fn set_built_in_dir(&mut self, dir: &Path) {
        self.built_in_dir = Some(dir.to_path_buf());
    }

    /// Load all knowledge files into the cache. Call at application startup. Returns the number of loaded knowledge
    /// files.
    pub fn load_with_bundled(&mut self) -> usize {
        self.include_bundled=true;
        self.load_all()
    }

    pub fn load_all(&mut self) -> usize {
        if self.loaded {
            return self.knowledge_cache.len();
        }
        for persona in PERSONAS {
            // A file next to the app (to try an edit) wins; else the copy the app ships
            let own = self.knowledge_dir.join(format!("{persona}_knowledge.json"));
            let text = if own.is_file() {
                std::fs::read_to_string(&own).ok()
            } else {
                self.built_in_dir
                    .as_ref()
                    .map(|dir| dir.join(format!("{persona}_knowledge.json")))
                    .filter(|path| path.is_file())
                    .and_then(|path| std::fs::read_to_string(path).ok())
            };
            let bundled=|| if self.include_bundled {
                match persona {
                    "jack" => Some(include_str!("../../../../../PitCrew.Services/Resources/knowledge/jack_knowledge.json")),
                    "carlo" => Some(include_str!("../../../../../PitCrew.Services/Resources/knowledge/carlo_knowledge.json")),
                    "fred" => Some(include_str!("../../../../../PitCrew.Services/Resources/knowledge/fred_knowledge.json")),
                    "ed" => Some(include_str!("../../../../../PitCrew.Services/Resources/knowledge/ed_knowledge.json")),
                    _=>None,
                }
            } else {None};
            if let Some(doc) = text.as_deref().or_else(bundled).and_then(|t| Json::parse(t).ok()) {
                put(&mut self.knowledge_cache, persona, doc);
            }

            let personality = self.knowledge_dir.join(format!("{persona}_personality.json"));
            if personality.is_file() {
                if let Some(doc) = std::fs::read_to_string(&personality).ok().and_then(|t| Json::parse(&t).ok()) {
                    put(&mut self.personality_cache, persona, doc);
                }
            }
        }
        self.loaded = true;
        self.knowledge_cache.len()
    }

    /// The topics container of a persona (the files differ): Jack `knowledge["topics"]`, Carlo
    /// `knowledge["domain_knowledge"]`, Fred and Ed the top-level keys.
    fn topics_container(&self, persona: &str) -> Option<&Json> {
        let persona = persona.to_lowercase();
        let knowledge = find(&self.knowledge_cache, &persona)?;
        if let Some(topics) = knowledge.get("topics").filter(|t| t.is_object()) {
            return Some(topics);
        }
        if let Some(domain) = knowledge.get("domain_knowledge").filter(|t| t.is_object()) {
            return Some(domain);
        }
        Some(knowledge)
    }

    /// The topic names of a persona.
    pub fn get_topic_names(&self, persona: &str) -> Vec<String> {
        let Some(container) = self.topics_container(persona) else {
            return Vec::new();
        };
        container
            .properties()
            .iter()
            .filter(|(name, value)| !META_KEYS.contains(&name.as_str()) && value.is_object())
            .map(|(name, _)| name.clone())
            .collect()
    }

    /// A topic's data.
    pub fn get_topic(&self, persona: &str, topic: &str) -> Option<&Json> {
        self.topics_container(persona)?.get(&topic.to_lowercase())
    }

    /// A compact context text for a topic, to put into an AI prompt as extra context.
    pub fn get_topic_context(&self, persona: &str, topic: &str) -> Option<String> {
        let data = self.get_topic(persona, topic)?;
        let mut out = String::new();
        let mut line = |text: &str| {
            out.push_str(text);
            out.push_str(NEW_LINE);
        };
        line(&L::get_args("kb.additional_knowledge", &[topic.into()]));

        for (key, title, limit) in
            [("key_concepts", "kb.key_concepts", 10), ("tips", "kb.tips", 8), ("common_mistakes", "kb.common_mistakes", 6)]
        {
            if let Some(Json::Array(items)) = data.get(key) {
                line(&L::get(title));
                for item in items.iter().take(limit) {
                    line(&format!("- {}", item.as_str().unwrap_or("")));
                }
            }
        }

        // Sub-topics
        for key in ["scenarios", "tools", "workflow", "game_specific", "advanced_concepts"] {
            if let Some(Json::Array(items)) = data.get(key) {
                line(&format!("{}:", key.replace('_', " ")));
                for item in items.iter().take(5) {
                    match item {
                        Json::String(text) => line(&format!("- {text}")),
                        Json::Object(_) => {
                            let name = item.get("name").or_else(|| item.get("title")).and_then(Json::as_str).unwrap_or("");
                            let desc =
                                item.get("description").or_else(|| item.get("fix")).and_then(Json::as_str).unwrap_or("");
                            if !name.is_empty() {
                                line(&if desc.is_empty() { format!("- {name}") } else { format!("- {name}: {desc}") });
                            }
                        }
                        _ => {}
                    }
                }
            }
        }

        let result = out.trim_matches(dotnet::is_white_space);
        // Only when there is meaningful content
        (dotnet::utf16_len(result) > 50).then(|| result.to_owned())
    }

    /// The personality profile of a persona.
    pub fn get_personality(&self, persona: &str) -> Option<&Json> {
        find(&self.personality_cache, &persona.to_lowercase())
    }

    pub fn has_topic(&self, persona: &str, topic: &str) -> bool {
        self.get_topic(persona, topic).is_some()
    }

    /// The context of several topics, one after the other.
    pub fn get_multi_topic_context<'a>(&self, persona: &str, topics: impl IntoIterator<Item = &'a str>) -> String {
        let mut out = String::new();
        for topic in topics {
            if let Some(context) = self.get_topic_context(persona, topic).filter(|c| !c.is_empty()) {
                out.push_str(&context);
                out.push_str(NEW_LINE);
                out.push_str(NEW_LINE);
            }
        }
        out
    }

    pub fn is_loaded(&self) -> bool {
        self.loaded
    }

    /// The number of loaded knowledge files.
    pub fn loaded_count(&self) -> usize {
        self.knowledge_cache.len()
    }
}

fn put(cache: &mut Vec<(String, Json)>, persona: &str, doc: Json) {
    match cache.iter_mut().find(|(name, _)| name == persona) {
        Some(entry) => entry.1 = doc,
        None => cache.push((persona.to_owned(), doc)),
    }
}

fn find<'a>(cache: &'a [(String, Json)], persona: &str) -> Option<&'a Json> {
    cache.iter().find(|(name, _)| name == persona).map(|(_, doc)| doc)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::test_guard;
    use crate::phrases::tests::knowledge_dir;

    #[test]
    fn the_shipped_knowledge_loads_and_gives_context() {
        let _guard = test_guard();
        let mut kb = KnowledgeBase::new();
        kb.initialize(Path::new("no-such-folder"));
        kb.set_built_in_dir(&knowledge_dir());
        assert_eq!(kb.load_all(), 4);
        assert!(kb.is_loaded() && kb.loaded_count() == 4);
        for persona in PERSONAS {
            let names = kb.get_topic_names(persona);
            assert!(!names.is_empty(), "{persona}");
            assert!(kb.has_topic(&persona.to_uppercase(), &names[0].to_uppercase()));
        }
        let topic = kb.get_topic_names("jack").into_iter().find(|t| kb.get_topic_context("jack", t).is_some()).unwrap();
        let context = kb.get_topic_context("Jack", &topic).unwrap();
        assert!(context.starts_with(&L::get_args("kb.additional_knowledge", &[topic.as_str().into()])));
        assert_eq!(kb.get_multi_topic_context("jack", [topic.as_str(), "no-such-topic"]), format!("{context}{NEW_LINE}{NEW_LINE}"));
        assert!(kb.get_personality("jack").is_none() && kb.get_topic("nobody", "x").is_none());
    }
}
