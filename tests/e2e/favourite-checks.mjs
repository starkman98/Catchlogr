import assert from 'node:assert/strict';

const zander = 'urn:lsid:dyntaxa.se:Taxon:206199';

function liveUnits(taps) {
  return taps.reduce((total, tap) =>
    total + (tap.undoOf || tap.detailOf ? -1 : tap.batch?.quantity ?? 1), 0);
}

function exactAddition(tap, window) {
  assert.match(tap.id, /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i);
  assert.notEqual(tap.id, '00000000-0000-0000-0000-000000000000');
  assert.match(tap.caughtAt, /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z$/);
  const instant = Date.parse(tap.caughtAt);
  assert(instant >= window.start - 2000 && instant <= window.end + 2000);
  for (const field of ['batch', 'undoOf', 'detailOf']) assert(tap[field] == null);
  return { id: tap.id, caughtAt: tap.caughtAt };
}

/** Compare live fish and preserve the original timestamp string down to device ticks. */
export function verifyOuting(rows, fish, expected) {
  const { tripId, id, window, previous } = expected;
  assert.equal(rows.length, 2);
  assert(rows.every(r => !r.removed && r.tripId === tripId));
  const personal = rows.find(r => r.customSpeciesId === id && !r.speciesId);
  const catalogue = rows.find(r => r.speciesId === zander && !r.customSpeciesId);
  assert(personal && catalogue);
  const details = fish.filter(c => c.fishingTripId === tripId);
  assert.deepEqual(details.map(c => c.speciesId), [zander]);
  assert.equal(catalogue.taps?.length ?? 0, 0);
  assert.equal(liveUnits(personal.taps) + details.length, 2);
  assert.equal(personal.taps.length, 1);
  const observed = exactAddition(personal.taps[0], window);
  if (previous) assert.deepEqual(observed, previous);
  return observed;
}

const downloads = [
  /^\/api\/fishing-trips\?modifiedSince=/, /^\/api\/custom-species$/,
  /^\/api\/tallies$/, /^\/api\/catches\?modifiedSince=/,
];

// Only observe while the phone is syncing. Independent collection reads never
// use modifiedSince and must not contribute to the observed download sequence.
function observeDownloads(complete) {
  const results = [];
  return (request, response) => {
    if (request.method !== 'GET') return;
    const position = downloads.findIndex(path => path.test(request.url));
    if (position < 0) return;
    response.once('finish', () => {
      results.push({ position, status: response.statusCode, authorization: request.headers.authorization });
      if (position === downloads.length - 1) complete(results.slice());
    });
  };
}

function syncedAccount(results) {
  assert.deepEqual(results.map(r => r.position), [0, 1, 2, 3]);
  const authorization = results[0].authorization;
  assert(authorization);
  assert(results.every(r => r.status === 200));
  assert(results.every(r => r.authorization === authorization));
  return authorization;
}

async function mobileSync({ server, refresh, timeout = 60000 }) {
  let observe;
  const completed = new Promise(resolve => { observe = observeDownloads(resolve); });
  server.on('request', observe);
  let timer;
  try {
    await refresh();
    const expired = new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error('Missing completed mobile downloads')), timeout);
    });
    return syncedAccount(await Promise.race([completed, expired]));
  } finally {
    clearTimeout(timer);
    server.off('request', observe);
  }
}

async function emptyCollections(read, headers) {
  for (const path of ['fishing-trips', 'catches', 'custom-species', 'tallies'])
    assert.deepEqual(await read(headers, path), []);
}

/** Confirm the phone synced as the expected user before inspecting its empty log. */
export async function verifyEmptySync(options) {
  const { read, headers, email, checkUI, logout } = options;
  const authorization = await mobileSync(options);
  const user = await read({ Authorization: authorization }, 'auth/me');
  assert.equal(user.email, email);
  await checkUI();
  await emptyCollections(read, headers);
  if (logout) {
    await logout();
    await emptyCollections(read, headers);
  }
}
