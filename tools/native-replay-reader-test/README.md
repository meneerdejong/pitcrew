# LMU and RaceRoom native replay readers

```powershell
dotnet run --project tools\native-replay-reader-test -c Debug
dotnet run --project tools\lmu-layout\test\LmuReaderTest -c Debug -- --parser-only
```

Offline native byte fixtures cover RaceRoom's explicit replay/paused/menu state, the complete scoring field, bounds and
layout-version rejection, and LMU standalone replays outside realtime (including finished cars and a spectator field
without a player slot). No game, audio device, network endpoint or production service is touched.

RaceRoom layouts are the official public-domain API 3.5, pinned to
`kwstudios-sweden/r3e-api` commit `29a3e9587d95edf70f6e32e40db317c6a9d0d5ef`. Driver offsets and stride are checked against
the map's own metadata. The map is accepted only after two identical copies; there is no native publication sequence.

Both games expose coherent fields suitable for Fred. Their current APIs do not identify the viewed camera independently
of player-only physics; technical replay analysis is therefore unavailable rather than attributed to the wrong car.
Replay elapsed time and absolute race countdown remain unknown pending validation against actual replay playback.
