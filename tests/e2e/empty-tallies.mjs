import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { takePhoto, verifyPhoto } from './photo-flow.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const label = 'gös · Sander lucioperca';
const speciesId = 'urn:lsid:dyntaxa.se:Taxon:206199';

async function seed(headers) {
  const post = (path, body) => jsonRequest(API + path, { method: 'POST', headers, body: JSON.stringify(body) });
  const trip = await post('/api/fishing-trips', {
    name: TRIP, startTime: '2025-06-12T08:00:00Z', isActive: true,
  });
  const path = `/api/fishing-trips/${trip.id}/catches`;
  await post(path, { species: 'gös', caughtAt: '2025-06-12T08:01:00Z' });
  await post(path, { species: 'gädda', speciesId: 'urn:lsid:dyntaxa.se:Taxon:206139', caughtAt: '2025-06-12T08:02:00Z' });
  return trip.id;
}

async function prepare(term, personal = false) {
  await android.click('OpenTally');
  await android.fill('SpeciesSearch', term);
  if (personal) {
    await android.click('CreatePrivateSpecies');
    await android.waitText('gös · Private');
  } else {
    await android.tapText(label);
    await android.waitText('Undo selection');
  }
  await android.click('SaveTally');
  await waitFor('picker closed', async () => !(await android.source()).includes('SaveTally'));
  await android.waitVisibleText('Catches (3)');
}

async function expectRow(selector, total) {
  await waitFor(`visible tally ${selector} with total ${total}`, async () => {
    const matches = await android.command('POST', `${android.prefix}/elements`, {
      using: 'xpath',
      value: `//*[${selector} and @displayed="true"]/following-sibling::*[1][@text="Total ${total}" and @displayed="true"]`,
    });
    return matches.length === 1;
  });
}

async function expectTotals() {
  await android.waitVisibleText('Catches (3)');
  await expectRow(`@text="${label}"`, 1);
  await expectRow('starts-with(@text, "gös · Private ")', 0);
}

async function offline() {
  await step('Log a photographed detail, add the same tally through two names, then remove it');
  await android.click('AddCatchButton');
  await android.fill('SpeciesSearch', 'gös');
  await android.tapText(label);
  await android.scrollTo('TakePhotoButton');
  await takePhoto(android);
  await android.scrollTo('SaveCatchButton');
  await android.click('SaveCatchButton');
  await android.waitVisibleText('Catches (3)');
  await prepare('gös');
  await prepare('Perca lucioperca');
  await expectRow(`@text="${label}"`, 1);
  await android.tapText('Remove');
  await waitFor('tally removed', async () => !(await android.source()).includes('Total 1'));
  await android.waitVisibleText('Catches (3)');
  await android.capture(`${artifacts}/removed`);
  await step('Recreate the tally and add an empty private namesake, then restart offline');
  await prepare('gös');
  await prepare('gös', true);
  await expectTotals();
  await android.restart();
  await expectTotals();
  await android.capture(`${artifacts}/offline`);
}

async function verify(headers, trip) {
  await step('Reconnect and verify the memberships, private photo, and history count');
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const rows = await waitFor('two memberships', async () => {
    const data = await jsonRequest(API + '/api/tallies', { headers });
    return data.length === 2 && data;
  });
  assert(rows.every(t => !t.removed && t.tripId === trip));
  assert.equal(rows.find(t => t.speciesId === speciesId)?.revision, 3);
  assert.equal(rows.filter(t => t.customSpeciesId).length, 1);
  const detail = await waitFor('uploaded photo', async () => {
    const fish = await jsonRequest(API + '/api/catches', { headers });
    return fish.length === 3 && fish.find(c => c.speciesId === speciesId && c.photoUrl);
  });
  await verifyPhoto(detail, headers);
  await expectTotals();
  await android.capture(`${artifacts}/reconnected`);
  await android.restart();
  await expectTotals();
  await android.click('TripHistoryButton');
  await android.waitText('LogCatchButton');
  await android.waitVisibleText('Catches (3)');
  await android.capture(`${artifacts}/history`);
}

try {
  await step('Resume an active trip with one unresolved and one untallied detail');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  const trip = await seed(headers);
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitVisibleText('Catches (2)');
  apiService('stop');
  try { await offline(); } finally { apiService('start'); }
  await verify(headers, trip);
} catch (error) {
  console.error(`Empty tally journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
