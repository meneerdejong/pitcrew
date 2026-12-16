//! Training reports a stream of events but also writes work/status.json atomically.
//! Retain the last checkpoint information when returning to the Lab after a restart.
use super::*;
use serde_json::Value;
use std::io::Read;

#[derive(Default)]
pub(super) struct Progress {
    saved: Option<Value>,
}

fn read_status(dir: &Path) -> Value {
    std::fs::File::open(dir.join("work/status.json"))
        .ok()
        .and_then(|f| serde_json::from_reader(f.take(16 * 1024)).ok())
        .unwrap_or_default()
}

fn step(status: &Value) -> Option<(u64, u64, u64)> {
    let total = status["total"].as_u64().filter(|n| *n > 0)?;
    let done = status["step"].as_u64()?.min(total);
    Some((done, total, (done as u128 * 100 / total as u128) as u64))
}

fn state(status: &Value, training: bool, paused_for_game: bool, checkpoint: bool) -> &'static str {
    if paused_for_game {
        "train_paused_driving"
    } else if training {
        if matches!(
            status["event"].as_str(),
            None | Some("prepare" | "prepared")
        ) {
            "train_preparing"
        } else {
            "train_running"
        }
    } else if status["state"] == "out_of_memory" {
        "train_oom"
    } else if checkpoint {
        if status["state"] == "finished" {
            "train_finished"
        } else {
            "train_paused"
        }
    } else {
        "train_ready"
    }
}

impl Progress {
    pub(super) fn show(
        &mut self,
        ui: &mut egui::Ui,
        dir: &Path,
        job: Option<&Job>,
        paused_for_game: bool,
        checkpoint: bool,
    ) {
        let training = job.is_some();
        let live;
        let status = if let Some(job) = job {
            self.saved = None;
            live = job.status.lock().unwrap().clone();
            &live
        } else {
            self.saved.get_or_insert_with(|| read_status(dir))
        };
        ui.strong(t(state(status, training, paused_for_game, checkpoint)));
        if let Some(lines) = status["lines"].as_u64() {
            ui.label(fmt(
                "prepared",
                &[lines.to_string(), status["minutes"].to_string()],
            ));
        }
        if let Some((done, total, pct)) = step(status) {
            let mut label = fmt(
                "train_detail",
                &[done.to_string(), total.to_string(), pct.to_string()],
            );
            if let Some(eta) = status["eta_s"].as_u64().filter(|s| training && *s > 0) {
                label.push_str("  ·  ");
                label.push_str(&fmt(
                    "train_eta",
                    &[(eta / 3600).to_string(), (eta / 60 % 60).to_string()],
                ));
            }
            ui.add(egui::ProgressBar::new(done as f32 / total as f32).text(label));
        } else if let Some(done) = status["done"].as_u64() {
            let total = status["total"].as_u64().unwrap_or(1).max(1);
            ui.add(egui::ProgressBar::new(done.min(total) as f32 / total as f32).show_percentage());
        } else if training {
            ui.spinner();
        }
        if let Some(n) = status["milestone"]
            .as_u64()
            .filter(|_| checkpoint && training)
        {
            ui.label(fmt("train_milestone", &[n.to_string()]));
        }
    }
}

/// A preview renders a separate temporary ONNX from the latest checkpoint.
/// Keep its cancellation and completion independent of the training process.
pub(super) struct Preview {
    job: Job,
    result: mpsc::Receiver<io::Result<PathBuf>>,
    text: String,
}

impl Drop for Preview {
    fn drop(&mut self) {
        self.job.stop.store(true, Ordering::Release);
    }
}
impl VoiceLab {
    pub(super) fn preview(&mut self, p: &Project, folder: &Path) {
        let text = board::preview_line(p, false);
        self.message = fmt("listen_making", std::slice::from_ref(&text));
        let input = Inputs::from(p, folder.to_owned(), text.clone());
        let job = Job::new(Action::Sample);
        let run = job.clone();
        let (tx, result) = mpsc::channel();
        std::thread::spawn(move || {
            let path = input
                .run(&run)
                .and_then(|p| p.ok_or_else(|| io::Error::other("Piper")));
            let _ = tx.send(path);
        });
        self.preview = Some(Preview { job, result, text });
    }
    pub(super) fn poll_preview(&mut self, driving: bool) {
        let Some(preview) = &self.preview else { return };
        let active = self.open && self.page == Page::Train && !driving;
        if !active {
            preview.job.stop.store(true, Ordering::Release);
        }
        let result = match preview.result.try_recv() {
            Err(mpsc::TryRecvError::Empty) => return,
            Err(mpsc::TryRecvError::Disconnected) => Err(io::Error::other("Piper")),
            Ok(result) => result,
        };
        if active && !preview.job.stop.load(Ordering::Acquire) {
            match result {
                Ok(path) => {
                    self.message = preview.text.clone();
                    self.play(&path);
                }
                Err(e) => self.message = fmt("listen_failed", &[e.to_string()]),
            }
        }
        self.preview = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn restart_uses_status_and_checkpoint_without_claiming_an_active_job() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("work");
        std::fs::create_dir(&path).unwrap();
        std::fs::write(
            path.join("status.json"),
            r#"{"state":"training","step":2480,"total":10000,"eta_s":435}"#,
        )
        .unwrap();
        let status = read_status(dir.path());
        assert_eq!(step(&status), Some((2480, 10000, 24)));
        assert_eq!(state(&status, false, false, true), "train_paused");
        assert_eq!(state(&status, false, true, true), "train_paused_driving");
        assert_eq!(state(&status, false, false, false), "train_ready");
        std::fs::write(path.join("status.json"), b"{").unwrap();
        assert_eq!(step(&read_status(dir.path())), None);
    }
    #[test]
    fn bad_totals_and_final_states() {
        assert_eq!(step(&serde_json::json!({"step":12,"total":0})), None);
        let done = serde_json::json!({"step":120,"total":100,"state":"finished"});
        assert_eq!(step(&done), Some((100, 100, 100)));
        assert_eq!(state(&done, false, false, true), "train_finished");
        let oom = serde_json::json!({"state":"out_of_memory"});
        assert_eq!(state(&oom, false, false, true), "train_oom");
    }
}
