import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { setTimeout as delay } from 'node:timers/promises';
import { Android } from './android.mjs';
import { fixtureHeaders, seedFixture, signIntoFixture } from './fixture.mjs';
import { API, PACKAGE, jsonRequest, waitFor } from './support.mjs';
import { apiService } from './sync-flow.mjs';

const android = new Android();
const artifacts = process.env.E2E_ARTIFACTS;
const step = name => writeFile(`${artifacts}/journey-step.txt`, name, { mode: 0o600 });
const endpoint = `${API}/api/fishing-trips`;

async function cachePlan(headers) {
  const plannedEndTime = new Date(Date.now() + 60000).toISOString();
  await jsonRequest(endpoint, {
    method: 'POST', headers,
    body: JSON.stringify({
      name: 'Evening reeds', isActive: true, plannedEndTime,
      startTime: new Date(Date.now() - 3600000).toISOString(),
    }),
  });
  await android.refresh();
  await android.tapText('Evening reeds');
  await android.waitText('Planned end ·');
  await android.waitVisibleText('Active');
  await android.capture(`${artifacts}/scheduled`);
  assert(Date.now() < Date.parse(plannedEndTime), 'Plan must still be in the future');
  return Date.parse(plannedEndTime);
}

async function offlineReturn(due) {
  await android.command('POST', `${android.prefix}/execute/sync`, {
    script: 'mobile: terminateApp', args: [{ appId: PACKAGE }],
  });
  apiService('stop');
  try {
    await delay(Math.max(0, due - Date.now() + 2000));
    await android.command('POST', `${android.prefix}/execute/sync`, {
      script: 'mobile: activateApp', args: [{ appId: PACKAGE }],
    });
    await android.waitVisibleText('Planned end');
    await android.capture(`${artifacts}/due`);
    await android.tapText('Keep fishing');
    await android.waitText('AddCatchButton');
    await android.waitText('Planned end ·');
    await android.waitVisibleText('Active');
    await android.capture(`${artifacts}/continued`);
    await android.click('EndTripButton');
    await android.waitVisibleText('Ended');
    await android.restart();
    await android.waitVisibleText('Ended');
    await android.tapText('Evening reeds');
    await android.waitVisibleText('Ended');
    await android.waitText('Planned end ·');
    await android.capture(`${artifacts}/history`);
  } finally {
    apiService('start');
  }
}

try {
  await step('Sign into a fresh account and download a future plan');
  await seedFixture('empty');
  const headers = await fixtureHeaders();
  await android.start();
  await signIntoFixture(android, 'empty');
  const due = await cachePlan(headers);
  await step('Force stop across due time, restart offline, dismiss and explicitly end later');
  await offlineReturn(due);
  await step('Reconnect and verify the actual end and the original plan');
  await waitFor('API restart', async () => (await fetch(`${API}/health`).catch(() => null))?.ok);
  await android.back();
  await android.refresh();
  await waitFor('independent actual end', async () => {
    const rows = await jsonRequest(endpoint, { headers });
    return rows.length === 1 && rows[0].isActive === false &&
      Date.parse(rows[0].plannedEndTime) === due && Date.parse(rows[0].endTime) > due;
  });
} catch (error) {
  console.error(`Planned end failed (${error.name})`);
  await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  await android.stop();
}
