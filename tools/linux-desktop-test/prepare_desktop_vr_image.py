"""Prepare an isolated Weston/XWayland/Mesa test image from the existing local SDK image."""
from datetime import datetime, timezone
import argparse
import json
from pathlib import Path
import subprocess
import uuid

root = Path(__file__).resolve().parents[3] / '.review-evidence' / 'linux-vr'
identity = uuid.uuid4().hex
run = root / ('desktop-image-' + datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ-') + identity[:8])
run.mkdir(parents=True)
container = None
image = 'pitcrew-linux-desktop-vr:net10'
parser = argparse.ArgumentParser()
parser.add_argument('--base-image', default='pitcrew-linux-wine-test:net10')
arguments = parser.parse_args()


def call(arguments, name, check=True):
    with (run / name).open('w', encoding='utf-8') as log:
        result = subprocess.run(arguments, stdout=log, stderr=subprocess.STDOUT)
    if check and result.returncode:
        raise RuntimeError('Desktop dependency preparation failed: ' + str(run / name))
    return result.returncode


try:
    created = subprocess.run(['docker', 'run', '--detach', '--name', 'pitcrew-desktop-builder-' + identity[:12],
        '--label', 'pitcrew.desktop.builder=' + identity, '--memory', '2g', '--cpus', '2', '--user', 'root',
        arguments.base_image], check=True, capture_output=True, text=True)
    container = created.stdout.strip().splitlines()[-1]
    if len(container) != 64 or any(character not in '0123456789abcdef' for character in container):
        raise RuntimeError('Invalid container identity')
    print('Preparing private Weston/XWayland/Mesa dependencies:', run, flush=True)
    call(['docker', 'exec', container, 'bash', '-ec', 'apt-get update\n'
        'DEBIAN_FRONTEND=noninteractive apt-get install --no-install-recommends -y '
        'weston xwayland wayland-utils mesa-utils vulkan-tools mesa-vulkan-drivers '
        'libegl1 libgles2 libwayland-client0 libwayland-egl1 libwayland-cursor0 '
        'fonts-noto-core fonts-noto-cjk fonts-noto-color-emoji libgtk-3-0t64 libglib2.0-bin '
        'xdg-desktop-portal xdg-desktop-portal-gtk desktop-file-utils binutils iproute2 '
        'lib32gcc-s1 lib32stdc++6 python3\n'], 'apt.log')
    call(['docker', 'exec', container, 'bash', '-ec', 'weston --version\nXwayland -version\n'
        'dpkg-query -W\n'], 'native-packages.txt')
    call(['docker', 'image', 'inspect', arguments.base_image], 'base-image.json')
    call(['docker', 'commit', '--change', 'USER pitcrew', '--change', 'ENV LP_NUM_THREADS=2',
        '--change', 'LABEL pitcrew.desktop.test=true', container, image], 'image-id.txt')
    call(['docker', 'image', 'inspect', image], 'image-inspect.json')
    (run / 'result.json').write_text(json.dumps({'success': True, 'image': image, 'memory_limit': '2g', 'cpus': 2,
        'runtime_tested': False, 'purpose': 'Private Weston/native Wayland/XWayland/software GL and installation probes'}, indent=2), encoding='utf-8')
    print('Desktop compositor image prepared:', image, run, flush=True)
finally:
    if container:
        owner = subprocess.run(['docker', 'inspect', '--format', '{{index .Config.Labels "pitcrew.desktop.builder"}}', container],
                               check=True, capture_output=True, text=True).stdout.strip()
        if owner != identity:
            raise RuntimeError('Container ownership mismatch; cleanup refused')
        call(['docker', 'rm', '--force', container], 'container-cleanup.log')
        (run / 'container-cleanup.json').write_text(json.dumps({'container_id': container, 'ownership_verified': True, 'removed': True}), encoding='utf-8')
