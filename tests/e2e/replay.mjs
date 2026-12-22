import { interruptDownload } from './download-recovery.mjs';
import { observeResponse } from './edit-race.mjs';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createServer, request } from 'node:http';
import { once } from 'node:events';
import { API, jsonRequest, waitFor } from './support.mjs';

// Only the full journey arms faults. The account-switch journey observes successful downloads.
let target;
let dropped;
let blockTripDownload;
function blockDownload(method, url) {
  return blockTripDownload && method === 'GET' && url.startsWith('/api/fishing-trips?');
}

function forward(outgoing, response) {
  outgoing.writeHead(response.statusCode, response.headers);
  response.pipe(outgoing);
}

const proxy = createServer((incoming, outgoing) => {
  const { method, url, headers } = incoming;
  if (blockDownload(method, url)) {
    outgoing.destroy();
    return;
  }
  const upstream = request({ hostname: '127.0.0.1', port: 15002, method, path: url, headers }, response => {
    if (interruptDownload(method, url, response, outgoing)) return;
    if (observeResponse(method, url, response, outgoing)) return;
    if (method !== 'POST' || response.statusCode !== 201) return forward(outgoing, response);
    if (target?.test(url)) {
      response.resume();
      response.on('end', () => {
        blockTripDownload = url === '/api/fishing-trips';
        dropped = true;
        outgoing.destroy();
      });
      return;
    }
    if (url === '/api/fishing-trips') blockTripDownload = false;
    forward(outgoing, response);
  });
  upstream.on('error', () => outgoing.destroy());
  incoming.pipe(upstream);
});

export async function startProxy() {
  assert.equal(process.env.E2E_API_PORT, '15002');
  proxy.listen(15001, '127.0.0.1');
  await once(proxy, 'listening');
  return proxy;
}

export function stopProxy() {
  proxy.close();
  proxy.closeAllConnections();
}

export function dropTripReply() {
  target = /^\/api\/fishing-trips$/;
  dropped = false;
}

export async function recoverReplies(android) {
  await waitFor('lost trip reply', () => dropped);
  target = /^\/api\/fishing-trips\/[^/]+\/catches$/;
  dropped = false;
  await android.restart();
  await android.waitText('Offline E2E trip');
  await waitFor('lost catch reply', () => dropped);
  target = undefined;
  await android.restart();
  await android.waitText('Offline E2E trip');
  await android.waitText('AddCatchButton');
  await android.waitText('Offline E2E perch');
  await android.waitText('Catches (1)');
  await android.capture(`${process.env.E2E_ARTIFACTS}/recovered`);
  await android.back();
  console.log('PASS: dropped trip and catch 201 replies, reopened details show Catches (1)');
}

async function race(url, fields, headers) {
  const clientCreateId = randomUUID();
  const post = () => jsonRequest(url, {
    method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' },
    body: JSON.stringify({ ...fields, clientCreateId }),
  });
  const [first, second] = await Promise.all([post(), post()]);
  assert.equal(first.clientCreateId, clientCreateId);
  assert.equal(first.id, second.id);
  return first.id;
}

export async function raceCreates(headers) {
  const trips = `${API}/api/fishing-trips`;
  const trip = await race(trips, { name: 'Race', startTime: '2025-06-01T10:00:00Z' }, headers);
  const fish = { species: 'Pike', caughtAt: '2025-06-01T11:00:00Z' };
  const path = `${trips}/${trip}/catches`;
  assert.notEqual(await race(path, fish, headers), await race(path, fish, headers));
  assert.equal((await jsonRequest(trips, { headers })).length, 1);
  assert.equal((await jsonRequest(path, { headers })).length, 2);
  console.log('PASS: concurrent creates, one trip and two intentional identical fish');
}
