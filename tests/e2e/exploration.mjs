import { existsSync } from 'node:fs';
import { rename, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { Android, SERVER } from './android.mjs';
import { seedFixture, signIntoFixture } from './fixture.mjs';
import { PACKAGE } from './support.mjs';

const [state, minutes] = process.argv.slice(2);
const seconds = Number(minutes) * 60;
const artifacts = process.env.E2E_ARTIFACTS;
const descriptor = join(artifacts, 'session.json');
const descriptorDraft = `${descriptor}.tmp`;
const observation = join(artifacts, 'observation.json');
const android = new Android();

async function waitForObservation(deadline) {
  while (performance.now() < deadline && !android.interrupted) {
    if (existsSync(observation)) return;
    await delay(250);
  }
  if (android.interrupted) throw new Error('Exploratory session interrupted');
  process.exitCode = 2;
}

try {
  console.log(`STEP: prepare exploratory starting state ${state}`);
  if (state !== 'signed-out') await seedFixture(state);
  const sessionId = await android.start(seconds + 60);
  console.log('STEP: verify the starting screen');
  if (state === 'signed-out') await android.element('LoginEmailEntry');
  else await signIntoFixture(android, state);

  const deadline = performance.now() + seconds * 1000;
  const details = {
    server: SERVER, sessionId, device: process.env.E2E_DEVICE, package: PACKAGE,
    activity: process.env.E2E_ACTIVITY, startingState: state,
    expiresAt: new Date(Date.now() + seconds * 1000).toISOString(), observation,
  };
  await writeFile(descriptorDraft, JSON.stringify(details, null, 2) + '\n', { mode: 0o600 });
  await rename(descriptorDraft, descriptor);
  console.log(`READY: ${descriptor} (${minutes} min). Submit ${observation} to finish. Ctrl+C cancels.`);
  await waitForObservation(deadline);
} catch (error) {
  console.error(`FAIL: exploratory session (${error.name}); request details withheld.`);
  if (!android.interrupted) await android.capture(artifacts).catch(() => {});
  process.exitCode = 1;
} finally {
  try {
    try {
      await Promise.all([rm(descriptor, { force: true }), rm(descriptorDraft, { force: true })]);
    } finally {
      await android.stop();
    }
  } catch (error) {
    console.error(`FAIL: exploratory cleanup (${error.name}); request details withheld.`);
    process.exitCode = 3;
  }
}
