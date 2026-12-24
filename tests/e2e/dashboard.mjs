import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const theme = process.env.E2E_THEME;
const species = 'Dashboard perch';
const entry = process.env.E2E_DASHBOARD_ENTRY;
const tripName = 'Dashboard outing';

function night(...args) {
  const device = process.env.E2E_DEVICE;
  assert.match(device, /^emulator-\d+$/);
  return execFileSync(`${process.env.ANDROID_HOME}/platform-tools/adb`,
    ['-s', device, 'shell', 'cmd', 'uimode', 'night', ...args], { encoding: 'utf8', timeout: 10000 });
}

async function expectActive() {
  await android.waitText('EndTripButton');
  await android.waitVisibleText('Active');
  await android.waitVisibleText('Catches (1)');
  await android.waitVisibleText(species);
  if (entry === 'start') await android.waitVisibleText(tripName);
}

async function openFirstDetail() {
  if (entry === 'start') {
    await step('Start an offline outing and add its first detail');
    await android.click('AddTripButton');
    await android.fill('TripNameEntry', tripName);
    await android.scrollTo('SaveTripButton');
    await android.click('SaveTripButton');
    await android.waitText('EndTripButton');
    await android.waitVisibleText(tripName);
    await android.waitVisibleText('Catches (0)');
    await android.click('AddCatchButton');
    return;
  }

  await step('Cancel the first detail and confirm empty History');
  await android.click('LogCatchButton');
  await android.scrollTo('CatchSpeciesEntry');
  await android.fill('CatchSpeciesEntry', 'Discard');
  await android.scrollTo('SaveCatchButton');
  await android.tapText('Cancel');
  await android.waitText('No fishing trips yet.');
  await android.click('LogCatchButton');
}

async function firstCatch() {
  apiService('stop');
  try {
    await openFirstDetail();
    await step('Save the first detail offline and relaunch directly into the outing');
    await android.scrollTo('CatchSpeciesEntry');
    await android.fill('CatchSpeciesEntry', species);
    await android.scrollTo('SaveCatchButton');
    await android.click('SaveCatchButton');
    await expectActive();
    await android.restart();
    await expectActive();
    await android.capture(`${artifacts}/offline`);
  } finally {
    apiService('start');
  }
}

async function checkPair(headers) {
  const trips = await jsonRequest(`${API}/api/fishing-trips`, { headers });
  const fish = await jsonRequest(`${API}/api/catches`, { headers });
  assert.equal(trips.length, 1);
  if (entry === 'start') assert.equal(trips[0].name, tripName);
  assert.equal(fish.length, 1);
  assert.equal(fish[0].species, species);
  assert.equal(fish[0].fishingTripId, trips[0].id);
  return trips[0];
}

async function reconnect(headers) {
  await step('Reconnect and verify exactly one linked pair, then return to idle');
  await waitFor('API restart', async () => (await fetch(`${API}/health`).catch(() => null))?.ok);
  await waitFor('automatic upload', async () => (await jsonRequest(`${API}/api/catches`, { headers })).length > 0);
  const trip = await checkPair(headers);
  assert.equal(trip.isActive, true);
  await android.restart();
  await expectActive();
  await android.capture(`${artifacts}/reconnected`);
  await android.click('TripHistoryButton');
  await android.waitVisibleText(trip.name);
  await android.waitVisibleText('Catches (1)');
  await android.click('AddTripButton');
  await android.waitText('Resolve previous trips');
  await android.click('android:id/button1'); // Positive action on the native review dialog.
  await expectActive();
  await android.click('EndTripButton');
  await android.waitText('LogCatchButton');
  await android.waitVisibleText('Ended');
  await waitFor('closure', async () => {
    const ended = await checkPair(headers);
    assert.equal(ended.id, trip.id);
    return ended.isActive === false;
  });
  await android.capture(`${artifacts}/idle`);
}

let original;
try {
  assert(['light', 'dark'].includes(theme));
  assert(['log', 'start'].includes(entry));
  await step(`Prepare an empty account in ${theme} mode`);
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  original = night().trim().match(/\b(yes|no|auto)$/)?.[1];
  assert(original, 'Unknown emulator night mode');
  const mode = theme === 'dark' ? 'yes' : 'no';
  night(mode);
  assert(night().trim().endsWith(mode));
  await android.start();
  await signIntoFixture(android, 'empty');
  await firstCatch();
  await reconnect(headers);
} catch (error) {
  console.error(`Dashboard journey failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  try {
    await android.stop();
  } finally {
    if (original) night(original);
  }
}
