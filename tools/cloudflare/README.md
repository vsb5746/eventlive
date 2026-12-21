# Cloud delivery on Cloudflare (D-065)

What EventStudio needs on Cloudflare, and how it was set up for Pure Heart Events (3 Dec 2026; moved on 8 Dec 2026 to
the account "Eventspureheart's Account" `00008179058c73fc47aaccf2bbe1b124`, zone `pureheartevents.com.au`, D-094):

| Piece | Value |
|---|---|
| R2 bucket | `eventstudio-live`, location hint Oceania |
| Public media address | custom domain `live-media.pureheartevents.com.au` on the bucket (TLS 1.2+) |
| CORS | `GET`, `HEAD` from `https://live.pureheartevents.com.au` (the guest site) |
| Lifecycle | delete objects after 7 days; abort unfinished uploads after 1 day |
| Cache rule (zone `pureheartevents.com.au`) | only `live-media.pureheartevents.com.au` paths ending `.ts`: cache at Cloudflare's edge for 1 day, browsers follow the object's own `Cache-Control`. The playlist (`.m3u8`) and everything else on the domain are not affected |
| Upload Worker | `eventstudio-upload` (this folder's `upload-worker.js`), on `eventstudio-upload.eventspureheart.workers.dev` |
| Worker bindings | `MEDIA` → bucket `eventstudio-live`; secret `UPLOAD_KEY` (the key pasted into EventStudio Settings) |

The Worker only accepts `PUT /<32 hex>/index.m3u8` and `PUT /<32 hex>/seg_NNNNN.ts` with `Authorization: Bearer <key>`,
`DELETE /<32 hex>` (deletes that one event's folder when the event is deleted in EventStudio), and `GET /check` for
the Settings "Test connection" button. Nothing can be read or listed through it.

## Set it up again (another account or domain)

1. R2 → Create bucket (any name). Settings → Custom domain → add e.g. `live-media.<your domain>` (the domain must be
   on Cloudflare). Add a CORS rule for your guest site's `https://` origin (GET, HEAD), and a lifecycle rule
   (delete after 7 days).
2. Workers → Create → paste `upload-worker.js`. Bindings: R2 bucket as `MEDIA`; Variables → secret `UPLOAD_KEY` with
   a long random value (e.g. `openssl rand -hex 32`).
3. In EventStudio: Settings → Cloud delivery → the Worker's address, the bucket's custom domain, the key → Test → Save.

## Change the upload key

Set a new `UPLOAD_KEY` secret on the Worker, then paste the same value in EventStudio Settings → Cloud delivery → Save.

## Log copies (D-079, 6 Dec 2026)

A copy of EventStudio's log files, so problems can be reviewed without copying logs off the PC. Separate from the
video: nothing here is public.

| Piece | Value |
|---|---|
| R2 bucket | `eventstudio-logs`, location hint Oceania, **no public domain**, no CORS |
| Lifecycle | delete objects after 30 days (FR-OPS-01); abort unfinished uploads after 1 day |
| Logs Worker | `eventstudio-logs` (this folder's `logs-worker.js`), on `eventstudio-logs.eventspureheart.workers.dev` |
| Worker bindings | `LOGS` → bucket `eventstudio-logs`; secret `LOG_KEY` = **the same value as the upload key** |
| Objects | `<pc name>/app-YYYYMMDD.log.gz`, `<pc name>/crash-YYYYMMDD-HHMMSS.txt.gz` (whole file, gzipped) |

The Worker only accepts `PUT` of those names with `Authorization: Bearer <key>` and `GET /check`; nothing can be read or
listed through it. The files are read with the Cloudflare API (R2 → bucket → objects), i.e. with account access only.

Set up:
1. Workers → `eventstudio-logs` → Settings → Variables and Secrets → Add → type **Secret**, name `LOG_KEY`, value: the
   upload key from EventStudio Settings → Cloud delivery (the same value as `UPLOAD_KEY` on `eventstudio-upload`).
2. In EventStudio: Settings → Cloud delivery → **Log copies address** `https://eventstudio-logs.eventspureheart.workers.dev` →
   Test log copies → Save settings.

When the upload key changes, set `LOG_KEY` to the new value too. Redeploying the Worker's code keeps the secret
(`keep_bindings: ["secret_text"]`).

## Control page (D-090, 7 Dec 2026)

Turns the Azure Studio PC on and off from a phone and opens the host page: Worker `eventstudio-control`
(`control-worker.js`) on `livesetup.pureheartevents.com.au`, KV namespace `eventstudio-control` bound as `CONTROL`. Step-by-step
setup (Azure, Windows, Cloudflare, EventStudio): [docs/CONTROL-PAGE-SETUP.md](../../docs/CONTROL-PAGE-SETUP.md).
Tests: `node --test tools/cloudflare/control-worker.test.mjs`. The page's guided tour (D-138, 0.22.0) is in the same
file (`controlTour`); it reaches the page only after the Worker is redeployed. So does **Update now** (D-139, 0.23.0:
`/api/update`, the Studio tab's update card, and auto-off staying on while an update downloads or installs).

Created 8 Dec 2026 in the new account (D-094; first made on 7 Dec in the old one): KV namespace `eventstudio-control`
(id `cd7e05aa38f946ed9ea40192f1c27315`), Worker `eventstudio-control` with bindings `CONTROL` (that KV) and text
`STUDIO_URL` = `https://live.pureheartevents.com.au`, custom domain `livesetup.pureheartevents.com.au`, and
`eventstudio-control.eventspureheart.workers.dev` for EventStudio's Settings (D-091). Added by the owner in the dashboard: text `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`,
`AZURE_SUBSCRIPTION_ID`, `AZURE_RESOURCE_GROUP`, `AZURE_VM_NAME`; secrets `AZURE_CLIENT_SECRET`, `CONTROL_KEY`.
When redeploying the code through the API, keep them: metadata `keep_bindings: ["secret_text", "plain_text"]`.

## Guest site (D-117, 16 Dec 2026)

Guest pages, private links, PINs, chat, reactions and the viewer count on Cloudflare, so guests can open their link
and see the countdown or the replay page while the PC is off. The video still comes from the cloud copy (above) or
the PC. Design and reasons: [docs/proposals/guest-site-cloudflare.md](../../docs/proposals/guest-site-cloudflare.md).
Tests: `node --test tests/web/guest-worker.test.mjs` (also run by `dotnet test`).

| Piece | Value |
|---|---|
| Worker | `eventstudio-guest`, built from `guest-worker.js` by `node tools/cloudflare/build-guest-worker.mjs --fetch-hls` (writes `dist/guest-worker.js`, about 115 KB: one file with the guest page files inside; rebuild after any change in `/web/guest`, `/web/assets/guest*.js`, `room-socket.js` or `guest.css`). With `--fetch-hls` the video player (hls.js) is left out: the Worker fetches the same npm file once from jsDelivr (or unpkg), checks its SHA-256 against `/web/vendor/hls.js`, and keeps it in KV |
| Address | custom domain `watch.pureheartevents.com.au` (new; nothing existing changes) |
| KV namespace | `eventstudio-guest`, bound as `GUEST` (address → event, covers, business name, logo) |
| Durable Object | class `EventRoom` (SQLite storage, Workers Free), bound as `ROOMS`; migration tag `v1`, `new_sqlite_classes: ["EventRoom"]` |
| Secret | `PC_KEY` = **the same value as the upload key** (as `LOG_KEY`) |
| R2 CORS | bucket `eventstudio-live` must also allow origin `https://watch.pureheartevents.com.au` (GET, HEAD), or guests there fall back to the PC for the video |

Deployed on 16 Dec 2026 (step 1 done: KV id `4bc71998f08445eca055346770ff1258`, Durable Object namespace
`3b7a1148555e43f3a421d46da3edfebe`, workers.dev off; step 3 done: CORS origin added). Switching it on (each Cloudflare step changes the account, so only
with the owner's go-ahead):
1. Create the KV namespace, then upload the built Worker as an ES module with the bindings above and the migration,
   and add the custom domain `watch.pureheartevents.com.au`.
2. The owner adds the secret `PC_KEY` in the dashboard (Workers → `eventstudio-guest` → Settings → Variables and
   Secrets → type **Secret**).
3. Add the CORS origin to `eventstudio-live` (an existing bucket: needs the owner's approval).
4. In EventStudio: Settings → Cloud delivery → **Guest site address** `https://watch.pureheartevents.com.au` → Test
   guest site → Save settings. Events are published within seconds; new links and invites start with the new address;
   links sent before are redirected there by the PC while it is on.

To switch it off, empty the address in Settings: links point to the PC again (links sent with the new address stop
working while it is off). Redeploying the code keeps the secret (`keep_bindings: ["secret_text"]`).

## Deploy from GitHub (D-140, 21 Dec 2026)

GitHub → the repository → **Actions → Deploy Cloudflare Worker → Run workflow**: choose the Worker (control, guest,
upload, logs) and run. It deploys `main` with the same Wrangler files as below (tests and a dry run first; tick
"Dry run" to only check). For the control Worker it also checks that the bundled page loads in a browser (D-142). Once, before the first run, add two repository secrets (Settings → Secrets and variables →
Actions):
- `CLOUDFLARE_API_TOKEN`: Cloudflare dashboard → My Profile → API Tokens → Create Token → template **Edit Cloudflare
  Workers** → Account Resources: this account only; Zone Resources: `pureheartevents.com.au` only → Create.
- `CLOUDFLARE_ACCOUNT_ID`: the Account ID shown on the Workers & Pages overview page.

## Deploying with Wrangler (D-131, 16 Dec 2026)

Each Worker's settings are in `tools/cloudflare/wrangler/` (`upload.jsonc`, `logs.jsonc`, `control.jsonc`,
`guest.jsonc`): the code file, compatibility date, bindings with their ids, the custom domains, the control page's
schedule and its Durable Object migration. They match what is on the account. Secrets and the variables added in the
dashboard (`UPLOAD_KEY`, `LOG_KEY`, `PC_KEY`, `CONTROL_KEY`, the `AZURE_*` values) are **not** in these files:
`keep_vars: true` keeps the dashboard's variables on deploy, and Wrangler never removes secrets.

From the repository folder, signed in with `npx wrangler login` (check first with `--dry-run`, which changes nothing):

```
npx wrangler deploy -c tools/cloudflare/wrangler/upload.jsonc
npx wrangler deploy -c tools/cloudflare/wrangler/logs.jsonc
npx wrangler deploy -c tools/cloudflare/wrangler/control.jsonc
node tools/cloudflare/build-guest-worker.mjs --fetch-hls && npx wrangler deploy -c tools/cloudflare/wrangler/guest.jsonc
```

The control page's first deploy with this file adds the Durable Object `SignInGuard` (bound as `SIGN_IN`, migration
`v1`) that counts wrong PINs exactly (D-125); until then the Worker counts them in KV as before.

Checked on 16 Dec 2026 (read only): on the account, `UPLOAD_KEY` (`eventstudio-upload`) and `LOG_KEY`
(`eventstudio-logs`) are stored as **plain text** variables, not secrets, so their values show in the dashboard. The
owner should change each to type **Secret** (Settings → Variables and Secrets → edit → type Secret, same value).

Checks in the Workers runtime itself (workerd), in `tools/cloudflare/workerd-check/` (how to run each is at the top of
its file; they need wrangler's miniflare, and `guest-page.mjs` also Playwright):
- `run.mjs`: the guest room (SQL index, follow, retention alarm, PIN change) and the control page's `SignInGuard`
  (50 wrong PINs at once).
- `load.mjs` (D-137): one room with 200 guests: joins, everyone reacting at once and then as fast as allowed for 10 s,
  a chat burst, the PC's follow. 17 Dec 2026: 200 joined in 0.5 s; 200 reactions at once reached everyone in 0.8 s as one
  message each (before batching: 40,000 messages, 3.1 s of the room's time); with everyone tapping, a chat message was
  still answered in about 20 ms; the PC's follow 6–9 ms.
- `guest-page.mjs`: the guest page in a browser on the guest site: it joins its room and shows other guests' reactions.
