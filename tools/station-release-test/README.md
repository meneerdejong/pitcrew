# Windows overlay ownership regressions

Run on Windows from the App clone:

```powershell
dotnet run --project tools/station-release-test -- C:\path\to\a\new\evidence-directory
```

The fourteen checks exercise the actual `VrOverlayService` creation/ownership cleanup boundary with fake native-create/destroy callbacks. They never initialize OpenVR, create a visible overlay, start PitCrew or a game, open audio, install a keyboard hook, or acquire a wheel. Logs and synthetic PNG filenames stay under the supplied evidence directory. If no directory is supplied, a unique test-output directory beside the test executable is used.

They verify unique process/nonce/generation keys, refusal to adopt colliding handles, cleanup after partial creation, thumbnail-before-dashboard destruction, no double destroy after a native error, per-instance frame-file cleanup, disposed initialization refusal, and preservation of the existing parameterless constructor. This is software regression evidence; it does not prove tracking, headset visibility or a native Linux compositor.
