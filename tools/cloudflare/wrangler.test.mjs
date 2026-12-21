// D-131: the Wrangler files in tools/cloudflare/wrangler/ agree with the Workers' code: every binding the code uses is
// either in the file or one of the values the owner sets in the dashboard, nothing in the file is unused, each Durable
// Object class exists and has its migration. node --test tools/cloudflare/wrangler.test.mjs (also run by `dotnet test`).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
// Comments are whole lines in these files (strings hold "https://", so only line comments are taken out).
const config = (name) => JSON.parse(readFileSync(join(here, 'wrangler', name + '.jsonc'), 'utf8').split('\n').filter((l) => !/^\s*\/\//.test(l)).join('\n'));
const comments = (name) => readFileSync(join(here, 'wrangler', name + '.jsonc'), 'utf8').split('\n').filter((l) => /^\s*\/\//.test(l)).join('\n');

// Set in the dashboard, never in these files (keys, and the owner's Azure details). AUTO_OFF_MINUTES is optional.
const DASHBOARD = {
  upload: ['UPLOAD_KEY'],
  logs: ['LOG_KEY'],
  control: ['CONTROL_KEY', 'AZURE_CLIENT_SECRET', 'AZURE_TENANT_ID', 'AZURE_CLIENT_ID', 'AZURE_SUBSCRIPTION_ID', 'AZURE_RESOURCE_GROUP', 'AZURE_VM_NAME'],
  guest: ['PC_KEY'],
};
const OPTIONAL = { control: ['AUTO_OFF_MINUTES'] };
const SOURCE = { upload: 'upload-worker.js', logs: 'logs-worker.js', control: 'control-worker.js', guest: 'guest-worker.js' };

function bindings(c) {
  return [
    ...(c.r2_buckets || []).map((b) => b.binding),
    ...(c.kv_namespaces || []).map((b) => b.binding),
    ...((c.durable_objects && c.durable_objects.bindings) || []).map((b) => b.name),
    ...Object.keys(c.vars || {}),
  ];
}

for (const name of Object.keys(SOURCE)) {
  test(`D-131: ${name}.jsonc matches ${SOURCE[name]}`, () => {
    const c = config(name), code = readFileSync(join(here, SOURCE[name]), 'utf8');
    const used = new Set(code.match(/env\.[A-Z_]+/g).map((x) => x.slice(4)));
    const inFile = bindings(c);
    for (const b of inFile) assert.ok(used.has(b), `${b} is in ${name}.jsonc but the code doesn't use it`);
    for (const u of used) {
      assert.ok(inFile.includes(u) || DASHBOARD[name].includes(u) || (OPTIONAL[name] || []).includes(u), `${u} is used but neither in ${name}.jsonc nor a documented dashboard value`);
    }
    for (const d of DASHBOARD[name]) {
      assert.ok(!inFile.includes(d), `${d} must stay out of the file (set in the dashboard)`);
      assert.match(comments(name), new RegExp('\\b' + d + '\\b'), `${name}.jsonc should say ${d} is set in the dashboard`);
    }
    assert.equal(c.keep_vars, true, 'deploying must keep the dashboard variables');
    assert.equal(c.compatibility_date, '2026-12-01');
    if (!c.main.includes('/dist/')) assert.ok(existsSync(join(here, 'wrangler', c.main)), c.main);
    for (const d of (c.durable_objects && c.durable_objects.bindings) || []) {
      assert.match(code, new RegExp('export class ' + d.class_name + '\\b'));
      assert.ok(c.migrations.some((m) => (m.new_sqlite_classes || []).includes(d.class_name)), `${d.class_name} needs a SQLite migration`);
    }
  });
}

test('D-131: the guest file deploys the built Worker, on its own domain only', () => {
  const c = config('guest');
  assert.equal(c.main, '../dist/guest-worker.js');
  assert.equal(c.workers_dev, false);
  assert.deepEqual(c.routes, [{ pattern: 'watch.pureheartevents.com.au', custom_domain: true }]);
});

test('D-140: the deploy workflow offers exactly the Workers that have a Wrangler file, and only from main', () => {
  const wf = readFileSync(join(here, '../../.github/workflows/deploy-worker.yml'), 'utf8');
  const options = /options:\s*\[([^\]]*)\]/.exec(wf)[1].split(',').map((s) => s.trim()).sort();
  assert.deepEqual(options, ['control', 'guest', 'logs', 'upload']);
  for (const w of options) assert.ok(existsSync(join(here, 'wrangler', w + '.jsonc')), w);
  assert.match(wf, /if: github\.ref == 'refs\/heads\/main'/);
  assert.match(wf, /wrangler@\d+\.\d+\.\d+/, 'Wrangler is pinned');
  assert.doesNotMatch(wf, /pull_request|push:/, 'runs only when started by hand');
});

// D-142: the control page's script carries controlTour()'s source text; Wrangler's keep_names would put __name(...)
// calls into it, which the browser doesn't have, and the page stopped loading. The deploy workflow checks the bundle.
test('D-142: control.jsonc turns keep_names off, and the deploy workflow checks the bundled control page', () => {
  assert.equal(config('control').keep_names, false);
  const code = readFileSync(join(here, 'control-worker.js'), 'utf8');
  assert.match(code, /\(\$\{controlTour\}\)\(\)/, 'still embeds controlTour (else keep_names could go back on)');
  const wf = readFileSync(join(here, '../../.github/workflows/deploy-worker.yml'), 'utf8');
  // Both with the same full path: a relative --outdir puts the bundle next to the Wrangler file (the first run failed).
  assert.match(wf, /--dry-run --outdir "\$RUNNER_TEMP\/dry-run"/);
  assert.match(wf, /node tools\/cloudflare\/check-control-bundle\.mjs "\$RUNNER_TEMP\/dry-run\/control-worker\.js"/);
});

test('D-142: check-control-bundle flags a script with bundler helpers and passes the plain Worker', async () => {
  const { spawnSync } = await import('node:child_process');
  const { mkdtempSync, writeFileSync } = await import('node:fs');
  const { tmpdir } = await import('node:os');
  const run = (f) => spawnSync(process.execPath, [join(here, 'check-control-bundle.mjs'), f], { encoding: 'utf8' });
  const ok = run(join(here, 'control-worker.js'));
  assert.equal(ok.status, 0, ok.stderr);
  // What Wrangler produced with keep_names on: the tour's functions wrapped in __name(...).
  const dir = mkdtempSync(join(tmpdir(), 'ccb-'));
  const src = readFileSync(join(here, 'control-worker.js'), 'utf8')
    .replace('function controlTour() {', 'function controlTour() {\n  var _n = __name(function () {}, "x");');
  writeFileSync(join(dir, 'bundled.mjs'), 'var __name = (f) => f;\n' + src);
  const bad = run(join(dir, 'bundled.mjs'));
  assert.equal(bad.status, 1);
  assert.match(bad.stderr, /bundler helpers the browser does not have: __name/);
});
