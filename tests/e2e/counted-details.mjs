import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture, TRIP } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const label = 'gös · Sander lucioperca';
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: '600' });

async function counts(quick, total) {
  await android.waitVisibleText(`Catches (${total})`);
  await android.scrollTo('QuickCount');
  await android.waitVisibleText(`Total ${total}`);
  await android.waitVisibleText(`Quick ${quick}`);
}

async function press(id) {
  await android.scrollTo(id);
  await android.click(id);
}

async function selectFish() {
  await android.fill('SpeciesSearch', 'gös');
  await android.tapText(label);
  await android.waitText('Undo selection');
}

async function attach(timing) {
  await press('DetailSource');
  const element = await waitFor('newest addition', async () => {
    const matches = await android.command('POST', `${android.prefix}/elements`, {
      using: 'xpath', value: '//*[starts-with(@text,"#1 · ") and @displayed="true"]',
    });
    return matches[0]?.['element-6066-11e4-a52e-4f735466cecf'];
  });
  await android.command('POST', `${android.prefix}/element/${element}/click`, {});
  await press('DetailCounted');
  await android.waitText('CountedSpecies');
  if (timing) {
    await android.scrollTo('InheritedTiming');
    await android.waitText(timing);
  }
  await android.scrollTo('CatchLengthEntry');
  await android.fill('CatchLengthEntry', '43');
  await press('SaveCatchButton');
}

async function exact() {
  await step('Count ten and undo the last fish');
  await android.click('OpenTally');
  await selectFish();
  await android.click('SaveTally');
  await counts(0, 0);
  for (let n = 1; n <= 10; n++) {
    await android.tapText('+');
    await counts(n, n);
  }
  await android.tapText('−');
  await counts(9, 9);
  await step('Detail one of nine, then log a new detailed fish');
  await attach();
  await counts(8, 9);
  await android.capture(`${artifacts}/attached`);
  await android.tapText('Log detailed catch');
  await selectFish();
  await press('SaveCatchButton');
  await counts(8, 10);
}

async function grouped() {
  for (const [timing, quick, total] of [['Approx.', 10, 12], ['Time unknown', 11, 14]]) {
    await step(`Add two and detail one with inherited timing ${timing}`);
    await press('OpenBatch');
    await android.scrollTo('BatchQuantity');
    await android.fill('BatchQuantity', '2');
    if (timing === 'Approx.') {
      await press('BatchTiming');
      await android.tapText('Approximate interval');
      await android.scrollTo('BatchTo');
      await android.fill('BatchFrom', '00:00');
      await android.fill('BatchTo', '00:01');
    }
    await press('SaveBatch');
    await counts(quick, total);
    await attach(timing);
    await counts(quick - 1, total);
  }
}

async function checkRemote(headers, expected) {
  await waitFor('API restart', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const fish = await waitFor('details uploaded', async () => {
    const rows = await jsonRequest(API + '/api/catches', { headers });
    return rows.length === expected && rows;
  });
  const [row] = await jsonRequest(API + '/api/tallies', { headers });
  const conversions = row.taps.filter(t => t.detailOf);
  assert.equal(conversions.length, expected - 1);
  assert.equal(conversions[0].detailOf, row.taps[8].id);
  for (const op of conversions) {
    const source = row.taps.find(t => t.id === op.detailOf);
    const detail = fish.find(c => c.clientCreateId === op.id);
    assert.equal(detail.length, 43);
    assert.equal(detail.speciesId, row.speciesId);
    if (source.batch) {
      const { quantity, ...timing } = source.batch;
      assert.equal(quantity, 2);
      assert.equal(detail.caughtAt, null);
      assert.deepEqual(detail.timing, timing);
    } else {
      assert.equal(Date.parse(detail.caughtAt), Date.parse(source.caughtAt));
    }
  }
}

async function cycle(headers, journey, quick, total) {
  apiService('stop');
  try {
    await journey();
    await android.restart();
    await counts(quick, total);
    await android.capture(`${artifacts}/offline-${total}`);
  } finally { apiService('start'); }
  await checkRemote(headers, total - quick);
  await counts(quick, total);
  await android.capture(`${artifacts}/synced-${total}`);
}

try {
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  await jsonRequest(API + '/api/fishing-trips', {
    method: 'POST', headers,
    body: JSON.stringify({ name: TRIP, startTime: new Date(Date.now() - 86400000).toISOString(), isActive: true }),
  });
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitVisibleText('Catches (0)');
  await cycle(headers, exact, 8, 10);
  await cycle(headers, grouped, 10, 14);
} catch (error) {
  console.error(`Counted details failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
