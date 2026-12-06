// EventStudio log copies (D-079): the PC uploads its log files (gzipped) here so they can be reviewed without copying
// them off the PC. This Worker writes them into a PRIVATE R2 bucket: no public domain, nothing can be read or listed
// through this Worker. They are read with the Cloudflare API (account access only) and expire after 30 days (FR-OPS-01).
//
// Bindings: LOGS (R2 bucket "eventstudio-logs"), LOG_KEY (secret; EventStudio sends its cloud upload key).
// Only "<pc name>/app-YYYYMMDD.log.gz" and "<pc name>/crash-YYYYMMDD-HHMMSS.txt.gz" can be written.

const OBJECT = /^[A-Za-z0-9-]{1,40}\/(app-\d{8}\.log|crash-\d{8}-\d{6}\.txt)\.gz$/;
const MAX_BYTES = 20 * 1024 * 1024;

async function authorised(request, env) {
  const header = request.headers.get('Authorization') || '';
  if (!env.LOG_KEY || !header.startsWith('Bearer ')) return false;
  const enc = new TextEncoder();
  // Compare digests so the lengths always match (timingSafeEqual needs equal lengths).
  const [a, b] = await Promise.all([
    crypto.subtle.digest('SHA-256', enc.encode(header.slice(7))),
    crypto.subtle.digest('SHA-256', enc.encode(env.LOG_KEY)),
  ]);
  return crypto.subtle.timingSafeEqual(a, b);
}

export default {
  async fetch(request, env) {
    if (!(await authorised(request, env))) return new Response('Unauthorised', { status: 401 });
    const key = new URL(request.url).pathname.slice(1);

    // "Test" in EventStudio Settings.
    if (request.method === 'GET' && key === 'check') return Response.json({ ok: true, logs: 1 });

    if (request.method !== 'PUT' || !OBJECT.test(key)) return new Response('Not found', { status: 404 });
    const length = Number(request.headers.get('Content-Length') || '0');
    if (!length || length > MAX_BYTES) return new Response('Bad length', { status: 413 });

    await env.LOGS.put(key, request.body, { httpMetadata: { contentType: 'application/gzip' } });
    return new Response(null, { status: 204 });
  },
};
