import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { chromium } from 'playwright';
import { confirmAccount, registerAccount } from './account.mjs';
import { API, jsonRequest, login } from './support.mjs';

const EMAIL = 'saved-journey@catchlogr.test';
const PASSWORD = 'Saved journey beside the reeds 42!';
export const TRIP = 'Willow Lake morning';
export const SPECIES = 'Northern pike';

/** Prepare a confirmed account and optionally a fixed trip or season through the real API. */
export async function seedFixture(state, email = EMAIL) {
  await registerAccount(email, PASSWORD);
  const browser = await chromium.launch({ headless: true });
  try {
    await confirmAccount(browser, email);
  } finally {
    await browser.close();
  }
  if (state === 'empty') return;

  const headers = await fixtureHeaders(email);
  if (state === 'season') await seedSeason(headers);
  else await seedTrip(headers);
  return headers;
}

export async function fixtureHeaders(email = EMAIL) {
  const signedIn = await login(email, PASSWORD);
  assert.equal(signedIn.status, 200, 'Fixture account must be confirmed');
  const { accessToken } = await signedIn.json();
  return { Authorization: `Bearer ${accessToken}`, 'Content-Type': 'application/json' };
}

async function seedSeason(headers) {
  const speciesId = 'urn:lsid:dyntaxa.se:Taxon:206199';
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

async function seedTrip(headers) {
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

/** Sign into the fixed synthetic account through the app and confirm its initial trip list. */
export async function signIntoFixture(android, state, email = EMAIL) {
  await android.fill('LoginEmailEntry', email);
  await android.fill('LoginPasswordEntry', PASSWORD);
  await android.click('LoginButton');
  if (state === 'empty') {
    // MAUI exposes the empty-list message and its instruction as one label.
    await android.waitText('No fishing trips yet.');
  } else {
    await android.waitVisibleText(TRIP);
  }
}
