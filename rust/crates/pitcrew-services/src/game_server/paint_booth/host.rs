use super::util::combine;
use std::sync::Arc;

#[derive(Clone)]
pub struct PaintBoothHost {
    pub root: String,
    env: Arc<dyn Fn(&str) -> Option<String> + Send + Sync>,
    pub steam_libraries: Arc<dyn Fn() -> Vec<String> + Send + Sync>,
}

impl PaintBoothHost {
    /// Select the application's own cache and preferences directory.
    pub fn new(root: String) -> Self {
        Self {
            root,
            env: Arc::new(|name| std::env::var(name).ok()),
            steam_libraries: Arc::new(super::ams2_library::steam_libraries),
        }
    }

    pub fn isolated(root: &str) -> Self {
        Self {
            root: root.to_owned(),
            env: Arc::new(|_| None),
            steam_libraries: Arc::new(Vec::new),
        }
    }

    pub(crate) fn env_var(&self, name: &str) -> Option<String> {
        (self.env)(name).filter(|v| !v.is_empty())
    }

    pub(crate) fn dir_file(&self) -> String {
        combine(&self.root, "ams2.dir.txt")
    }
}
