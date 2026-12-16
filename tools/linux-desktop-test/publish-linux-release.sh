#!/usr/bin/env bash
# Dry-run verifies a private snapshot with the independently pinned product key.
# No network is used without --apply or --rollback. See linux-release-verify/README.md.
set -euo pipefail
exec python3 "$(dirname "$0")/publish_linux_release.py" "$@"
