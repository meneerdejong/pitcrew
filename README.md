# PitCrew

PitCrew is a free sim-racing companion: a driving coach (Jack), a race engineer and spotter (Carlo) and race commentary
(Fred), with telemetry, setups, leagues and voice chat, for Windows and Linux. Website: https://pitcrewdrive.nl

## Licence

PitCrew is free software: you can redistribute it and/or modify it under the terms of the **GNU General Public License,
version 3** (see [LICENSE](LICENSE)), as published by the Free Software Foundation. PitCrew is distributed in the hope that
it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
PARTICULAR PURPOSE. See the GNU General Public License for more details.

Copyright © 2026 Andre de Jong.

The components PitCrew is built with keep their own licences; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Building

- Windows app: `dotnet build PitCrew.sln -c Debug` (.NET 10 SDK). The app is `PitCrew.App`; `PitCrew.Core` and
  `PitCrew.Services` are shared with the Linux app (`PitCrew.Linux`, Avalonia).
- Self-checks: `powershell -ExecutionPolicy Bypass -File tools\run-checks.ps1`.
- Voice chat uses SIPSorcery 6.2.4 built from source in `vendor/SIPSorcery` (see its `README-PitCrew.md`).
- The livery painter's web source is in `tools/PaintBoothHelper/source` (see its README).
- Voices, speech models and the Linux package are prepared by the scripts under `tools/` (`tools/linux-desktop-test`).

The server (api.pitcrewdrive.nl) and the website are separate projects and are not part of this repository.
