import assert from 'node:assert/strict';
import { waitFor } from './support.mjs';

let armed = false;
let held;
let pulls = 0;

export function pauseCatchCreate() {
  armed = true;
}

export function observeResponse(method, url, response, outgoing) {
  if (response.statusCode === 200 && url.startsWith('/api/catches?')) {
    outgoing.once('finish', () => pulls++);
  }
  if (!armed || method !== 'POST') return false;
  if (response.statusCode !== 201 || !url.endsWith('/catches')) return false;
  armed = false;
  held = { response, outgoing };
  return true;
}

async function reconcile(android) {
  const before = pulls;
  await android.restart();
  await waitFor('mobile catch download after restart', () => pulls > before);
  await android.waitText('AddCatchButton');
  await android.waitText('Catches (1)');
  await android.waitVisibleText('Edited E2E pike');
}

export async function editDuringCreate(android) {
  await waitFor('paused catch create', () => held);
  const { response, outgoing } = held;
  const before = pulls;
  try {
    await android.tapText('Online E2E trip');
    await android.tapText('Online E2E pike');
    await android.scrollTo('CatchSpeciesEntry');
    await android.fill('CatchSpeciesEntry', 'Edited E2E pike');
    await android.scrollTo('SaveCatchButton');
    await android.click('SaveCatchButton');
    await android.waitText('Catches (1)');
    await android.waitVisibleText('Edited E2E pike');
    assert(!outgoing.destroyed, 'Create must still be in flight when the edit is saved');
  } finally {
    outgoing.writeHead(response.statusCode, response.headers);
    response.pipe(outgoing);
    held = undefined;
  }
  await waitFor('catch download after delayed create', () => pulls > before);
  await reconcile(android);
  await reconcile(android);
  await android.capture(`${process.env.E2E_ARTIFACTS}/edited`);
  await android.back();
  console.log('PASS: edited during delayed catch create, reopened and reconciled twice');
}
