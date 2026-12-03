# Cloud delivery on Cloudflare (D-065)

What EventStudio needs on Cloudflare, and how it was set up for Pure Heart Events (3 Dec 2026):

| Piece | Value |
|---|---|
| R2 bucket | `eventstudio-live`, location hint Oceania |
| Public media address | custom domain `live-media.mayilabel.com` on the bucket (TLS 1.2+) |
| CORS | `GET`, `HEAD` from `https://live.mayilabel.com` (the guest site) |
| Lifecycle | delete objects after 7 days; abort unfinished uploads after 1 day |
| Cache rule (zone `mayilabel.com`) | only `live-media.mayilabel.com` paths ending `.ts`: cache at Cloudflare's edge for 1 day, browsers follow the object's own `Cache-Control`. The playlist (`.m3u8`) and everything else on the domain are not affected |
| Upload Worker | `eventstudio-upload` (this folder's `upload-worker.js`), on `eventstudio-upload.vsb546.workers.dev` |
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
