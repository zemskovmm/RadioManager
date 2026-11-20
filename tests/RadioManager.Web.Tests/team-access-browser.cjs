const assert = require('node:assert/strict');
const fs = require('node:fs');
const { chromium } = require('../../.local/browser-tools/node_modules/playwright');

const origin = process.argv[2];
const settings = '/settings/team-access';
const chrome = '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome';
const seedEmail = 'team@example.test';
const newEmail = 'new@example.test';
const fields = (channel, identifier, operation, extra) => ({ channel, identifier, operation, ...extra });

async function login(context, code) {
  const challenge = await context.request.get(origin + '/auth/sign-in', { maxRedirects: 0 });
  assert.equal(challenge.status(), 302);
  const location = new URL(challenge.headers().location);
  assert.equal(location.hostname, 'accounts.google.com');
  const callback = await context.request.get(origin + '/signin-google?' + new URLSearchParams({ code, state: location.searchParams.get('state') }), { maxRedirects: 0 });
  assert.equal(callback.status(), 302);
  return callback.headers().location;
}

const post = (context, form) => context.request.post(origin + settings, { form, maxRedirects: 0 });
const get = (context, path = settings) => context.request.get(origin + path, { maxRedirects: 0 });
const token = page => page.locator('input[name="__RequestVerificationToken"]').first().getAttribute('value');

async function change(page, label) {
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url() === origin + settings && r.request().method() === 'POST'),
    page.getByRole('button', { name: label, exact: true }).click()
  ]);
  assert.equal(response.status(), 302);
  await page.getByRole('status').waitFor();
  assert.equal(await page.getByRole('status').textContent(), 'Team access updated.');
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE || (fs.existsSync(chrome) ? chrome : undefined), headless: true });
  try {
    const [seed, member, outsider] = await Promise.all(Array.from({ length: 3 }, () => browser.newContext({ ignoreHTTPSErrors: true })));
    for (const [context, code] of [[outsider, 'outsider'], [member, 'new-member']]) {
      assert.equal(await login(context, code), '/auth/denied');
      assert.equal((await get(context)).status(), 302);
      assert.equal((await post(context, fields('web', newEmail, 'grant', { actorEmail: seedEmail }))).status(), 302);
    }

    assert.equal(await login(seed, 'controlled-code'), '/');
    const a = await seed.newPage();
    await a.goto(origin);
    await a.locator('.console[data-interactive="true"]').waitFor();
    await a.getByRole('region', { name: 'Settings' }).getByRole('link', { name: 'Team access' }).click();
    await a.getByRole('heading', { name: 'Team access' }).waitFor();
    assert.ok((await get(seed)).headers()['cache-control'].includes('no-store'));
    await a.getByRole('list', { name: 'Approved Google emails' }).getByText(seedEmail).waitFor();
    await a.getByRole('list', { name: 'Approved Telegram users' }).getByText('seed-presenter').waitFor();
    assert.equal(await a.getByRole('button', { name: `Revoke web access for ${seedEmail}` }).isDisabled(), true);
    const seedToken = await token(a);
    assert.ok(seedToken);
    assert.equal((await post(seed, fields('web', newEmail, 'grant'))).status(), 400);
    assert.equal((await post(seed, fields('web', seedEmail, 'revoke', { __RequestVerificationToken: seedToken }))).status(), 409);
    assert.equal((await post(seed, fields('telegram', '0', 'grant', { __RequestVerificationToken: seedToken, internalName: 'invalid-id' }))).status(), 400);
    assert.equal((await post(seed, fields('telegram', '43', 'grant', { __RequestVerificationToken: seedToken, internalName: 'invalid name' }))).status(), 400);
    assert.equal(await login(member, 'new-member'), '/auth/denied');

    await a.getByRole('textbox', { name: 'Google email', exact: true }).fill(newEmail);
    await change(a, 'Grant web access');
    await a.getByRole('list', { name: 'Approved Google emails' }).getByText(newEmail).waitFor();
    assert.equal(await login(member, 'unverified-member'), '/auth/denied');
    assert.equal(await login(member, 'new-member'), '/');
    const b = await member.newPage();
    await b.goto(origin);
    await b.locator('.console[data-interactive="true"]').waitFor();
    await b.getByRole('region', { name: 'Settings' }).getByRole('link', { name: 'Team access' }).click();
    await b.getByRole('heading', { name: 'Team access' }).waitFor();

    assert.equal((await post(member, fields('telegram', '43', 'grant', { __RequestVerificationToken: seedToken, internalName: 'csrf-probe' }))).status(), 400);
    await b.getByRole('textbox', { name: 'Telegram user ID', exact: true }).fill('43');
    await b.getByRole('textbox', { name: 'Internal name', exact: true }).fill('new-presenter');
    await change(b, 'Grant Telegram access');
    await b.getByRole('list', { name: 'Approved Telegram users' }).getByText('new-presenter').waitFor();
    await change(b, 'Revoke Telegram access for seed-presenter (ID 42)');
    assert.equal(await b.getByText('seed-presenter', { exact: true }).count(), 0);
    await b.getByRole('list', { name: 'Approved Google emails' }).getByText(seedEmail).waitFor();

    // Keep both an existing circuit and a previously rendered settings form alive across revocation.
    const oldCircuit = await seed.newPage();
    await oldCircuit.goto(origin);
    await oldCircuit.locator('.console[data-interactive="true"]').waitFor();
    await oldCircuit.getByLabel('Theme', { exact: true }).fill('Revoked user draft');
    const staleSave = oldCircuit.getByRole('button', { name: 'Save episode' });
    await oldCircuit.getByRole('button', { name: 'Team access' }).waitFor();
    assert.equal(await oldCircuit.getByRole('button', { name: 'Team access' }).isDisabled(), true);
    await change(b, `Revoke web access for ${seedEmail}`);
    await staleSave.click();
    await oldCircuit.getByText('Your web access could not be confirmed. This change was not saved.').waitFor();
    assert.equal(await b.getByText(seedEmail, { exact: true }).count(), 0);
    await b.getByRole('list', { name: 'Approved Telegram users' }).getByText('new-presenter').waitFor();
    for (const path of [settings, '/', '/console.css']) assert.equal((await get(seed, path)).status(), 302);
    const negotiate = await seed.request.post(origin + '/_blazor/negotiate?negotiateVersion=1', { maxRedirects: 0 });
    assert.ok([302, 401].includes(negotiate.status()));
    const denied = await post(seed, fields('web', seedEmail, 'grant', { __RequestVerificationToken: await token(a), actorEmail: newEmail }));
    assert.equal(denied.status(), 302);
    assert.match(denied.headers().location, /\/auth\/sign-in/);
    assert.equal(await login(seed, 'controlled-code'), '/auth/denied');
    await oldCircuit.getByRole('heading', { name: 'Sign in required' }).waitFor({ timeout: 75000 });
    console.log('PASS Team access Chromium: both channels, equal privileges, verified Google gate, stale cookie and circuit, antiforgery, validation, last-member protection.');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
