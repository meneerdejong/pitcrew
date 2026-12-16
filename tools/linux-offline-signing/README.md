# Offline Linux release signing experiment

This is a standalone local tool for preparing a P-256 signed Linux package. Its envelope is understood by the PitCrew
signed download code, but this is **not a complete public release process**. No real release key is provisioned in the
repository. The user chose offline private-key custody with their own backup; neither this program nor its tests can
establish that a machine is offline or that a backup exists. Use a genuinely disconnected, trusted machine and plan
recovery before creating a real key. Never copy a private key into a Git checkout, online system, chat, command-line
argument or logs. On Megatron, create the key directly on suitable offline storage with private Linux ownership and
permissions; detach the key and backup media before reconnecting. The owner enters the real passphrase locally.

See [first-install verification](../linux-release-verify/README.md) for the separate verifier and independent public
fingerprint requirement. The publisher verifies a private snapshot with the same product pins; its current empty pinset
prevents real publication. `PITCREW_RELEASE_PACKAGE=1` creates an unsigned Release candidate for this signer; ordinary
local test packages remain refused. Do not generate a real key to run the disposable-key tests.

The signer requires the Linux x86-64 system library `libz.so.1` (Ubuntu/Debian package `zlib1g`); missing or unusable zlib prevents signing. The archive reader accepts plain regular-file and directory GNU/ustar headers, not v7, PAX, GNU long-name records, base-256 sizes, links or special files. Other distributions and zlib builds have not been verified.

Directory entries and file sync results are checked before and after writing `READY`. If a marker write or its final directory sync fails, the destination can already contain `READY`; the tool reports failure, retains the destination and requires inspection. Successful sync calls and injected-failure tests do not prove behavior under actual power loss or establish that a backup exists.

Build ahead of disconnecting on the intended machine with the .NET 10 SDK already installed:

```sh
dotnet build tools/linux-offline-signing/LinuxOfflineSigning.csproj -c Debug
```

The following are **experimental syntax examples**, not an instruction to publish a release. Both destination directories must be new, below existing private user-owned directories; paths and metadata values are not secrets. No passphrase is accepted as an argument, environment variable or redirected standard input: a local terminal is required and the prompt suppresses echo. Choose a strong, unique passphrase and make the owner's separate offline backup of the entire encrypted key directory, its passphrase and recovery information. A 16-character minimum is only a length check, not an entropy guarantee.

```sh
dotnet tools/linux-offline-signing/bin/Debug/net10.0/LinuxOfflineSigning.dll init /private/offline/new-key

dotnet tools/linux-offline-signing/bin/Debug/net10.0/LinuxOfflineSigning.dll sign \
  /private/offline/new-key/private-key.pem /private/offline/candidate.tar.gz \
  /private/offline/new-signed-output 0.8.7 2027-01-01T00:00:00Z
```

`init` creates a P-256 key, encrypts its PKCS#8 private representation with AES-256-CBC and PBKDF2-SHA256 (600,000 iterations), and writes a DER SubjectPublicKeyInfo and its SHA-256 key ID. It refuses an existing destination, linked path parents, nonprivate parent and keys under a Git checkout. Files and new directories have owner-only permissions. It does not provide a hardware security module, prevent swap/core dumps, encrypt the entire filesystem or guarantee physical isolation. A compromised host can steal a key or passphrase even while offline.

`sign` accepts only an intact key directory created by `init`: its READY marker, stored public key and key ID must match the decrypted P-256 key. It copies the source archive to a new private output, inspects its version/platform manifest and checks archive entry count, paths, type, length and bounded decompression. It refuses packages containing the existing `NON-REDISTRIBUTABLE-TEST-PACKAGE.txt` marker; renaming or removing a marker does not make an archive releasable. It hashes and signs the copied package using exact UTF-8 JSON metadata and P1363 ECDSA; it then invokes the actual `LinuxSignedRelease` verifier for both metadata and package. Output is `package.tar.gz`, `metadata.json`, raw 64-byte `metadata.sig`, `channel-envelope.json`, `public-key.spki.der` and a `READY` marker. The envelope encodes the exact signed metadata and signature bytes as canonical base64 under the proposed channel contract; this is a local fixture output, not a deployed endpoint or publication. The signed metadata uses an explicit UTC expiry supplied by the operator; the current system clock is checked again immediately before writing READY, but the tool cannot establish that the clock is trustworthy. Verifying a manifest or signature does **not** prove the package is safe, healthy, licensed, made from the intended source or suitable for release. The tool does not authenticate its input or fix earlier steps. The product verifier still needs independently provisioned keys, expiry/clock policy, antirollback, transport, installation, recovery and health checks before a public release.

The key output and signed output are created exclusively and never overwrite an existing destination. An interrupted/failed operation can leave a private incomplete directory; inspect and remove only your own temporary output before retrying. The marker is written last but directory entries are not fsync-journalled; power loss and concurrent modification by a process with the same user ID have not been tested or ruled out. Treat an error or interruption as an uncertain outcome rather than publishing its output. Paths and local permission checks do not defend against a compromised same-user process. Keep the offline original and independent backup out of this repository.

Tests use only throwaway synthetic keys, passphrases and packages:

```sh
dotnet run --project tools/linux-offline-signing-test/LinuxOfflineSigningTest.csproj -c Debug
python3 tools/linux-offline-signing-test/test-terminal.py
```
