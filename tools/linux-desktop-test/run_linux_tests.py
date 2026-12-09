"""Local Linux tests in a bounded, private Docker container; evidence is never stored in TEMP."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import uuid
import sys


def main():
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8', errors='backslashreplace')
    parser = argparse.ArgumentParser()
    parser.add_argument('--evidence', type=Path)
    parser.add_argument('--skip-image-build', action='store_true')
    parser.add_argument('--suite', choices=['all', 'native', 'platform', 'keys', 'bridge', 'webrtc', 'desktop', 'managed-vr', 'real-vr', 'vr', 'installed'], default='all')
    parser.add_argument('--image', help='An already prepared local test image; does not change any image tag.')
    parser.add_argument('--display-session', choices=['x11', 'wayland-headless', 'wayland-nested', 'xwayland'], default='x11')
    parser.add_argument('--bridge', action='store_true', help='Use the separate Wine64/MinGW image and compile/test the bridge.')
    parser.add_argument('--prepare-only', action='store_true', help='Record preparation/build results without claiming runtime test success.')
    parser.add_argument('--desktop', action='store_true', help='Publish and run the self-contained native desktop smoke test.')
    parser.add_argument('--voices', type=Path, help='Existing public Supertonic3/eSpeak assets, mounted read-only and hashed.')
    parser.add_argument('--upgrade-from', type=Path, help='Previously verified local archive for the owned fresh-user upgrade probe.')
    parser.add_argument('--candidate-package', type=Path, help='Reuse an explicitly hashed existing candidate for independent desktop/install harness tests; does not claim current product-source build.')
    args = parser.parse_args()
    if args.suite in {'desktop', 'installed'} and not args.desktop:
        parser.error('--suite desktop requires --desktop to build and exercise the packaged native UI.')
    if args.display_session != 'x11' and (not args.desktop or args.suite != 'desktop'):
        parser.error('Compositor sessions require the explicitly selected desktop suite.')
    if args.upgrade_from and args.suite != 'installed':
        parser.error('--upgrade-from is only valid with the explicit installed suite.')
    if args.candidate_package and (not args.desktop or args.suite not in {'desktop', 'installed'}):
        parser.error('--candidate-package requires the explicit desktop or installed suite with --desktop.')
    repo = Path(__file__).resolve().parents[2]
    evidence = args.evidence or repo.parent / '.review-evidence' / 'linux'
    run = evidence / ('run-' + datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ-') + uuid.uuid4().hex[:8])
    run.mkdir(parents=True)
    identity = uuid.uuid4().hex
    image = args.image or ('pitcrew-linux-wine-test:net10' if args.bridge else 'pitcrew-linux-test:net10')
    if args.bridge and not args.skip_image_build:
        parser.error('Prepare the separate Wine image first, then use --bridge --skip-image-build.')
    name = 'pitcrew-linux-' + identity[:12]
    builder = 'pitcrew-linux-builder-' + identity[:10]
    container = None
    def selected(relative):
        if not relative or Path(relative).name.lower() == '.env':
            return False
        native_assets = {'tools/proton-shm-bridge/bin/pitcrew-proton-bridge.exe',
                         'tools/linux-sdl/bin/linux-x64/libSDL2-2.0.so.0',
                         'tools/linux-vr/bin/linux-x64/pitcrew-vr-host',
                         'tools/linux-vr/bin/linux-x64/libopenvr_api.so'}
        if any(part.lower() in {'bin', 'obj', '__pycache__'} for part in Path(relative).parts) and relative not in native_assets:
            return False
        if not args.bridge and relative.startswith('tools/proton-shm-bridge/'):
            return False
        if args.suite == 'bridge' and not (relative.startswith(('PitCrew.Core/', 'tools/proton-shm-bridge/', 'tools/linux-desktop-test/')) or relative == 'Directory.Build.props'):
            return False
        return (args.desktop or not relative.startswith('PitCrew.Linux/')) and (repo / relative).is_file()
    def command(argv, log=None, check=True):
        chunks = []
        target = (run / log).open('w', encoding='utf-8') if log else None
        try:
            with subprocess.Popen(argv, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding='utf-8', errors='replace') as process:
                for line in process.stdout:
                    chunks.append(line)
                    if target:
                        target.write(line)
                        target.flush()
                process.wait()
                result = subprocess.CompletedProcess(argv, process.returncode, ''.join(chunks))
        finally:
            if target:
                target.close()
        if check and result.returncode:
            raise RuntimeError('Command failed: ' + ' '.join(argv[:5]) + '\n' + result.stdout[-12000:])
        return result
    try:
        if not args.skip_image_build:
            print('Building bounded .NET10/Xvfb/PulseAudio image:', run, flush=True)
            command(['docker', 'buildx', 'create', '--name', builder, '--driver', 'docker-container',
                     '--driver-opt', 'memory=2g,cpu-period=100000,cpu-quota=200000'], 'builder-create.log')
            try:
                command(['docker', 'buildx', 'build', '--builder', builder, '--load', '--tag', image,
                         str(Path(__file__).parent)], 'image-build.log')
            finally:
                command(['docker', 'buildx', 'rm', builder], 'builder-cleanup.log', check=False)
        snapshot = run / 'App'
        files = command(['git', '-C', str(repo), 'ls-files', '-z', '--cached', '--others', '--exclude-standard']).stdout.split('\0')
        manifest = []
        for relative in filter(None, files):
            if not selected(relative):
                continue
            source = repo / relative
            if not source.is_file() or source.name.lower() == '.env':
                continue
            target = snapshot / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, target)
            manifest.append({'path': relative, 'sha256': hashlib.sha256(target.read_bytes()).hexdigest()})
        (run / 'source-manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
        changed = [entry['path'] for entry in manifest
                   if not (repo / entry['path']).is_file() or hashlib.sha256((repo / entry['path']).read_bytes()).hexdigest() != entry['sha256']]
        copied = {entry['path'] for entry in manifest}
        current_files = command(['git', '-C', str(repo), 'ls-files', '-z', '--cached', '--others', '--exclude-standard']).stdout.split('\0')
        changed += [relative for relative in current_files if selected(relative) and relative not in copied]
        (run / 'snapshot-consistency.json').write_text(json.dumps({'files': len(manifest), 'changed_during_copy': changed}, indent=2), encoding='utf-8')
        if changed:
            raise RuntimeError('Source changed while the snapshot was copied; retry after a brief source freeze: ' + ', '.join(changed[:10]))
        (run / 'source-revision.json').write_text(json.dumps({'head': command(['git', '-C', str(repo), 'rev-parse', 'HEAD']).stdout.strip(),
            'suite': args.suite, 'desktop': args.desktop}, indent=2), encoding='utf-8')
        mounts = []
        if args.voices:
            voices = args.voices.resolve(strict=True)
            if not voices.is_dir():
                raise ValueError('--voices must be the existing public voice asset directory')
            voice_manifest = [{'path': str(path.relative_to(voices)), 'sha256': hashlib.sha256(path.read_bytes()).hexdigest()}
                              for path in sorted(voices.rglob('*')) if path.is_file()]
            (run / 'voice-manifest.json').write_text(json.dumps(voice_manifest, indent=2), encoding='utf-8')
            mounts = ['--mount', f'type=bind,source={voices},target=/voice-source,readonly']
        if args.upgrade_from:
            previous_archive = args.upgrade_from.resolve(strict=True)
            if not previous_archive.is_file() or not previous_archive.name.endswith('-linux-x64.tar.gz'):
                raise ValueError('--upgrade-from must be the existing verified Linux archive')
            (run / 'upgrade-input.json').write_text(json.dumps({'path': str(previous_archive),
                'sha256': hashlib.sha256(previous_archive.read_bytes()).hexdigest()}, indent=2), encoding='utf-8')
            mounts += ['--mount', f'type=bind,source={previous_archive},target=/upgrade-source/previous-linux-x64.tar.gz,readonly']
        if args.candidate_package:
            candidate = args.candidate_package.resolve(strict=True)
            if not candidate.is_file() or not candidate.name.startswith('PitCrew-') or not candidate.name.endswith('-linux-x64.tar.gz'):
                raise ValueError('--candidate-package must be the existing verified Linux archive')
            (run / 'candidate-package-input.json').write_text(json.dumps({'path': str(candidate),
                'sha256': hashlib.sha256(candidate.read_bytes()).hexdigest(),
                'product_source_build_from_this_snapshot': False,
                'purpose': 'Independent harness tests of the explicitly selected prior candidate'}, indent=2), encoding='utf-8')
            mounts += ['--mount', f'type=bind,source={candidate},target=/candidate-source/{candidate.name},readonly']
        created = command(['docker', 'run', '--detach', '--rm', '--init', '--name', name,
            '--label', 'pitcrew.linux.test=' + identity, '--memory', '2g', '--cpus', '2', '--shm-size', '128m',
            '--network', 'bridge', '--env', 'PITCREW_TEST_SUITE=' + args.suite,
            '--env', 'PITCREW_DISPLAY_SESSION=' + args.display_session,
            '--env', 'PITCREW_TEST_DESKTOP=' + ('1' if args.desktop else '0'),
            '--env', 'PITCREW_TEST_BRIDGE=' + ('1' if args.bridge else '0'),
            '--env', 'PITCREW_UPGRADE_FROM=' + ('/upgrade-source/previous-linux-x64.tar.gz' if args.upgrade_from else ''),
            '--env', 'PITCREW_CANDIDATE_PACKAGE=' + ('/candidate-source/' + args.candidate_package.name if args.candidate_package else ''),
            '--mount', f'type=bind,source={snapshot.resolve()},target=/source,readonly',
            '--mount', f'type=bind,source={run.resolve()},target=/artifacts',
            '--mount', 'type=volume,source=pitcrew-linux-nuget,target=/cache'] + mounts + [image]).stdout
        container = created.strip().splitlines()[-1]
        if len(container) != 64 or any(c not in '0123456789abcdef' for c in container):
            raise RuntimeError('Docker did not return a container ID')
        command(['docker', 'exec', container, 'bash', '-c', 'cp -a /source /work/App'], 'snapshot-copy.log')
        if args.voices:
            command(['docker', 'exec', container, 'bash', '-c', 'cp -a /voice-source /work/App/Voices'], 'voice-copy.log')
        if args.desktop:
            # Older local test images can be augmented without downloading an identical SDK into a fresh builder cache.
            command(['docker', 'exec', '--user', 'root', container, 'bash', '-ec',
                'if ! dpkg -s fonts-noto-cjk fonts-noto-color-emoji xdg-desktop-portal-gtk libgtk-3-0t64 binutils python3 >/dev/null 2>&1; then\n'
                'apt-get update\napt-get install --no-install-recommends -y fonts-noto-core fonts-noto-cjk fonts-noto-color-emoji libgtk-3-0t64 libglib2.0-0t64 xdg-desktop-portal xdg-desktop-portal-gtk binutils python3\nfi'], 'gui-prerequisites.log')
        print('Restoring and building real Linux targets', flush=True)
        command(['docker', 'exec', container, 'bash', '/work/App/tools/linux-desktop-test/run-in-container.sh', 'prepare'], 'prepare.log')
        if args.prepare_only:
            (run / 'result.json').write_text(json.dumps({'exit_code': 0, 'prepared_only': True, 'runtime_tested': False}, indent=2), encoding='utf-8')
            print('Preparation complete; runtime not tested. Evidence:', run, flush=True)
            return 0
        command(['docker', 'network', 'disconnect', 'bridge', container], 'network-disconnect.log')
        print('Running the selected offline Linux suite: ' + args.suite, flush=True)
        if args.suite == 'installed':
            command(['docker', 'exec', '--user', 'root', container, 'bash', '-ec',
                'useradd --create-home --uid 10002 --shell /bin/bash pitcrew-install\n'
                'for name in default explicit; do install -d -o 10002 -g 10002 -m 700 /home/pitcrew-install/$name /home/pitcrew-install/$name/runtime /home/pitcrew-install/$name/config /home/pitcrew-install/$name/data /home/pitcrew-install/$name/evidence; done\n'], 'install-user-setup.log')
            reports = []
            exit_code = 0
            for case in ['default', 'explicit']:
                home = '/home/pitcrew-install/' + case
                result = command(['docker', 'exec', '--user', 'pitcrew-install', '--env', 'HOME=' + home,
                    '--env', 'XDG_RUNTIME_DIR=' + home + '/runtime', '--env', 'XDG_CONFIG_HOME=' + home + '/config',
                    '--env', 'XDG_DATA_HOME=' + home + '/data', '--env', 'PITCREW_INSTALL_CASE=' + case,
                    container, 'bash', '/work/App/tools/linux-desktop-test/installed-session.sh'], 'install-' + case + '.log', check=False)
                command(['docker', 'exec', '--user', 'root', container, 'cp', '-a', home + '/evidence', '/artifacts/install-' + case], 'install-' + case + '-copy.log')
                try:
                    report = json.loads((run / ('install-' + case) / 'install.json').read_text())
                    if result.returncode != 0 or not report.get('success') or not all(report.get('checks', {}).values()):
                        exit_code = 1
                    reports.append(report)
                except (ValueError, OSError):
                    exit_code = 1
            (run / 'installed-summary.json').write_text(json.dumps({'success': exit_code == 0, 'cases': reports}, indent=2), encoding='utf-8')
        else:
            result = command(['docker', 'exec', container, 'bash', '/work/App/tools/linux-desktop-test/run-in-container.sh', 'test'], 'tests.log', check=False)
            exit_code = result.returncode
        if args.desktop and args.suite != 'installed':
            report_exit = 0
            try:
                report = json.loads((run / 'desktop-smoke.json').read_text(encoding='utf-8-sig'))
                checks = report.get('Checks')
                if report.get('Success') is not True or report.get('Failures') or not isinstance(checks, dict) or any(value is not True for value in checks.values()):
                    exit_code = 1
                    report_exit = 1
                    print('Desktop smoke failures:', report.get('Failures'), flush=True)
                if args.display_session != 'x11':
                    descriptor = str(report.get('ActualPlatformHandleDescriptor', '')).lower()
                    windowing = str(report.get('ActualWindowingImplementation', '')).lower()
                    environment = (run / 'app-display-environment.txt').read_text(encoding='utf-8')
                    compositor_trace = (run / 'wayland-server.log').read_text(encoding='utf-8')
                    if args.display_session.startswith('wayland'):
                        # Native Wayland intentionally may not expose an IPlatformHandle. The actual public
                        # window implementation and this app's own protocol trace still identify its backend.
                        client_trace = (run / 'desktop.log').read_text(encoding='utf-8')
                        correct_backend = ('wayland' in windowing or 'wayland' in descriptor or descriptor == 'wl_surface') and not any(line.startswith('DISPLAY=') for line in environment.splitlines())
                        correct_backend = correct_backend and all('get_xdg_surface' in trace and '.commit(' in trace for trace in (compositor_trace, client_trace))
                    else:
                        correct_backend = ('x11' in windowing or 'x11' in descriptor or descriptor == 'xid') and (run / 'xwayland-process.txt').is_file() and 'PitCrew' in (run / 'xwayland-client-window-tree.txt').read_text()
                    if args.display_session == 'wayland-nested':
                        native_input = json.loads((run / 'native-input-ready.result.json').read_text(encoding='utf-8'))
                        correct_backend = correct_backend and native_input.get('ExpectedFixtureReceived') is True and native_input.get('KeyDown', 0) > 0 and native_input.get('KeyUp', 0) > 0
                    (run / 'compositor-verification.json').write_text(json.dumps({'success': correct_backend,
                        'requested': args.display_session, 'actual_window_implementation': windowing,
                        'platform_handle_descriptor': report.get('ActualPlatformHandleDescriptor'),
                        'display_set_in_app': any(line.startswith('DISPLAY=') for line in environment.splitlines())}, indent=2), encoding='utf-8')
                    if not correct_backend:
                        report_exit = exit_code = 1
                        print('Selected compositor/backend/input proof did not match the requested session.', flush=True)
            except (ValueError, OSError) as error:
                exit_code = 1
                report_exit = 1
                print('Desktop smoke report missing or invalid:', str(error), flush=True)
            with (run / 'suite-exit-codes.tsv').open('a', encoding='utf-8') as results:
                results.write('desktop-json\t' + str(report_exit) + '\n')
        (run / 'result.json').write_text(json.dumps({'exit_code': exit_code, 'container': container,
            'memory_limit': '2g', 'cpus': 2, 'external_network_disconnected_for_tests': True,
            'loopback_only_for_tests': True}, indent=2), encoding='utf-8')
        differences = [entry['path'] for entry in manifest
                       if not (repo / entry['path']).is_file() or hashlib.sha256((repo / entry['path']).read_bytes()).hexdigest() != entry['sha256']]
        current_files = command(['git', '-C', str(repo), 'ls-files', '-z', '--cached', '--others', '--exclude-standard']).stdout.split('\0')
        differences += [relative for relative in current_files if selected(relative) and relative not in copied]
        (run / 'current-source-comparison.json').write_text(json.dumps({'files': len(manifest), 'matches_current_source': not differences,
            'differences': differences}, indent=2), encoding='utf-8')
        print(result.stdout[-16000:], flush=True)
        print('Evidence:', run, flush=True)
        return exit_code
    finally:
        if container:
            owner = command(['docker', 'inspect', '--format', '{{index .Config.Labels "pitcrew.linux.test"}}', container]).stdout.strip()
            if owner == identity:
                command(['docker', 'rm', '--force', container], 'container-cleanup.log')
                (run / 'container-cleanup.json').write_text(json.dumps({'container_id': container,
                    'ownership_verified': True, 'removed': True}), encoding='utf-8')


if __name__ == '__main__':
    raise SystemExit(main())
