import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

// Match Appium's first mInputShown field, keeping the input method dump on the guest.
const probe = "dumpsys input_method | grep -o 'mInputShown=[[:alnum:]_]*' | head -n 1";

/** Return the keyboard visibility before deciding whether Back is safe. */
export async function keyboardShown(appium, env = process.env, run = promisify(execFile)) {
  if (env.E2E_DEVICE_KEYBOARD_PROBE !== '1') return appium();
  if (!/^emulator-\d+$/.test(env.E2E_DEVICE)) throw new Error('Expected an emulator serial');
  const { stdout } = await run(`${env.ANDROID_HOME}/platform-tools/adb`,
    ['-s', env.E2E_DEVICE, 'shell', probe], { timeout: 10000, maxBuffer: 1024 });
  const state = stdout.trim();
  if (state === 'mInputShown=true') return true;
  if (state === 'mInputShown=false') return false;
  throw new Error('Unexpected Android keyboard state');
}
