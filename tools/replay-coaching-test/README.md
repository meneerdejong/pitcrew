# Replay coaching checks

Run from `App` in Windows PowerShell:

```powershell
dotnet run --project tools\replay-coaching-test -c Debug
```

Synthetic frames for the nine requested games exercise the separate replay observers and the real `SessionHost` routing. They check
confirmed field overtakes, quiet initial/seek/finish baselines, camera changes, explicit pause and frozen pictures, speed
changes and lap-line timing, the rolling real-time AI budget, and measured retrospective wheel-lock analysis. The host
check deliberately has no recording store, corner learner, voice chat or live-context dependencies: replay must never
reach them.

The generic routing scenarios supply explicit synthetic capabilities; they do not establish that a particular game's
current native interface emits those capabilities. The installed RBR/NGP UDP provider emits no replay packets, so RBR
still needs an additional data source. Separate native parser tests live in `tools/ac-replay-test`,
`tools/native-replay-reader-test`, `tools/rally-reader-test`, and `tools/beamng-test`.

This is not validation against a running AMS2 replay or an audio device. Native shared memory has no explicit replay
position/speed contract. The clock estimates continuous picture time from the same cars' distance and speed; backwards
or large forward jumps start a new observation window. Absolute race duration/time remaining are deliberately unknown in
the replay commentary until the native countdown's meaning in real replays is established. All live records and learning
remain excluded. Jack and Carlo only analyse own-camera physics, after rolling wheel-speed calibration; Carlo's brake-bias
direction is a hypothesis after three separate observed braking zones. Readers may explicitly prove coherent focus
physics for another camera; otherwise the technical reviewers remain silent. The no-field path gives measured solo
commentary and supplied circuit background without inventing competitors, positions or weather. Native cursor, field
movement and anonymous picture-motion clocks have separate boundaries. Manual viewing never saves driving data.
