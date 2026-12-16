#!/usr/bin/env python3
"""Exercise the actual release archive with a disposable terminal-only signer key. Never publishes."""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import pty
import secrets
import select
import shutil
import signal
import subprocess
import tempfile
import time


def terminal(signer, arguments, prompts, phrase):
    pid, fd = pty.fork()
    if pid == 0:
        os.execvp('dotnet', ['dotnet', str(signer), *map(str, arguments)])
    pending = list(prompts)
    observed = bytearray()
    window = bytearray()
    status = None
    deadline = time.monotonic() + 180
    try:
        while time.monotonic() < deadline:
            ready, _, _ = select.select([fd], [], [], .2)
            if ready:
                try:
                    chunk = os.read(fd, 4096)
                except OSError:
                    break
                if not chunk:
                    break
                observed.extend(chunk)
                window.extend(chunk)
                if len(observed) > 65536:
                    raise AssertionError('Unexpectedly large signer output')
                if pending and pending[0].encode() in window:
                    pending.pop(0)
                    time.sleep(.2)
                    os.write(fd, phrase + b'\n')
                    window.clear()
            finished, current = os.waitpid(pid, os.WNOHANG)
            if finished:
                status = current
                break
        else:
            raise TimeoutError('Signer terminal timed out')
        while status is None and time.monotonic() < deadline:
            finished, current = os.waitpid(pid, os.WNOHANG)
            if finished:
                status = current
            else:
                time.sleep(.05)
        if status is None:
            raise TimeoutError('Signer did not exit after closing the terminal')
        if phrase in observed:
            raise AssertionError('Synthetic phrase was echoed; transcript suppressed')
        if os.waitstatus_to_exitcode(status) != 0 or pending:
            raise AssertionError('Signer failed: ' + observed.decode(errors='replace'))
    finally:
        if status is None:
            try:
                os.kill(pid, signal.SIGKILL)
                os.waitpid(pid, 0)
            except ProcessLookupError:
                pass
        os.close(fd)


def run(command, *, ok=True):
    result = subprocess.run(list(map(str, command)), capture_output=True, text=True, timeout=180)
    if (result.returncode == 0) != ok:
        raise AssertionError(f'Unexpected command exit {result.returncode}: {result.stdout}\n{result.stderr}')
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('package', type=Path)
    parser.add_argument('version')
    parser.add_argument('evidence', type=Path, help='New output directory below an existing private user-owned directory')
    args = parser.parse_args()
    app = Path(__file__).resolve().parents[2]
    signer = app / 'tools/linux-offline-signing/bin/Debug/net10.0/LinuxOfflineSigning.dll'
    verifier = app / 'tools/linux-release-verify/bin/Release/net10.0/LinuxReleaseVerify.dll'
    if not signer.is_file() or not verifier.is_file():
        raise SystemExit('Build the Debug offline signer and Release verifier first.')
    source = args.package.resolve(strict=True)
    args.evidence.mkdir(mode=0o700)
    evidence = args.evidence.resolve()
    (evidence / 'THROWAWAY-KEY-NOT-FOR-PUBLICATION.txt').write_text(
        'Disposable-key chain test only. Do not publish these signed outputs. No product trust pin was installed.\n')
    key_parent = Path(tempfile.mkdtemp(prefix='pitcrew-disposable-release-key-'))
    os.chmod(key_parent, 0o700)
    phrase = secrets.token_hex(32).encode()
    try:
        key_dir = key_parent / 'key'
        terminal(signer, ['init', key_dir], ['New passphrase:', 'Repeat passphrase:'], phrase)
        pin = (key_dir / 'key-id.txt').read_text().strip()
        public = key_dir / 'public-key.spki.der'
        expiry = (datetime.now(timezone.utc) + timedelta(hours=2)).strftime('%Y-%m-%dT%H:%M:%SZ')
        signed = evidence / 'signed-output'
        terminal(signer, ['sign', key_dir / 'private-key.pem', source, signed, args.version, expiry], ['Passphrase:'], phrase)
        trust = ['--public-key', public, '--fingerprint', pin]
        bundle = run(['dotnet', verifier, 'bundle', signed, '--expected-version', args.version, *trust])
        report = json.loads(bundle.stdout)
        first = run(['dotnet', verifier, 'package', signed / 'package.tar.gz', signed / 'channel-envelope.json',
                     '--expected-version', args.version, *trust])
        assert json.loads(first.stdout) == report
        # A corrupt signature in an otherwise well-formed envelope must fail the real first-install CLI.
        envelope = json.loads((signed / 'channel-envelope.json').read_text())
        import base64
        signature = bytearray(base64.b64decode(envelope['signature'], validate=True))
        signature[0] ^= 1
        envelope['signature'] = base64.b64encode(signature).decode()
        bad = evidence / 'modified-envelope.json'
        bad.write_text(json.dumps(envelope))
        run(['dotnet', verifier, 'package', signed / 'package.tar.gz', bad,
             '--expected-version', args.version, *trust], ok=False)
        # Change one byte of this test output and restore it even if the negative check fails.
        with (signed / 'package.tar.gz').open('r+b') as file:
            original = file.read(1)
            file.seek(0)
            file.write(bytes([original[0] ^ 1]))
        try:
            run(['dotnet', verifier, 'bundle', signed, *trust], ok=False)
        finally:
            with (signed / 'package.tar.gz').open('r+b') as file:
                file.write(original)
        dry = run(['bash', app / 'tools/linux-desktop-test/publish-linux-release.sh', signed, *trust])
        (evidence / 'publisher-dry-run.log').write_text(dry.stdout + dry.stderr)
        run(['dotnet', verifier, 'bundle', signed, *trust])
        # With no product key configured, default trust must still reject this disposable signature.
        run(['dotnet', verifier, 'bundle', signed], ok=False)
        with source.open('rb') as file:
            source_sha = hashlib.file_digest(file, 'sha256').hexdigest()
        assert source_sha == report['sha256']
        (evidence / 'chain-result.json').write_text(json.dumps({
            'package': str(source), 'release': report, 'signer_terminal_flows': 2,
            'bundle_verified': True, 'first_install_verified': True,
            'changed_signature_rejected': True, 'changed_package_rejected': True,
            'publisher_dry_run_verified': True, 'product_trust_rejected_test_key': True,
            'published': False, 'key_kind': 'disposable-only',
        }, indent=2) + '\n')
        print(json.dumps({'result': 'PASS', 'version': args.version, 'sha256': source_sha,
                          'size': report['size'], 'evidence': str(evidence), 'published': False}))
    finally:
        shutil.rmtree(key_parent)
        phrase = b''


if __name__ == '__main__':
    main()
