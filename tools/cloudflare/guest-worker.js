// Pure Heart Event Live Management Studio — guest site on Cloudflare (D-117, docs/proposals/guest-site-cloudflare.md).
//
// Serves the guest pages (invite, countdown, player, replay, PIN), checks private links and PINs, and runs each
// event's chat, reactions and viewer count in a Durable Object ("room"), so guests can open their link while the
// Studio PC is off. EventStudio on the PC publishes each event here and follows its room (chat for moderation,
// viewers, the guests' players for the phone's health light). The video still comes from R2 (D-065).
//
// Bindings (Workers → Settings → Variables and Secrets / Bindings):
//   PC_KEY   secret: the cloud upload key from EventStudio Settings → Cloud delivery (as LOG_KEY, D-079).
//   GUEST    KV namespace: slug → event, covers, the business name and logo.
//   ROOMS    Durable Object namespace, class EventRoom (SQLite storage).
// The page files (/web) are put into this file by tools/cloudflare/build-guest-worker.mjs.
//
// Same rules as EventStudio's own guest server: private links (SEC-03, D-016: only token hashes leave the PC), PIN
// with 5 tries per 10 minutes then 10 minutes' wait (SEC-05), access cookie re-checked on every use so revoking a link
// locks it out (FR-EVT-04, D-018), strict CSP with nothing from elsewhere (NFR-08, SEC-07), chat rules FR-WEB-05 /
// FR-MOD-01…05 / SEC-06, viewer cap FR-WEB-08.

export const ASSETS = /*ASSETS*/{}/*ASSETS*/;

// The video player (hls.js, 390 KB) when it isn't inside this file (build-guest-worker.mjs --fetch-hls, to keep the
// upload small): the same file from the npm package, fetched once by this Worker, checked against the SHA-256 of
// /web/vendor/hls.js, and kept in KV. Guests' browsers still load it only from this site (NFR-08).
export const VENDOR = /*VENDOR*/null/*VENDOR*/;

const COOKIE_DAYS = 30, VIEWER_DAYS = 90, TICKET_HOURS = 12;
const PIN_FAILS = 5, PIN_WINDOW_MS = 10 * 60000, PIN_LOCK_MS = 10 * 60000;
const MAX_TEXT = 300, MAX_NAME = 40, MIN_POST_MS = 2000, RECENT = 200, REACTION_MS = 700;
const REACTIONS = ['heart', 'party', 'clap'];
// D-137: reactions go out together every 250 ms as counts ({heart: 3, clap: 1}): one message per guest per window
// instead of one per reaction (200 guests reacting at once were 40,000 messages and 3 s of the room's time).
const REACTION_FLUSH_MS = 250;
const PLAYER_STATES = ['loading', 'playing', 'holding', 'recovering', 'fallback', 'away'];
const SLOW_LOADING_MS = 8000, MAX_SESSIONS = 5000, MAX_COVER = 5 * 1024 * 1024;
// D-129: guests' data is kept as on the PC (RetentionService): chat, viewers and players' reports until the replay expires
// (PRIV-03), the address hash of a viewer 30 days after they were last seen (PRIV-01). Checked once a day by each room.
const RETENTION_CHECK_MS = 24 * 3600000, IP_DAYS = 30;
const TOKEN_LEN = 22;
const HEX32 = /^[0-9a-f]{32}$/;

export const CSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; " +
  "media-src 'self' blob:; connect-src 'self'; worker-src 'self' blob:; font-src 'self'; " +
  "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

// ---------------------------------------------------------------- the Worker

export default {
  async fetch(request, env) {
    try {
      const r = await route(request, env);
      return r.status === 101 ? r : withHeaders(r);
    } catch (err) {
      console.log('guest site error', err && err.stack || String(err));
      return withHeaders(new Response('Something went wrong. Please try again in a moment.', { status: 500 }));
    }
  },
};

async function route(request, env) {
  const url = new URL(request.url), path = url.pathname, method = request.method;
  if (path.startsWith('/pc/')) return pcApi(request, env, path);
  if (method === 'GET' && VENDOR && path === '/' + VENDOR.name && !ASSETS[VENDOR.name]) return vendor(env);
  if (method === 'GET' && (path.startsWith('/assets/') || path.startsWith('/vendor/hls.js/'))) return asset(path.slice(1));
  if (method === 'GET' && path === '/privacy') return asset('guest/privacy.html');
  if (method === 'GET' && path === '/brand/logo') return logo(env);

  let m = /^\/e\/([^/]+)$/.exec(path);
  if (m && method === 'GET') {
    const key = decodeURIComponent(m[1]), link = splitLink(key);
    if (link) {
      const room = await roomBySlug(env, link.slug);
      return room ? room.fetch(internal(request, 'link', { token: link.token, slug: link.slug })) : notFound();
    }
    const room = await roomBySlug(env, key);
    return room ? room.fetch(internal(request, 'page')) : notFound();
  }
  m = /^\/e\/([^/]+)\/(info|cover|event\.ics|pin|room)$/.exec(path);
  if (m) {
    const action = m[2] === 'event.ics' ? 'ics' : m[2];
    if ((action === 'pin') !== (method === 'POST') || (method !== 'GET' && method !== 'POST')) return notFound();
    const room = await roomBySlug(env, decodeURIComponent(m[1]));
    if (!room) return new Response('Not found', { status: 404 });
    return room.fetch(internal(request, action, {}, method === 'POST' ? (await request.text()).slice(0, 1000) : undefined));
  }
  return notFound();
}

/** PC → Worker (Bearer PC_KEY): publish events, covers, the brand; follow and moderate rooms. */
async function pcApi(request, env, path) {
  if (!(await authorised(request, env))) return new Response('Unauthorised', { status: 401 });
  const method = request.method;
  if (method === 'GET' && path === '/pc/check') return Response.json({ ok: true, version: 1 });
  if (method === 'PUT' && path === '/pc/brand') {
    const b = await request.json().catch(() => null);
    if (!b || typeof b !== 'object') return new Response('Bad request', { status: 400 });
    const old = (await env.GUEST.get('brand', 'json')) || {};
    await env.GUEST.put('brand', JSON.stringify({ businessName: str(b.businessName, 100) || null, hasLogo: !!old.hasLogo }));
    return new Response(null, { status: 204 });
  }
  if (path === '/pc/brand/logo' && (method === 'PUT' || method === 'DELETE')) {
    const brand = (await env.GUEST.get('brand', 'json')) || {};
    if (method === 'DELETE') {
      await env.GUEST.delete('logo');
      brand.hasLogo = false;
    } else {
      const bytes = await imageBody(request);
      if (!bytes) return new Response('Bad image', { status: 413 });
      await env.GUEST.put('logo', bytes, { metadata: { type: imageType(request) } });
      brand.hasLogo = true;
    }
    await env.GUEST.put('brand', JSON.stringify(brand));
    return new Response(null, { status: 204 });
  }
  // D-127 (review 2026-12-16, D4): the events this site holds, so the PC can delete those it no longer has (also after a
  // restart, or while the guest site was off). From KV: the address of each event, and covers.
  if (method === 'GET' && path === '/pc/events') return Response.json({ ids: await publishedIds(env) });
  const m = /^\/pc\/events\/([0-9a-f]{32})(?:\/(cover|room|chat|delete|pin|mute))?$/.exec(path);
  if (!m) return new Response('Not found', { status: 404 });
  const id = m[1], part = m[2];
  const room = env.ROOMS.get(env.ROOMS.idFromName(id));

  if (!part && method === 'PUT') {
    const snap = await request.json().catch(() => null);
    if (!validSnapshot(snap, id)) return new Response('Bad event', { status: 400 });
    const r = await room.fetch(internal(request, 'pc-put', {}, JSON.stringify(snap)));
    if (!r.ok) return r;
    const { oldSlug } = await r.json();
    if (oldSlug !== snap.slug) {
      if (oldSlug && (await env.GUEST.get('slug:' + oldSlug)) === id) await env.GUEST.delete('slug:' + oldSlug);
      await env.GUEST.put('slug:' + snap.slug, id);
    }
    return new Response(null, { status: 204 });
  }
  if (!part && method === 'DELETE') {
    const r = await room.fetch(internal(request, 'pc-delete'));
    const { slug } = await r.json();
    if (slug && (await env.GUEST.get('slug:' + slug)) === id) await env.GUEST.delete('slug:' + slug);
    await env.GUEST.delete('cover:' + id);
    return new Response(null, { status: 204 });
  }
  if (part === 'cover' && method === 'PUT') {
    const bytes = await imageBody(request);
    if (!bytes) return new Response('Bad image', { status: 413 });
    await env.GUEST.put('cover:' + id, bytes, { metadata: { type: imageType(request) } });
    return new Response(null, { status: 204 });
  }
  if (part === 'cover' && method === 'DELETE') {
    await env.GUEST.delete('cover:' + id);
    return new Response(null, { status: 204 });
  }
  if (part === 'room' && method === 'GET') return room.fetch(internal(request, 'pc-room'));
  if ((part === 'chat' || part === 'delete' || part === 'pin' || part === 'mute') && method === 'POST') {
    return room.fetch(internal(request, part === 'delete' ? 'pc-remove' : 'pc-' + part, {}, await request.text()));
  }
  return new Response('Not found', { status: 404 });
}

/** D-127: ids of the events with an address (slug) or a cover in KV. */
async function publishedIds(env) {
  const ids = new Set();
  for (const prefix of ['slug:', 'cover:']) {
    let cursor;
    do {
      const page = await env.GUEST.list({ prefix, cursor });
      for (const k of page.keys) {
        const id = prefix === 'cover:' ? k.name.slice(prefix.length) : await env.GUEST.get(k.name);
        if (id && HEX32.test(id)) ids.add(id);
      }
      cursor = page.list_complete ? undefined : page.cursor;
    } while (cursor);
  }
  return [...ids].sort();
}

async function roomBySlug(env, slug) {
  if (!slug || slug.length > 64) return null;
  const id = await env.GUEST.get('slug:' + slug);
  return id && HEX32.test(id) ? env.ROOMS.get(env.ROOMS.idFromName(id)) : null;
}

/** The request as passed to the room: the original (cookies, upgrade, body) plus what to do. */
function internal(request, action, extra = {}, body) {
  const headers = new Headers(request.headers);
  headers.set('X-Room-Action', action);
  for (const [k, v] of Object.entries(extra)) headers.set('X-Room-' + k, v);
  // redirect 'manual': the room's own redirect (a link → /e/{slug}) goes back to the guest; by default the stub's fetch
  // follows it itself, back into the room, until "Too many redirects" (found in the first real test, 16 Dec).
  const init = { method: body !== undefined ? 'POST' : request.method, headers, redirect: 'manual' };
  if (body !== undefined) init.body = body;
  return new Request(request.url, init);
}

async function logo(env) {
  const v = await env.GUEST.getWithMetadata('logo', 'arrayBuffer');
  if (!v || !v.value) return new Response('Not found', { status: 404 });
  return new Response(v.value, { headers: { 'Content-Type': v.metadata && v.metadata.type || 'image/jpeg', 'Cache-Control': 'public, max-age=300' } });
}

async function imageBody(request) {
  const length = Number(request.headers.get('Content-Length') || '0');
  if (length > MAX_COVER) return null;
  const bytes = await request.arrayBuffer();
  return bytes.byteLength > 0 && bytes.byteLength <= MAX_COVER ? bytes : null;
}
function imageType(request) {
  const t = (request.headers.get('Content-Type') || '').toLowerCase();
  return t === 'image/png' || t === 'image/webp' ? t : 'image/jpeg';
}

// ---------------------------------------------------------------- pages and headers

const TYPES = { html: 'text/html; charset=utf-8', js: 'text/javascript; charset=utf-8', css: 'text/css; charset=utf-8',
  png: 'image/png', svg: 'image/svg+xml', json: 'application/json', webmanifest: 'application/manifest+json' };

export function asset(name, status = 200) {
  const a = ASSETS[name];
  if (!a) return new Response('Not found', { status: 404 });
  const body = a.b64 ? Uint8Array.from(atob(a.b64), (c) => c.charCodeAt(0)) : a.text;
  const ext = name.slice(name.lastIndexOf('.') + 1);
  return new Response(body, { status, headers: { 'Content-Type': TYPES[ext] || 'application/octet-stream',
    'Cache-Control': ext === 'html' ? 'no-store' : 'public, max-age=300' } });
}
async function vendor(env) {
  const key = 'vendor:' + VENDOR.sha256;
  let bytes = await env.GUEST.get(key, 'arrayBuffer');
  if (!bytes) {
    for (const url of VENDOR.urls) {
      try {
        const r = await fetch(url);
        if (!r.ok) continue;
        const body = await r.arrayBuffer();
        if (toHex(await crypto.subtle.digest('SHA-256', body)) !== VENDOR.sha256) { console.log('vendor file mismatch', url); continue; }
        await env.GUEST.put(key, body);
        bytes = body;
        break;
      } catch (err) { console.log('vendor file fetch failed', url, String(err)); }
    }
  }
  if (!bytes) return new Response('The video player is not available right now. Please try again in a minute.', { status: 503 });
  return new Response(bytes, { headers: { 'Content-Type': TYPES.js, 'Cache-Control': 'public, max-age=86400' } });
}

function notFound() { return asset('guest/notfound.html', 404); }

function withHeaders(response) {
  const r = new Response(response.body, response);
  const h = r.headers;
  if (!h.has('Content-Security-Policy')) h.set('Content-Security-Policy', CSP);
  h.set('X-Frame-Options', 'DENY');
  h.set('X-Content-Type-Options', 'nosniff');
  if (!h.has('Referrer-Policy')) h.set('Referrer-Policy', 'no-referrer');
  h.set('Permissions-Policy', 'camera=(), microphone=(), geolocation=()');
  return r;
}

/** D-065: the guest page may also load video from the cloud copy and the PC (fallback), and nothing else. */
export function cspFor(origins) {
  const list = [...new Set(origins.filter(Boolean))].join(' ');
  return list ? CSP.replace("media-src 'self' blob:;", `media-src 'self' blob: ${list};`).replace("connect-src 'self';", `connect-src 'self' ${list};`) : CSP;
}

// ---------------------------------------------------------------- helpers

const enc = new TextEncoder();

export function b64url(bytes) {
  let s = '';
  for (const b of new Uint8Array(bytes)) s += String.fromCharCode(b);
  return btoa(s).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');
}
export function fromB64url(s) {
  const b = s.replace(/-/g, '+').replace(/_/g, '/');
  return Uint8Array.from(atob(b + '='.repeat((4 - b.length % 4) % 4)), (c) => c.charCodeAt(0));
}
function hexBytes(hex) { return Uint8Array.from(hex.match(/../g), (h) => parseInt(h, 16)); }
function toHex(bytes) { return [...new Uint8Array(bytes)].map((b) => b.toString(16).padStart(2, '0')).join(''); }

async function hmac(keyBytes, data) {
  const key = await crypto.subtle.importKey('raw', keyBytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return new Uint8Array(await crypto.subtle.sign('HMAC', key, typeof data === 'string' ? enc.encode(data) : data));
}
/** A key for one purpose, from PC_KEY. The PC derives the same: HMAC-SHA256(UTF-8 key, UTF-8 purpose). */
export function purposeKey(pcKey, purpose) { return hmac(enc.encode(pcKey), purpose); }
async function sha256Hex(text) { return toHex(await crypto.subtle.digest('SHA-256', enc.encode(text))); }
function sameBytes(a, b) {
  if (a.length !== b.length) return false;
  let d = 0;
  for (let k = 0; k < a.length; k++) d |= a[k] ^ b[k];
  return d === 0;
}

async function authorised(request, env) {
  const header = request.headers.get('Authorization') || '';
  if (!env.PC_KEY || !header.startsWith('Bearer ')) return false;
  const [a, b] = await Promise.all([crypto.subtle.digest('SHA-256', enc.encode(header.slice(7))), crypto.subtle.digest('SHA-256', enc.encode(env.PC_KEY))]);
  return sameBytes(new Uint8Array(a), new Uint8Array(b));
}

/** "{slug}-{token}" (Tokens.TrySplitLink on the PC). */
export function splitLink(s) {
  const n = s.length;
  if (n < TOKEN_LEN + 2 || s[n - TOKEN_LEN - 1] !== '-') return null;
  const token = s.slice(n - TOKEN_LEN);
  if (!/^[A-Za-z0-9_-]{22}$/.test(token)) return null;
  const slug = s.slice(0, n - TOKEN_LEN - 1);
  return slug ? { slug, token } : null;
}

function str(v, max) { return typeof v === 'string' ? v.slice(0, max) : null; }

function cookies(request) {
  const out = {};
  for (const part of (request.headers.get('Cookie') || '').split(';')) {
    const k = part.indexOf('=');
    if (k > 0) out[part.slice(0, k).trim()] = part.slice(k + 1).trim();
  }
  return out;
}

export function validSnapshot(s, id) {
  return !!s && typeof s === 'object' && s.id === id && typeof s.slug === 'string' && /^[a-z0-9-]{1,64}$/.test(s.slug) &&
    typeof s.title === 'string' && typeof s.state === 'string' && Array.isArray(s.access) &&
    s.access.every((a) => a && HEX32.test(a.id) && /^[0-9a-f]{64}$/.test(a.tokenHash || ''));
}

// ---------------------------------------------------------------- rules shared with the PC

/** What the guest page shows (GuestAccessService.GuestState). */
export function guestState(s, now) {
  switch (s.state) {
    case 'Draft': case 'Scheduled': return 'before';
    case 'Live': return 'live';
    case 'Paused': return 'paused';
    case 'Ended': case 'Archived': return s.replayUntil && Date.parse(s.replayUntil) > now ? 'replay' : 'ended';
    default: return 'gone';
  }
}
function onAir(s) { return s.state === 'Live' || s.state === 'Paused'; }

/** ChatService.CleanName. */
export function cleanName(name) {
  if (typeof name !== 'string' || !name.trim()) return null;
  // eslint-disable-next-line no-control-regex
  let n = name.trim().replace(/\s+/g, ' ').replace(/[\u0000-\u001f\u007f-\u009f]/g, '');
  if (n.length > MAX_NAME) n = n.slice(0, MAX_NAME);
  return n.length ? n : null;
}
/** ChatService.CleanText. */
export function cleanText(text) {
  if (typeof text !== 'string' || !text.trim()) return null;
  // eslint-disable-next-line no-control-regex
  let t = text.trim().replace(/[\u0000-\u0009\u000b-\u001f\u007f-\u009f]/g, '').replace(/\n{3,}/g, '\n\n');
  return t.length ? t : null;
}
/** ChatService.Mask (FR-MOD-03): whole words, any case; each letter becomes '*'. */
export function mask(text, words) {
  for (const w of (words || []).map((x) => String(x).trim()).filter(Boolean)) {
    const re = new RegExp('(?<![\\p{L}\\p{N}])' + w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '(?![\\p{L}\\p{N}])', 'giu');
    text = text.replace(re, (m) => '*'.repeat(m.length));
  }
  return text;
}

/** Calendar.Build (FR-WEB-02 "Add to calendar", RFC 5545). */
export function calendar(s, url, organiser, now) {
  const T = (ms) => new Date(ms).toISOString().replace(/[-:]/g, '').replace(/\.\d{3}/, '');
  const esc = (v) => v.replace(/\\/g, '\\\\').replace(/;/g, '\\;').replace(/,/g, '\\,').replace(/\r/g, '').replace(/\n/g, '\\n');
  const start = Date.parse(s.startsAtUtc);
  const desc = 'Watch live: ' + url + (s.hostMessage && s.hostMessage.trim() ? '\n\n' + s.hostMessage : '');
  const lines = ['BEGIN:VCALENDAR', 'VERSION:2.0', 'PRODID:-//EventStudio//EN', 'CALSCALE:GREGORIAN', 'METHOD:PUBLISH', 'BEGIN:VEVENT',
    `UID:${s.id}@eventstudio`, `DTSTAMP:${T(now)}`, `DTSTART:${T(start)}`, `DTEND:${T(start + (s.durationMin || 0) * 60000)}`,
    `SUMMARY:${esc(s.title + ' (live stream)')}`, `DESCRIPTION:${esc(desc)}`, `URL:${url}`];
  if (organiser && organiser.trim()) lines.push(`ORGANIZER;CN=${esc(organiser)}:mailto:noreply@invalid`);
  lines.push('BEGIN:VALARM', 'TRIGGER:-PT15M', 'ACTION:DISPLAY', 'DESCRIPTION:Starting soon', 'END:VALARM', 'END:VEVENT', 'END:VCALENDAR');
  let out = '';
  for (const line of lines) {
    if (enc.encode(line).length <= 75) { out += line + '\r\n'; continue; }
    let cur = '', len = 0;
    for (const ch of line) {
      const n = enc.encode(ch).length;
      if (len + n > 74) { out += cur + '\r\n '; cur = ''; len = 1; }
      cur += ch; len += n;
    }
    out += cur + '\r\n';
  }
  return out;
}

/** PinHasher.Verify: "pbkdf2-sha256$iterations$salt$hash" (standard base64). */
export async function verifyPin(pin, stored) {
  const p = String(stored || '').split('$');
  if (p.length !== 4 || p[0] !== 'pbkdf2-sha256' || !/^\d+$/.test(p[1]) || !/^\d{4,8}$/.test(String(pin))) return false;
  const salt = Uint8Array.from(atob(p[2]), (c) => c.charCodeAt(0)), expected = Uint8Array.from(atob(p[3]), (c) => c.charCodeAt(0));
  const key = await crypto.subtle.importKey('raw', enc.encode(String(pin)), 'PBKDF2', false, ['deriveBits']);
  const bits = new Uint8Array(await crypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations: Number(p[1]) }, key, expected.length * 8));
  return sameBytes(bits, expected);
}

/**
 * The guest's access cookie (as AccessCookie on the PC, D-018, D-124): event, link, version 2, expiry, PIN stamp (8 bytes,
 * all zero when no PIN was entered), HMAC. Cookies from before D-124 (57 bytes, a "PIN ok" byte) are still read, but
 * their "PIN ok" can't say which PIN, so a link with a PIN asks again.
 */
export async function protectCookie(key, eventId, accessId, pinStamp, expiresMs) {
  const buf = new Uint8Array(16 + 16 + 1 + 8 + 8 + 16);
  buf.set(hexBytes(eventId), 0);
  buf.set(hexBytes(accessId), 16);
  buf[32] = 2;
  new DataView(buf.buffer).setBigInt64(33, BigInt(Math.floor(expiresMs / 1000)));
  if (pinStamp && pinStamp.length === 8) buf.set(pinStamp, 41);
  buf.set((await hmac(key, buf.subarray(0, 49))).subarray(0, 16), 49);
  return b64url(buf);
}
export async function unprotectCookie(key, value, eventId, now) {
  if (!value || value.length > 100) return null;
  let buf;
  try { buf = fromB64url(value); } catch { return null; }
  const length = buf.length - 16;
  if (length !== 49 && length !== 41) return null;
  const mac = (await hmac(key, buf.subarray(0, length))).subarray(0, 16);
  if (!sameBytes(mac, buf.subarray(length))) return null;
  if (length === 49 && buf[32] !== 2) return null;
  const expires = Number(new DataView(buf.buffer, buf.byteOffset).getBigInt64(33)) * 1000;
  if (toHex(buf.subarray(0, 16)) !== eventId || expires < now) return null;
  const stamp = length === 49 && buf.subarray(41, 49).some((b) => b !== 0) ? buf.slice(41, 49) : null;
  return { accessId: toHex(buf.subarray(16, 32)), pinStamp: stamp };
}

/** D-124: which PIN a guest entered: HMAC-SHA256(cookie key, "pin|" + the PIN's stored hash), first 8 bytes, never all zero. */
export async function pinStamp(key, pinHash) {
  const stamp = (await hmac(key, enc.encode('pin|' + pinHash))).slice(0, 8);
  if (stamp.every((b) => b === 0)) stamp[0] = 1;
  return stamp;
}

/** D-124: the cookie's PIN is the link's PIN now (a PIN added or changed later doesn't match). */
export async function pinMatches(key, cookie, pinHash) {
  return !!(cookie && cookie.pinStamp && pinHash && sameBytes(cookie.pinStamp, await pinStamp(key, pinHash)));
}

/**
 * The PC fallback's ticket (D-117): the guest has no PC cookie, so the PC's video address carries this instead.
 * base64url(event id 16 bytes | expiry seconds, 8 bytes big-endian | HMAC-SHA256(key "media-ticket")[0..16]).
 */
export async function mediaTicket(pcKey, eventId, expiresMs) {
  const buf = new Uint8Array(40);
  buf.set(hexBytes(eventId), 0);
  new DataView(buf.buffer).setBigInt64(16, BigInt(Math.floor(expiresMs / 1000)));
  buf.set((await hmac(await purposeKey(pcKey, 'media-ticket'), buf.subarray(0, 24))).subarray(0, 16), 24);
  return b64url(buf);
}

/** GuestPlaybackTracker.Measure's checks (D-088). */
export function validBeacon(b) {
  const inRange = (v, max) => typeof v === 'number' && isFinite(v) && v >= 0 && v <= max;
  const int = (v) => Number.isInteger(v);
  if (!b || typeof b !== 'object' || typeof b.session !== 'string' || !/^[0-9a-f]{16}$/.test(b.session)) return false;
  if (!int(b.stalls) || b.stalls < 0 || b.stalls > 100000 || !inRange(b.stalledS, 172800) || !inRange(b.watchedS, 172800)) return false;
  if (b.firstFrameMs != null && !inRange(b.firstFrameMs, 600000)) return false;
  if (b.source !== 'cloud' && b.source !== 'pc' || b.player !== 'native' && b.player !== 'hlsjs') return false;
  if (b.fallbacks != null && (!int(b.fallbacks) || b.fallbacks < 0 || b.fallbacks > 10000)) return false;
  if (b.fallbackWhy != null && (typeof b.fallbackWhy !== 'string' || !/^[A-Za-z0-9:_-]{1,60}$/.test(b.fallbackWhy))) return false;
  if (b.quality != null && (!int(b.quality) || b.quality < 1 || b.quality > 4320)) return false;
  if (b.picked != null && (!int(b.picked) || b.picked < 0 || b.picked > 4320)) return false;
  if (b.behindS != null && !inRange(b.behindS, 600)) return false; // D-123
  return true;
}

function uaFamily(ua) {
  return /SamsungBrowser/.test(ua) ? 'Samsung Internet' : /Edg\//.test(ua) ? 'Edge' : /Firefox\//.test(ua) ? 'Firefox'
    : /Chrome\/|CriOS\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'Other';
}

// ---------------------------------------------------------------- the room (one per event)

/**
 * One event: its published details, chat, viewers and live guests. Storage: the Durable Object's own storage.
 *   snap               the event as the PC published it last
 *   seq, peak, pinned  last message number, most viewers at once, the pinned message
 *   m:<12 digits>      chat messages {id, viewer, author, text, at, host, deleted}
 *   v:<viewer id>      viewers {id, name, muted, first, last, watchS, ip, ua, lastPost, updated}
 *   b:<session>        players' measurements {beacon, updated} (D-088)
 *   p:<ip hash>        wrong PINs {fails: [ms], lockedUntil}
 *   bcount             how many b: there are (D-129: counted, not listed, when a new player reports)
 *   SQL table changed  (key, updated) of every v: and b:, indexed by updated: the PC's follow reads only what changed
 *                      (D-129); an alarm once a day removes what the retention rules say (PRIV-01/03).
 * Guests' pages connect with a WebSocket (hibernation: the room sleeps between messages). Each socket's attachment:
 *   {viewer, access, ip, ua, joined, full, since, name, state, stateAt, lastReaction}
 */
export class EventRoom {
  constructor(ctx, env) {
    this.ctx = ctx;
    this.env = env;
    this.storage = ctx.storage;
    this.now = () => Date.now();
    if (globalThis.WebSocketRequestResponsePair && ctx.setWebSocketAutoResponse) {
      ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair('ping', 'pong'));
    }
  }

  async snap() {
    if (this._snap === undefined) this._snap = (await this.storage.get('snap')) || null;
    return this._snap;
  }
  async key(purpose) { return purposeKey(this.env.PC_KEY, purpose); }

  async fetch(request) {
    const action = request.headers.get('X-Room-Action');
    const s = await this.snap();
    if (action && action.startsWith('pc-')) return this.pc(action, request, s);
    if (!s || s.state === 'Deleted') return action === 'page' || action === 'link' ? notFound() : new Response('Not found', { status: 404 });
    switch (action) {
      case 'link': return this.link(request, s);
      case 'page': return this.page(request, s);
      case 'info': return this.info(request, s);
      case 'pin': return this.pin(request, s);
      case 'cover': return this.cover(request, s);
      case 'ics': return this.ics(request, s);
      case 'room': return this.upgrade(request, s);
      default: return new Response('Not found', { status: 404 });
    }
  }

  // ---- access (SEC-03/04/05)

  /** Granted / NeedsPin / None for this request's cookie, with the link it came from. */
  async access(request, s) {
    const key = await this.key('guest-cookie');
    const c = await unprotectCookie(key, cookies(request)['es_' + s.id], s.id, this.now());
    if (!c) return { decision: 'none' };
    const a = s.access.find((x) => x.id === c.accessId && !x.revoked && (x.kind || 'View') === 'View');
    if (!a) return { decision: 'none' };
    // D-124: the PIN the guest entered must be the link's PIN now.
    return { decision: a.pinHash && !(await pinMatches(key, c, a.pinHash)) ? 'pin' : 'granted', access: a };
  }

  /** `pinHash`: the PIN the guest entered (null: none). */
  async setCookie(headers, s, accessId, pinHash) {
    const expires = this.now() + COOKIE_DAYS * 86400000, key = await this.key('guest-cookie');
    const value = await protectCookie(key, s.id, accessId, pinHash ? await pinStamp(key, pinHash) : null, expires);
    headers.append('Set-Cookie', `es_${s.id}=${value}; Path=/; Expires=${new Date(expires).toUTCString()}; HttpOnly; Secure; SameSite=Lax`);
  }
  viewerCookie(headers, request, s) {
    if (cookies(request)['esv_' + s.id]) return;
    const id = b64url(crypto.getRandomValues(new Uint8Array(12)));
    headers.append('Set-Cookie', `esv_${s.id}=${id}; Path=/; Expires=${new Date(this.now() + VIEWER_DAYS * 86400000).toUTCString()}; HttpOnly; Secure; SameSite=Lax`);
  }

  async link(request, s) {
    const hash = await sha256Hex(request.headers.get('X-Room-token') || '');
    const a = s.access.find((x) => !x.revoked && (x.kind || 'View') === 'View' && sameBytes(enc.encode(x.tokenHash), enc.encode(hash)));
    if (!a) return this.page(request, s); // not a valid link: as /e/{slug} (the cookie may still be good)
    const existing = await this.access(request, s);
    // Opening the link again keeps the PIN the guest entered, if it is still this link's PIN (D-124).
    const entered = a.pinHash && existing.access && existing.access.id === a.id && existing.decision === 'granted' ? a.pinHash : null;
    const headers = new Headers({ Location: '/e/' + s.slug, 'Cache-Control': 'no-store' });
    await this.setCookie(headers, s, a.id, entered);
    this.viewerCookie(headers, request, s);
    return new Response(null, { status: 302, headers });
  }

  async page(request, s) {
    if ((await this.access(request, s)).decision === 'none') return notFound();
    const r = asset('guest/event.html');
    const headers = new Headers(r.headers);
    headers.set('Content-Security-Policy', cspFor([origin(s.cloudMediaUrl), origin(s.pcMediaUrl)]));
    this.viewerCookie(headers, request, s);
    return new Response(r.body, { status: 200, headers });
  }

  async info(request, s) {
    const a = await this.access(request, s);
    const noStore = { 'Cache-Control': 'no-store' };
    if (a.decision === 'none') return Response.json({}, { status: 404, headers: noStore });
    if (a.decision === 'pin') return Response.json({ state: 'pin', needsPin: true, title: s.title, accent: s.accent }, { status: 401, headers: noStore });
    const now = this.now(), state = guestState(s, now), brand = (await this.env.GUEST.get('brand', 'json')) || {};
    const media = await this.media(s, now, state);
    return Response.json({
      state, needsPin: false, title: s.title, accent: s.accent, type: s.type || null, startsAtUtc: s.startsAtUtc || null,
      timeZoneId: s.timeZoneId || null, durationMin: s.durationMin || null, hostMessage: s.hostMessage || null, hasCover: !!s.hasCover,
      mediaUrl: media.url, businessName: brand.businessName || null, hasLogo: !!brand.hasLogo, showViewerCount: !!s.showViewerCount,
      fallbackMediaUrl: media.fallback, room: `/e/${s.slug}/room`,
    }, { headers: noStore });
  }

  /** Where the video is: the cloud copy while it is there and healthy, else the PC (with a ticket), D-065/D-117. */
  async media(s, now, state) {
    if (!(state === 'live' || state === 'paused' || state === 'replay')) return { url: null, fallback: null };
    let pc = null;
    if (s.pcMediaUrl) {
      const ticket = await mediaTicket(this.env.PC_KEY, s.id, now + TICKET_HOURS * 3600000);
      pc = s.pcMediaUrl.replace(`/media/${s.id}/`, `/media/${s.id}/t/${ticket}/`);
    }
    const cloudThere = s.cloudMediaUrl && (onAir(s) || !s.cloudUntil || Date.parse(s.cloudUntil) > now);
    if (cloudThere && s.useCloud !== false) return { url: s.cloudMediaUrl, fallback: pc };
    return { url: pc, fallback: null };
  }

  async pin(request, s) {
    const a = await this.access(request, s);
    if (a.decision === 'none') return Response.json({}, { status: 404 });
    if (a.decision === 'granted') return Response.json({ ok: true });
    const ip = await this.ipHash(request), now = this.now();
    const key = 'p:' + ip, rec = (await this.storage.get(key)) || { fails: [], lockedUntil: 0 };
    if (rec.lockedUntil > now) {
      const wait = Math.ceil((rec.lockedUntil - now) / 1000);
      return Response.json({ ok: false, locked: true, retryAfterSec: wait }, { status: 429, headers: { 'Retry-After': String(wait) } });
    }
    const body = await request.json().catch(() => ({}));
    if (!(await verifyPin(body && body.pin, a.access.pinHash))) {
      rec.fails = rec.fails.filter((t) => now - t <= PIN_WINDOW_MS);
      rec.fails.push(now);
      if (rec.fails.length >= PIN_FAILS) { rec.lockedUntil = now + PIN_LOCK_MS; rec.fails = []; }
      await this.storage.put(key, rec);
      await this.ensureAlarm();
      return Response.json({ ok: false, locked: false }, { status: 401 });
    }
    await this.storage.delete(key);
    const headers = new Headers();
    await this.setCookie(headers, s, a.access.id, a.access.pinHash);
    return Response.json({ ok: true }, { headers });
  }

  async cover(request, s) {
    if ((await this.access(request, s)).decision !== 'granted' || !s.hasCover) return new Response('Not found', { status: 404 });
    const v = await this.env.GUEST.getWithMetadata('cover:' + s.id, 'arrayBuffer');
    if (!v || !v.value) return new Response('Not found', { status: 404 });
    return new Response(v.value, { headers: { 'Content-Type': v.metadata && v.metadata.type || 'image/jpeg', 'Cache-Control': 'private, max-age=300' } });
  }

  async ics(request, s) {
    if ((await this.access(request, s)).decision !== 'granted') return new Response('Not found', { status: 404 });
    const brand = (await this.env.GUEST.get('brand', 'json')) || {};
    const url = new URL(request.url);
    return new Response(calendar(s, `${url.protocol}//${url.host}/e/${s.slug}`, brand.businessName, this.now()), {
      headers: { 'Content-Type': 'text/calendar; charset=utf-8', 'Content-Disposition': `attachment; filename="${s.slug}.ics"` },
    });
  }

  async ipHash(request) {
    const ip = request.headers.get('CF-Connecting-IP') || '?';
    return toHex(await hmac(await this.key('ip-hash'), 'ip:' + ip)).slice(0, 32); // PRIV-01: never the address itself
  }

  // ---- the guests' WebSocket (§12.2)

  async upgrade(request, s) {
    if (request.headers.get('Upgrade') !== 'websocket') return new Response('Expected a WebSocket', { status: 426 });
    const from = request.headers.get('Origin');
    if (from && from !== new URL(request.url).origin) return new Response('Not allowed', { status: 403 }); // only our own pages
    const a = await this.access(request, s);
    if (a.decision !== 'granted') return new Response('Not allowed', { status: 403 });
    const viewer = cookies(request)['esv_' + s.id];
    const pair = new WebSocketPair();
    this.accept(pair[1], {
      viewer: /^[A-Za-z0-9_-]{16,32}$/.test(viewer || '') ? viewer : b64url(crypto.getRandomValues(new Uint8Array(12))),
      access: a.access.id, ip: await this.ipHash(request), ua: uaFamily(request.headers.get('User-Agent') || ''),
      pin: a.access.pinHash || null, // D-124: the PIN this guest got in with (a later PIN closes the socket)
    });
    return new Response(null, { status: 101, webSocket: pair[0] });
  }

  accept(ws, attachment) {
    this.ctx.acceptWebSocket(ws);
    ws.serializeAttachment({ ...attachment, joined: false, full: false, since: 0, name: null, state: null, stateAt: 0, lastReaction: 0 });
  }

  async webSocketMessage(ws, data) {
    if (data === 'ping') { ws.send('pong'); return; }
    let msg;
    try { msg = JSON.parse(data); } catch { return; }
    if (!msg || typeof msg.m !== 'string' || !Array.isArray(msg.a)) return;
    const call = { Join: this.join, SetName: this.setName, SendChat: this.sendChat, SendReaction: this.sendReaction,
      PlayerState: this.playerState, PlayerStats: this.playerStats }[msg.m];
    let reply;
    try {
      if (!call) throw new Error('Unknown call.');
      reply = { i: msg.i, r: (await call.call(this, ws, ...msg.a)) ?? null };
    } catch (err) {
      reply = { i: msg.i, x: err && err.message || 'Something went wrong.' };
    }
    if (msg.i != null) send(ws, reply);
  }

  async webSocketClose(ws) { await this.leave(ws); }
  async webSocketError(ws) { await this.leave(ws); }

  sockets() { return this.ctx.getWebSockets(); }
  joined() { return this.sockets().filter((w) => { const a = w.deserializeAttachment(); return a && a.joined; }); }
  count() { return new Set(this.joined().map((w) => w.deserializeAttachment().viewer)).size; }
  broadcast(event, arg) { for (const w of this.joined()) send(w, { e: event, a: arg }); }

  async join(ws, slug, displayName) {
    const s = await this.snap(), att = ws.deserializeAttachment();
    const a = s && s.state !== 'Deleted' && s.access.find((x) => x.id === att.access && !x.revoked);
    if (!a) throw new Error('Not allowed.');
    const state = guestState(s, this.now());
    const current = new Set(this.joined().filter((w) => w !== ws).map((w) => w.deserializeAttachment().viewer));
    if (s.viewerCap > 0 && !current.has(att.viewer) && current.size >= s.viewerCap) {
      // FR-WEB-08: not counted, no chat; the page asks again in 30 s.
      ws.serializeAttachment({ ...att, full: true, joined: false });
      return { state, full: true, showViewerCount: false, viewerCount: 0, chat: { enabled: false, slowModeSec: 0 }, messages: [], pinned: null, muted: false };
    }
    const now = this.now(), name = cleanName(displayName);
    ws.serializeAttachment({ ...att, full: false, joined: true, since: att.joined ? att.since : now, name });
    const v = await this.touchViewer(att.viewer, name, att.ip, att.ua);
    await this.countChanged();
    return { state, full: false, showViewerCount: !!s.showViewerCount, viewerCount: this.count(),
      chat: chatSettings(s), messages: await this.recent(), pinned: await this.pinnedDto(), muted: !!v.muted };
  }

  async setName(ws, name) {
    const att = ws.deserializeAttachment();
    if (!att.joined) return { ok: false, error: 'Not joined.' };
    const clean = cleanName(name);
    if (!clean) return { ok: false, error: 'Please enter a name.' };
    ws.serializeAttachment({ ...att, name: clean });
    await this.touchViewer(att.viewer, clean, null, null);
    return { ok: true, error: null };
  }

  async sendChat(ws, text) {
    const att = ws.deserializeAttachment();
    if (!att.joined) return { ok: false, error: 'Not joined.' };
    const s = await this.snap();
    if (!s || s.state === 'Deleted') return { ok: false, error: 'This event is no longer available.' };
    const chat = chatSettings(s);
    if (!chat.enabled) return { ok: false, error: 'Chat is turned off by the host.' };
    if (s.state === 'Ended' || s.state === 'Archived') return { ok: false, error: 'Chat is closed — the event has ended.' };
    const name = cleanName(att.name);
    if (!name) return { ok: false, error: 'Please enter your name first.' };
    const body = cleanText(text);
    if (!body) return { ok: false, error: 'Type a message first.' };
    if (body.length > MAX_TEXT) return { ok: false, error: `Messages can be up to ${MAX_TEXT} characters.` };
    const v = (await this.storage.get('v:' + att.viewer)) || {};
    if (v.muted) return { ok: false, error: "You can't post messages in this chat." };
    const interval = Math.max(MIN_POST_MS, chat.slowModeSec * 1000), now = this.now();
    if (v.lastPost && now - v.lastPost < interval) {
      return { ok: false, error: `Slow mode — you can send another message in ${Math.ceil((interval - (now - v.lastPost)) / 1000)} s.` };
    }
    await this.storage.put('v:' + att.viewer, { ...v, lastPost: now }); // 'updated' unchanged: nothing for the PC
    const m = await this.addMessage({ viewer: att.viewer, author: name, text: mask(body, s.words), host: false });
    return { ok: true, error: null, message: dto(m) };
  }

  async sendReaction(ws, kind) {
    const att = ws.deserializeAttachment(), now = this.now();
    if (!att.joined || !REACTIONS.includes(kind) || now - att.lastReaction < REACTION_MS) return null; // SEC-06
    ws.serializeAttachment({ ...att, lastReaction: now });
    this.reactions = this.reactions || {};
    this.reactions[kind] = (this.reactions[kind] || 0) + 1;
    if (!this.reactionTimer) this.reactionTimer = setTimeout(() => this.flushReactions(), REACTION_FLUSH_MS);
    return null;
  }

  /** D-137: the reactions of the last 250 ms, as counts, to every guest. */
  flushReactions() {
    clearTimeout(this.reactionTimer);
    this.reactionTimer = null;
    const counts = this.reactions;
    this.reactions = null;
    if (counts) this.broadcast('Reactions', counts);
  }

  playerState(ws, state) {
    const att = ws.deserializeAttachment();
    if (!att.joined || !PLAYER_STATES.includes(state)) return null;
    if (att.state !== state) ws.serializeAttachment({ ...att, state, stateAt: this.now() });
    return null;
  }

  async playerStats(ws, beacon) {
    const att = ws.deserializeAttachment();
    if (!att.joined || !validBeacon(beacon)) return null;
    const key = 'b:' + beacon.session;
    if (!(await this.storage.get(key))) {
      // D-129: counted, not listed (a list read every report, up to 5,000 rows, each time a new player reported).
      let n = await this.storage.get('bcount');
      if (n === undefined) n = (await this.storage.list({ prefix: 'b:' })).size; // a room from before: counted once
      if (n >= MAX_SESSIONS) {
        await this.dropOldestReport();
        n--;
      }
      await this.storage.put('bcount', n + 1);
    }
    await this.putTracked(key, { beacon, updated: this.now() });
    return null;
  }

  async leave(ws) {
    const att = ws.deserializeAttachment();
    if (!att || !att.joined) return;
    ws.serializeAttachment({ ...att, joined: false });
    const v = await this.storage.get('v:' + att.viewer);
    if (v) await this.putTracked('v:' + att.viewer, { ...v, watchS: (v.watchS || 0) + Math.max(0, Math.round((this.now() - att.since) / 1000)), updated: this.now() });
    await this.countChanged();
  }

  async countChanged() {
    const n = this.count();
    if (n > ((await this.storage.get('peak')) || 0)) await this.storage.put('peak', n);
    this.broadcast('ViewerCount', n);
  }

  async touchViewer(id, name, ip, ua) {
    const now = this.now(), v = (await this.storage.get('v:' + id)) || { id, first: now, watchS: 0, muted: false };
    const next = { ...v, name: name || v.name || null, last: now, ip: ip || v.ip || null, ua: ua || v.ua || null, updated: now };
    await this.putTracked('v:' + id, next);
    return next;
  }

  async addMessage(m) {
    const id = ((await this.storage.get('seq')) || 0) + 1;
    const stored = { id, viewer: m.viewer || null, author: m.author, text: m.text, at: new Date(this.now()).toISOString(), host: !!m.host, deleted: false };
    await this.storage.put({ seq: id, ['m:' + String(id).padStart(12, '0')]: stored });
    await this.ensureAlarm();
    this.broadcast('Chat', dto(stored));
    return stored;
  }

  async recent() {
    const list = await this.storage.list({ prefix: 'm:', reverse: true, limit: RECENT * 2 });
    return [...list.values()].filter((m) => !m.deleted).slice(0, RECENT).reverse().map(dto);
  }
  async pinnedDto() {
    const id = await this.storage.get('pinned');
    const m = id ? await this.storage.get('m:' + String(id).padStart(12, '0')) : null;
    return m && !m.deleted ? dto(m) : null;
  }

  /** D-086: guests watching and buffering now (GuestPlaybackTracker.Summary). */
  playback() {
    const now = this.now();
    let watching = 0, buffering = 0;
    for (const w of this.joined()) {
      const a = w.deserializeAttachment();
      if (!a.state || a.state === 'away') continue;
      watching++;
      if (a.state === 'holding' || a.state === 'recovering' || a.state === 'fallback' || a.state === 'loading' && now - a.stateAt > SLOW_LOADING_MS) buffering++;
    }
    return { watching, buffering };
  }

  // ---- the PC (already authorised by the Worker)

  async pc(action, request, s) {
    const body = request.method === 'POST' ? await request.text() : '';
    const arg = body ? JSON.parse(body) : {};
    switch (action) {
      case 'pc-put': return this.publish(arg, s);
      case 'pc-delete': {
        for (const w of this.sockets()) w.close(4000, 'Event deleted');
        if (this.storage.deleteAlarm) await this.storage.deleteAlarm();
        await this.storage.deleteAll();
        this._snap = null;
        this._sql = null;
        this._alarmChecked = false;
        return Response.json({ slug: s && s.slug || null });
      }
      case 'pc-room': return this.follow(new URL(request.url).searchParams);
      case 'pc-chat': {
        const text = cleanText(arg.text);
        if (!text || text.length > MAX_TEXT) return Response.json({ ok: false, error: 'Type a message first.' }, { status: 400 });
        return Response.json({ ok: true, message: dto(await this.addMessage({ author: cleanName(arg.author) || 'Host', text, host: true })) });
      }
      case 'pc-remove': {
        // FR-MOD-02: the host deletes a message; guests' pages remove it.
        const key = 'm:' + String(arg.id | 0).padStart(12, '0'), m = await this.storage.get(key);
        if (!m) return Response.json({ ok: false }, { status: 404 });
        if (!m.deleted) {
          await this.storage.put(key, { ...m, deleted: true });
          if ((await this.storage.get('pinned')) === m.id) { await this.storage.put('pinned', 0); this.broadcast('Pinned', null); }
          this.broadcast('ChatDeleted', m.id);
        }
        return Response.json({ ok: true });
      }
      case 'pc-pin': {
        const m = arg.id ? await this.storage.get('m:' + String(arg.id).padStart(12, '0')) : null;
        await this.storage.put('pinned', m && !m.deleted ? m.id : 0);
        this.broadcast('Pinned', m && !m.deleted ? dto(m) : null);
        return Response.json({ ok: true });
      }
      case 'pc-mute': {
        const key = 'v:' + String(arg.viewer || ''), v = await this.storage.get(key);
        if (!v) return Response.json({ ok: false }, { status: 404 });
        await this.putTracked(key, { ...v, muted: !!arg.muted, updated: this.now() });
        return Response.json({ ok: true });
      }
      default: return new Response('Not found', { status: 404 });
    }
  }

  /** The PC publishes the event: keep it, tell the guests what changed, lock out revoked links (D-018). */
  async publish(next, old) {
    await this.storage.put('snap', next);
    this._snap = next;
    if (old) {
      const now = this.now();
      // The video's address counts too (D-120): guests who opened the page before the cloud copy was ready get the PC
      // and move to the cloud once the PC says so, as the PC's own guest server does (D-065).
      if (guestState(old, now) !== guestState(next, now) || mediaKey(old) !== mediaKey(next)) this.broadcast('State', guestState(next, now));
      const a = chatSettings(old), b = chatSettings(next);
      if (a.enabled !== b.enabled || a.slowModeSec !== b.slowModeSec) this.broadcast('ChatSettings', b);
      // D-124: a PIN added or changed closes the sockets of guests who got in without it; the page then asks for it.
      const live = new Map(next.access.filter((x) => !x.revoked).map((x) => [x.id, x.pinHash || null]));
      for (const w of this.sockets()) {
        const att = w.deserializeAttachment();
        if (!live.has(att.access)) w.close(4003, 'Access revoked');
        else if (live.get(att.access) && live.get(att.access) !== (att.pin || null)) w.close(4003, 'PIN changed');
      }
      if (next.state === 'Deleted') for (const w of this.sockets()) w.close(4000, 'Event deleted');
    }
    return Response.json({ oldSlug: old ? old.slug : null });
  }

  // ---- D-129: the index of changes, and retention

  /** The SQL index (SQLite-backed rooms; null where there is no SQL, e.g. the unit tests' stand-in without it). */
  sqlIndex() {
    const sql = this.storage.sql;
    if (!sql) return null;
    if (!this._sql) {
      sql.exec('CREATE TABLE IF NOT EXISTS changed (key TEXT PRIMARY KEY, updated INTEGER NOT NULL)');
      sql.exec('CREATE INDEX IF NOT EXISTS changed_updated ON changed (updated)');
      this._sql = sql;
    }
    return this._sql;
  }

  /** A viewer or a player's report: stored, and noted in the index with its time. */
  async putTracked(key, value) {
    await this.storage.put(key, value);
    const sql = this.sqlIndex();
    if (sql) sql.exec('INSERT INTO changed (key, updated) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET updated = excluded.updated', key, value.updated);
    await this.ensureAlarm();
  }

  async getMany(keys) {
    const out = new Map();
    for (let i = 0; i < keys.length; i += 128) for (const [k, v] of await this.storage.get(keys.slice(i, i + 128))) out.set(k, v);
    return out;
  }

  async dropOldestReport() {
    const sql = this.sqlIndex();
    let oldest = sql ? (sql.exec("SELECT key FROM changed WHERE key >= 'b:' AND key < 'b;' ORDER BY updated LIMIT 1").toArray()[0] || {}).key : null;
    if (!oldest) {
      let best = null;
      for (const [k, v] of await this.storage.list({ prefix: 'b:' })) if (!best || v.updated < best[1]) best = [k, v.updated];
      oldest = best && best[0];
    }
    if (!oldest) return;
    await this.storage.delete(oldest);
    if (sql) sql.exec('DELETE FROM changed WHERE key = ?', oldest);
  }

  /** The daily retention check is set once the room holds guests' data. */
  async ensureAlarm() {
    if (this._alarmChecked || !this.storage.getAlarm) return;
    this._alarmChecked = true;
    if ((await this.storage.getAlarm()) == null) await this.storage.setAlarm(this.now() + RETENTION_CHECK_MS);
  }

  /**
   * D-129, as RetentionService on the PC: once the event's replay has expired, its chat, viewers, players' reports and
   * wrong-PIN records go (PRIV-03; the event itself stays, so its page says it has ended, until the PC deletes it).
   * Before that, viewers' address hashes go 30 days after they were last seen (PRIV-01), and wrong-PIN records once
   * they no longer lock anyone out. Runs again a day later while any of that is left.
   */
  async alarm() {
    const now = this.now(), s = await this.snap();
    const until = s && (s.state === 'Ended' || s.state === 'Archived') ? s.dataUntil || (s.replayUntil && !s.replayUntil.startsWith('9999') ? s.replayUntil : null) : null;
    if (until && Date.parse(until) <= now) {
      for (const prefix of ['m:', 'v:', 'b:', 'p:']) {
        const keys = [...(await this.storage.list({ prefix })).keys()];
        for (let i = 0; i < keys.length; i += 128) await this.storage.delete(keys.slice(i, i + 128));
      }
      await this.storage.delete(['seq', 'peak', 'pinned', 'bcount']);
      const sql = this.sqlIndex();
      if (sql) sql.exec('DELETE FROM changed');
      console.log('room retention: guest data removed', s.id);
      return; // nothing left to check
    }
    for (const [k, v] of await this.storage.list({ prefix: 'v:' })) {
      if (v.ip && now - (v.last || v.first || 0) > IP_DAYS * 86400000) await this.storage.put(k, { ...v, ip: null });
    }
    for (const [k, rec] of await this.storage.list({ prefix: 'p:' })) {
      if (!(rec.lockedUntil > now) && !(rec.fails || []).some((t) => now - t <= PIN_WINDOW_MS)) await this.storage.delete(k);
    }
    let left = false;
    for (const prefix of ['m:', 'v:', 'b:', 'p:']) if ((await this.storage.list({ prefix, limit: 1 })).size) left = true;
    if (left) await this.storage.setAlarm(now + RETENTION_CHECK_MS);
  }

  /**
   * What the PC follows every couple of seconds while the event is on (D-117): viewers now and at most, the guests'
   * players, chat after `after`, and the viewers and players changed since `since` (ms).
   */
  async follow(q) {
    const after = Math.max(0, Number(q.get('after')) | 0), since = Math.max(0, Number(q.get('since')) || 0);
    const msgs = await this.storage.list({ prefix: 'm:', start: 'm:' + String(after + 1).padStart(12, '0'), limit: 500 });
    // Watch time so far: what finished connections added, plus the time of those still open (FR-EVT-09).
    const now = this.now(), open = new Map();
    for (const w of this.joined()) {
      const a = w.deserializeAttachment();
      open.set(a.viewer, (open.get(a.viewer) || 0) + Math.max(0, Math.round((now - a.since) / 1000)));
    }
    const viewers = [], beacons = [];
    // D-129: after the first call (since 0: everything), only the records changed since then, from the index; this runs
    // every 2 s while an event is on, and reading every viewer and report each time ran into the free plan's row limit.
    const sql = since > 0 ? this.sqlIndex() : null;
    let vs, bs;
    if (sql) {
      const keys = new Set(sql.exec('SELECT key FROM changed WHERE updated > ?', since).toArray().map((r) => r.key));
      for (const id of open.keys()) keys.add('v:' + id);
      const got = await this.getMany([...keys]);
      vs = [...got].filter(([k]) => k.startsWith('v:')).map(([, v]) => v);
      bs = [...got].filter(([k]) => k.startsWith('b:')).map(([, b]) => b);
    } else {
      vs = (await this.storage.list({ prefix: 'v:' })).values();
      bs = (await this.storage.list({ prefix: 'b:' })).values();
    }
    for (const v of vs) {
      if (v.updated > since || open.has(v.id)) viewers.push({ id: v.id, name: v.name, muted: !!v.muted, firstSeenUtc: new Date(v.first).toISOString(),
        lastSeenUtc: new Date(open.has(v.id) ? now : v.last).toISOString(), watchS: (v.watchS || 0) + (open.get(v.id) || 0), ipHash: v.ip, ua: v.ua });
    }
    for (const b of bs) if (b.updated > since) beacons.push(b.beacon);
    return Response.json({
      now, viewerCount: this.count(), peak: (await this.storage.get('peak')) || 0, playback: this.playback(),
      messages: [...msgs.values()].map((m) => ({ ...dto(m), viewer: m.viewer, deleted: !!m.deleted })), viewers, beacons,
    }, { headers: { 'Cache-Control': 'no-store' } });
  }
}

function send(ws, obj) { try { ws.send(JSON.stringify(obj)); } catch { /* gone */ } }
function dto(m) { return { id: m.id, author: m.author, text: m.text, sentAtUtc: m.at, isHost: !!m.host }; }
function chatSettings(s) { return { enabled: !!(s.chat && s.chat.enabled), slowModeSec: Math.max(0, (s.chat && s.chat.slowModeSec) | 0) }; }
function mediaKey(s) { return [s.cloudMediaUrl || '', s.pcMediaUrl || '', s.useCloud !== false, s.cloudUntil || ''].join(' '); }
function origin(u) { try { return u ? new URL(u).origin : null; } catch { return null; } }
