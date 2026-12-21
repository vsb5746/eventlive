# EventStudio — instructions for coding agents

- **Start here:** `docs/INSTRUCTIONS.md` (how we work, addresses, Cloudflare/secrets/log rules) and `docs/PLAN.md`
  (current state, what's waiting, next steps). Update `docs/PLAN.md` at the end of each piece of work.
- **Core principles** (details in `docs/INSTRUCTIONS.md` §0):
  1. Think before coding: state assumptions and trade-offs; ask when it's unclear.
  2. Simplicity first: the least code that solves the request.
  3. Surgical changes: touch only what the request needs; don't change unrelated areas.
  4. Goal-driven: define checks for "done", then test and validate until they pass.
  5. Every change has tests: add new ones, update affected ones, so regressions are flagged later.
  6. Think about the whole project: no contradictions with other parts, the spec or `docs/DECISIONS.md`.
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
- MediaMTX (phone camera WebRTC relay, D-050) is pinned in `tools/mediamtx/get-mediamtx.*` and configured only in
  `src/EventStudio.Media/Phone/MediaMtxConfig.cs`; run `PhonePipelineTests` before changing its version.
- Guest web assets live in `/web` and are copied to `wwwroot`. No external CDNs, fonts or scripts (NFR-08, FR-WEB-09).
  Strict CSP: no inline scripts or styles.
- Admin features never go on the web server (SEC-01).
- CI (D-044, D-053): `ci.yml` on every push (build + tests, Linux + Windows, with the shipped FFmpeg line — validate new
  FFmpeg flags against that version, not the distro's). `windows-e2e.yml` and `installer.yml` run on PRs to main (or
  manually); docs-only changes run nothing. `release.yml` on main builds the installer and publishes it as a GitHub
  Release `v<Version>` — no Actions artifacts (the free plan's artifact storage fills up, D-052). `deploy-worker.yml`
  (D-140) deploys a Cloudflare Worker from main, only when someone runs it by hand.
- Owner's logs (D-079): copies of the PC's logs are in the private R2 bucket `eventstudio-logs`
  (`<pc>/app-YYYYMMDD.log.gz`, gzipped, 30 days). Read them with the Cloudflare API (list/get objects) when the owner
  reports a problem, instead of asking for the log file. Read only; never change existing Cloudflare resources.
