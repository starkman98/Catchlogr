import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { Android } from './android.mjs';
import { seedFixture, signIntoFixture, SPECIES, TRIP } from './fixture.mjs';

const artifacts = process.env.E2E_ARTIFACTS;
const android = new Android();
let step;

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
  await doStep('create the confirmed synthetic account and saved trip with one catch', () => seedFixture('populated'));
  await doStep('sign in and open Willow Lake morning', async () => {
    await android.start();
    await signIntoFixture(android, 'populated');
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
