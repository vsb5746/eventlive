// D-128 (review 2026-12-16, D5): the guest-site Worker against the shared cases in tests/shared/guest-rules.json.
// The PC's side of the same cases: tests/EventStudio.Web.Tests/SharedGuestRulesTests.cs.
//   node --test tests/web/guest-rules.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, writeFileSync, mkdtempSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { build } from '../../tools/cloudflare/build-guest-worker.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const C = JSON.parse(readFileSync(join(here, '..', 'shared', 'guest-rules.json'), 'utf8'));
const dir = mkdtempSync(join(tmpdir(), 'gr-'));
writeFileSync(join(dir, 'w.mjs'), build());
const W = await import(pathToFileURL(join(dir, 'w.mjs')).href);
const hex = (b) => Buffer.from(b).toString('hex');

test('names', () => { for (const [input, want] of C.names) assert.equal(W.cleanName(input), want, JSON.stringify(input)); });
test('chat text', () => { for (const [input, want] of C.texts) assert.equal(W.cleanText(input), want, JSON.stringify(input)); });
test('word filter', () => { for (const [input, words, want] of C.masks) assert.equal(W.mask(input, words), want, JSON.stringify(input)); });
test('private links', () => {
  for (const [input, slug, token] of C.links) assert.deepEqual(W.splitLink(input), slug === null ? null : { slug, token }, input);
});
test('PINs', async () => { for (const [pin, stored, want] of C.pins) assert.equal(await W.verifyPin(pin, stored), want, pin + ' ' + stored); });

test('the access cookie and the PIN stamp are the same bytes as on the PC', async () => {
  const c = C.cookie, key = Buffer.from(c.keyHex, 'hex'), expires = Date.parse(c.expiresAtUtc), now = Date.parse(c.nowUtc);
  assert.equal(hex(await W.pinStamp(key, c.pinHashA)), c.stampA);
  assert.equal(await W.protectCookie(key, c.eventId, c.accessId, null, expires), c.noPin);
  assert.equal(await W.protectCookie(key, c.eventId, c.accessId, await W.pinStamp(key, c.pinHashA), expires), c.withPinA);
  const read = async (v) => W.unprotectCookie(key, v, c.eventId, now);
  assert.equal((await read(c.noPin)).pinStamp, null);
  assert.equal(await W.pinMatches(key, await read(c.withPinA), c.pinHashA), true);
  assert.equal(await W.pinMatches(key, await read(c.withPinA), c.pinHashB), false, 'another PIN');
  for (const legacy of [c.legacyPinOk, c.legacyNoPin]) {
    const r = await read(legacy);
    assert.equal(r.accessId, c.accessId);
    assert.equal(await W.pinMatches(key, r, c.pinHashA), false, "a cookie from before can't say which PIN");
  }
  assert.equal(await W.unprotectCookie(key, c.withPinA, c.accessId, now), null, 'another event');
  assert.equal(await W.unprotectCookie(key, c.withPinA, c.eventId, expires + 1000), null, 'expired');
});

test('media tickets and purpose keys', async () => {
  for (const t of C.tickets) assert.equal(await W.mediaTicket(t.pcKey, t.eventId, Date.parse(t.expiresAtUtc)), t.ticket);
  for (const k of C.purposeKeys) assert.equal(hex(await W.purposeKey(k.pcKey, k.purpose)), k.keyHex);
});

test('players\u2019 reports', () => {
  for (const { beacon, valid } of C.beacons) assert.equal(W.validBeacon(beacon), valid, JSON.stringify(beacon));
});
