import { keyboardShown } from './keyboard.mjs';
import { mkdir, writeFile } from 'node:fs/promises';
import { PACKAGE, waitFor } from './support.mjs';

export const SERVER = 'http://127.0.0.1:4723';
const ELEMENT = 'element-6066-11e4-a52e-4f735466cecf';

const categories = new Set([
  'stale element reference', 'no such element', 'element not interactable',
  'element click intercepted', 'invalid session id', 'timeout', 'unknown error',
]);

class WebDriverError extends Error {
  constructor(error) {
    super('Appium command failed');
    this.category = categories.has(error) ? error : 'unclassified';
    this.name = `WebDriverError (${this.category})`;
  }
}

function verifyResponse(response, error, method) {
  // A previous attempt can close the same session after its response timed out.
  const sessionClosed = response.status === 404 && error === 'invalid session id';
  if (method === 'DELETE' && sessionClosed) return;
  // WebDriver errors may echo entered credentials. Never propagate their bodies.
  if (!response.ok || error) throw new WebDriverError(error);
}

/** Drives only the disposable E2E package on the explicitly selected emulator. */
export class Android {
  constructor(sessionId) {
    this.prefix = sessionId ? `/session/${sessionId}` : undefined;
    this.interrupted = false;
    for (const signal of ['SIGINT', 'SIGTERM']) {
      process.once(signal, () => { this.interrupted = true; });
    }
  }

  async command(method, path, data) {
    // Let an in-flight command return its session ID before deleting the session.
    if (this.interrupted && method !== 'DELETE') throw new Error('Android run cancelled');
    const response = await fetch(`${SERVER}${path}`, {
      method,
      headers: { 'Content-Type': 'application/json' },
      body: data === undefined ? undefined : JSON.stringify(data),
      signal: AbortSignal.timeout(method === 'DELETE' ? 10000 : 180000),
    });
    const { value } = await response.json();
    verifyResponse(response, value?.error, method);
    return value;
  }

  async start(commandTimeout = 300) {
    const result = await this.command('POST', '/session', {
      capabilities: { alwaysMatch: {
        platformName: 'Android',
        'appium:automationName': 'UiAutomator2',
        'appium:udid': process.env.E2E_DEVICE ?? 'emulator-5554',
        'appium:appPackage': PACKAGE,
        'appium:appActivity': process.env.E2E_ACTIVITY,
        'appium:noReset': true,
        'appium:autoGrantPermissions': true,
        'appium:forceAppLaunch': true,
        'appium:newCommandTimeout': commandTimeout,
        'appium:adbExecTimeout': 120000,
        'appium:uiautomator2ServerInstallTimeout': 120000,
        'appium:uiautomator2ServerLaunchTimeout': 120000,
      } },
    });
    this.prefix = `/session/${result.sessionId}`;
    return result.sessionId;
  }

  async source() { return this.command('GET', `${this.prefix}/source`); }

  async waitText(text) {
    return waitFor(`UI text ${text}`, async () => (await this.source()).includes(text));
  }

  async element(id) {
    return waitFor(`control ${id}`, async () => {
      const matches = await this.command('POST', `${this.prefix}/elements`, {
        using: 'xpath',
        value: `//*[@resource-id="${id}" or @resource-id="${PACKAGE}:id/${id}" or @content-desc="${id}"]`,
      });
      return matches[0]?.[ELEMENT];
    });
  }

  async click(id) {
    const element = await this.element(id);
    await this.command('POST', `${this.prefix}/element/${element}/click`, {});
  }

  async fill(id, text) {
    const element = await this.element(id);
    await this.command('POST', `${this.prefix}/element/${element}/clear`, {});
    await this.command('POST', `${this.prefix}/element/${element}/value`, { text });
    // Android Back dismisses the keyboard only when it is shown.
    const shown = await keyboardShown(() => this.command('GET', `${this.prefix}/appium/device/is_keyboard_shown`));
    if (shown) await this.command('POST', `${this.prefix}/back`, {});
  }

  async back() {
    const element = await this.command('POST', `${this.prefix}/element`, {
      using: 'accessibility id', value: 'Navigate up',
    });
    await this.command('POST', `${this.prefix}/element/${element[ELEMENT]}/click`, {});
  }

  async waitVisibleText(text) {
    return waitFor('visible text', async () => {
      const matches = await this.command('POST', `${this.prefix}/elements`, {
        using: 'xpath', value: `//*[@text="${text}" and @displayed="true"]`,
      });
      return matches[0]?.[ELEMENT];
    });
  }

  async tapText(text) {
    const element = await this.waitVisibleText(text);
    await this.command('POST', `${this.prefix}/element/${element}/click`, {});
  }

  /** Re-locate a trip once if list refresh invalidates its handle before navigation. */
  async openTrip(text) {
    const element = await this.waitVisibleText(text);
    try {
      await this.command('POST', `${this.prefix}/element/${element}/click`, {});
    } catch (error) {
      if (!(error instanceof WebDriverError) || error.category !== 'stale element reference') throw error;
      console.warn('Trip navigation: stale element reference, locating the row once more');
      await this.tapText(text);
    }
  }

  async restart() {
    for (const script of ['mobile: terminateApp', 'mobile: activateApp']) {
      await this.command('POST', `${this.prefix}/execute/sync`, { script, args: [{ appId: PACKAGE }] });
    }
  }

  async scrollTo(id) {
    const visible = await this.command('POST', `${this.prefix}/elements`, {
      using: 'xpath', value: `//*[@resource-id="${PACKAGE}:id/${id}" and @displayed="true"]`,
    });
    if (visible.length) return;
    await this.command('POST', `${this.prefix}/element`, {
      using: '-android uiautomator',
      value: `new UiScrollable(new UiSelector().scrollable(true)).scrollIntoView(new UiSelector().resourceId("${PACKAGE}:id/${id}"))`,
    });
  }

  async refresh() {
    await this.command('POST', `${this.prefix}/execute/sync`, {
      script: 'mobile: swipeGesture',
      args: [{ left: 150, top: 600, width: 750, height: 1200, direction: 'down', percent: 0.8 }],
    });
  }

  async capture(directory, screenshot = true) {
    if (!this.prefix) return;
    await mkdir(directory, { recursive: true, mode: 0o700 });
    const source = await this.source();
    const redacted = source.replace(/(text|content-desc|hint)="[^"]*"/g, '$1="[redacted]"');
    await writeFile(`${directory}/ui.xml`, redacted, { mode: 0o600 });
    if (!screenshot) return;
    // Screenshot capture has been unreliable on this host; hierarchy remains useful.
    try {
      const png = await this.command('GET', `${this.prefix}/screenshot`);
      await writeFile(`${directory}/screen.png`, Buffer.from(png, 'base64'), { mode: 0o600 });
    } catch { console.warn('Screenshot unavailable; redacted hierarchy retained.'); }
  }

  async stop() {
    if (this.prefix) {
      try {
        await this.command('DELETE', this.prefix);
      } catch (error) {
        if (error.name !== 'TimeoutError') throw error;
        await this.command('DELETE', this.prefix);
      }
      this.prefix = undefined;
    }
  }
}
