import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const speciesId = 'urn:lsid:dyntaxa.se:Taxon:206199';
const label = 'gös · Sander lucioperca';

async function season(headers) {
  const post = (path, body) => jsonRequest(API + path, { method: 'POST', headers, body: JSON.stringify(body) });
  const customSpeciesId = randomUUID();
  await post('/api/custom-species', { id: customSpeciesId, name: 'gös' });
  for (const [day, name, locationName, fish] of [
    [10, 'Legacy', null, {}],
    [11, 'Blank', 'Willow Lake', null],
    [12, 'Private', 'Willow Lake', { customSpeciesId }],
    [13, 'Bay', 'East Bay', { speciesId }],
    [14, TRIP, 'Willow Lake', { speciesId }],
  ]) {
    const startTime = `2025-06-${day}T11:00:00Z`;
    const trip = await post('/api/fishing-trips', {
      name, locationName, startTime, isActive: name === TRIP, note: 'By the reeds',
    });
    if (fish) await post(`/api/fishing-trips/${trip.id}/catches`, {
      ...fish, species: 'gös', caughtAt: startTime,
    });
  }
}

async function show(count) {
  await android.click('HistoryShow');
  await android.waitVisibleText(`Trips shown · ${count} of 5`);
}

async function selectZander() {
  await android.scrollTo('SpeciesSearch');
  await android.fill('SpeciesSearch', 'Perca lucioperca');
  await android.tapText(label);
}

async function inspect(stage, total) {
  await step(`Check zero, no matches, combined filters and detail on ${stage}`);
  await android.waitVisibleText(`Catches (${total})`);
  await android.click('TripHistoryButton');
  await android.click('HistoryFilters');
  await android.click('HistoryReset');
  await android.fill('HistoryWater', 'willow');
  await android.fill('HistoryFrom', '2025-06-11');
  await show(1);
  await android.waitVisibleText('Blank');
  await android.waitVisibleText('Catches (0)');
  await android.click('HistoryFilters');
  await android.click('HistorySpecies');
  await selectZander();
  await show(0);
  await android.waitText('No matching trips');
  await android.click('HistoryFilters');
  await android.fill('HistoryThrough', '2025-06-14');
  await show(1);
  await android.waitVisibleText(TRIP);
  await android.waitVisibleText(`Catches (${total})`);
  await android.capture(`${artifacts}/${stage}`);
  await android.openTrip(TRIP);
  await android.waitVisibleText('Active');
  await android.scrollTo('TripHistoryNote');
  await android.waitVisibleText('By the reeds');
}

async function offline() {
  apiService('stop');
  try {
    await inspect('initial', 1);
    await step('Add two quick fish offline and recheck after force-stop');
    await android.click('OpenTally');
    await selectZander();
    await android.click('SaveTally');
    await android.scrollTo('QuickCount');
    await android.tapText('+');
    await android.waitVisibleText('Catches (2)');
    await android.tapText('+');
    await android.waitVisibleText('Catches (3)');
    await android.click('TripHistoryButton');
    await android.waitVisibleText('Trips shown · 1 of 5');
    await android.waitVisibleText('Catches (3)');
    await android.restart();
    await inspect('restart', 3);
  } finally { apiService('start'); }
}

try {
  await step('Seed five outings and download the mixed season');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  await season(headers);
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitVisibleText('Active');
  await android.waitVisibleText('Catches (1)');
  await offline();
  await step('Verify the two quick fish reached the isolated API');
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const row = await waitFor('two taps', async () => {
    const rows = await jsonRequest(API + '/api/tallies', { headers });
    return rows.find(t => t.taps?.length === 2);
  });
  assert.equal(row.speciesId, speciesId);
  await inspect('synced', 3);
  await android.click('TripHistoryButton');
  await android.click('HistoryFilters');
  await android.click('HistoryReset');
  await show(5);
  await android.capture(`${artifacts}/reset`);
} catch (error) {
  console.error(`History journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
