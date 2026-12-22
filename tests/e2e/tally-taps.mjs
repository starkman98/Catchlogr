import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { writeFile } from 'node:fs/promises';
import { setTimeout as delay } from 'node:timers/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { API, PACKAGE, jsonRequest, waitFor } from './support.mjs';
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

async function burst() {
  const plus = await android.waitVisibleText('+');
  const minus = await android.waitVisibleText('−');
  const actions = [...Array(10).fill(plus), minus].flatMap(element => [
    { type: 'pointerMove', duration: 0, origin: { 'element-6066-11e4-a52e-4f735466cecf': element }, x: 0, y: 0 },
    { type: 'pointerDown', button: 0 },
    { type: 'pause', duration: 50 },
    { type: 'pointerUp', button: 0 },
    { type: 'pause', duration: 65 },
  ]);
  await android.command('POST', `${android.prefix}/actions`, {
    actions: [{ type: 'pointer', id: 'finger', parameters: { pointerType: 'touch' }, actions }],
  });
}

async function restartWithHistory() {
  const app = script => android.command('POST', `${android.prefix}/execute/sync`, {
    script, args: [{ appId: PACKAGE }],
  });
  await app('mobile: terminateApp');
  const reader = fileURLToPath(new URL('./tally_history.py', import.meta.url));
  const history = JSON.parse(execFileSync('python3', [reader], { encoding: 'utf8', timeout: 30000 }));
  await app('mobile: activateApp');
  return history;
}

async function addSeveral(quantity, earlier) {
  await android.tapText('Add several');
  await android.fill('BatchQuantity', String(quantity));
  if (earlier) {
    await android.click('BatchTiming');
    await android.tapText('Approximate interval');
    await android.scrollTo('BatchTo');
    await android.fill('BatchFrom', '00:00');
    await android.fill('BatchTo', '00:01');
  }
  await android.scrollTo('SaveBatch');
  await android.click('SaveBatch');
}

// Keep the tap and editor opening on the same local day, after the 00:00–00:01 interval.
async function avoidMidnight() {
  const device = process.env.E2E_DEVICE;
  assert.match(device, /^emulator-\d+$/);
  const clock = execFileSync(`${process.env.ANDROID_HOME}/platform-tools/adb`,
    ['-s', device, 'shell', 'date', '+%H:%M:%S'], { encoding: 'utf8', timeout: 15000 }).trim();
  assert.match(clock, /^\d{2}:\d{2}:\d{2}$/);
  const [hours, minutes, seconds] = clock.split(':').map(Number);
  const elapsed = hours * 3600 + minutes * 60 + seconds;
  const sinceMidnight = elapsed >= 86400 - 60 ? elapsed - 86400 : elapsed;
  if (sinceMidnight < 61) await delay((61 - sinceMidnight) * 1000);
}

async function mixed() {
  await avoidMidnight();
  await step('Add an exact fish, three earlier fish and two unknown fish');
  await android.tapText('+');
  await counts(1);
  await addSeveral(3, true);
  await counts(4);
  await addSeveral(2, false);
  await counts(6);
  await android.tapText('−');
  await counts(5);
  const history = await restartWithHistory();
  const [exact, earlier, unknown, correction] = history.slice(20);
  assert(exact.caughtAt.endsWith('Z'));
  assert.equal(earlier.caughtAt, null);
  assert.equal(unknown.caughtAt, null);
  assert.equal(earlier.batch.precision, 'Approximate');
  assert.equal(earlier.batch.quantity, 3);
  assert(Date.parse(earlier.batch.toUtc) < Date.parse(exact.caughtAt));
  assert.equal(Date.parse(earlier.batch.toUtc) - Date.parse(earlier.batch.fromUtc), 60000);
  assert.deepEqual(unknown.batch, { quantity: 2, precision: 'Unknown', fromUtc: null, toUtc: null });
  assert.equal(correction.undoOf, unknown.id);
  await counts(5);
  await android.capture(`${artifacts}/mixed-offline`);
  for (let left = 4; left >= 0; left--) {
    await android.tapText('−');
    await counts(left);
  }
  await android.capture(`${artifacts}/mixed-zero`);
  return history;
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
  await step('Undo down to zero, then count ten and undo immediately in one burst');
  await android.tapText('−');
  await counts(9);
  for (let remaining = 8; remaining >= 0; remaining--) {
    await android.tapText('−');
    await counts(remaining);
  }
  const partial = await mixed();
  await step('Verify undo order and rapid taps after returning to zero');
  await burst();
  await counts(9);
  await android.capture(`${artifacts}/burst`);
  const history = await restartWithHistory();
  assert.equal(history.length, 40);
  assert.deepEqual(history.slice(0, 24), partial);
  assert.deepEqual(history.slice(24, 29).map(t => t.undoOf), [22, 21, 21, 21, 20].map(i => history[i].id));
  assert.equal(history[39].undoOf, history[38].id);
  await counts(9);
  await android.capture(`${artifacts}/offline`);
  return { windows, history };
}

async function verify(headers, trip, { windows, history }) {
  await step('Verify the tap instants, undo target and both totals on reconnect');
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const row = await waitFor('uploaded tally', async () => {
    const rows = await jsonRequest(API + '/api/tallies', { headers });
    return rows.length === 1 && rows[0];
  });
  assert.equal(row.tripId, trip.id);
  assert.equal(row.speciesId, 'urn:lsid:dyntaxa.se:Taxon:206199');
  assert.equal(row.removed, false);
  assert.deepEqual(row.taps, history);
  assert.equal(new Set(row.taps.map(t => t.id)).size, history.length);
  for (const tap of history.slice(29, 39)) assert(tap.caughtAt.endsWith('Z'));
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
    body: JSON.stringify({ name: TRIP, startTime: new Date(Date.now() - 86400000).toISOString(), isActive: true }),
  });
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitVisibleText('Catches (0)');
  await android.waitText('OpenTally');
  apiService('stop');
  let evidence;
  try { evidence = await offline(); } finally { apiService('start'); }
  await verify(headers, trip, evidence);
} catch (error) {
  console.error(`Quick tally journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
