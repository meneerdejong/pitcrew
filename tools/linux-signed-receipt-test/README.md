# Signed receipt verification across restart

Run `dotnet run --project tools/linux-signed-receipt-test/LinuxSignedReceiptTest.csproj -c Debug`.
This fixture uses ephemeral P-256 keys, synthetic bytes and an in-memory HTTP handler. It checks the
actual Services receipt/channel/verifier sources, including a fresh child process reading a temporary
receipt and independently provided public key. It does not use a real package, app, network or key.

The receipt contains the exact signed metadata and signature, not a trusted key. The consumer must
independently supply trusted keys, current time and installed version. The service bounds the receipt,
verifies its signature, streams and verifies the package size/digest, then rechecks trust, time and
version before returning. Two snapshots do not establish that trust was uninterrupted between them;
the caller must guard trust and state through later use. Test fixtures cover malformed/oversized receipts, substitutions and changes
during reads, cancellation, replay relative to the supplied installed version and a real process restart.

This is a reusable verification component, not an installer or product integration. It does not
atomically persist the receipt with the package, establish or protect trust, supply an anti-rollback
policy, make the clock trustworthy, or guarantee the package remains unchanged after verification.
The future installer must independently authenticate and use the same stable bytes under its own
installation lock. Its streams must honor cancellation; callers need their own idle-read policy.
The return type records only a prior verification snapshot; it is not an install capability. An
earlier signed version that is still newer than the supplied installed version can be replayed unless
the caller independently enforces durable version-and-digest history. This fixture is Linux x64 only.
