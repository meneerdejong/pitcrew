# Third-party components

PitCrew is licensed under the GNU General Public License version 3 (`LICENSE`). It is built with the components below,
which keep their own licences. Each one is compatible with distribution under GPL-3.0; the licence texts are in the
packages named (NuGet cache, the release folders below, or the vendored source). Checked 9 December 2026.

## In the program (Windows and Linux)

| Component | Version | Licence | Where its licence text is |
|---|---|---|---|
| SIPSorcery (voice chat, WebRTC) | 6.2.4 + PitCrew fixes | BSD-3-Clause; parts Apache-2.0 (jitsi-srtp) | `vendor/SIPSorcery/LICENSE.md` |
| SIPSorceryMedia.Abstractions | 1.2.1 | BSD-3-Clause | NuGet package |
| Portable.BouncyCastle | 1.9.0 | MIT (Bouncy Castle licence) | NuGet package |
| DnsClient | 1.7.0 | Apache-2.0 | NuGet package |
| SIPSorcery.WebSocketSharp | 0.0.1 | MIT | NuGet package |
| Concentus (Opus) | 2.2.2 | BSD-3-Clause (Xiph.Org, Skype, Microsoft and others) | NuGet package `LICENSE` |
| sherpa-onnx (speech engine) | 1.13.8 | Apache-2.0 | NuGet package; `PitCrew.Linux/Licenses/sherpa-onnx-Apache-2.0.txt` |
| eSpeak NG (inside sherpa-onnx, for Piper voices) | — | GPL-3.0 | `Voices/espeak-ng-data/COPYING` |
| ONNX Runtime (inside sherpa-onnx) | — | MIT | sherpa-onnx package |
| SocketIOClient | 3.1.1 | MIT | NuGet package |
| Microsoft.Data.Sqlite | 10.0.4 | MIT | NuGet package |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.13 | Apache-2.0 | NuGet package |
| System.Data.SQLite.Core | 1.0.118 | Public domain (SQLite) | sqlite.org/copyright.html |
| NAudio / NAudio.Core | 2.2.1 | MIT | NuGet package |
| NLayer.NAudioSupport | 2.0.1 | MIT | NuGet package |
| OVRSharp | 1.2.0 | MIT | NuGet package |
| OpenVR | — | BSD-3-Clause | `tools/linux-vr/vendor/OpenVR-LICENSE.txt` |
| SharpDX.DirectInput | 4.2.0 | MIT | sharpdx.org/License.txt |
| SharpVectors.Wpf (Windows) | 1.8.4 | BSD-3-Clause | NuGet package |
| Microsoft.Web.WebView2 (Windows) | 1.0.4258.31 | BSD-3-Clause style (Microsoft) | NuGet package `LICENSE.txt` |
| System.Drawing.Common, System.Windows.Extensions, System.Security.Cryptography.ProtectedData | 8.0.0 | MIT | NuGet packages |
| Avalonia (Linux) | 12.1.x | MIT | NuGet packages |
| .NET runtime | 10 | MIT, with its third-party notices | the runtime pack's `LICENSE.TXT`, `THIRD-PARTY-NOTICES.TXT` |
| SDL2 (Linux) | — | zlib; HIDAPI BSD | `PitCrew.Linux/Licenses/SDL2*.txt` |
| Selawik font (Linux) | 1.01 | SIL Open Font Licence | `PitCrew.Linux/Licenses/Selawik*.txt` |
| RaceRoom shared-memory definitions | — | Public domain (Unlicense) | `PitCrew.Core/SharedMemory/RaceRoom/LICENSE.txt` |

## In the livery painter (PaintBooth web bundle)

| Component | Version | Licence |
|---|---|---|
| three.js | r170 | MIT (`PitCrew.Linux/Licenses/three-js-r170-MIT.txt`) |
| three-mesh-bvh | 0.8.x | MIT |
| ag-psd | 31.x | MIT |

## Shipped data, not part of the program

These are distributed beside the program (an aggregate, GPL-3.0 section 5) and keep their own terms:

| Data | Licence | Note |
|---|---|---|
| Supertonic 3 voices (`Voices/supertonic-3`) | code MIT; model BigScience Open RAIL-M | The model licence restricts some uses; they apply to whoever uses the voices (`LICENSE-MODEL.txt`). |
| Wake-word model (`Voices/wake-word`) | Apache-2.0 | sherpa-onnx KWS model |
| Silero VAD (`silero_vad.onnx`) | MIT | `PitCrew.Linux/Licenses/silero-vad-MIT.txt` |
| eSpeak NG data (`Voices/espeak-ng-data`) | GPL-3.0 | `COPYING` in that folder |
| PaintBooth demo car (`tools/PaintBoothHelper/web/demo`) | Game data from Automobilista 2 (Alpine A110 GT4 Evo), not GPL | Shown for display only; exporting or installing a livery needs the player's own game files. |

Piper and Whisper models are not shipped: the player downloads the ones they choose, each with its own licence.

## Open points

- SQLite's `extension-functions.c` (inside System.Data.SQLite) carries no licence statement; it is commonly treated as
  public domain.
