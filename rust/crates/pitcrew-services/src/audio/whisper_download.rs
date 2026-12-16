//! User-requested installation of the same offline Whisper models as SpeechRecognizer.cs.
//! Stage all three files and publish the verified directory with one rename.
use ring::digest::{Context, SHA256};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{
    atomic::{AtomicBool, AtomicU8, Ordering},
    mpsc, Arc,
};
use std::time::Duration;

struct File {
    suffix: &'static str,
    size: u64,
    digest: &'static str,
}
struct Pack {
    model: &'static str,
    revision: &'static str,
    files: [File; 3],
}
const TOKENS: File = File {
    suffix: "tokens.txt",
    size: 816730,
    digest: "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126",
};
const BASE: Pack = Pack {
    model: "base",
    revision: "bb53ee204431c90d314c1cc08d28d23e5b7927cc",
    files: [
        File {
            suffix: "encoder.int8.onnx",
            size: 29120534,
            digest: "0b8fb1304b6109976038efff5ace81720e00386f3ff6b54ee8c75291ca0a1e11",
        },
        File {
            suffix: "decoder.int8.onnx",
            size: 130672026,
            digest: "9759d217388a01b3a4c7c15533201067b48ae819c4daafc8624e64b9409dc02d",
        },
        TOKENS,
    ],
};
const SMALL: Pack = Pack {
    model: "small",
    revision: "8f3c18b358db4d1f2fc1eae49d75cd20989e4309",
    files: [
        File {
            suffix: "encoder.int8.onnx",
            size: 112442483,
            digest: "4cbe7b22fa9026b843b60a68640c747de05bafb1a11b57edc0e66c232d9f33a9",
        },
        File {
            suffix: "decoder.int8.onnx",
            size: 262226114,
            digest: "acad50b5c782696e91b55914cc5ab4f756f1532f76e22aa6fc615f39fb69a8ee",
        },
        TOKENS,
    ],
};

fn pack(lang: &str) -> &'static Pack {
    match lang
        .split(['-', '_'])
        .next()
        .unwrap_or("")
        .to_ascii_lowercase()
        .as_str()
    {
        "fr" | "ko" | "ja" => &SMALL,
        _ => &BASE,
    }
}
pub(super) fn versioned(root: &Path, lang: &str) -> PathBuf {
    let p = pack(lang);
    root.join("Speech")
        .join(format!("whisper-{}-{}", p.model, p.revision))
}
pub(super) fn size_mb(lang: &str) -> i32 {
    ((pack(lang).files.iter().map(|f| f.size).sum::<u64>() + 500_000) / 1_000_000) as i32
}

pub(super) struct Download {
    pub progress: Arc<AtomicU8>,
    pub cancel: Arc<AtomicBool>,
    result: mpsc::Receiver<bool>,
}
impl Download {
    pub(super) fn start(root: &Path, lang: &str) -> Self {
        let p = pack(lang);
        let target = versioned(root, lang);
        let progress = Arc::new(AtomicU8::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let (percent, stop) = (progress.clone(), cancel.clone());
        let (send, result) = mpsc::channel();
        std::thread::spawn(move || {
            let client = ureq::AgentBuilder::new()
                .timeout_connect(Duration::from_secs(10))
                .timeout_read(Duration::from_secs(20))
                .build();
            let result = stage(&target, p, &stop, &percent, |file| {
                let url = format!(
                    "https://huggingface.co/csukuangfj/sherpa-onnx-whisper-{}/resolve/{}/{}-{}",
                    p.model, p.revision, p.model, file.suffix
                );
                client
                    .get(&url)
                    .call()
                    .map(|r| r.into_reader())
                    .map_err(|_| io::Error::other("download failed"))
            });
            let _ = send.send(result.is_ok());
        });
        Self {
            progress,
            cancel,
            result,
        }
    }
    pub(super) fn poll(&self) -> Option<bool> {
        match self.result.try_recv() {
            Ok(ok) => Some(ok),
            Err(mpsc::TryRecvError::Disconnected) => Some(false),
            _ => None,
        }
    }
}
impl Drop for Download {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}

fn stage<R: Read>(
    target: &Path,
    p: &Pack,
    cancel: &AtomicBool,
    progress: &AtomicU8,
    mut read: impl FnMut(&File) -> io::Result<R>,
) -> io::Result<()> {
    let parent = target
        .parent()
        .ok_or_else(|| io::Error::other("invalid model directory"))?;
    std::fs::create_dir_all(parent)?;
    let dir = tempfile::Builder::new()
        .prefix(".whisper-")
        .tempdir_in(parent)?;
    let total: u64 = p.files.iter().map(|f| f.size).sum();
    let mut previous = 0;
    for file in &p.files {
        if cancel.load(Ordering::Acquire) {
            return Err(io::Error::other("cancelled"));
        }
        let mut reader = read(file)?;
        let mut out =
            std::fs::File::create(dir.path().join(format!("{}-{}", p.model, file.suffix)))?;
        let mut digest = Context::new(&SHA256);
        let mut copied = 0;
        let mut buf = [0; 32 * 1024];
        loop {
            if cancel.load(Ordering::Acquire) {
                return Err(io::Error::other("cancelled"));
            }
            let n = reader.read(&mut buf)?;
            if n == 0 {
                break;
            }
            copied += n as u64;
            if copied > file.size {
                return Err(io::Error::other("wrong file size"));
            }
            digest.update(&buf[..n]);
            out.write_all(&buf[..n])?;
            progress.store(
                (((previous + copied) * 100 / total).min(99)) as u8,
                Ordering::Release,
            );
        }
        let hash: String = digest
            .finish()
            .as_ref()
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect();
        if copied != file.size || hash != file.digest {
            return Err(io::Error::other("incorrect model checksum"));
        }
        out.sync_all()?;
        previous += copied;
    }
    if cancel.load(Ordering::Acquire) {
        return Err(io::Error::other("cancelled"));
    }
    // An installer in another desktop session may already have published this same verified pack.
    if !target.is_dir() {
        std::fs::rename(dir.path(), target).or_else(|e| {
            if target.is_dir() {
                Ok(())
            } else {
                Err(e)
            }
        })?;
    }
    progress.store(100, Ordering::Release);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_complete_verified_pack_becomes_visible() {
        let file = || File {
            suffix: "test",
            size: 3,
            digest: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
        };
        let p = Pack {
            model: "fixture",
            revision: "local",
            files: [
                File {
                    suffix: "encoder",
                    ..file()
                },
                File {
                    suffix: "decoder",
                    ..file()
                },
                file(),
            ],
        };
        let root = tempfile::tempdir().unwrap();
        let target = root.path().join("installed");
        let (stop, progress) = (AtomicBool::new(false), AtomicU8::new(0));
        assert!(stage(&target, &p, &stop, &progress, |f| Ok(
            if f.suffix == "decoder" {
                &b"bad"[..]
            } else {
                &b"abc"[..]
            }
        ))
        .is_err());
        assert!(!target.exists());
        stage(&target, &p, &stop, &progress, |_| Ok(&b"abc"[..])).unwrap();
        assert_eq!(
            std::fs::read(target.join("fixture-encoder")).unwrap(),
            b"abc"
        );
        assert_eq!(std::fs::read_dir(target).unwrap().count(), 3);
        assert_eq!(progress.load(Ordering::Acquire), 100);
    }
}
