use super::protocol::{self, Check, Envelope, Metadata, Offer, Source};
use crate::profile_sync::test_server::TestServer;
use base64::{engine::general_purpose::STANDARD, Engine};
use pitcrew_services::api::zip::ZipWriter;
use ring::{
    rand::SystemRandom,
    signature::{EcdsaKeyPair, KeyPair, ECDSA_P256_SHA256_FIXED_SIGNING},
};
use sha2::{Digest, Sha256};
use std::{
    fs,
    sync::atomic::{AtomicBool, AtomicU8},
    time::{SystemTime, UNIX_EPOCH},
};
fn archive(target: &str, version: &str, managed: bool) -> Vec<u8> {
    archive_omitting(target, version, managed, None)
}
fn archive_omitting(target: &str, version: &str, managed: bool, omit: Option<&str>) -> Vec<u8> {
    let windows = target == "windows-x64";
    let mut binary = vec![0; 1024];
    if windows {
        binary[..2].copy_from_slice(b"MZ");
        binary[60..64].copy_from_slice(&128u32.to_le_bytes());
        binary[128..134].copy_from_slice(b"PE\0\0\x64\x86");
        binary[152..154].copy_from_slice(&[11, 2]);
        binary[260..264].copy_from_slice(&16u32.to_le_bytes());
        if managed {
            binary[376] = 1;
        }
    } else {
        binary[..7].copy_from_slice(b"\x7fELF\x02\x01\x01");
        binary[18] = 62;
    }
    let marker = format!("PITCREW-RUST-NATIVE/1/{target}/{version}/END");
    binary.extend_from_slice(marker.as_bytes());
    let mut a = ZipWriter::new(Vec::new());
    let components = if windows {
        vec![
            "pitcrew-rust.exe",
            "onnxruntime.dll",
            "sherpa-onnx-c-api.dll",
            "vr/pitcrew-vr-host.exe",
            "vr/openvr_api.dll",
            "vr/OpenVR-LICENSE.txt",
            "LICENSE.txt",
            "THIRD-PARTY-NOTICES.md",
        ]
    } else {
        vec![
            "pitcrew-rust",
            "libonnxruntime.so",
            "libsherpa-onnx-c-api.so",
            "bridge/pitcrew-proton-bridge",
            "bridge/pitcrew-proton-bridge.exe",
            "vr/pitcrew-vr-host",
            "vr/libopenvr_api.so",
            "vr/OpenVR-LICENSE.txt",
            "LICENSE.txt",
            "THIRD-PARTY-NOTICES.md",
        ]
    };
    a.add(components[0], &binary, true).unwrap();
    for name in &components[1..] {
        if omit != Some(*name) {
            a.add(name, b"fixture", false).unwrap();
        }
    }
    if managed && !windows {
        a.add("PitCrew.Linux.dll", b"C# fixture", false).unwrap();
    }
    a.finish().unwrap()
}
struct Publisher {
    server: TestServer,
    key: EcdsaKeyPair,
    source: Source,
    temp: tempfile::TempDir,
}
impl Publisher {
    fn new() -> Self {
        let rng = SystemRandom::new();
        let pk = EcdsaKeyPair::generate_pkcs8(&ECDSA_P256_SHA256_FIXED_SIGNING, &rng).unwrap();
        let key =
            EcdsaKeyPair::from_pkcs8(&ECDSA_P256_SHA256_FIXED_SIGNING, pk.as_ref(), &rng).unwrap();
        let server = TestServer::start();
        let source = Source {
            base: server.url(),
            public_key: STANDARD.encode(key.public_key().as_ref()),
        };
        Self {
            server,
            key,
            source,
            temp: tempfile::tempdir().unwrap(),
        }
    }
    fn release(&self, target: &str, version: &str, bundle: &[u8]) -> Metadata {
        Metadata {
            schema: "pitcrew-rust-release-v1".into(),
            product: "pitcrew-rust".into(),
            version: version.into(),
            target: target.into(),
            sequence: 5,
            expires: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_secs()
                + 3600,
            file: format!("PitCrew-Rust-{version}-{target}.zip"),
            size: bundle.len() as u64,
            sha256: format!("{:x}", Sha256::digest(bundle)),
        }
    }
    fn envelope(&self, m: &Metadata) -> Envelope {
        let payload = serde_json::to_vec(m).unwrap();
        let signed = self.key.sign(&SystemRandom::new(), &payload).unwrap();
        Envelope {
            payload: STANDARD.encode(payload),
            signature: STANDARD.encode(signed.as_ref()),
        }
    }
    fn offer(&self, m: &Metadata) -> Offer {
        self.server
            .push(200, &serde_json::to_string(&self.envelope(m)).unwrap());
        let Check::Available(offer) = protocol::check(
            &self.source,
            &m.target,
            "0.1.0",
            self.temp.path(),
            &AtomicBool::new(false),
        )
        .unwrap() else {
            panic!("missing offer")
        };
        offer
    }
    fn download(
        &self,
        o: &Offer,
        dir: &std::path::Path,
        cancel: bool,
    ) -> Result<std::path::PathBuf, String> {
        protocol::download(
            &self.source,
            o,
            &o.release.target,
            "0.1.0",
            self.temp.path(),
            dir,
            &AtomicBool::new(cancel),
            &AtomicU8::new(0),
        )
    }
}
#[test]
fn signed_rust_releases_for_both_platforms_save_only_after_verification() {
    let p = Publisher::new();
    for target in ["linux-x64", "windows-x64"] {
        let dest = tempfile::tempdir().unwrap();
        let data = archive(target, "0.1.1", false);
        let meta = p.release(target, "0.1.1", &data);
        let offer = p.offer(&meta);
        p.server.push_with(200, &[], &data);
        let path = p.download(&offer, dest.path(), false).unwrap();
        assert_eq!(fs::read(path).unwrap(), data);
        assert!(p.download(&offer, dest.path(), false).is_err());
        let requests = p.server.take();
        assert_eq!(requests.len(), 2);
        assert_eq!(
            requests[0].target,
            format!("/pitcrew-rust-v1/{target}/release.json")
        );
        assert!(requests.iter().all(|r| r.header("Authorization").is_none()));
    }
}
#[test]
fn incomplete_linux_bridge_is_rejected_even_when_the_release_is_signed() {
    for missing in ["bridge/pitcrew-proton-bridge", "bridge/pitcrew-proton-bridge.exe"] {
        let publisher = Publisher::new();
        let data = archive_omitting("linux-x64", "0.1.1", false, Some(missing));
        let offer = publisher.offer(&publisher.release("linux-x64", "0.1.1", &data));
        let destination = tempfile::tempdir().unwrap();
        publisher.server.push_with(200, &[], &data);
        assert!(publisher.download(&offer, destination.path(), false).is_err());
        assert_eq!(destination.path().read_dir().unwrap().count(), 0);
    }
}
#[test]
fn official_metadata_renamed_managed_windows_and_non_rust_linux_payloads_are_rejected() {
    let p = Publisher::new();
    let cancel = AtomicBool::new(false);
    let dir = tempfile::tempdir().unwrap();
    p.server.push(200,r#"{"success":true,"update_available":true,"latest_version":"9.2.0","download_url":"https://pit.example/PitCrew.msi"}"#);
    assert!(protocol::check(&p.source, "windows-x64", "0.1.0", p.temp.path(), &cancel).is_err());
    for t in ["windows-x64", "linux-x64"] {
        let data = archive(t, "0.1.1", true);
        let o = p.offer(&p.release(t, "0.1.1", &data));
        p.server.push_with(200, &[], &data);
        assert!(p.download(&o, dir.path(), false).is_err());
    }
    assert_eq!(dir.path().read_dir().unwrap().count(), 0);
}
#[test]
fn invalid_signer_expiry_rollback_reused_serial_and_corrupted_download_do_not_publish() {
    let p = Publisher::new();
    let other = Publisher::new();
    let dir = tempfile::tempdir().unwrap();
    let stop = AtomicBool::new(false);
    let t = "linux-x64";
    let data = archive(t, "0.1.1", false);
    let original = p.release(t, "0.1.1", &data);
    let check = || protocol::check(&p.source, t, "0.1.0", p.temp.path(), &stop);
    p.server.push(
        200,
        &serde_json::to_string(&other.envelope(&original)).unwrap(),
    );
    assert!(check().is_err());
    let offer = p.offer(&original);
    for tweak in 0..5 {
        let mut m = original.clone();
        match tweak {
            0 => m.sequence -= 1,
            1 => m.expires += 1,
            2 => m.expires = 1,
            3 => m.target = "windows-x64".into(),
            _ => m.file = "PitCrew-0.1.1-linux-x64.tar.gz".into(),
        }
        p.server
            .push(200, &serde_json::to_string(&p.envelope(&m)).unwrap());
        assert!(check().is_err());
    }
    let mut corrupt = data.clone();
    corrupt[100] ^= 1;
    p.server.push_with(200, &[], &corrupt);
    assert!(p.download(&offer, dir.path(), false).is_err());
    p.server.push_with(200, &[], &data[..data.len() - 1]);
    assert!(p.download(&offer, dir.path(), false).is_err());
    assert!(p.download(&offer, dir.path(), true).is_err());
    assert_eq!(dir.path().read_dir().unwrap().count(), 0);
}
#[test]
fn unpublished_feed_and_current_version_are_distinct_from_untrusted_redirects() {
    let p = Publisher::new();
    let t = "linux-x64";
    let flag = AtomicBool::new(false);
    let check = || protocol::check(&p.source, t, "0.1.1", p.temp.path(), &flag);
    p.server.push(404, "");
    assert!(matches!(check(), Ok(Check::None)));
    let m = p.release(t, "0.1.1", b"fixture");
    p.server
        .push(200, &serde_json::to_string(&p.envelope(&m)).unwrap());
    assert!(matches!(check(), Ok(Check::Current)));
    let external = TestServer::start();
    p.server
        .push_with(302, &[("Location", &external.url())], b"");
    assert!(check().is_err());
    assert!(external.take().is_empty());
    let mut source = p.source.clone();
    source.base = "http://example.test/".into();
    assert!(!source.valid(t));
    source.base = "https://someone@example.test/".into();
    assert!(!source.valid(t));
}

#[test]
#[ignore = "requires a locally prepared release archive"]
fn prepared_native_distribution_contains_the_current_build() {
    let path = std::env::var_os("PITCREW_RUST_TEST_BUNDLE").expect("local archive");
    super::bundle::verify(
        &std::fs::File::open(path).unwrap(),
        env!("CARGO_PKG_VERSION"),
        super::bundle::target(),
        &AtomicBool::new(false),
    )
    .unwrap();
}
