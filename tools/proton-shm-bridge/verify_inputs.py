"""Reject a packaged bridge built from a different checked-in source.

This is a consistency record, not a signed provenance attestation.
"""
import hashlib
from pathlib import Path
import re
import sys


def verify(root):
    root = Path(root).resolve(strict=True)
    required = {'bridge.c', 'build.sh', 'bin/pitcrew-proton-bridge.exe'}
    lines = (root / 'runtime.sha256').read_text(encoding='ascii').splitlines()
    entries = {}
    for line in lines:
        match = re.fullmatch(r'([0-9a-f]{64})  (.+)', line)
        if not match or match[2] not in required or match[2] in entries:
            raise ValueError('Invalid or duplicate bridge build input')
        path = (root / match[2]).resolve(strict=True)
        if not path.is_relative_to(root) or not path.is_file():
            raise ValueError('Bridge build input escapes its source directory')
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        if actual != match[1]:
            raise ValueError('Bridge source or executable differs from its build record: ' + match[2])
        entries[match[2]] = actual
    if entries.keys() != required:
        raise ValueError('Bridge build record is incomplete')
    return entries


if __name__ == '__main__':
    try:
        verify(sys.argv[1])
        print('Proton bridge build inputs verified')
    except (OSError, ValueError, IndexError) as error:
        print('Proton bridge verification failed: ' + str(error), file=sys.stderr)
        sys.exit(1)
