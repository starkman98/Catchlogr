import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { startProxy, stopProxy } from './replay.mjs';
import { verifyEmptySync, verifyOuting } from './favourite-checks.mjs';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const other = 'second-angler@catchlogr.test';
const catalogue = 'gös · Sander lucioperca';
const read = (headers, path) => jsonRequest(API + '/api/' + path, { headers });

async function beside(label, action, click = false) {
  const element = await waitFor('unique visible action beside species', async () => {
    const matches = await android.command('POST', `${android.prefix}/elements`, {
      using: 'xpath',
      value: `//*[@text="${label}" and @displayed="true"]/following-sibling::*[1][@text="${action}" and @displayed="true"]`,
    });
    return matches.length === 1 && matches[0]['element-6066-11e4-a52e-4f735466cecf'];
  });
  if (click) await android.command('POST', `${android.prefix}/element/${element}/click`, {});
}

async function prepareTally(label) {
  // A tally behind the picker can have exactly the same label as the result.
  const button = await waitFor('unique selectable species', async () => {
    const matches = await android.command('POST', `${android.prefix}/elements`, {
      using: 'xpath', value: `//*[@text="${label}" and @clickable="true" and @displayed="true"]`,
    });
    return matches.length === 1 && matches[0]['element-6066-11e4-a52e-4f735466cecf'];
  });
  await android.command('POST', `${android.prefix}/element/${button}/click`, {});
  await android.waitText('Undo selection');
  await android.click('SaveTally');
  await waitFor('tally saved', async () => !(await android.source()).includes('SaveTally'));
}

async function totals(personal) {
  await android.waitVisibleText('Catches (2)');
  await beside(personal, 'Total 1');
  await beside(catalogue, 'Total 1');
}

async function offline(personal) {
  await step('Pin private gös, count one, prepare catalogue gös and force-stop offline');
  await android.click('OpenTally');
  await android.fill('SpeciesSearch', 'gös');
  await beside(personal, 'Favourite', true);
  await beside(personal, 'Unfavourite');
  await prepareTally(personal);
  const start = Date.now();
  await android.tapText('+');
  await android.waitVisibleText('Catches (2)');
  const end = Date.now();
  await android.click('OpenTally');
  await android.fill('SpeciesSearch', 'Perca lucioperca');
  await prepareTally(catalogue);
  await totals(personal);
  await android.restart();
  await totals(personal);
  await android.click('OpenTally');
  await beside(personal, 'Unfavourite');
  await beside(catalogue, 'Favourite');
  const picker = (await android.source()).split('SpeciesSearch').at(-1);
  assert(picker.includes(personal) && picker.indexOf(personal) < picker.indexOf(catalogue));
  await android.capture(`${artifacts}/pinned`);
  await prepareTally(personal);
  await totals(personal);
  return { start, end };
}

async function verifyOwner(headers, id, window, previous) {
  const trips = await read(headers, 'fishing-trips');
  assert.equal(trips.length, 5);
  const trip = trips.find(t => t.name === TRIP);
  const rows = await waitFor('both memberships and one tap', async () => {
    const data = await read(headers, 'tallies');
    return data.length === 2 && data.some(r => r.taps?.length) && data;
  });
  const fish = await read(headers, 'catches');
  assert.equal(fish.length, 4);
  return verifyOuting(rows, fish, { tripId: trip.id, id, window, previous });
}

async function signOut() {
  await android.waitText('LogCatchButton');
  await android.click('More options');
  await android.tapText('Sign out');
  await android.waitText('LoginEmailEntry');
}

async function checkEmpty(stage) {
  await android.waitText('No fishing trips yet.');
  await android.waitVisibleText('Trips shown · 0 of 0');
  await android.click('HistoryFilters');
  assert.doesNotMatch(await android.source(), /gös · Private|Clear species|Willow Lake/);
  await android.scrollTo('HistorySpecies');
  await android.click('HistorySpecies');
  await android.scrollTo('SpeciesSearch');
  await android.fill('SpeciesSearch', 'gös');
  await beside(catalogue, 'Favourite');
  assert.doesNotMatch(await android.source(), /gös · Private|Unfavourite|Clear species|Willow Lake/);
  await android.capture(`${artifacts}/${stage}`);
  await android.click('HistoryShow');
}

async function reconnect() {
  apiService('start');
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
}

async function leaveFilteredHistory(personal) {
  await step('Filter the season by private gös and water before signing out');
  await android.click('TripHistoryButton');
  await android.waitVisibleText('Trips shown · 5 of 5');
  await android.waitVisibleText('Catches (2)');
  await android.click('HistoryFilters');
  await android.fill('HistoryWater', 'Willow Lake');
  await android.scrollTo('HistorySpecies');
  await android.click('HistorySpecies');
  await android.scrollTo('SpeciesSearch');
  await android.tapText(personal);
  await android.click('HistoryShow');
  await android.waitVisibleText('Trips shown · 2 of 5');
  await android.waitVisibleText('Private');
  await android.capture(`${artifacts}/private-history`);
  await signOut();
}

async function switchAccounts(personal, server) {
  await leaveFilteredHistory(personal);
  await step('Switch to a clean account, restart offline and check isolation after reconnect');
  const account = {
    server, read, email: other, headers: await fixtureHeaders(other),
    refresh: () => signIntoFixture(android, 'empty', other),
  };
  await verifyEmptySync({
    ...account, checkUI: () => checkEmpty('empty'),
  });
  apiService('stop');
  try {
    await android.restart();
    await checkEmpty('empty-restart');
  } finally { await reconnect(); }
  await step('Observe completed downloads and recheck all four collections after logout');
  await verifyEmptySync({
    ...account, refresh: () => android.refresh(),
    checkUI: () => checkEmpty('empty-reconnected'), logout: signOut,
  });
  await step('Sign the second account back in and verify its log after logout preparation');
  await verifyEmptySync({
    ...account, checkUI: () => checkEmpty('empty-returned'), logout: signOut,
  });
  await step('Return to the first outing, remove the favourite and verify persistence');
  await signIntoFixture(android, 'season');
  await totals(personal);
  await android.click('OpenTally');
  await beside(personal, 'Unfavourite', true);
  await beside(personal, 'Favourite');
  await android.restart();
  await totals(personal);
  await android.click('OpenTally');
  await beside(personal, 'Favourite');
  await android.capture(`${artifacts}/returned`);
}

try {
  const server = await startProxy();
  await step('Confirm two accounts and resume the five-trip season');
  const headers = await seedFixture('season');
  await seedFixture('empty', other);
  const [choice] = await read(headers, 'custom-species');
  const personal = 'gös · Private ' + choice.id.replaceAll('-', '');
  await android.start();
  await signIntoFixture(android, 'season');
  await android.waitVisibleText('Catches (1)');
  apiService('stop');
  let window;
  try { window = await offline(personal); } finally { await reconnect(); }
  await step('Check the original detail and private tap against the API');
  const tap = await verifyOwner(headers, choice.id, window);
  await totals(personal);
  await switchAccounts(personal, server);
  await verifyOwner(await fixtureHeaders(), choice.id, window, tap);
} catch (error) {
  console.error(`Favourite switch failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  try { await android.stop(); } finally { stopProxy(); }
}
