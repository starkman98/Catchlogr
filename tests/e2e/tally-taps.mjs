import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const label = 'gös · Sander lucioperca';

async function counts(n) {
  await android.waitVisibleText(`Catches (${n})`);
  await android.waitVisibleText(label);
  await android.waitVisibleText(`Total ${n}`);
  await android.waitVisibleText(`Quick ${n}`);
}

async function offline() {
  await step('Prepare gös offline and count ten quick fish');
  await android.click('OpenTally');
  await android.fill('SpeciesSearch', 'gös');
  await android.tapText(label);
  await android.waitText('Undo selection');
  await android.click('SaveTally');
  await counts(0);
  const windows = [];
  for (let i = 0; i < 10; i++) {
    const start = Date.now();
    await android.tapText('+');
    await counts(i + 1);
    windows.push([start, Date.now()]);
  }
  await android.capture(`${artifacts}/ten`);
  await step('Undo the tenth fish and restart offline with nine');
  await android.tapText('−');
  await counts(9);
  await android.restart();
  await counts(9);
  await android.capture(`${artifacts}/offline`);
  return windows;
}

async function verify(headers, trip, windows) {
  await step('Verify the tap instants, undo target and both totals on reconnect');
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const row = await waitFor('uploaded tally', async () => {
    const rows = await jsonRequest(API + '/api/tallies', { headers });
    return rows.length === 1 && rows[0];
  });
  assert.equal(row.tripId, trip.id);
  assert.equal(row.speciesId, 'urn:lsid:dyntaxa.se:Taxon:206199');
  assert.equal(row.removed, false);
  assert.equal(row.taps.length, 11);
  assert.equal(new Set(row.taps.map(t => t.id)).size, 11);
  windows.forEach(([start, end], i) => {
    const time = row.taps[i].caughtAt;
    assert(time.endsWith('Z'));
    assert(Date.parse(time) >= start - 2000 && Date.parse(time) <= end + 2000);
  });
  assert.equal(row.taps[10].undoOf, row.taps[9].id);
  assert.deepEqual(await jsonRequest(API + '/api/catches', { headers }), []);
  await counts(9);
  await android.capture(`${artifacts}/reconnected`);
  await android.click('TripHistoryButton');
  await android.waitText('LogCatchButton');
  await android.waitVisibleText('Catches (9)');
  await android.capture(`${artifacts}/history`);
}

try {
  await step('Resume an active trip with no catches');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  const trip = await jsonRequest(API + '/api/fishing-trips', {
    method: 'POST', headers,
    body: JSON.stringify({ name: TRIP, startTime: new Date(Date.now() - 3600000).toISOString(), isActive: true }),
  });
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitVisibleText('Catches (0)');
  await android.waitText('OpenTally');
  apiService('stop');
  let windows;
  try { windows = await offline(); } finally { apiService('start'); }
  await verify(headers, trip, windows);
} catch (error) {
  console.error(`Quick tally journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
