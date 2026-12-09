#!/usr/bin/env bash
# Keep package identity compatible with LinuxUpdateCheck and the managed-install prototype.
is_linux_release_version() {
  [[ "$1" =~ ^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$ ]]
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  [[ $# == 1 ]] && is_linux_release_version "$1"
fi
