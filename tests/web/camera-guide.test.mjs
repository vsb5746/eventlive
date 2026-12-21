// Tests for the camera page's guided tour (D-138): node --test tests/web/camera-guide.test.mjs (also run by `dotnet test`).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';

const G = createRequire(import.meta.url)('../../web/assets/camera-guide.js');
const S = (o = {}) => ({ cam: false, state: 'scheduled', immersive: false, menu: false, wide: false, preflight: false, home: true, health: false, ...o });
const ids = (s) => { const out = []; for (let i = G.next(-1, s, 1); i >= 0; i = G.next(i, s, 1)) out.push(G.STEPS[i].id); return out; };
const at = (id) => G.STEPS.findIndex((s) => s.id === id);

test('D-138: the steps follow the camera: before it starts, and on air', () => {
  assert.deepEqual(ids(S()), ['welcome', 'rotate', 'role', 'tools', 'start', 'golive', 'control', 'done']);
  assert.deepEqual(ids(S({ cam: true })), ['welcome', 'rotate', 'role', 'tools', 'start', 'picture', 'golive', 'control', 'done']);
  assert.deepEqual(ids(S({ cam: true, state: 'live', health: true })),
    ['welcome', 'rotate', 'role', 'tools', 'start', 'picture', 'golive', 'health', 'pause', 'end', 'control', 'done']);
  assert.deepEqual(ids(S({ state: 'ended', home: false })), ['welcome', 'done']);
});

test('D-138: sideways, Start camera and Go live move the guide on by themselves', () => {
  assert.match(G.view(at('rotate'), S()).text, /rotation lock/);
  assert.equal(G.view(at('rotate'), S({ wide: true })).done, true);
  let v = G.view(at('start'), S());
  assert.equal(v.wait, true, 'Next waits for Start camera');
  assert.match(v.text, /Allow/);
  assert.equal(G.view(at('start'), S({ cam: true })).done, true);
  v = G.view(at('golive'), S({ cam: true }));
  assert.equal(v.wait, false, 'not time yet: Next is allowed');
  assert.match(v.text, /Go live/);
  assert.match(G.view(at('golive'), S()).text, /Start the camera first/);
  assert.equal(G.view(at('golive'), S({ cam: true, state: 'live' })).done, true);
  assert.equal(G.view(at('golive'), S({ cam: true, state: 'paused' })).done, true);
});

test('D-138: with the picture full screen, a button in the closed menu is reached through Controls', () => {
  let v = G.view(at('golive'), S({ cam: true, immersive: true }));
  assert.equal(v.target, '#menu-btn');
  assert.equal(v.viaMenu, true);
  assert.match(v.text, /^Tap Controls/);
  v = G.view(at('golive'), S({ cam: true, immersive: true, menu: true }));
  assert.equal(v.target, '#go-live');
  assert.equal(v.viaMenu, false);
  assert.equal(G.view(at('picture'), S({ cam: true, immersive: true })).target, '.stage', 'not in the menu: as is');
  assert.equal(G.view(at('role'), S()).target, '#role', 'camera off: the controls are on the page');
});

test('D-138: every step points at something on the camera page, and the page loads the guide', () => {
  const html = readFileSync(new URL('../../web/camera/index.html', import.meta.url), 'utf8');
  assert.match(html, /<script src="\/assets\/camera-guide\.js"><\/script>\s*<script src="\/assets\/camera\.js">/);
  for (const id of ['guide-btn', 'guide-spot', 'guide-card', 'guide-next', 'guide-back', 'guide-close', 'menu-btn']) assert.match(html, new RegExp(`id="${id}"`));
  for (const st of G.STEPS) {
    if (!st.target) continue;
    const m = /^([#.])([\w-]+)$/.exec(st.target);
    assert.ok(m, `${st.id}: one id or class`);
    assert.match(html, m[1] === '#' ? new RegExp(`id="${m[2]}"`) : new RegExp(`class="[^"]*\\b${m[2]}\\b`), `${st.id}: ${st.target}`);
  }
  const last = G.view(G.STEPS.length - 1, S());
  assert.equal(last.last, true);
  assert.equal(G.next(0, S(), -1), -1);
});

test('D-141: the guide card keeps its buttons on screen; a sideways phone gets a side panel', () => {
  const css = readFileSync(new URL('../../web/assets/camera.css', import.meta.url), 'utf8');
  const js = readFileSync(new URL('../../web/assets/camera.js', import.meta.url), 'utf8');
  assert.match(css, /\.guide-card \{[^}]*display: flex; flex-direction: column; overflow: hidden;/, 'a column that does not scroll as a whole');
  assert.match(css, /#guide-text \{[^}]*overflow-y: auto;/, 'only the text scrolls');
  assert.match(css, /\.guide-card\[hidden\] \{ display: none; \}/, 'display:flex must not override hidden');
  assert.match(css, /\.guide-card\.side \{[^}]*max-height: calc\(100dvh - 16px\)/);
  assert.match(js, /function guideSideways\(w, h\) \{ return h < 520 && w > h; \}/, 'every sideways phone, not only full screen');
});
