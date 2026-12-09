"""Deliberately corrupt only a private native-source copy to exercise package rejection."""
import json
from pathlib import Path
import shutil
import sys
import tempfile

from verify_native_inputs import verify


def main():
    source = Path(sys.argv[1]).resolve(strict=True)
    output = Path(sys.argv[2])
    cases = {}
    with tempfile.TemporaryDirectory(prefix='pitcrew-native-provenance-') as temporary:
        fixture = Path(temporary) / 'vr'
        fixture.mkdir()
        paths = ['host.cpp', 'build.sh', 'vendor/openvr.h', 'vendor/OpenVR-LICENSE.txt',
                 'bin/linux-x64/libopenvr_api.so', 'bin/linux-x64/pitcrew-vr-host', 'build-provenance.json']
        for name in paths:
            target = fixture / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source / name, target)
        verified = verify(fixture)
        cases['current_source_and_artifacts_accepted'] = verified['success']

        def rejected(name, mutate, restore):
            try:
                mutate()
                try:
                    verify(fixture)
                    cases[name] = False
                except ValueError:
                    cases[name] = True
            finally:
                restore()

        host = fixture / 'host.cpp'
        original = host.read_bytes()
        rejected('changed_source_rejected', lambda: host.write_bytes(original + b'\n// private mutation\n'), lambda: host.write_bytes(original))
        provenance = fixture / 'build-provenance.json'
        original_provenance = provenance.read_text()
        rejected('duplicate_json_key_rejected', lambda: provenance.write_text(original_provenance.replace('{', '{"host_sha256":"duplicate",', 1)), lambda: provenance.write_text(original_provenance))
        binary = fixture / 'bin/linux-x64/pitcrew-vr-host'
        original_binary = binary.read_bytes()
        rejected('changed_artifact_rejected', lambda: binary.write_bytes(original_binary + b'corrupt'), lambda: binary.write_bytes(original_binary))
        outside = Path(temporary) / 'outside-owned-fixture'
        outside.write_text('Owned public fixture, not a host file.')
        def escape():
            binary.unlink()
            binary.symlink_to(outside)
        def restore_binary():
            binary.unlink()
            binary.write_bytes(original_binary)
        rejected('artifact_symlink_escape_rejected', escape, restore_binary)
        cases['restored_source_and_artifacts_accepted'] = verify(fixture)['success']
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps({'success': all(cases.values()), 'cases': cases, 'host_sha256': verified['host_sha256'],
        'scope': 'Native package consistency validator; only private fixture mutations, no product source edits'}, indent=2))
    print(output.read_text())
    return 0 if all(cases.values()) else 1


if __name__ == '__main__':
    raise SystemExit(main())
