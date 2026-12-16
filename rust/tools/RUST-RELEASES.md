# PitCrew RUST releases

Settings → PitCrew update checks a separate portable Windows x64 or Linux x64 build. Enter the HTTPS release base and a trusted P-256 public key. An operator can also set `PITCREW_RUST_RELEASE_BASE` and `PITCREW_RUST_RELEASE_PUBLIC_KEY` at compile time. The public key is the Base64 encoding of the 65-byte uncompressed SEC1 point. No production key or release URL ships by default.

The client fetches `<base>/pitcrew-rust-v1/<target>/release.json` without account credentials. HTTP 204 or 404 means the producer has not yet published a release. The owner chooses a destination folder before downloading. PitCrew verifies the signature, version, expiry, monotonically increasing release sequence, exact byte count, SHA-256 digest, archive structure and platform-specific executable identity. It leaves an existing destination file intact. The saved ZIP can be unpacked in a new directory and started manually. On Linux, use a ZIP tool that preserves executable permissions.

## Preparing an archive

Use Python 3.10 or later on either build host. Pass a Cargo build directory containing `pitcrew-rust` or `pitcrew-rust.exe`, the native speech runtime and the `vr` directory. Linux builds also stage `bridge/pitcrew-proton-bridge` and its Win64 helper in `bridge/`. Preparing the Linux archive checks both files against the bridge project and its recorded build inputs. The tool checks the actual executable's embedded product, target and version marker before creating the archive. To inspect the running executable's build identity, use `pitcrew-rust --package-identity`.

```sh
python3 tools/rust_release.py prepare --target linux-x64 --version 0.1.0 \
  --build-dir target/debug --output /path/to/staging \
  --sequence 1 --expires <UTC-Unix-expiry>
```

For Windows use `--target windows-x64` and the Windows build directory. Use the existing Cargo version. Choose the next unused sequence for this target and signing key. Add `--voices /path/to/Voices` when the selected distributable models should travel with the application. An archive without models can use the installed Voices directory or configured online speech providers.

The output directory contains the ZIP and its unsigned UTF-8 metadata under `pitcrew-rust-v1/<target>/`. The client accepts stable three-component versions. Use a fresh staging directory when preparing a subsequent envelope.

## Using shared-memory telemetry with Proton

Start PitCrew RUST and launch the game through Steam with its chosen Proton tool. In a terminal in the same Steam runtime, run the launcher from the extracted Linux bundle. Replace the three paths with your Steam paths and the game's existing App ID directory.

```sh
./bridge/pitcrew-proton-bridge \
  --proton '/path/to/the-selected-Proton/proton' \
  --compat-data '/path/to/SteamLibrary/steamapps/compatdata/APPID' \
  --steam-root '/path/to/Steam' --group ams2
```

The compatibility-data directory contains the game's `pfx`. Use the Proton version selected in that game's Steam compatibility settings. Choose the group `ams2`, `ac`, `acr`, `acevo`, `lmu` or `rr` to match the simulator. Keep the launcher running during the session and press Ctrl+C when finished. BeamNG.drive, DiRT Rally 2.0 and Richard Burns Rally send telemetry directly over UDP.

## Signing and publication

The release producer signs the exact contents of the generated `.metadata.json` with its existing ECDSA P-256 key and SHA-256. A signing service or a local signing tool can produce the detached DER signature. The packaging tool takes the public signature as input and assembles the metadata envelope.

```sh
python3 tools/rust_release.py envelope --metadata /path/to/PitCrew-Rust-VERSION-TARGET.zip.metadata.json \
  --signature /path/to/metadata.sig.der
```

Publish the archive first and the matching `release.json` last under the configured platform directory. Keep the signer separate from the feed. A replacement signature over changed metadata requires a higher sequence. For key rotation distribute the new trusted public key independently. The prepare and envelope commands operate on local files and do not publish or install anything.
