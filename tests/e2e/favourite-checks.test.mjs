import assert from 'node:assert/strict';
import test from 'node:test';
import { EventEmitter } from 'node:events';
import { verifyEmptySync, verifyOuting } from './favourite-checks.mjs';

const zander = 'urn:lsid:dyntaxa.se:Taxon:206199';
const tap = { id: '108fc697-699d-4c80-a422-7b6f90e4d839', caughtAt: '2025-06-14T12:00:00.1234567Z' };
const time = Date.parse(tap.caughtAt);
const detail = { fishingTripId: 'trip', speciesId: zander };

function check(taps, previous, fish = [detail]) {
  const rows = [
    { tripId: 'trip', customSpeciesId: 'private', taps },
    { tripId: 'trip', speciesId: zander, taps: null },
  ];
  return verifyOuting(rows, fish, { tripId: 'trip', id: 'private', window: { start: time, end: time }, previous });
}

test('one live private tap plus one catalogue detail retains its exact identity', () => {
  const original = check([tap]);
  assert.deepEqual(original, tap);
  check([{ ...tap }], original);
  assert.throws(() => check([{ ...tap, id: 'b6f36f65-0e22-4db4-bcd6-a757cb71c444' }], original));
  assert.throws(() => check([{ ...tap, caughtAt: '2025-06-14T12:00:00.1234568Z' }], original));
});

test('one event cannot stand in for one exact live fish', () => {
  for (const change of [
    { batch: { quantity: 6 } }, { batch: { quantity: 1 } }, { undoOf: tap.id },
    { detailOf: tap.id }, { id: null }, { caughtAt: null },
    { caughtAt: '2025-06-14T12:00:00+00:00' }, { caughtAt: '2025-06-14T12:00:05Z' },
  ]) assert.throws(() => check([{ ...tap, ...change }]));
  assert.throws(() => check([tap, tap]));
  assert.throws(() => check([tap], undefined, [detail, detail]));
  assert.throws(() => check([tap], undefined, []));
});

const paths = ['fishing-trips?modifiedSince=start', 'custom-species', 'tallies', 'catches?modifiedSince=start'];

function fixture() {
  const server = new EventEmitter();
  const events = [];
  let leaked = false;
  function request(path, statusCode = 200, authorization = 'Bearer fixture') {
    const response = Object.assign(new EventEmitter(), { statusCode });
    server.emit('request', { method: 'GET', url: '/api/' + path, headers: { authorization } }, response);
    return response;
  }
  const options = {
    server, email: 'other@example.test',
    read: async (headers, path) => {
      events.push(path);
      if (path === 'auth/me') {
        assert.equal(headers.Authorization, 'Bearer fixture');
        return { email: 'other@example.test' };
      }
      return leaked && path === 'tallies' ? [{}] : [];
    },
    headers: { Authorization: 'Bearer independent' },
    checkUI: async () => events.push('UI'),
    logout: async () => events.push('logout'),
    refresh: async () => { for (const path of paths) request(path).emit('finish'); },
    timeout: 50,
  };
  return { options, events, request, leak: () => { leaked = true; } };
}

test('empty UI and authenticated reads wait for final successful mobile response and repeat reads after logout', async () => {
  const { options, events, request } = fixture();
  options.refresh = async () => {
    for (const path of paths.slice(0, -1)) request(path).emit('finish');
    const last = request(paths.at(-1));
    setImmediate(() => { events.push('finished'); last.emit('finish'); });
  };
  await verifyEmptySync(options);
  const lists = ['fishing-trips', 'catches', 'custom-species', 'tallies'];
  assert.deepEqual(events, ['finished', 'auth/me', 'UI', ...lists, 'logout', ...lists]);
  assert.equal(options.server.listenerCount('request'), 0);
});

test('missing, failed or foreign downloads cannot certify an empty account', async () => {
  for (const status of [0, 503]) {
    const { options, request } = fixture();
    options.refresh = async () => {
      for (const path of paths.slice(0, -1)) request(path).emit('finish');
      if (status) request(paths.at(-1), status).emit('finish');
    };
    await assert.rejects(verifyEmptySync(options));
    assert.equal(options.server.listenerCount('request'), 0);
  }
  const { options } = fixture();
  options.email = 'owner@example.test';
  await assert.rejects(verifyEmptySync(options));
});

test('a mixed account or out-of-order response cannot complete the expected sync', async () => {
  for (const sequence of [[0, 2, 1, 3], [0, 1, 2, 3]]) {
    const { options, request } = fixture();
    options.refresh = async () => {
      for (const index of sequence) {
        const mixed = sequence[1] === 1 && index === 2;
        request(paths[index], 200, mixed ? 'Bearer other' : 'Bearer fixture').emit('finish');
      }
    };
    await assert.rejects(verifyEmptySync(options), assert.AssertionError);
  }
});

test('a late foreign upload at refresh or logout fails authenticated isolation', async () => {
  for (const phase of ['refresh', 'logout']) {
    const { options, leak } = fixture();
    const action = options[phase];
    options[phase] = async () => { await action(); leak(); };
    await assert.rejects(verifyEmptySync(options), assert.AssertionError);
  }
});
