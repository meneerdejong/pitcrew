# Linux talk-route checks

Run `dotnet run --project tools/linux-talk-route-test/LinuxTalkRouteTest.csproj -c Debug` from the App directory.
The final checks exercise the real `VoiceNoteService` button callback and stop before opening a file or microphone.

Known pre-existing limitation: the separate note button and the shared PTT input use the same unsynchronised
`VoiceNoteService._pressed` state. When both are held, releasing either one can end the recording even while the
other remains held. Simultaneous callbacks may also race. The talk-route checks do not validate real audio devices,
wake-word capture, Windows interaction or overlapping physical button presses.
