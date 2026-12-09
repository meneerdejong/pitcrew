# Smoke startup isolation fixture

`dotnet run --project tools/linux-smoke-isolation-test/SmokeIsolationTest.csproj -c Debug`

The fixture compiles the real early-startup isolation code and invokes it in child
processes with synthetic existing credentials/profile sentinels. It checks that
`--smoke-test` plus `--data-root` is rejected before environment or filesystem
changes and that an accepted smoke gets a new owner-only home, XDG data/config/
cache/state and log root while preserving XDG_RUNTIME_DIR. An existing synthetic
state sentinel is preserved, and an unset state variable is tested separately.
It also runs the real
exclusive report writer against existing files, directories and symlinks. It
launches neither PitCrew nor a browser. The actual graphical smoke and its exit
code when report writing fails remain separate.
