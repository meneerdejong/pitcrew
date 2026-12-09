#!/usr/bin/env bash
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install --no-install-recommends -y build-essential cmake ninja-build pkg-config \
  libasound2-dev libpulse-dev libpipewire-0.3-dev libudev-dev libusb-1.0-0-dev libdbus-1-dev
if ! id pitcrew >/dev/null 2>&1; then useradd --create-home --uid 10001 --shell /bin/bash pitcrew; fi
mkdir -p /work
chown pitcrew:pitcrew /work
