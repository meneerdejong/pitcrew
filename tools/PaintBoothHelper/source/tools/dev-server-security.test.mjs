// A real Vite server and the real game-library middleware, bound only to loopback.
// Requests use an unknown API path, so no game folder is scanned or modified.
import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import https from 'node:https';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createServer } from 'vite';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
for (const protocol of ['http', 'https']) test(`${protocol}: game-library middleware rejects foreign origins, missing mutation origins and rebinding hosts`, async () => {
  const server = await createServer({ root, mode: protocol === 'https' ? 'https' : 'development', optimizeDeps: { noDiscovery: true, include: [] }, server: { host: '127.0.0.1', port: 0, open: false, strictPort: false }, logLevel: 'error' });
  await server.listen();
  const port = server.httpServer.address().port;
  const origin = `${protocol}://127.0.0.1:${port}`;
  function request(method, headers = {}, route = '/api/not-a-real-route') {
    return new Promise((resolve, reject) => {
      // Only the locally generated dev certificate is accepted here; production requests keep TLS verification.
      const req = (protocol === 'https' ? https : http).request({ hostname: '127.0.0.1', port, method, path: route, headers, rejectUnauthorized: false }, res => {
        let body = ''; res.on('data', value => { body += value; }); res.on('end', () => resolve({ status: res.statusCode, body, headers: res.headers }));
      }); req.on('error', reject); req.end();
    });
  }
  try {
    assert.equal((await request('GET')).status, 404, 'same-origin browser GET without Origin remains usable');
    assert.equal((await request('GET', { Origin: origin })).status, 404);
    assert.equal((await request('POST', { Origin: origin })).status, 404);
    assert.equal((await request('OPTIONS', { Origin: origin })).status, 204);
    assert.equal((await request('POST')).status, 403);
    assert.equal((await request('GET', { Origin: 'https://attacker.invalid' })).status, 403);
    assert.equal((await request('POST', { Origin: 'https://attacker.invalid' })).status, 403);
    assert.equal((await request('GET', { Host: `rebinding.invalid:${port}`, Origin: `http://rebinding.invalid:${port}` })).status, 403);
    assert.equal((await request('GET', { 'Sec-Fetch-Site': 'cross-site' })).status, 403);
    const official = await request('GET', { Origin: 'https://pitcrewdrive.nl' });
    assert.equal(official.status, 404); assert.equal(official.headers['access-control-allow-origin'], 'https://pitcrewdrive.nl');
    const index = await request('GET', {}, '/'); assert.equal(index.status, 200);
    assert.match(index.body, /PaintBooth/);
  } finally { await server.close(); }
});
