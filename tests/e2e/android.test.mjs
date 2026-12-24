import assert from 'node:assert/strict';
import test from 'node:test';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { interruptDownload, recoverDownload } from './download-recovery.mjs';
import { API } from './support.mjs';
import { Android } from './android.mjs';
import { endOnlineTrip } from './sync-flow.mjs';

const stale = 'stale element reference';
const android = new Android('synthetic');

test('capture redacts private names in visible and spoken text', async t => {
  const directory = await mkdtemp(join(tmpdir(), 'catchlogr-capture-'));
  t.after(() => rm(directory, { recursive: true }));
  t.mock.method(android, 'source', async () =>
    '<node resource-id="QuickCount" text="private fish" content-desc="Count private fish" hint="private fish"/>');
  await android.capture(directory, false);
  const xml = await readFile(join(directory, 'ui.xml'), 'utf8');
  assert.match(xml, /QuickCount/);
  assert.doesNotMatch(xml, /private fish/);
});

function simulate(t, ...errors) {
  const calls = [];
  let lookup = 0;
  t.mock.method(globalThis, 'fetch', async (url, options) => {
    if (url.startsWith(`${API}/api/fishing-trips`)) return Response.json({ id: 'synthetic-trip' });
    const path = new URL(url).pathname.replace('/session/synthetic/', '');
    if (path === 'elements') {
      calls.push(JSON.parse(options.body).value);
      return Response.json({ value: [{ 'element-6066-11e4-a52e-4f735466cecf': ++lookup }] });
    }
    calls.push(path);
    const error = errors.shift();
    return error
      ? Response.json({ value: { error, message: 'private details' } }, { status: 404 })
      : Response.json({ value: null });
  });
  return calls;
}

test('trip navigation re-locates the same displayed row after a stale click', async t => {
  const calls = simulate(t, stale);
  await android.openTrip('Offline E2E trip');
  const selector = '//*[@text="Offline E2E trip" and @displayed="true"]';
  assert.deepEqual(calls, [selector, 'element/1/click', selector, 'element/2/click']);
});

test('before the outage a stale trip row is located again and the trip ends once', async t => {
  const calls = simulate(t, stale);
  await endOnlineTrip(android);
  const row = '//*[@text="Online E2E trip" and @displayed="true"]';
  assert.deepEqual(calls.slice(0, 4), [row, 'element/1/click', row, 'element/2/click']);
  assert.match(calls[4], /EndTripButton/);
  assert.deepEqual(calls.slice(5), ['element/3/click', '//*[@text="Ended" and @displayed="true"]']);
});

function simulateRecovery(t, ...rowErrors) {
  const calls = simulate(t, null, ...rowErrors); // History opens on the first click.
  const path = '/api/catches?cursor=synthetic';
  const response = { statusCode: 200, resume() {} };
  t.mock.method(android, 'refresh', async () => {
    assert.equal(interruptDownload('GET', path, response, { destroyed: false, destroy() {} }), true);
  });
  t.mock.method(android, 'restart', async () => {
    assert.equal(interruptDownload('GET', path, response, { once: (_, finish) => finish() }), false);
  });
  t.mock.method(android, 'source', async () => 'Catches (2)');
  t.mock.method(android, 'capture', async () => {});
  return calls;
}

test('interrupted download re-locates a stale Reed Bay row and verifies both fish', async t => {
  const calls = simulateRecovery(t, stale);
  await recoverDownload(android, { accessToken: 'synthetic' });
  const row = '//*[@text="Reed Bay recovery" and @displayed="true"]';
  assert.match(calls[0], /TripHistoryButton/);
  assert.deepEqual(calls.slice(1), [
    'element/1/click', row, 'element/2/click', row, 'element/3/click',
    '//*[@text="Bay perch" and @displayed="true"]',
    '//*[@text="Bay pike" and @displayed="true"]',
  ]);
  assert.equal(android.source.mock.callCount(), 1);
  assert.equal(android.capture.mock.callCount(), 1);
});

for (const errors of [[stale, stale], ['no such element']]) {
  test(`Reed Bay navigation stops after ${errors.join(' then ')}`, async t => {
    const calls = simulateRecovery(t, ...errors);
    await assert.rejects(recoverDownload(android, { accessToken: 'synthetic' }),
      { name: `WebDriverError (${errors.at(-1)})` });
    assert.equal(calls.length, 2 + 2 * errors.length);
    assert.equal(android.capture.mock.callCount(), 0);
  });
}

test('a stale End Trip click fails without repeating the mutation', async t => {
  const calls = simulate(t, null, stale);
  await assert.rejects(endOnlineTrip(android), { name: 'WebDriverError (stale element reference)' });
  assert.match(calls[2], /EndTripButton/);
  assert.equal(calls.length, 4);
});

test('a second stale click fails', async t => {
  const calls = simulate(t, stale, stale);
  await assert.rejects(android.openTrip('Trip'), { name: 'WebDriverError (stale element reference)' });
  assert.equal(calls.length, 4);
});

test('other failures are terminal and only allowlisted categories are disclosed', async t => {
  for (const [error, label] of [['no such element', 'no such element'], ['private details', 'unclassified']]) {
    const calls = simulate(t, error);
    await assert.rejects(android.openTrip('Trip'), e => {
      assert.equal(e.name, `WebDriverError (${label})`);
      assert.doesNotMatch(e.stack, /private details/);
      return true;
    });
    assert.equal(calls.length, 2);
    t.mock.restoreAll();
  }
});

test('stale save and ordinary text clicks are never repeated', async t => {
  const calls = simulate(t, stale, stale);
  await assert.rejects(android.click('SaveCatchButton'), { name: 'WebDriverError (stale element reference)' });
  await assert.rejects(android.tapText('Save'), { name: 'WebDriverError (stale element reference)' });
  assert.equal(calls.length, 4);
});
