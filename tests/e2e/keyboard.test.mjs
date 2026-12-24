import assert from 'node:assert/strict';
import test from 'node:test';
import { keyboardShown } from './keyboard.mjs';

const env = { ANDROID_HOME: '/sdk', E2E_DEVICE: 'emulator-5554' };

test('the ordinary runner keeps the Appium keyboard check', async () => {
  assert.equal(await keyboardShown(async () => true, env), true);
});

test('hosted keyboard check accepts only the selected emulator and a boolean', async () => {
  const hosted = { ...env, E2E_DEVICE_KEYBOARD_PROBE: '1' };
  for (const shown of [true, false]) {
    const run = async (file, args) => {
      assert.equal(file, '/sdk/platform-tools/adb');
      assert.deepEqual(args.slice(0, 3), ['-s', 'emulator-5554', 'shell']);
      return { stdout: `mInputShown=${shown}\r\n` };
    };
    assert.equal(await keyboardShown(assert.fail, hosted, run), shown);
  }
  await assert.rejects(keyboardShown(assert.fail, { ...hosted, E2E_DEVICE: 'physical' }, assert.fail), /emulator/);
  for (const stdout of ['', 'private details', 'mInputShown=true1', 'mInputShown=false_invalid', 'mInputShown=true\nmInputShown=false']) {
    await assert.rejects(keyboardShown(assert.fail, hosted, async () => ({ stdout })),
      { message: 'Unexpected Android keyboard state' });
  }
});
