"""Replace the broken Ubuntu Wine9 test runtime with the official WineHQ amd64 package, only inside an owned container."""
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import subprocess
import urllib.request
import uuid
import argparse
import shutil

parser = argparse.ArgumentParser()
parser.add_argument('--package', type=Path, help='Reuse a previously downloaded amd64 archive, still verified against the current official index.')
args = parser.parse_args()

run = Path(__file__).resolve().parents[3] / '.review-evidence/linux' / ('winehq-' + datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ-') + uuid.uuid4().hex[:8])
run.mkdir(parents=True)
base = 'https://dl.winehq.org/wine-builds/ubuntu/'
index = urllib.request.urlopen(base + 'dists/noble/main/binary-amd64/Packages', timeout=30).read().decode()
block = next(block for block in index.split('\n\n') if block.startswith('Package: wine-stable-amd64\n'))
package = dict(line.split(': ', 1) for line in block.splitlines() if ': ' in line and not line.startswith(' '))
(run / 'official-package.json').write_text(json.dumps(package, indent=2), encoding='utf-8')
archive = run / 'winehq-amd64.deb'
print('Downloading official WineHQ', package['Version'], 'amd64 test runtime:', run, flush=True)
if args.package:
    shutil.copyfile(args.package, archive)
else:
    with urllib.request.urlopen(base + package['Filename'], timeout=60) as response, archive.open('wb') as destination:
        while chunk := response.read(1024 * 1024):
            destination.write(chunk)
if archive.stat().st_size != int(package['Size']) or hashlib.sha256(archive.read_bytes()).hexdigest() != package['SHA256']:
    raise RuntimeError('WineHQ package integrity mismatch')
wrapper_block = next(block for block in index.split('\n\n') if block.startswith('Package: wine-stable\n'))
wrapper = dict(line.split(': ', 1) for line in wrapper_block.splitlines() if ': ' in line and not line.startswith(' '))
(run / 'official-wrapper.json').write_text(json.dumps(wrapper, indent=2), encoding='utf-8')
wrapper_path = run / 'winehq-wrapper.deb'
wrapper_path.write_bytes(urllib.request.urlopen(base + wrapper['Filename'], timeout=60).read())
if wrapper['Version'] != package['Version'] or wrapper_path.stat().st_size != int(wrapper['Size']) or hashlib.sha256(wrapper_path.read_bytes()).hexdigest() != wrapper['SHA256']:
    raise RuntimeError('WineHQ wrapper integrity mismatch')

identity = uuid.uuid4().hex
container = None


def command(argv, name):
    with (run / name).open('w', encoding='utf-8') as log:
        result = subprocess.run(argv, stdout=log, stderr=subprocess.STDOUT, text=True)
    if result.returncode:
        raise RuntimeError('WineHQ test setup failed: ' + name)


try:
    result = subprocess.run(['docker', 'run', '--detach', '--user', 'root', '--name', 'pitcrew-winehq-' + identity[:12],
        '--label', 'pitcrew.winehq.builder=' + identity, '--memory', '2g', '--cpus', '2',
        '--mount', f'type=bind,source={run},target=/artifacts', 'pitcrew-linux-wine-test:net10'],
        check=True, capture_output=True, text=True)
    container = result.stdout.strip()
    if len(container) != 64 or any(character not in '0123456789abcdef' for character in container):
        raise RuntimeError('Invalid container ID')
    command(['docker', 'exec', container, 'bash', '-ec', 'apt-get update\napt-get install --no-install-recommends -y /artifacts/winehq-amd64.deb\n'
        'dpkg-query -W wine-stable-amd64\n'
        'dpkg-deb -x /artifacts/winehq-wrapper.deb /\nfind /opt/wine-stable/bin -maxdepth 1 -type f\n'], 'install.log')
    probe = subprocess.run(['docker', 'exec', container, 'bash', '-ec',
        'if test -x /opt/wine-stable/bin/wine64; then echo /opt/wine-stable/bin/wine64; else echo /opt/wine-stable/bin/wine; fi'],
        check=True, capture_output=True, text=True).stdout.strip()
    if probe not in ('/opt/wine-stable/bin/wine64', '/opt/wine-stable/bin/wine'):
        raise RuntimeError('Unexpected WineHQ executable path')
    command(['docker', 'exec', container, probe, '--version'], 'version.txt')
    command(['docker', 'commit', '--change', 'USER pitcrew', '--change', 'ENV PITCREW_WINE=' + probe,
        container, 'pitcrew-linux-wine-test:net10'], 'image-id.txt')
    print('Official WineHQ test runtime ready; evidence:', run, flush=True)
finally:
    if container:
        owner = subprocess.run(['docker', 'inspect', '--format', '{{index .Config.Labels "pitcrew.winehq.builder"}}', container],
            check=True, capture_output=True, text=True).stdout.strip()
        if owner != identity:
            raise RuntimeError('Container ownership mismatch; cleanup refused')
        command(['docker', 'rm', '--force', container], 'container-cleanup.log')
        (run / 'container-cleanup.json').write_text(json.dumps({'container_id': container, 'ownership_verified': True, 'removed': True}), encoding='utf-8')
