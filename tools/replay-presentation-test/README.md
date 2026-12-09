# Replay presentation checks

Run from `App` in Windows PowerShell:

```powershell
dotnet run --project tools\replay-presentation-test -c Debug
```

The offline checks exercise the actual queued speech settings, prefetch keys, interrupted-line delivery, and provider
requests against a local fake HTTP endpoint. They verify Fred's event-specific cadence without changing saved voice
settings, stop-generation boundaries, and the retrospective evidence rules for each coach. No model, API key, audio
device, game, or production service is used. A listening test with the selected voice is still required.
