import assert from 'node:assert/strict';
import test from 'node:test';
import { Android } from './android.mjs';

const stale = 'stale element reference';
const android = new Android('synthetic');

function simulate(t, ...errors) {
  const calls = [];
  let lookup = 0;
  t.mock.method(globalThis, 'fetch', async (url, options) => {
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
