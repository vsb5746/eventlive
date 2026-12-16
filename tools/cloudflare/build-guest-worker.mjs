// Builds the guest site Worker (D-117): guest-worker.js with the guest page files from /web put inside it, as one file
// that can be pasted into the Cloudflare dashboard or uploaded with the API.
//   node tools/cloudflare/build-guest-worker.mjs [--fetch-hls] [out file]   (default: tools/cloudflare/dist/guest-worker.js)
// --fetch-hls leaves the video player out (110 KB instead of 500 KB); the Worker then fetches it once (VENDOR).
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';

const here = dirname(fileURLToPath(import.meta.url));
const web = resolve(here, '../../web');

// Only what guests need. The phone camera page, the host page and SignalR stay on the PC.
export const FILES = [
  'guest/event.html', 'guest/notfound.html', 'guest/privacy.html',
  'assets/guest.css', 'assets/guest.js', 'assets/guest-logic.js', 'assets/room-socket.js',
  'vendor/hls.js/hls.light.min.js',
];
// Any line ending: a Windows checkout has CRLF.
const SIGNALR_TAG = /^[ \t]*<script src="\/vendor\/signalr\/signalr\.min\.js"><\/script>\r?\n/m;

const HLS = 'vendor/hls.js/hls.light.min.js';

/** With fetchHls the player isn't put inside (see VENDOR in guest-worker.js): the Worker fetches the same file. */
export function assets({ fetchHls = false } = {}) {
  const out = {};
  for (const f of FILES) {
    if (fetchHls && f === HLS) continue;
    let text = readFileSync(join(web, f), 'utf8');
    if (f === 'guest/event.html') {
      if (!SIGNALR_TAG.test(text)) throw new Error('event.html: the SignalR script tag moved; update build-guest-worker.mjs');
      text = text.replace(SIGNALR_TAG, ''); // the room is a WebSocket here (room-socket.js)
    }
    out[f] = { text };
  }
  return out;
}

export function vendor() {
  const version = readFileSync(join(web, 'vendor/hls.js/VERSION'), 'utf8').trim().split(/\s+/)[0];
  const sha256 = createHash('sha256').update(readFileSync(join(web, HLS))).digest('hex');
  const file = 'dist/hls.light.min.js';
  return { name: HLS, sha256, urls: [`https://cdn.jsdelivr.net/npm/hls.js@${version}/${file}`, `https://unpkg.com/hls.js@${version}/${file}`] };
}

/**
 * deploy: the Workers runtime accepts only handlers and classes as a module's named exports ("Incorrect type for map
 * entry 'CSP'"), so the uploaded file keeps just `export default` and `export class EventRoom`; the others are there for
 * the unit tests.
 */
export function build({ fetchHls = false, deploy = false } = {}) {
  const src = readFileSync(join(here, 'guest-worker.js'), 'utf8');
  const marker = /\/\*ASSETS\*\/\{\}\/\*ASSETS\*\//, vendorMarker = /\/\*VENDOR\*\/null\/\*VENDOR\*\//;
  if (!marker.test(src) || !vendorMarker.test(src)) throw new Error('guest-worker.js: an /*ASSETS*/ or /*VENDOR*/ marker is missing');
  const out = src.replace(marker, () => JSON.stringify(assets({ fetchHls })))
    .replace(vendorMarker, () => (fetchHls ? JSON.stringify(vendor()) : 'null'));
  return deploy ? out.replace(/^export (const|function|async function) /gm, '$1 ') : out;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2), fetchHls = args.includes('--fetch-hls');
  const out = resolve(args.find((a) => !a.startsWith('--')) || join(here, 'dist', 'guest-worker.js'));
  mkdirSync(dirname(out), { recursive: true });
  const code = build({ fetchHls, deploy: true });
  writeFileSync(out, code);
  console.log(`${out}: ${(code.length / 1024).toFixed(0)} KB`);
}
