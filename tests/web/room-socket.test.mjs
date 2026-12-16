// Tests of the guest page's room connection (D-117): node --test tests/web/*.test.mjs (also run by `dotnet test`).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

globalThis.location = { protocol: 'https:', host: 'watch.example.com' };
const RoomSocket = createRequire(import.meta.url)('../../web/assets/room-socket.js');

function fakeWS() {
  const made = [];
  class WS {
    constructor(url) { this.url = url; this.sent = []; made.push(this); }
    send(d) { this.sent.push(d); }
    close() { this.onclose && this.onclose(); }
    open() { this.onopen(); }
    push(obj) { this.onmessage({ data: JSON.stringify(obj) }); }
  }
  return { WS, made };
}
const tick = (ms = 0) => new Promise((r) => setTimeout(r, ms));

test('calls get their answers, errors become rejections, pushes reach handlers', async () => {
  const { WS, made } = fakeWS();
  const c = new RoomSocket('/e/x/room', WS);
  const started = c.start();
  assert.equal(made[0].url, 'wss://watch.example.com/e/x/room');
  made[0].open();
  await started;
  assert.equal(c.state, 'Connected');
  const p1 = c.invoke('Join', 'x', 'Ann'), p2 = c.invoke('SendChat', 'hi');
  assert.deepEqual(made[0].sent.map((s) => JSON.parse(s)), [{ i: 1, m: 'Join', a: ['x', 'Ann'] }, { i: 2, m: 'SendChat', a: ['hi'] }]);
  made[0].push({ i: 2, x: 'Not joined.' });
  made[0].push({ i: 1, r: { state: 'live' } });
  assert.deepEqual(await p1, { state: 'live' });
  await assert.rejects(p2, /Not joined/);
  const got = [];
  c.on('Chat', (m) => got.push(m));
  made[0].push({ e: 'Chat', a: { id: 1 } });
  assert.deepEqual(got, [{ id: 1 }]);
  await c.stop();
  assert.equal(c.state, 'Disconnected');
});

test('a dropped connection fails pending calls, reconnects and says so', async () => {
  const { WS, made } = fakeWS();
  const c = new RoomSocket('/e/x/room', WS);
  const started = c.start();
  made[0].open();
  await started;
  let reconnected = 0;
  c.onreconnected(() => reconnected++);
  const p = c.invoke('Join', 'x', null);
  made[0].close();
  await assert.rejects(p, /Connection lost/);
  assert.equal(c.state, 'Reconnecting');
  await assert.rejects(c.invoke('SendChat', 'x'), /Not connected/);
  await tick();
  made[1].open();
  await tick();
  assert.equal(c.state, 'Connected');
  assert.equal(reconnected, 1);
  await c.stop();
});

test('a first connection that fails rejects start', async () => {
  const { WS, made } = fakeWS();
  const c = new RoomSocket('/e/x/room', WS);
  const started = c.start();
  made[0].close();
  await assert.rejects(started);
  assert.equal(c.state, 'Disconnected');
});
