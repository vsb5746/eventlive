// D-142: checks the control Worker exactly as Wrangler bundled it (wrangler deploy --dry-run --outdir <dir>): the page
// and its script are served, the script parses and uses no bundler helper (__name, __publicField, ...) that only exists
// inside the Worker. The deploy workflow runs this before deploying the control Worker.
// node tools/cloudflare/check-control-bundle.mjs dry-run/control-worker.js
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';

const file = process.argv[2];
if (!file) { console.error('usage: node check-control-bundle.mjs <bundled control-worker.js>'); process.exit(2); }
const worker = (await import(pathToFileURL(resolve(file)).href)).default;
const env = { CONTROL: { get: async () => null, put: async () => {}, delete: async () => {} } };
const get = async (path) => {
  const r = await worker.fetch(new Request('https://control.check' + path), env, { waitUntil() {} });
  if (r.status !== 200) throw new Error(`${path} answered ${r.status}`);
  return r.text();
};

const problems = [];
const html = await get('/');
if (!html.includes('src="/app.js"')) problems.push('the page does not load /app.js');
const js = await get('/app.js');
try { new Function(js); } catch (e) { problems.push('app.js does not parse: ' + e.message); }
// esbuild's helpers are named __name, __publicField, __export, ...: none of them exists in the browser.
const helpers = [...new Set(js.match(/\b__[a-zA-Z]+\(/g) || [])];
if (helpers.length) problems.push('app.js calls bundler helpers the browser does not have: ' + helpers.join(', '));

if (problems.length) { for (const p of problems) console.error('::error::' + p); process.exit(1); }
console.log(`control bundle OK: page ${html.length} bytes, app.js ${js.length} bytes`);
