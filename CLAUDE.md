# EventStudio — instructions for coding agents

- The spec is `docs/EventStudio-Requirements-and-Design.md`. Follow §0: build milestones in order (§15), reference
  requirement IDs (FR-/NFR-/SEC-) in commits and in comments for non-obvious logic.
- Record every ambiguity/deviation in `docs/DECISIONS.md` (next free D-number). Update `docs/CHANGELOG.md` and bump
  `<Version>` in `Directory.Build.props` for each release build.
- Do not build anything in §3.2 (out of scope) unless the owner asks.
- Package versions live only in `Directory.Packages.props` (central management, SEC-10).
- `TreatWarningsAsErrors` is on. Build: `dotnet build EventStudio.sln`. Test: `dotnet test --solution EventStudio.sln`.
  The WPF app compiles on Linux (EnableWindowsTargeting) but only runs on Windows.
- FFmpeg arguments are built only in `src/EventStudio.Media/Pipeline/PipelineBuilder.cs` (pure, unit-tested). Validate any
  new FFmpeg flag by actually running it (the Media integration tests use the test-pattern source).
- Guest web assets live in `/web` and are copied to `wwwroot`. No external CDNs, fonts or scripts (NFR-08, FR-WEB-09).
  Strict CSP: no inline scripts or styles.
- Admin features never go on the web server (SEC-01).
