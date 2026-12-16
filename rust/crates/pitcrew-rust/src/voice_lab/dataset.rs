use flate2::read::GzDecoder;
use indexmap::IndexMap;
use std::{
    collections::{BTreeMap, HashMap, HashSet, VecDeque},
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::LazyLock,
};

pub const LANGS: [(&str, &str, &str); 10] = [
    ("nl", "nl", "nl_NL"),
    ("en", "en-us", "en_US"),
    ("de", "de", "de_DE"),
    ("fr", "fr-fr", "fr_FR"),
    ("es", "es", "es_ES"),
    ("it", "it", "it_IT"),
    ("pl", "pl", "pl_PL"),
    ("ko", "ko", "ko_KR"),
    ("ru", "ru", "ru_RU"),
    ("pt", "pt-br", "pt_BR"),
];
pub fn language(code: &str) -> (&'static str, &'static str, &'static str) {
    LANGS
        .iter()
        .find(|l| l.0 == code)
        .copied()
        .unwrap_or(LANGS[1])
}

#[derive(Clone, Debug)]
pub struct Line {
    pub id: String,
    pub coach: String,
    pub part: char,
    pub text: String,
}
type Corpus = HashMap<String, HashMap<String, IndexMap<String, Vec<String>>>>;
static RESPONSES: LazyLock<Corpus> = LazyLock::new(|| {
    #[derive(serde::Deserialize)]
    #[serde(untagged)]
    enum Section {
        Coaches(HashMap<String, IndexMap<String, Vec<String>>>),
        Metadata(serde::de::IgnoredAny),
    }
    let sections: HashMap<String, Section> = serde_json::from_reader(GzDecoder::new(
        &include_bytes!(concat!(env!("OUT_DIR"), "/responses.gz"))[..],
    ))
    .expect("embedded coach corpus");
    sections
        .into_iter()
        .filter_map(|(lang, section)| match section {
            Section::Coaches(c) if LANGS.iter().any(|entry| entry.0 == lang) => Some((lang, c)),
            _ => None,
        })
        .collect()
});
static NUMBERS: LazyLock<HashMap<String, Vec<String>>> = LazyLock::new(|| {
    serde_json::from_str(include_str!("numbers.json")).expect("embedded numerical lines")
});

pub fn atomic(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let parent = path.parent().ok_or_else(|| io::Error::other("path"))?;
    fs::create_dir_all(parent)?;
    let mut file = tempfile::NamedTempFile::new_in(parent)?;
    file.write_all(bytes)?;
    file.as_file().sync_all()?;
    file.persist(path).map_err(|e| e.error)?;
    Ok(())
}
fn build(lang: &str) -> Vec<Line> {
    let mut parts = [Vec::new(), Vec::new()];
    let mut seen = HashSet::new();
    if let Some(coaches) = RESPONSES.get(lang) {
        for who in ["Fred", "Jack", "Carlo"] {
            let Some(triggers) = coaches.get(who) else {
                continue;
            };
            for (trigger, variants) in triggers {
                for s in variants {
                    let text = s.split_whitespace().collect::<Vec<_>>().join(" ");
                    if text.is_empty() || text.contains(['{', '|']) || !seen.insert(text.clone()) {
                        continue;
                    }
                    let short = trigger.starts_with("spot_")
                        || trigger.starts_with("cc_cue_")
                        || text.split(' ').count() <= 6;
                    let group = &mut parts[usize::from(!short)];
                    let part = if short { 'A' } else { 'B' };
                    group.push(Line {
                        id: format!(
                            "{lang}_{part}_{}_{:04}",
                            who.to_lowercase(),
                            group.len() + 1
                        ),
                        coach: who.into(),
                        part,
                        text,
                    });
                }
            }
        }
    }
    let mut lines: Vec<Line> = parts.into_iter().flatten().collect();
    lines.extend(
        NUMBERS
            .get(lang)
            .into_iter()
            .flatten()
            .enumerate()
            .map(|(i, s)| Line {
                id: format!("{lang}_C_getal_{:04}", i + 1),
                coach: "Carlo".into(),
                part: 'C',
                text: s.clone(),
            }),
    );
    lines
}

fn valid_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 96
        && id
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-'))
}
fn number(id: &str) -> usize {
    id.rsplit('_')
        .next()
        .and_then(|n| n.parse().ok())
        .unwrap_or(0)
}
fn read_list(p: &Path) -> io::Result<Vec<Line>> {
    let mut out = Vec::new();
    let mut ids = HashSet::new();
    for row in fs::read_to_string(p)?
        .trim_start_matches('\u{feff}')
        .lines()
        .filter(|s| !s.trim().is_empty())
    {
        let mut f = row.splitn(4, '|');
        let (Some(id), Some(who), Some(part), Some(text)) =
            (f.next(), f.next(), f.next(), f.next())
        else {
            return Err(io::Error::other("recording_list.csv"));
        };
        if !valid_id(id)
            || !["A", "B", "C"].contains(&part)
            || !ids.insert(id.to_owned())
            || text.is_empty()
        {
            return Err(io::Error::other("recording_list.csv"));
        }
        out.push(Line {
            id: id.into(),
            coach: who.into(),
            part: part.chars().next().unwrap(),
            text: text.into(),
        });
    }
    if out.is_empty() {
        Err(io::Error::other("recording_list.csv"))
    } else {
        Ok(out)
    }
}

fn recording_order(lines: &[Line]) -> Vec<usize> {
    let mut queues: IndexMap<(&str, char), VecDeque<usize>> = IndexMap::new();
    let mut numbers = VecDeque::new();
    for (i, l) in lines.iter().enumerate() {
        if l.part == 'C' {
            numbers.push_back(i)
        } else {
            queues.entry((&l.coach, l.part)).or_default().push_back(i)
        }
    }
    let mut result: Vec<_> = numbers.drain(..numbers.len().min(4)).collect();
    let total = queues.values().map(VecDeque::len).sum::<usize>().max(1);
    let mut weights: Vec<_> = queues
        .into_values()
        .map(|q| (q.len() as f64 / total as f64, 0., q))
        .collect();
    while weights.iter().any(|(_, _, q)| !q.is_empty()) {
        for (weight, credit, queue) in &mut weights {
            *credit += *weight * 6.;
            while *credit >= 1. && !queue.is_empty() {
                result.push(queue.pop_front().unwrap());
                *credit -= 1.;
            }
        }
        if result.len() % 40 < 6 {
            if let Some(i) = numbers.pop_front() {
                result.push(i);
            }
        }
    }
    result.extend(numbers);
    result
}

pub struct Project {
    pub dir: PathBuf,
    pub lang: String,
    pub lines: Vec<Line>,
    pub order: Vec<usize>,
    pub cursor: usize,
    pub finished: bool,
    pub recorded: HashSet<String>,
    pub name: String,
    pub voice_id: Option<String>,
}
impl Project {
    pub fn open(dir: PathBuf, lang: &str, default_name: String) -> io::Result<Self> {
        let now = build(lang);
        let list = dir.join("recording_list.csv");
        let taken = dir.join("takes");
        let mut recorded: HashSet<String> = fs::read_dir(&taken)
            .into_iter()
            .flatten()
            .filter_map(Result::ok)
            .map(|p| p.path())
            .filter(|p| p.extension().is_some_and(|s| s == "wav"))
            .filter_map(|p| p.file_stem()?.to_str().map(str::to_string))
            .collect();
        let mut lines = if !list.exists() && recorded.is_empty() {
            now
        } else {
            let mut kept = read_list(&list)?;
            let texts: HashSet<_> = kept.iter().map(|l| l.text.clone()).collect();
            let mut last: BTreeMap<char, usize> = BTreeMap::new();
            for l in &kept {
                let n = last.entry(l.part).or_default();
                *n = (*n).max(number(&l.id));
            }
            for mut line in now.into_iter().filter(|l| !texts.contains(&l.text)) {
                let n = last.entry(line.part).or_default();
                *n += 1;
                let who = if line.part == 'C' {
                    "getal".into()
                } else {
                    line.coach.to_lowercase()
                };
                line.id = format!("{lang}_{}_{who}_{n:04}", line.part);
                kept.push(line);
            }
            kept
        };
        lines.sort_by_key(|l| (l.part, number(&l.id)));
        let content = lines
            .iter()
            .map(|l| format!("{}|{}|{}|{}\n", l.id, l.coach, l.part, l.text))
            .collect::<String>();
        if fs::read(&list).ok().as_deref() != Some(content.as_bytes()) {
            atomic(&list, content.as_bytes())?;
        }
        let order = recording_order(&lines);
        // Unrelated WAV files in the folder must not count towards training.
        let ids: HashSet<_> = lines.iter().map(|line| &line.id).collect();
        recorded.retain(|id| ids.contains(id));
        let next = order.iter().position(|i| !recorded.contains(&lines[*i].id));
        let meta: serde_json::Value = fs::read(dir.join("project.json"))
            .ok()
            .and_then(|v| serde_json::from_slice(&v).ok())
            .unwrap_or_default();
        let name = meta["name"]
            .as_str()
            .filter(|s| !s.trim().is_empty())
            .map(str::to_owned)
            .unwrap_or(default_name);
        let voice_id = meta["voice_id"]
            .as_str()
            .filter(|id| valid_id(id))
            .map(str::to_owned);
        Ok(Self {
            dir,
            lang: lang.into(),
            lines,
            order,
            cursor: next.unwrap_or(0),
            finished: next.is_none(),
            recorded,
            name,
            voice_id,
        })
    }
    pub fn line(&self) -> &Line {
        &self.lines[self.order[self.cursor]]
    }
    pub fn take(&self) -> PathBuf {
        self.dir
            .join("takes")
            .join(format!("{}.wav", self.line().id))
    }

    /// Skipping stops at the last available line. Keeping a take also revisits
    /// any missed lines before the cursor, without overwriting existing takes.
    fn next_missing(&self, wrap: bool) -> Option<usize> {
        let start = self.cursor + 1;
        (start..self.order.len())
            .chain(0..if wrap { start } else { 0 })
            .find(|&idx| !self.recorded.contains(&self.lines[self.order[idx]].id))
    }
    pub fn kept(&mut self) -> bool {
        let added = self.recorded.insert(self.line().id.clone());
        if let Some(next) = self.next_missing(true) {
            self.review(next);
        } else {
            // Keep a valid line for training and previews even after completion.
            self.finished = true;
        }
        added
    }
    pub fn skip(&mut self) {
        if let Some(next) = self.next_missing(false) {
            self.review(next);
        }
    }
    pub fn review(&mut self, cursor: usize) {
        self.cursor = cursor;
        self.finished = false;
    }
    pub fn edit(&mut self, text: &str) -> io::Result<()> {
        let text = text.split_whitespace().collect::<Vec<_>>().join(" ");
        if text.is_empty() || text.contains('|') {
            return Err(io::Error::other("recording_list.csv"));
        }
        let mut rows = self.lines.clone();
        rows[self.order[self.cursor]].text = text;
        let content = rows
            .iter()
            .map(|l| format!("{}|{}|{}|{}\n", l.id, l.coach, l.part, l.text))
            .collect::<String>();
        atomic(&self.dir.join("recording_list.csv"), content.as_bytes())?;
        self.lines = rows;
        Ok(())
    }
    pub fn minutes(&self) -> f64 {
        self.recorded
            .iter()
            .filter_map(|id| {
                hound::WavReader::open(self.dir.join("takes").join(format!("{id}.wav"))).ok()
            })
            .map(|w| f64::from(w.duration()) / f64::from(w.spec().sample_rate.max(1)) / 60.)
            .sum()
    }
    pub fn save_meta(&self) -> io::Result<()> {
        atomic(
            &self.dir.join("project.json"),
            &serde_json::to_vec(&serde_json::json!({"name":self.name,"voice_id":self.voice_id}))?,
        )
    }
    pub fn training_list(&self) -> io::Result<()> {
        let s = self
            .lines
            .iter()
            .map(|l| format!("{}|{}\n", l.id, l.text))
            .collect::<String>();
        atomic(&self.dir.join("lines.csv"), s.as_bytes())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pinned_take_and_edited_transcript_survive_new_corpus_and_reopen() {
        let d = tempfile::tempdir().unwrap();
        let id = "en_A_jack_6030";
        atomic(
            &d.path().join("recording_list.csv"),
            format!("{id}|Jack|A|Old corner\n").as_bytes(),
        )
        .unwrap();
        let clip = super::super::sound::Take {
            samples: vec![0; 22050],
            issue: None,
        };
        let wav = d.path().join("takes").join(format!("{id}.wav"));
        clip.save(&wav).unwrap();
        let mut p = Project::open(d.path().into(), "en", "Demo".into()).unwrap();
        assert!(p.lines.len() > 300);
        let all: HashSet<_> = p.order.iter().copied().collect();
        assert_eq!(all.len(), p.lines.len());
        assert_eq!(p.lines[p.order[0]].part, 'C');
        p.cursor = p.order.iter().position(|&i| p.lines[i].id == id).unwrap();
        assert!(p.take().is_file());
        p.edit("Same  pinned   ID").unwrap();
        assert!(p.edit("bad|caption").is_err());
        let again = Project::open(d.path().into(), "en", "Demo".into()).unwrap();
        assert!(again
            .lines
            .iter()
            .any(|l| l.id == id && l.text == "Same pinned ID"));
        assert!((again.minutes() - 1. / 60.).abs() < 1e-8);
        again.training_list().unwrap();
        assert!(fs::read_to_string(d.path().join("lines.csv"))
            .unwrap()
            .contains(&format!("{id}|Same pinned ID\n")));
    }
    #[test]
    fn corpus_has_ten_training_languages_and_no_escaping_ids() {
        for (code, _, _) in LANGS {
            let lines = build(code);
            assert!(lines.len() > 300, "{code}");
            assert!(lines
                .iter()
                .all(|l| valid_id(&l.id) && !l.text.contains(['{', '|'])));
            assert_eq!(lines.iter().filter(|l| l.part == 'C').count(), 24);
        }
        let d = tempfile::tempdir().unwrap();
        let bad = d.path().join("recording_list.csv");
        atomic(&bad, b"../outside|Jack|A|Text\n").unwrap();
        assert!(Project::open(d.path().into(), "en", "x".into()).is_err());
        assert_eq!(fs::read(bad).unwrap(), b"../outside|Jack|A|Text\n");
    }

    #[test]
    fn keep_skips_recorded_lines_and_returns_to_holes_before_finishing() {
        let dir = tempfile::tempdir().unwrap();
        let first = Project::open(dir.path().into(), "nl", "Demo".into()).unwrap();
        assert_eq!(first.cursor, 0);
        atomic(&dir.path().join("takes/unrelated.wav"), b"extra").unwrap();
        let mut p = Project::open(dir.path().into(), "nl", "Demo".into()).unwrap();
        assert!(p.recorded.is_empty());
        p.order.truncate(4);
        p.skip();
        assert_eq!(p.cursor, 1);
        assert!(p.kept());
        assert_eq!(p.cursor, 2);
        p.review(0);
        p.skip();
        assert_eq!(p.cursor, 2);
        assert!(p.kept());
        assert!(p.kept());
        assert_eq!(p.cursor, 0);
        assert!(!p.finished);
        assert!(p.kept());
        assert!(p.finished);
        p.review(3);
        assert!(!p.finished);
        assert!(!p.kept());
        assert!(p.finished);
        assert_eq!(p.recorded.len(), 4);
    }
}
