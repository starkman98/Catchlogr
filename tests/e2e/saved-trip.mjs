import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { chromium } from 'playwright';
import { confirmAccount, registerAccount } from './account.mjs';
import { Android } from './android.mjs';
import { API, jsonRequest, login } from './support.mjs';

const EMAIL = 'saved-journey@catchlogr.test';
const PASSWORD = 'Saved journey beside the reeds 42!';
const TRIP = 'Willow Lake morning';
const SPECIES = 'Northern pike';
const artifacts = process.env.E2E_ARTIFACTS;
const android = new Android();
let step;

async function seedTrip() {
  await registerAccount(EMAIL, PASSWORD);
  const browser = await chromium.launch({ headless: true });
  try {
    await confirmAccount(browser, EMAIL);
  } finally {
    await browser.close();
  }

  const signedIn = await login(EMAIL, PASSWORD);
  assert.equal(signedIn.status, 200, 'Fixture account must be confirmed');
  const { accessToken } = await signedIn.json();
  const headers = { Authorization: `Bearer ${accessToken}`, 'Content-Type': 'application/json' };
  const trip = await jsonRequest(`${API}/api/fishing-trips`, {
    method: 'POST', headers,
    body: JSON.stringify({
      name: TRIP, locationName: 'Willow Lake', startTime: '2025-06-12T08:00:00Z',
      endTime: '2025-06-12T10:00:00Z',
    }),
  });
  await jsonRequest(`${API}/api/fishing-trips/${trip.id}/catches`, {
    method: 'POST', headers,
    body: JSON.stringify({
      species: SPECIES, length: 42, weight: 900, caughtAt: '2025-06-12T08:30:00Z',
    }),
  });
}

async function doStep(name, action) {
  step = name;
  await writeFile(join(artifacts, 'journey-step.txt'), name, { mode: 0o600 });
  console.log(`STEP: ${name}`);
  await action();
}

async function openSavedTrip() {
  await android.tapText(TRIP);
  await android.waitVisibleText('Catches (1)');
  await android.waitVisibleText(SPECIES);
}

try {
  await doStep('create the confirmed synthetic account and saved trip with one catch', seedTrip);
  await doStep('sign in and open Willow Lake morning', async () => {
    await android.start();
    await android.fill('LoginEmailEntry', EMAIL);
    await android.fill('LoginPasswordEntry', PASSWORD);
    await android.click('LoginButton');
    await openSavedTrip();
  });
  await doStep('relaunch and reopen the saved trip with its Northern pike catch', async () => {
    await android.restart();
    await openSavedTrip();
  });
} catch (error) {
  console.error(`FAIL: ${step} (${error.name})`);
  if (android.prefix) await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
