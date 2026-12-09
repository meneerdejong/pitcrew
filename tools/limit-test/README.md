# limit-test

The car's own limit (10 November 2026): what the coaches know about the car itself, apart from the driver.

    dotnet run --project tools/limit-test/LimitTest -c Debug

No game, no database, no network. It checks:

- **The set the app ships with** (`PitCrew.Core/Coaching/CarLimits/car_limits.json`, read by `CarLimits`): it loads, a car many
  drove has its own record, an unknown car falls back to its class, a GT3 has downforce and a Formula Vee has none, rally
  games are not in it.
- **A session's corners against the car** (`LimitUse`): a kind of corner is weak only when the driver is clearly closer to
  the car in another kind; one corner alone has to be further off (it may be a crest); a compression or a banking is held
  against the load on the tyres there; a kink in the next corner's braking zone and passes in traffic do not count; braking
  is judged on the real stops; "all of the car is used" needs the car's own record made by enough drivers.
- **Carlo's tyre window from where the car runs** (`TyreWindow.FromMeasured`): a road tyre that works at 45 degrees is not
  cold at 50, a formula tyre that works at 100 is not hot at 105.
- **Jack saying it** (`CornerCoach.Limit`): a made-up practice of nine laps on a lap with a slow, a medium and a fast corner;
  once a session, not again at the same share, progress when the share went up, the brakes when the corners are used, and
  nothing in qualifying, after four laps or with a record few drivers made.

- **The engine and where to shift** (`CarPower`, 11 November 2026): every shift point the night worked out is found again
  from the shipped file with the same ratios (all gear pairs of all cars); an engine past its best is shifted before the
  limiter and one that gains to the top is not; the ratios as driven (`DrivenRatios`: the median of the frames under drive);
  where the driver shifts (`ShiftWatch`: full throttle held, neutral between the gears looked through, no lifts, downshifts
  or pit lane); his shifting against the engine (`ShiftAdvice`: late or early only when it gives away 4% of the power and
  is 200 rpm off, never past 97% of the game's own maximum); and the four shapes of Carlo's answer (`ShiftPlan`).

The set itself is made by `Server/tools/archive/car_limits.py` from the archive (the night on Station runs it); copy
`Archive/derived/car-limits/car-limits.app.json` over `car_limits.json` to ship a newer one. To see what Jack makes of a
recorded session: `corner-coach-sim <session-id>` prints the car's record at the top and the verdict at the end; with
`--engine --warnings` it plays the session through the whole engine and shows the car's engine ("Engine: ...") and Carlo's
shift advice when there is any. The engine's wiring (HUD shift point, Carlo's answer and advice in a made-up practice) is
checked by `talkback-sim --engine`.
