//! A `Dictionary<string, T>` as .NET keeps one, for the order it is walked in.
//!
//! The tracker walks its drivers in the dictionary's order, and that order decides which event comes first. .NET
//! gives the entries in the order they were added, and a new entry takes the place of the one removed last (its free
//! list): after a driver change on a car, the renamed driver is back where he was.

use std::collections::HashMap;

#[derive(Debug, Clone)]
pub(super) struct NameMap<T> {
    slots: Vec<Option<(String, T)>>,
    /// The free places, the one freed last on top.
    free: Vec<usize>,
    index: HashMap<String, usize>,
}

impl<T> Default for NameMap<T> {
    fn default() -> Self {
        NameMap {
            slots: Vec::new(),
            free: Vec::new(),
            index: HashMap::new(),
        }
    }
}

impl<T: Copy> NameMap<T> {
    pub fn clear(&mut self) {
        self.slots.clear();
        self.free.clear();
        self.index.clear();
    }

    pub fn get(&self, name: &str) -> Option<T> {
        self.index
            .get(name)
            .and_then(|&slot| self.slots[slot].as_ref().map(|(_, value)| *value))
    }

    pub fn contains(&self, name: &str) -> bool {
        self.index.contains_key(name)
    }

    /// `dictionary[name] = value`.
    pub fn set(&mut self, name: &str, value: T) {
        if let Some(&slot) = self.index.get(name) {
            self.slots[slot] = Some((name.to_string(), value));
            return;
        }
        let slot = match self.free.pop() {
            Some(slot) => {
                self.slots[slot] = Some((name.to_string(), value));
                slot
            }
            None => {
                self.slots.push(Some((name.to_string(), value)));
                self.slots.len() - 1
            }
        };
        self.index.insert(name.to_string(), slot);
    }

    pub fn remove(&mut self, name: &str) -> bool {
        match self.index.remove(name) {
            Some(slot) => {
                self.slots[slot] = None;
                self.free.push(slot);
                true
            }
            None => false,
        }
    }

    /// `dictionary.Values`, in .NET's order.
    pub fn values(&self) -> Vec<T> {
        self.slots
            .iter()
            .filter_map(|slot| slot.as_ref().map(|(_, value)| *value))
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_new_entry_takes_the_place_freed_last() {
        let mut map = NameMap::default();
        for (i, name) in ["a", "b", "c", "d"].iter().enumerate() {
            map.set(name, i);
        }
        assert!(map.remove("b"));
        assert!(map.remove("c"));
        map.set("e", 4);
        map.set("f", 5);
        map.set("g", 6);
        // .NET: e in c's place, f in b's, g at the end
        assert_eq!(map.values(), [0, 5, 4, 3, 6]);
        assert_eq!(map.get("f"), Some(5));
        assert!(!map.remove("zz") && map.contains("g"));
    }
}
