// Builds the guest site Worker (D-117): guest-worker.js with the guest page files from /web put inside it, as one file
// that can be pasted into the Cloudflare dashboard or uploaded with the API.
//   node tools/cloudflare/build-guest-worker.mjs [out file]   (default: tools/cloudflare/dist/guest-worker.js)
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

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

export function assets() {
  const out = {};
  for (const f of FILES) {
    let text = readFileSync(join(web, f), 'utf8');
    if (f === 'guest/event.html') {
      if (!SIGNALR_TAG.test(text)) throw new Error('event.html: the SignalR script tag moved; update build-guest-worker.mjs');
      text = text.replace(SIGNALR_TAG, ''); // the room is a WebSocket here (room-socket.js)
    }
    out[f] = { text };
  }
  return out;
}

export function build() {
  const src = readFileSync(join(here, 'guest-worker.js'), 'utf8');
  const marker = /\/\*ASSETS\*\/\{\}\/\*ASSETS\*\//;
  if (!marker.test(src)) throw new Error('guest-worker.js: the /*ASSETS*/ marker is missing');
  return src.replace(marker, () => JSON.stringify(assets()));
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const out = resolve(process.argv[2] || join(here, 'dist', 'guest-worker.js'));
  mkdirSync(dirname(out), { recursive: true });
  const code = build();
  writeFileSync(out, code);
  console.log(`${out}: ${(code.length / 1024).toFixed(0)} KB`);
}
