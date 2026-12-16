// Test entry for the workerd check (run.mjs): the real guest Worker, plus a room whose clock can be moved and whose
// retention check can be run on request (alarms are not waited for in a test).
import worker, { EventRoom } from './guest-worker.js';
export default worker;
export class TestRoom extends EventRoom {
  constructor(ctx, env) { super(ctx, env); }
  async fetch(request) {
    const t = request.headers.get('X-Test');
    if (t) {
      const shift = Number(request.headers.get('X-Shift') || 0);
      if (shift) { const base = Date.now() + shift; this.now = () => base; }
      if (t === 'alarm') { await this.alarm(); }
      const keys = [...(await this.storage.list()).keys()];
      const idx = this.storage.sql.exec('SELECT COUNT(*) AS n FROM changed').toArray()[0].n;
      return Response.json({ keys, idx, alarm: await this.storage.getAlarm() });
    }
    return super.fetch(request);
  }
}
