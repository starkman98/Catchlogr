import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { API, WEB, confirmationLink } from './support.mjs';

/** Register through the normal API so the disposable inbox receives a real code. */
export async function registerAccount(email, password) {
  const response = await fetch(`${API}/api/auth/register`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ email, password }), signal: AbortSignal.timeout(15000),
  });
  assert.equal(response.status, 200, 'Registration must succeed');
}

/** Confirm through the real Web page in an isolated Chromium context. */
export async function confirmAccount(browser, email, recordVideo) {
  const link = await confirmationLink(email);
  const context = await browser.newContext({ ignoreHTTPSErrors: true, recordVideo });
  try {
    await context.route('**/*', route => new URL(route.request().url()).origin === WEB
      ? route.continue() : route.abort());
    const page = await context.newPage();
    await page.goto(link, { waitUntil: 'domcontentloaded', timeout: 30000 });
    assert.equal(await page.locator('h1').innerText(), 'Email confirmed');
    // Keep the successful page readable in an explicitly requested walkthrough.
    if (recordVideo) await delay(3000);
  } finally {
    await context.close();
  }
}
