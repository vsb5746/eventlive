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
Tests: `node --test tools/cloudflare/control-worker.test.mjs`.

Created 8 Dec 2026 in the new account (D-094; first made on 7 Dec in the old one): KV namespace `eventstudio-control`
(id `cd7e05aa38f946ed9ea40192f1c27315`), Worker `eventstudio-control` with bindings `CONTROL` (that KV) and text
`STUDIO_URL` = `https://live.pureheartevents.com.au`, custom domain `livesetup.pureheartevents.com.au`, and
`eventstudio-control.eventspureheart.workers.dev` for EventStudio's Settings (D-091). Added by the owner in the dashboard: text `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`,
`AZURE_SUBSCRIPTION_ID`, `AZURE_RESOURCE_GROUP`, `AZURE_VM_NAME`; secrets `AZURE_CLIENT_SECRET`, `CONTROL_KEY`.
When redeploying the code through the API, keep them: metadata `keep_bindings: ["secret_text", "plain_text"]`.
