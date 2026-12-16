# Verify a signed Linux release before the first installation

This separate Linux x86-64 command authenticates the archive without extracting or executing it. It uses the same
`LinuxSignedRelease` implementation and `LinuxReleaseTrust` pins as the app. It requires a trustworthy current clock.
It checks exact signed metadata, P-256/P1363 signature, platform, requested version, expiry, archive size and SHA-256.
It does not establish that the signed software is safe or install anything. Verification describes the bytes read;
keep the verified archive in your own directory and do not replace or modify it before extraction.

The real release key has not been created or pinned. Default product verification therefore fails closed. For manual
first installation, obtain the public SPKI DER and its lowercase SHA-256 fingerprint independently, confirmed by the
owner. A key, fingerprint and verifier downloaded only alongside an untrusted archive cannot establish independent
trust. Obtain this verifier from reviewed source/a previously trusted installation; do not run a verifier extracted
from the archive you are trying to check. The fingerprint is public; no private key or passphrase is needed.

Build from trusted source using the .NET 10 SDK (no third-party NuGet dependencies):

```bash
dotnet build tools/linux-release-verify/LinuxReleaseVerify.csproj -c Release -p:UseSharedCompilation=false -m:1
```

The command below needs the .NET 10 runtime. A maintainer can instead produce a separate self-contained verifier
with `dotnet publish tools/linux-release-verify/LinuxReleaseVerify.csproj -c Release -r linux-x64 --self-contained true -o /absolute/new-verifier-directory`.
Its executable accepts the same arguments; acquire that executable through an already trusted route.

After downloading a versioned archive and its versioned envelope to a directory you own, verify **before** `tar` or
`install-user.sh`. Replace the illustrative paths and fingerprint with independently confirmed public values:

```bash
dotnet tools/linux-release-verify/bin/Release/net10.0/LinuxReleaseVerify.dll package \
  /absolute/downloads/PitCrew-0.8.9-linux-x64.tar.gz \
  /absolute/downloads/PitCrew-0.8.9-linux-x64.envelope.json \
  --expected-version 0.8.9 \
  --public-key /absolute/trusted/pitcrew-release.spki.der \
  --fingerprint 'REPLACE_WITH_OWNER_CONFIRMED_SHA256'
```

Exit 0 prints a JSON report containing authenticated version, digest, length, expiry and key ID. Exit 1 means
verification failed; exit 2 means invalid arguments. On either failure, stop. On success, extract that same archive
into a new permanent directory and run `PitCrew/install-user.sh` there if you want a menu entry. There is no automatic
installation or rollback. The first 0.8.9 installation is manual; the in-app update check offers only newer versions.

Omit `--public-key` and `--fingerprint` to use only the independently provisioned product pins. Both explicit options
are required together. An explicit key is useful for manual verification and throwaway-key tests; the publisher
refuses it with `--apply`. The bundle's own `public-key.spki.der` never grants trust.

For maintainers, verify a complete offline-signing output (including exact READY marker, loose metadata/signature
binding and public key match) with:

```bash
dotnet tools/linux-release-verify/bin/Release/net10.0/LinuxReleaseVerify.dll bundle /absolute/signed-output \
  --expected-version 0.8.9
```

Tests cover authentic first installation and refusal of altered bytes, wrong pins/version/platform, expired metadata,
inconsistent bundle files, duplicate fields, symlinks and FIFOs. They never extract or run package contents:

```bash
dotnet run --project tools/linux-release-verify-test/LinuxReleaseVerifyTest.csproj -c Release -- \
  tools/linux-release-verify/bin/Release/net10.0/LinuxReleaseVerify.dll
```

To repeat the full local chain on an actual unsigned release archive, build the Debug signer as described in its
README and run the bounded terminal harness. The evidence parent must already be private and user-owned; the final
evidence directory must not exist:

```bash
python3 tools/linux-release-verify-test/test-release-chain.py \
  /absolute/PitCrew-0.8.9-linux-x64.tar.gz 0.8.9 /absolute/private/new-chain-evidence
```

It generates a random throwaway passphrase in memory, drives the actual hidden terminal prompts, checks both verifier
modes and the publisher dry run, and rejects altered archive/signature data. It removes its temporary encrypted private
key even on failure. Retained evidence is explicitly marked **not for publication** and does not add the test pin to the
product. It does not disconnect the computer, claim offline custody, invoke `--apply`, or exercise live transport.

## Publisher and rollback

Run the publisher from the App clone after building the Release verifier. Normal dry-run uses the fixed product pins:

```bash
bash tools/linux-desktop-test/publish-linux-release.sh /absolute/signed-output
```

For a disposable-key **dry run only**, append the independently supplied `--public-key` and `--fingerprint` options.
The publisher snapshots all input files to a private temporary directory, verifies that snapshot, and uses those exact
files for upload. It publishes these immutable names (with the signed version in place of `0.8.9`):

- `PitCrew-0.8.9-linux-x64.tar.gz`
- `PitCrew-0.8.9-linux-x64.envelope.json`
- `PitCrew-0.8.9-linux-x64.metadata.json`
- `PitCrew-0.8.9-linux-x64.metadata.sig`
- `PitCrew-0.8.9-linux-x64.public-key.spki.der`

Existing identical static files can be reused; different bytes never overwrite a release. The published DER is a
convenience copy, not an independent trust anchor. Keep the versioned envelope: the API channel changes over time.

For a later, separately authorized production release, `--apply --state-dir /absolute/new-private-release-state`
uploads to Matrix and the Pi download backup, verifies public downloads, saves the previous channel value durably,
and changes the channel with a compare-and-set. Public channel verification failure triggers conditional rollback.
Explicit key overrides are refused with `--apply`. The product pins are empty, so this workflow currently refuses
real publication. Never use a disposable test key as a product pin.

`--rollback /absolute/original-release-state` restores the previous channel only while the current value still matches
that publication. A newer concurrent release is never blindly replaced. Static files are retained during rollback.
After interruption, keep the state directory and inspect it; use this conditional rollback to recover an uncertain
channel change. Files uploaded before a failed channel switch can remain available without being offered by the API.
The Pi receives static download files; its signed API fallback remains maintenance/503, without an unsigned fallback.
No live publish or rollback was performed as part of the local test chain.
