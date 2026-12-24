import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { Android } from './android.mjs';
import { seedFixture, signIntoFixture, fixtureHeaders, TRIP } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(join(artifacts, 'journey-step.txt'), name, { mode: 0o600 });
const exact = '2025-06-12T08:30:42.123456Z';

async function seedHistory(headers) {
  const post = (path, body) => jsonRequest(API + path, { method: 'POST', headers, body: JSON.stringify(body) });
  const trip = await post('/api/fishing-trips', {
    name: TRIP, startTime: '2025-06-12T08:00:00Z', isActive: true,
  });
  const legacy = await post(`/api/fishing-trips/${trip.id}/catches`, { species: 'löja', caughtAt: exact });
  assert.equal(legacy.speciesId ?? null, null);
  return legacy.id;
}

function shell(...args) {
  const device = process.env.E2E_DEVICE;
  assert.match(device, /^emulator-\d+$/);
  return execFileSync(join(process.env.ANDROID_HOME, 'platform-tools', 'adb'),
    ['-s', device, 'shell', ...args], { encoding: 'utf8', timeout: 15000 }).trim();
}

async function showCatch(name) {
  await android.waitText('AddCatchButton');
  await waitFor('saved catch in trip', async () => {
    const visible = await android.command('POST', `${android.prefix}/elements`, {
      using: 'xpath', value: `//*[@text="${name}" and @displayed="true"]`,
    });
    if (visible.length) return true;
    const scrolled = await android.command('POST', `${android.prefix}/elements`, {
      using: '-android uiautomator',
      value: `new UiScrollable(new UiSelector().scrollable(true)).scrollIntoView(new UiSelector().text("${name}"))`,
    });
    return scrolled.length;
  });
}

async function selectFish(query, choice, name) {
  await android.fill('SpeciesSearch', query);
  if (query === 'löja') {
    await android.waitVisibleText('löja · Alburnus alburnus');
    await android.capture(join(artifacts, 'collision'));
  }
  await android.tapText(choice);
  await android.waitVisibleText(choice);
  await android.scrollTo('SaveCatchButton');
  await android.click('SaveCatchButton');
  await showCatch(name);
}

let privateLabel;

async function addPrivate(reuse) {
  await android.click('AddCatchButton');
  await android.fill('SpeciesSearch', 'gös');
  await android.waitVisibleText('gös · Sander lucioperca');
  if (reuse) {
    await android.waitVisibleText(privateLabel);
    await android.capture(join(artifacts, 'private-collision'));
    await android.tapText(privateLabel);
  } else {
    await android.click('CreatePrivateSpecies');
    privateLabel = await waitFor('private selection', async () =>
      (await android.source()).match(/gös · Private [a-f0-9]{32}/)?.[0]);
  }
  await android.waitVisibleText(privateLabel);
  await android.scrollTo('SaveCatchButton');
  await android.click('SaveCatchButton');
  await android.waitText('AddCatchButton');
}

async function offline() {
  await android.tapText('löja');
  await selectFish('löja', 'siklöja · Coregonus albula', 'siklöja');
  await android.click('AddCatchButton');
  await selectFish('Perca lucioperca', 'gös · Sander lucioperca', 'gös');
  await android.click('AddCatchButton');
  await selectFish('Atlantic mackerel', 'makrill · Scomber scombrus', 'makrill');
  await android.restart();
  await android.waitText('AddCatchButton');
  await android.waitVisibleText(TRIP);
  await android.waitVisibleText('Catches (3)');
  await showCatch('gös');
  await showCatch('makrill');
  await android.capture(join(artifacts, 'offline'));
  await showCatch('siklöja');
  await android.tapText('siklöja');
  await android.waitVisibleText('Original text: löja');
  await android.waitVisibleText('siklöja · Coregonus albula');
  await android.back();
  await addPrivate(false);
  await android.restart();
  await android.waitText('AddCatchButton');
  await android.waitVisibleText(TRIP);
  await android.waitVisibleText('Catches (4)');
  await addPrivate(true);
  await android.waitVisibleText('Catches (5)');
  await android.capture(join(artifacts, 'private-reused'));
}

async function airplaneJourney() {
  const state = () => shell('settings', 'get', 'global', 'airplane_mode_on');
  assert.equal(state(), '0', 'Start with the emulator connected');
  apiService('stop');
  try {
    shell('cmd', 'connectivity', 'airplane-mode', 'enable');
    await waitFor('airplane mode', () => state() === '1');
    await offline();
  } finally {
    try {
      shell('cmd', 'connectivity', 'airplane-mode', 'disable');
      await waitFor('airplane mode disabled', () => state() === '0');
    } finally {
      apiService('start');
    }
  }
}

async function verifyUpload(headers, id) {
  await waitFor('API recovery', async () => (await fetch(API + '/health').catch(() => null))?.ok);
  const rows = await waitFor('five identified catches', async () => {
    const data = await jsonRequest(API + '/api/catches', { headers });
    return data.length === 5 && data.every(c => c.speciesId || c.customSpeciesId) && data;
  });
  await verifyIdentities(headers, rows, id);
  await android.restart();
  await android.waitText('AddCatchButton');
  await android.waitVisibleText(TRIP);
  await android.click('AddCatchButton');
  await android.fill('SpeciesSearch', 'gös');
  await android.waitVisibleText(privateLabel);
  await android.waitVisibleText('gös · Sander lucioperca');
  await android.capture(join(artifacts, 'reconnected'));
}

async function verifyIdentities(headers, rows, id) {
  const choices = await jsonRequest(API + '/api/custom-species', { headers });
  assert.equal(choices.length, 1);
  assert.equal(privateLabel, 'gös · Private ' + choices[0].id.replaceAll('-', ''));
  assert.equal(rows.filter(c => c.customSpeciesId === choices[0].id && !c.speciesId).length, 2);
  for (const [name, taxon] of [['gös', 206199], ['makrill', 206243], ['siklöja', 6000083]])
    assert.equal(rows.find(c => c.species === name && !c.customSpeciesId)?.speciesId, `urn:lsid:dyntaxa.se:Taxon:${taxon}`);
  const identified = rows.find(c => c.id === id);
  assert.equal(identified.originalSpecies, 'löja');
  assert.equal(identified.caughtAt, exact);
}

try {
  await step('Sign in with an active trip and one unidentified catch');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  const id = await seedHistory(headers);
  await android.start();
  await signIntoFixture(android, 'populated');
  await android.waitText('AddCatchButton');
  await android.waitVisibleText(TRIP);
  await android.waitVisibleText('löja');
  await step('Identify the ambiguous fish and save inland and coastal catches in airplane mode');
  await airplaneJourney();
  await step('Reconnect and verify catalogue and private IDs, original text and timestamp');
  await verifyUpload(headers, id);
} catch (error) {
  console.error(`Catalogue journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
