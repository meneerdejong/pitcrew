# Linux real-race context checks

Run `dotnet run --project tools/linux-real-race-test/LinuxRealRaceTest.csproj -c Debug` from App. The fake HTTP handler answers in process and never contacts a real server. The checks cover context selection, previous-season fallback, language and profile cache separation, malformed data, and cancellation on both profile and session transitions. A local script stands in for Codex to check chat-history and cancellation behavior.

The tests exercise the context service, not a real AI model, game, microphone or voice playback. They do not prove the quality of a coach's generated answer.
