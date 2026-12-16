# How we work on EventStudio

Working rules for anyone (person or coding agent) picking up this project, including a fresh chat. They come from
`CLAUDE.md`, the spec, and what the owner has asked for along the way. Read in this order:

1. `CLAUDE.md`: the short rules (loaded automatically by Claude Code).
2. **This file**: how the work is done day to day.
3. `docs/PLAN.md`: where the project stands and what is next.
4. `docs/DECISIONS.md`: why things are the way they are ("At a glance" at the top, then every decision D-001…).
5. `docs/EventStudio-Requirements-and-Design.md`: the spec (requirement IDs FR-/NFR-/SEC-).

---

## 0. Core principles (apply to every change)

The first four are the well-known rules for coding agents (from Andrej Karpathy's notes on where AI coding goes
wrong). The last two are the owner's own.

1. **Think before coding.**
   - Don't assume. If the request can mean two things, say so and ask, or pick one and say which.
   - Say what you're unsure of, and the trade-offs, before writing code rather than after.
   - If there's a simpler way than what was asked, say so.
2. **Simplicity first.**
   - Write the least code that solves the problem asked, nothing for "later".
   - No new options, layers or abstractions unless they're needed now.
   - If a reviewer would call it over-built, cut it down.
3. **Surgical changes: touch only what needs to change.**
   - Every changed line should trace back to the request.
   - Don't reformat, rename, "improve" or delete things in areas the request doesn't touch.
   - Clean up only what your own change left behind (unused code, imports).
   - Unrelated problems you notice: mention them, or put them in `docs/PLAN.md`. Don't fix them silently.
4. **Goal-driven execution: test and validate.**
   - Before starting, define what "done" means as checks you can run, for example "the camera menu opens on an
     844×390 screen, and Go live closes it".
   - Work until those checks pass, then run the wider suite.
   - Report what was verified and how. Report what wasn't, too (for example "not tried on a real iPhone").
5. **Tests cover every change** (owner's rule).
   - New behaviour gets new tests. Changed behaviour gets its existing tests updated in the same change.
   - Tests should go red if the behaviour breaks or slips back later: they flag regressions in future changes.
   - Keep them quick. Mocks and fakes are fine (the fake camera, fake Azure/PC/KV); no long real-time runs unless
     needed.
   - Where tests live: .NET tests in `tests/*`; Worker tests in `tools/cloudflare/*.test.mjs`; the Windows end to
     end test in `tests/E2E/phone.mjs`.
6. **Think about the whole project: no contradictions** (owner's rule).
   - Before suggesting or building something, check how it touches the other parts:
     - PC app, phone camera page, guest page;
     - cloud delivery, control page;
     - CI, installer, docs.
   - Check it against `docs/DECISIONS.md` and the spec too. A change must not quietly undo an earlier decision. If it
     has to, record a new decision that supersedes the old one, with the reason.
   - Proposals should name what else they affect and how that is kept working, for example "the Windows E2E taps
     must change too".
   - Keep docs, tests and code saying the same thing (CHANGELOG, OPERATOR-GUIDE, DECISIONS, PLAN).

---

## 1. The product and its addresses

**Pure Heart Event Live Management Studio** is the owner's brand. Use it wherever the company is named. The app's
working name is **EventStudio** (D-001).

| What | Address | Runs on |
|---|---|---|
| Guests watch, phone camera page | `https://live.pureheartevents.com.au` (`/e/…`, `/camera`) | EventStudio on the Azure Windows VM |
| Guests' video copies (cloud) | `https://live-media.pureheartevents.com.au` | R2 bucket `eventstudio-live` (D-065) |
| Upload from the PC to the cloud | `https://eventstudio-upload.eventspureheart.workers.dev` | Worker `eventstudio-upload` |
| Control page (phones) | `https://livesetup.pureheartevents.com.au` | Worker `eventstudio-control` + KV (D-090/D-092) |
| Control page (EventStudio Settings) | `https://eventstudio-control.eventspureheart.workers.dev` | same Worker (D-091: Bot Fight Mode) |
| Log copies | `https://eventstudio-logs.eventspureheart.workers.dev` → R2 bucket `eventstudio-logs`, private | Worker `eventstudio-logs` (D-079) |
| Guest site (deployed 16 Dec; on once the owner adds `PC_KEY` and sets it in Settings) | `https://watch.pureheartevents.com.au` (`/e/…`) | Worker `eventstudio-guest` + KV + Durable Object `EventRoom` (D-117) |

All of it is in the Cloudflare account "Eventspureheart's Account" (id `00008179058c73fc47aaccf2bbe1b124`), zone
`pureheartevents.com.au`, since 8 Dec 2026 (D-094). The zone's root and `www` records are the owner's website: leave them.

The PC's clock is Australian Eastern (+11:00 in summer); log times are in that zone.

## 2. Git, pull requests and releases

- Work on a branch named `claude/<topic>` cut from the latest `main`. **Never merge** unless the owner asks.
- If the branch's pull request was already merged, start a new branch from `main`. Force-push is not allowed.
- Commit and push before stopping. Check the push landed with `git ls-remote origin <branch>`.
- Commit messages name the requirement or decision IDs (FR-/NFR-/SEC-/D-). Comments do too, for non-obvious logic.
- No AI model names or IDs in commits, PRs or code.
- Open PRs with the REST API (`gh api repos/vsb5746/eventlive/pulls -f title=… -f head=… -f base=main -F body=@file`).
  Use a full link, `[vsb5746/eventlive#N](https://github.com/vsb5746/eventlive/pull/N)`, never a bare `#N`.
- **Every release build:**
  - bump `<Version>` in `Directory.Build.props`;
  - add a `docs/CHANGELOG.md` entry, written for the owner (plain words, what changes for them);
  - record each ambiguity or deviation in `docs/DECISIONS.md` under the next free D-number;
  - update `docs/OPERATOR-GUIDE.md` or `docs/SETUP-GUIDE.md` when what the owner does changes.
- CI (D-044/D-053/D-058):
  - `ci.yml` runs on every push: build and tests on Linux and Windows, with the shipped FFmpeg.
  - `windows-e2e.yml` and `installer.yml` run on PRs to `main`.
  - Docs-only changes run nothing.
  - `release.yml` on `main` publishes the installer as GitHub Release `v<Version>`. There are no Actions artifacts
    (D-052).

## 3. Code rules (from `CLAUDE.md`, kept here with the reasons)

- `dotnet build EventStudio.sln` / `dotnet test --solution EventStudio.sln`. `TreatWarningsAsErrors` is on.
- Package versions only in `Directory.Packages.props` (SEC-10).
- FFmpeg arguments only in `src/EventStudio.Media/Pipeline/PipelineBuilder.cs`. Validate any new flag by running it
  with the **shipped** FFmpeg, not the distro's.
- MediaMTX (phone WebRTC relay, D-050): the version is pinned in `tools/mediamtx/get-mediamtx.*`, and it is
  configured only in `src/EventStudio.Media/Phone/MediaMtxConfig.cs`. Run `PhonePipelineTests` before changing it.
- Guest and camera web files live in `/web`:
  - no external CDNs, fonts or scripts (NFR-08);
  - strict CSP, so no inline scripts or styles.
- Admin features never go on the PC's web server (SEC-01). The only exception is the control-key routes
  `/control/*` that the control Worker calls (D-092).
- Nothing from §3.2 (out of scope) unless the owner asks.

## 4. Testing: enough to be sure, without long runs

The owner's rule: *"Fix and validate, do not break it. Tests built reasonably, not consuming a lot of time."*

- Run the tests for the area you changed, then the full suite before pushing. To run one project:
  `dotnet test --project tests/EventStudio.Web.Tests`.
- Control Worker: `node --test tools/cloudflare/control-worker.test.mjs` (fakes for Azure, the PC and KV).
- Guest player and camera page decisions: `node --test tests/web/*.test.mjs` (also run by `dotnet test`, D-116). Keep
  new rules in `web/assets/guest-logic.js` / `camera-logic.js` with a test; tests stay out of `/web` (it is served).
- Web page changes (guest, camera, control page):
  - drive the page with Playwright on phone screens, both **844×390** (sideways) and **390×844** (upright);
  - use the fake camera (`--use-fake-device-for-media-stream`) and a small mock server;
  - check for script errors;
  - look at the screenshots yourself, then send the owner the useful ones.
- The Windows E2E (`tests/E2E/phone.mjs`) taps like a person: it shows the bar, opens the Controls menu, then taps
  the button. Keep it in step with the camera page.

## 5. Cloudflare: create new, never change what exists

- The owner's rule: *"Do not touch what currently exists. Only create new."* Read-only checks are fine.
  - Zone `pureheartevents.com.au`: leave the website's records (root, `www`, `_domainconnect`, `_dmarc`) and the
    zone's security settings alone. Only add new names.
  - Changing **our own** Workers' code is allowed when the owner wants it: `eventstudio-control`,
    `eventstudio-upload`, `eventstudio-logs`, and `eventstudio-guest` (D-117).
- Deploying the control Worker from a chat, with the Cloudflare connector:
  1. Its sandbox can't fetch GitHub, so split `tools/cloudflare/control-worker.js` into about 5 chunks. Put each
     chunk in KV `eventstudio-control` (id `cd7e05aa38f946ed9ea40192f1c27315`) as `deploy-chunk-N`, and check each chunk's SHA-256.
  2. Join the chunks and check the SHA-256 of the whole file.
  3. Upload with metadata `{ main_module: 'worker.js', compatibility_date: '2026-12-01', bindings: [CONTROL KV],
     keep_bindings: ['secret_text', 'plain_text'] }`. `keep_bindings` keeps the owner's Azure variables and keys.
  4. Delete the chunk keys, then confirm the bindings are still there.
- Details of every resource: `tools/cloudflare/README.md`.

## 6. Secrets

- Never ask for a secret in chat, never print one, and never commit one.
- The owner types keys straight into Cloudflare (Worker → Settings → Variables and Secrets, type **Secret**) or
  into EventStudio Settings.
- The local file holding the upload key is not to be read.
- Do not put the owner's email or other private details in requests to outside services.

## 7. Reading the owner's logs (D-079)

When the owner reports a problem, read the logs from R2 instead of asking for the file. Read only, nothing changes.

- Location: bucket `eventstudio-logs`, files named `<pc>/app-YYYYMMDD.log.gz` (the PC is `eventlive`).
- With the Cloudflare connector: list, then get, the objects; gunzip with `DecompressionStream('gzip')`.
- Filter for `[WRN]`/`[ERR]`, version starts, state changes, `Guest playback`, `health light`, `Cloud delivery`,
  then read the lines around each hit.
- Uploads lag behind the PC, so the newest test may not be there yet. Say so if it's missing.

Lines that look bad but are normal:

| Line | Meaning |
|---|---|
| `Failed reading RTSP data: Error number -10053` (before 0.18.7) or `Error during demuxing: Input/output error` (0.18.7+, D-110) right after `video connection closed by the phone: Stop camera pressed` | Someone pressed Stop camera; the PC waits for the phone and restarts by itself |
| `Phone page reported: info: browser-internal script error (details hidden by Safari…)` | Safari's own scripts, not ours (D-059) |
| `[hls @ …] packet … has duration 0. The segment duration may not be precise.` | Burst at stream start, harmless |
| `100 buffers queued … something may be wrong` right after a restart | Start-up burst, clears in a second |
| `FFmpeg exited without being asked to (code 0)` after the phone stopped | The input ended; self-healing takes over (D-035) |

Worth acting on:
- `Phone page reported: stall: no new video frames`
- `Could not write header`
- `Server returned 404 Not Found` while live
- repeated `Self-healing attempt` with no `Stream healed`
- `Non-monotonic DTS` from 0.18.7 on (sound and picture should no longer be re-timed, D-110)
- `… failed` lines from background work (`Stall check failed`, `Self-healing restart failed`, `Finishing the recording of … failed`, D-110)
- `Guest playback … stalled` above about 10% in several minutes in a row

## 8. Talking with the owner

- Plain language and short steps. When something needs doing in Azure, Cloudflare or Windows, give numbered clicks.
- Say what was tested and what wasn't. Never claim a real-phone result from a fake-camera run.
- Send screenshots of UI changes.
- When the owner reports an issue but asks only for an explanation, explain. Don't change code until asked.

## 9. Starting a new chat

Paste this first, then the request:

```
Continue on EventStudio. Read docs/INSTRUCTIONS.md and docs/PLAN.md first.
```

`docs/PLAN.md` holds the current state, so keep it up to date at the end of each piece of work.
