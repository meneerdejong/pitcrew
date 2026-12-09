#!/usr/bin/env python3
"""Exercise the real terminal prompt using temporary synthetic data; never print the test phrase."""
import base64
import io
import json
import os
from pathlib import Path
import pty
import select
import shutil
import tarfile
import tempfile
import time
from datetime import datetime, timedelta, timezone

app = Path(__file__).resolve().parent.parent / 'linux-offline-signing/bin/Debug/net10.0/LinuxOfflineSigning.dll'
if not app.is_file():
    raise SystemExit('Build LinuxOfflineSigning.csproj first.')
root = Path(tempfile.mkdtemp(prefix='pitcrew-sign-terminal-'))
os.chmod(root, 0o700)
phrase = 'synthetic-terminal-passphrase-123'

def run(args, prompts):
    pid, fd = pty.fork()
    if pid == 0:
        os.execvp('dotnet', ['dotnet', str(app), *map(str, args)])
    transcript = bytearray()
    pending = list(prompts)
    observed = bytearray()
    status = None
    deadline = time.monotonic() + 45
    try:
        while time.monotonic() < deadline:
            ready, _, _ = select.select([fd], [], [], .2)
            if ready:
                try: chunk = os.read(fd, 4096)
                except OSError: break
                if not chunk: break
                transcript.extend(chunk)
                observed.extend(chunk)
                if pending and pending[0].encode() in transcript:
                    pending.pop(0)
                    # Allow the child to enter its no-echo ReadKey before sending fixture input.
                    time.sleep(.2)
                    os.write(fd, (phrase + '\n').encode())
                    transcript.clear()
            finished, current_status = os.waitpid(pid, os.WNOHANG)
            if finished:
                status = current_status
                break
        else:
            os.kill(pid, 9)
            os.waitpid(pid, 0)
            raise AssertionError('Prompt timed out')
        if status is None:
            _, status = os.waitpid(pid, 0)
        assert os.waitstatus_to_exitcode(status) == 0
        assert not pending, 'Expected terminal prompt was not displayed'
        assert phrase.encode() not in observed, 'Passphrase appeared in output'
    finally:
        os.close(fd)

try:
    key_dir = root / 'key'
    run(['init', key_dir], ['New passphrase:', 'Repeat passphrase:'])
    assert (key_dir / 'READY').is_file()
    package = root / 'synthetic.tar.gz'
    with tarfile.open(package, 'w:gz', format=tarfile.USTAR_FORMAT) as tar:
        directory = tarfile.TarInfo('PitCrew/')
        directory.type = tarfile.DIRTYPE
        directory.mode = 0o700
        tar.addfile(directory)
        def add_file(name, content, mode=0o600):
            entry = tarfile.TarInfo('PitCrew/' + name)
            entry.size = len(content)
            entry.mode = mode
            tar.addfile(entry, io.BytesIO(content))
        content = json.dumps({'schema': 1, 'platform': 'linux-x64', 'version': '0.8.7'}).encode()
        add_file('release-manifest.json', content)
        add_file('pitcrew', b'fixture', 0o700)
        elf = bytearray(20)
        elf[:7] = b'\x7fELF\x02\x01\x01'
        elf[18] = 0x3e
        add_file('PitCrew.Linux', elf, 0o700)
        baseline = Path(__file__).resolve().parent / 'bin/Debug/net10.0/signer-baseline-fixture.dll'
        add_file('PitCrew.Linux.dll', baseline.read_bytes())
        for name in ('PitCrew.Linux.deps.json', 'PitCrew.Linux.runtimeconfig.json', 'libcoreclr.so', 'libhostpolicy.so'):
            add_file(name, b'fixture')
    expiry = (datetime.now(timezone.utc) + timedelta(hours=1)).strftime('%Y-%m-%dT%H:%M:%SZ')
    output = root / 'signed'
    run(['sign', key_dir / 'private-key.pem', package, output, '0.8.7', expiry], ['Passphrase:'])
    assert (output / 'READY').is_file()
    assert json.loads((output / 'metadata.json').read_text())['version'] == '0.8.7'
    envelope = json.loads((output / 'channel-envelope.json').read_text())
    assert set(envelope) == {'metadata', 'signature'}
    assert base64.b64decode(envelope['metadata'], validate=True) == (output / 'metadata.json').read_bytes()
    assert base64.b64decode(envelope['signature'], validate=True) == (output / 'metadata.sig').read_bytes()
    print('2 terminal flows passed; synthetic passphrase was not printed.')
finally:
    shutil.rmtree(root)
