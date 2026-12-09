"""Add only public Wine64/MinGW packages to the existing local test image, in a bounded owned container."""
import json
from datetime import datetime, timezone
from pathlib import Path
import subprocess
import uuid

root = Path(__file__).resolve().parents[3] / '.review-evidence' / 'linux'
run = root / ('wine-image-' + datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ-') + uuid.uuid4().hex[:8])
run.mkdir(parents=True)
identity = uuid.uuid4().hex
name = 'pitcrew-wine-builder-' + identity[:12]
container = None


def call(argv, filename):
    with (run / filename).open('w', encoding='utf-8') as log:
        result = subprocess.run(argv, text=True, stdout=log, stderr=subprocess.STDOUT)
    if result.returncode:
        raise RuntimeError('Wine test-image setup failed: ' + filename)


try:
    result = subprocess.run(['docker', 'run', '--detach', '--name', name, '--user', 'root',
        '--label', 'pitcrew.wine.builder=' + identity, '--memory', '2g', '--cpus', '2',
        'pitcrew-linux-test:net10'], check=True, capture_output=True, text=True)
    container = result.stdout.strip()
    if len(container) != 64 or any(character not in '0123456789abcdef' for character in container):
        raise RuntimeError('Invalid container ID')
    print('Installing Wine64 and static x86_64 MinGW in bounded local container:', run, flush=True)
    call(['docker', 'exec', container, 'bash', '-ec', 'apt-get update\n'
          'apt-get install --no-install-recommends -y wine64 gcc-mingw-w64-x86-64-posix binutils-mingw-w64-x86-64\n'], 'apt.log')
    call(['docker', 'exec', container, 'bash', '-ec', 'x86_64-w64-mingw32-gcc --version\n/usr/lib/wine/wine64 --version\n'
          'dpkg-query -W wine64 libwine gcc-mingw-w64-x86-64-posix\n'], 'toolchain.txt')
    call(['docker', 'commit', '--change', 'USER pitcrew', '--change', 'LABEL pitcrew.wine.test=true',
          container, 'pitcrew-linux-wine-test:net10'], 'image-id.txt')
    call(['docker', 'image', 'inspect', 'pitcrew-linux-wine-test:net10'], 'image-inspect.json')
    print('Wine64/MinGW test image ready; evidence:', run, flush=True)
finally:
    if container:
        owner = subprocess.run(['docker', 'inspect', '--format', '{{index .Config.Labels "pitcrew.wine.builder"}}', container],
                               check=True, capture_output=True, text=True).stdout.strip()
        if owner != identity:
            raise RuntimeError('Container ownership mismatch; cleanup refused')
        call(['docker', 'rm', '--force', container], 'container-cleanup.log')
        (run / 'container-cleanup.json').write_text(json.dumps({'container_id': container, 'ownership_verified': True, 'removed': True}), encoding='utf-8')
