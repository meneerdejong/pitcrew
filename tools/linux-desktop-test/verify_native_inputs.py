"""Reject a VR runtime built from different sources before packaging.

This verifies consistency with the checked-in build record; it is not a signed
attestation or proof of an external runtime/headset.
"""
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import sys


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('Duplicate key in VR build provenance')
        result[key] = value
    return result


def verify(root):
    root = Path(root).resolve(strict=True)
    record = json.loads((root / 'build-provenance.json').read_text(encoding='utf-8-sig'), object_pairs_hook=unique_keys)
    required = {'host.cpp', 'build.sh', 'vendor/openvr.h', 'vendor/OpenVR-LICENSE.txt',
                'bin/linux-x64/libopenvr_api.so'}
    entries = record.get('build_inputs')
    if not isinstance(entries, list) or len(entries) != len(required):
        raise ValueError('VR provenance must contain exactly the required build inputs')
    found = {}
    for entry in entries:
        name, expected = entry.get('path'), entry.get('sha256')
        if not isinstance(name, str) or name not in required or name in found:
            raise ValueError('Invalid or duplicate VR build input')
        relative = PurePosixPath(name)
        if relative.is_absolute() or '..' in relative.parts or '\\' in name:
            raise ValueError('Unsafe VR build input path')
        path = (root / name).resolve(strict=True)
        if not path.is_relative_to(root) or not path.is_file():
            raise ValueError('VR build input escapes its source directory')
        if not isinstance(expected, str) or not re.fullmatch('[0-9a-f]{64}', expected):
            raise ValueError('Invalid VR build input hash')
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        if actual != expected:
            raise ValueError('VR build input changed since the native build: ' + name)
        found[name] = actual
    if found.keys() != required or record.get('host_source_sha256') != found['host.cpp']:
        raise ValueError('VR source hash is missing or inconsistent')
    for key, name in [('host_sha256', 'pitcrew-vr-host'), ('sdk_client_sha256', 'libopenvr_api.so')]:
        path = (root / 'bin/linux-x64' / name).resolve(strict=True)
        if not path.is_relative_to(root) or not path.is_file():
            raise ValueError('VR runtime artifact escapes its source directory')
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        if record.get(key) != actual:
            raise ValueError('VR artifact differs from its build provenance: ' + name)
    return {'success': True, 'build_inputs_verified': found, 'host_sha256': record['host_sha256'],
            'sdk_client_sha256': record['sdk_client_sha256']}


if __name__ == '__main__':
    try:
        print(json.dumps(verify(sys.argv[1]), indent=2))
    except (OSError, ValueError, TypeError, AttributeError, KeyError) as error:
        print('Native VR provenance verification failed: ' + str(error), file=sys.stderr)
        sys.exit(1)
