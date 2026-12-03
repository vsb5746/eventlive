// EventStudio cloud delivery (D-065): the PC uploads each finished HLS chunk and then the playlist here; this Worker
// writes them into the R2 bucket. Guests read them from the bucket's public domain, not through this Worker.
//
// Bindings: MEDIA (R2 bucket "eventstudio-live"), UPLOAD_KEY (secret, the upload key pasted into EventStudio Settings).
// Only "<32 hex chars>/index.m3u8" and "<32 hex chars>/seg_NNNNN.ts" can be written — nothing can be read or deleted.

const OBJECT = /^[0-9a-f]{32}\/(index\.m3u8|seg_\d{5,9}\.ts)$/;
const MAX_BYTES = 64 * 1024 * 1024;

async function authorised(request, env) {
  const header = request.headers.get('Authorization') || '';
  if (!env.UPLOAD_KEY || !header.startsWith('Bearer ')) return false;
  const enc = new TextEncoder();
  // Compare digests so the lengths always match (timingSafeEqual needs equal lengths).
  const [a, b] = await Promise.all([
    crypto.subtle.digest('SHA-256', enc.encode(header.slice(7))),
    crypto.subtle.digest('SHA-256', enc.encode(env.UPLOAD_KEY)),
  ]);
  return crypto.subtle.timingSafeEqual(a, b);
}

export default {
  async fetch(request, env) {
    if (!(await authorised(request, env))) return new Response('Unauthorised', { status: 401 });
    const key = new URL(request.url).pathname.slice(1);

    // "Test connection" in EventStudio Settings.
    if (request.method === 'GET' && key === 'check') return Response.json({ ok: true, version: 1 });

    if (request.method !== 'PUT' || !OBJECT.test(key)) return new Response('Not found', { status: 404 });
    const length = Number(request.headers.get('Content-Length') || '0');
    if (!length || length > MAX_BYTES) return new Response('Bad length', { status: 413 });

    const playlist = key.endsWith('.m3u8');
    await env.MEDIA.put(key, request.body, {
      httpMetadata: {
        contentType: playlist ? 'application/vnd.apple.mpegurl' : 'video/mp2t',
        // Chunks never change; the playlist changes every 2 s and must never be served stale.
        cacheControl: playlist ? 'public, max-age=1' : 'public, max-age=31536000, immutable',
      },
    });
    return new Response(null, { status: 204 });
  },
};
