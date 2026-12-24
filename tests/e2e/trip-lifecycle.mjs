import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { writeFile } from 'node:fs/promises';
import { Android } from './android.mjs';
import { seedFixture, signIntoFixture, fixtureHeaders } from './fixture.mjs';
import { API, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });

function seedAmbiguousRows() {
  const project = process.env.E2E_COMPOSE_PROJECT;
  assert.match(project ?? '', /^catchlogr-e2e-[a-f0-9]{12}$/);
  execFileSync('docker', ['compose', '--project-name', project, '--file', 'deploy/e2e/compose.yml',
    'exec', '-T', 'db', 'psql', '-U', 'catchlogr_e2e', '-v', 'ON_ERROR_STOP=1'], {
    input: `
      INSERT INTO "FishingTrips" ("Id","UserId","Name","StartTime","CreatedAt","LastModified")
      SELECT gen_random_uuid(),"UserId",n,now()-interval '1 day',now(),now()
      FROM "FishingTrips" CROSS JOIN unnest(ARRAY['Legacy A','Legacy B']) n;
      INSERT INTO "Catches" ("Id","TripId","Species","CaughtAt","LastModified")
      SELECT gen_random_uuid(),"Id",'Pike',now()-interval '12 hours',now() FROM "FishingTrips" WHERE "Name"='Legacy A';`,
  });
}

async function offlineOuting() {
  apiService('stop');
  try {
    await android.click('AddTripButton');
    await android.scrollTo('SaveTripButton');
    await android.click('SaveTripButton');
    await android.waitVisibleText('Active');
    await android.click('EndTripButton');
    await android.waitVisibleText('Ended');
    await android.restart();
    await android.waitVisibleText('Ended');
    await android.waitVisibleText('Catches (0)');
    await android.capture(`${artifacts}/zero`);
  } finally {
    apiService('start');
  }
}

async function reviewLegacy() {
  await android.refresh();
  await android.tapText('Legacy A');
  await android.waitVisibleText('Pike');
  await android.click('EndUnknownButton');
  await android.waitVisibleText('Ended · time unknown');
  await android.restart();
  await android.tapText('Legacy B');
  await android.click('KeepTripActive');
  await android.waitVisibleText('Active');
  await android.back();
  await android.refresh();
  await android.restart();
  await android.waitVisibleText('Active');
  await android.click('TripHistoryButton');
  await android.tapText('Legacy A');
  await android.waitVisibleText('Ended · time unknown');
  await android.waitVisibleText('Catches (1)');
  await android.waitVisibleText('Pike');
  await android.capture(`${artifacts}/reviewed`);
}

try {
  await step('Sign into a fresh empty account');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  const trips = () => jsonRequest(`${API}/api/fishing-trips`, { headers });
  await android.start();
  await signIntoFixture(android, 'empty');
  await step('Save defaults offline, end now, restart and verify zero');
  await offlineOuting();
  await waitFor('API restart', async () => (await fetch(`${API}/health`).catch(() => null))?.ok);
  await waitFor('automatic zero upload', async () => (await trips()).some(t => t.isActive === false && t.endTime));
  assert.equal((await trips()).length, 1);
  await step('Resolve unknown, restart and keep the remaining trip active');
  seedAmbiguousRows();
  await reviewLegacy();
  await waitFor('reviewed server history', async () => {
    const rows = await trips();
    return rows.length === 3 && rows.some(t => t.name === 'Legacy A' && t.isActive === false && !t.endTime)
      && rows.some(t => t.name === 'Legacy B' && t.isActive === true);
  });
  assert.equal((await jsonRequest(`${API}/api/catches`, { headers })).length, 1);
} catch (error) {
  console.error(`Trip lifecycle failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
