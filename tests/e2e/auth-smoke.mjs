import { recoverDownload } from './download-recovery.mjs';
import { seedFixture, TRIP, SPECIES } from './fixture.mjs';
import { raceCreates, startProxy, stopProxy } from './replay.mjs';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { chromium } from 'playwright';
import { API, jsonRequest, login } from './support.mjs';
import { confirmAccount, registerAccount } from './account.mjs';
import { Android } from './android.mjs';
import { syncFlow } from './sync-flow.mjs';
import { ownershipFlow } from './ownership-flow.mjs';

const backendOnly = process.argv.includes('--backend-only');
const email = `e2e-${randomUUID()}@catchlogr.test`;
const password = `quiet reeds beside water ${randomUUID()}`;
const android = backendOnly ? undefined : new Android();
let browser;
let step = 'start';
let tokens;

async function register() {
  if (!android) return registerAccount(email, password);
  await android.start();
  await android.waitText('LoginEmailEntry');
  await android.scrollTo('OpenRegisterButton');
  await android.click('OpenRegisterButton');
  await android.fill('RegisterEmailEntry', email);
  await android.fill('RegisterPasswordEntry', password);
  await android.fill('RegisterConfirmPasswordEntry', password);
  await android.scrollTo('RegisterButton');
  await android.click('RegisterButton');
  await android.waitText('ConfirmationEmailEntry');
}

async function rejectUnconfirmedLogin() {
  const rejected = await login(email, password);
  assert.equal(rejected.status, 401, 'Unconfirmed account must not receive tokens');
  if (!android) return;
  await android.scrollTo('ConfirmationOpenLoginButton');
  await android.click('ConfirmationOpenLoginButton');
  await android.fill('LoginEmailEntry', email);
  await android.fill('LoginPasswordEntry', password);
  await android.click('LoginButton');
  await android.waitText('The email address or password is incorrect.');
}

async function confirmInBrowser() {
  browser = await chromium.launch({ headless: true });
  // Only this disposable browser context accepts the generated local certificate.
  const recordVideo = process.env.E2E_RECORD_VIDEO === '1'
    ? { dir: join(process.env.E2E_ARTIFACTS, 'confirmation-video'), size: { width: 1280, height: 720 } }
    : undefined;
  await confirmAccount(browser, email, recordVideo);
}

async function verifyFixtures() {
  const read = (headers, path) => jsonRequest(API + '/api/' + path, { headers });
  const season = await seedFixture('season');
  const saved = await seedFixture('populated', 'saved-trip@catchlogr.test');
  const trips = await read(season, 'fishing-trips');
  assert.equal(trips.length, 5);
  assert.deepEqual(trips.filter(t => t.isActive).map(t => t.name), [TRIP]);
  const fish = await read(season, 'catches');
  const [choice] = await read(season, 'custom-species');
  const identities = trips.map(trip => {
    const rows = fish.filter(c => c.fishingTripId === trip.id);
    return [trip.name, rows.map(c => c.speciesId ?? c.customSpeciesId ?? c.species)];
  });
  const zander = 'urn:lsid:dyntaxa.se:Taxon:206199';
  assert.deepEqual(Object.fromEntries(identities), {
    Legacy: ['gös'], Blank: [], Private: [choice.id], Bay: [zander], [TRIP]: [zander],
  });
  assert.deepEqual((await read(saved, 'catches')).map(c => c.species), [SPECIES]);
  assert.deepEqual(await read(saved, 'custom-species'), []);
  const headers = { Authorization: `Bearer ${tokens.accessToken}` };
  for (const path of ['fishing-trips', 'catches', 'custom-species', 'tallies'])
    assert.deepEqual(await read(headers, path), []);
  await raceCreates(headers);
}

async function verifyAuthenticatedAccess() {
  const response = await login(email, password);
  assert.equal(response.status, 200, 'Confirmed account must receive tokens');
  tokens = await response.json();
  assert(tokens.accessToken && tokens.refreshToken, 'Real Identity tokens must be issued');
  const trips = await jsonRequest(`${API}/api/fishing-trips`, {
    headers: { Authorization: `Bearer ${tokens.accessToken}` },
  });
  assert.deepEqual(trips, [], 'New account must start with no trips');
  const anonymous = await fetch(`${API}/api/fishing-trips`);
  assert.equal(anonymous.status, 401, 'Anonymous access must remain rejected');
  if (!android) return;
  await android.click('LoginButton');
  await android.waitText('No fishing trips yet.');
}

try {
  if (android) await startProxy();
  for (const [name, action] of [
    ['registration', register],
    ['unconfirmed login rejection', rejectUnconfirmedLogin],
    ['email and Web confirmation', confirmInBrowser],
    ['confirmed login and protected API access', verifyAuthenticatedAccess],
  ]) {
    step = name;
    console.log(`STEP: ${name}`);
    await action();
    console.log(`PASS: ${name}`);
  }
  if (android) {
    step = 'trip/catch sync and offline recovery';
    await syncFlow(android, tokens, email, password);
    step = 'account resource isolation';
    await ownershipFlow(browser, tokens);
    step = 'interrupted outing download';
    await recoverDownload(android, tokens);
  } else {
    step = 'saved fixtures, account isolation and concurrent creates';
    await verifyFixtures();
  }
  if (process.env.E2E_CAPTURE_SUCCESS === '1') {
    await android?.capture(process.env.E2E_ARTIFACTS, false).catch(() => {});
  }
  console.log(backendOnly ? 'PASS: backend authentication smoke (Android omitted)' : 'PASS: Android authentication and sync E2E');
} catch (error) {
  // Browser errors can include confirmation URLs; emit no error bodies or stacks.
  console.error(`FAIL: ${step} (${error.name}); account-action URLs and credentials withheld.`);
  // Only local test-file locations; omit error messages, browser stacks and URLs.
  const frames = error.stack?.split('\n').filter(line => /\/tests\/e2e\/[\w.-]+\.mjs:\d+:\d+\)?$/.test(line)) ?? [];
  for (const frame of frames) console.error(frame);
  if (android) await android.capture(process.env.E2E_ARTIFACTS).catch(() => {});
  process.exitCode = 1;
} finally {
  try {
    if (android) stopProxy();
    await browser?.close();
  } finally {
    await android?.stop();
  }
}
