import assert from 'node:assert/strict';
import { API, jsonRequest, waitFor } from './support.mjs';

const outing = 'Reed Bay recovery';
const species = ['Bay perch', 'Bay pike'];
let armed = false;
let held;
let completed = 0;

// The proxy only sees the mobile client's incremental GETs on this path.
export function interruptDownload(method, url, response, outgoing) {
  if (method !== 'GET' || response.statusCode !== 200) return false;
  if (!url.startsWith('/api/catches?')) return false;
  if (!armed) {
    outgoing.once('finish', () => completed++);
    return false;
  }
  armed = false;
  held = { response, outgoing };
  return true;
}

async function seedOuting(tokens) {
  const headers = { Authorization: `Bearer ${tokens.accessToken}`, 'Content-Type': 'application/json' };
  const post = (url, body) => jsonRequest(url, { method: 'POST', headers, body: JSON.stringify(body) });
  const startTime = new Date(Date.now() - 3600000).toISOString();
  const endTime = new Date().toISOString();
  const trip = await post(`${API}/api/fishing-trips`, { name: outing, startTime, endTime });
  for (const name of species) {
    await post(`${API}/api/fishing-trips/${trip.id}/catches`, { species: name, caughtAt: startTime });
  }
}

/** Interrupt the refresh after trips commit and before catches reach the device. */
export async function recoverDownload(android, tokens) {
  await seedOuting(tokens);
  armed = true;
  try {
    await android.refresh();
    await waitFor('paused catch download', () => held);
    assert(!held.outgoing.destroyed, 'Catch response must still be pending');
    const before = completed;
    await android.restart();
    await waitFor('catch download after relaunch', () => completed > before);
  } finally {
    armed = false;
    held?.response.resume();
    held?.outgoing.destroy();
    held = undefined;
  }
  await android.click('TripHistoryButton');
  await android.openTrip(outing);
  await android.waitText('Catches (2)');
  for (const name of species) await android.waitVisibleText(name);
  await android.capture(`${process.env.E2E_ARTIFACTS}/download-recovery`);
  console.log('PASS: interrupted refresh, reopened Reed Bay with both fish exactly once');
}
