const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const {chromium} = require('../../.local/browser-tools/node_modules/playwright');
const fixturePath = process.argv[2], f = JSON.parse(fs.readFileSync(fixturePath));
const passed = [];
function check(value, label) { if (!value) throw new Error(label); }
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');

(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE ||
      (fs.existsSync('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome') ? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' : undefined),
    headless: true
  });
  let page;
  const errors = [], unexpectedNetwork = [];
  try {
    const context = await browser.newContext({ignoreHTTPSErrors: true, viewport: {width: 1512, height: 982}, acceptDownloads: true});
    // The browser context's request API starts the real Google challenge without following the
    // external redirect (same convention as console-browser.cjs). Chromium navigates the callback;
    // GoogleHandler performs token/user-info exchange and issues the real approved session cookie.
    await context.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin === f.origin) return route.continue();
      unexpectedNetwork.push(url.origin); return route.abort();
    });
    page = await context.newPage();
    page.setDefaultTimeout(15000);
    page.on('pageerror', error => errors.push(error.message));
    const attachmentPath = `/topics/${f.topic}/attachments/${f.attachment}`;
    check((await context.request.get(f.origin + attachmentPath, {maxRedirects: 0})).status() === 302, 'anonymous Blob attachment must require sign-in');
    const anonymous = await context.request.get(f.origin + '/', {maxRedirects: 0});
    check(anonymous.status() === 302, 'anonymous presenter console must require sign-in');
    const start = await context.request.get(f.origin + '/auth/sign-in', {maxRedirects: 0});
    check(start.status() === 302, 'actual Google challenge redirect');
    const challenge = new URL(start.headers().location);
    check(challenge.hostname === 'accounts.google.com' && challenge.searchParams.get('redirect_uri') === f.origin + '/signin-google', 'real Google middleware challenge with exact TLS callback');
    const state = challenge.searchParams.get('state');
    check(state && state.length > 20, 'real protected OAuth state');
    await page.goto(f.origin + '/signin-google?code=controlled-code&state=' + encodeURIComponent(state));
    await page.waitForSelector('.console[data-interactive="true"]');
    const cookie = (await context.cookies(f.origin)).find(c => c.name === '__Host-RadioManager');
    check(cookie?.secure && cookie.httpOnly && cookie.sameSite === 'Lax', 'real secure approved session cookie, not browser-injected auth');
    check((await page.locator('.topbar .profile').innerText()).includes('Cloud Presenter'), 'Google user-info profile rendered');
    check(await page.locator(`.topic-card[data-topic-id="${f.running}"]`).count() === 1, 'current episode loaded from Cloud store');
    passed.push('Production HTTPS host: real Google challenge/callback/cookie and hydrated Blazor circuit');

    async function location(name) {
      await page.getByRole('button', {name, exact: true}).click();
      await page.waitForFunction(name => document.querySelector('.location-header h1')?.textContent === name && document.querySelector('.feed')?.getAttribute('aria-busy') === 'false', name);
    }
    async function select(id, title) {
      await page.locator(`.topic-card[data-topic-id="${id}"]`).click();
      await page.waitForFunction(title => document.querySelector('#topic-title')?.value === title, title);
    }
    async function signal(name) {
      const target = path.join(path.dirname(fixturePath), name);
      fs.writeFileSync(target, '');
      const deadline = Date.now() + 20000;
      while (!fs.existsSync(target + '-done') && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 50));
      check(fs.existsSync(target + '-done'), 'Storage rendezvous completed: ' + name);
    }
    async function search(query) {
      await page.locator('#search-query').fill(query);
      await page.locator('.search-form').evaluate(form => form.requestSubmit());
      await page.waitForFunction(query => document.querySelector('.search-results strong')?.textContent === 'Search: ' + query && document.querySelector('.search-results')?.getAttribute('aria-busy') === 'false', query);
    }
    async function actions() {
      const menu = page.locator('.topic-actions');
      if (!(await menu.evaluate(element => element.open))) await menu.locator('summary').click();
    }
    const ids = () => page.locator('.topic-card').evaluateAll(elements => elements.map(e => e.dataset.topicId));
    await location('Review'); await select(f.review, 'Cloud review item');
    check((await page.locator('.topic-meta').innerText()).includes('Review'), 'interactive folder/Topic selection reads Cloud location');
    await search('semanticneedle');
    const semantic = page.locator('.search-result').filter({hasText: 'Topic: Archive cloud item'});
    check(await semantic.count() === 1 && await semantic.getByText('Semantic match', {exact: true}).count() === 1, 'semantic-only Topic from Storage-derived vectors, without a matching text term');
    await semantic.click();
    await page.waitForFunction(() => document.querySelector('#topic-title')?.value === 'Archive cloud item');
    check((await page.locator('.topic-meta').innerText()).includes('01 Nov 2026'), 'semantic result opens its actual historical location');
    await signal('embedding-outage');
    await search('Cloud editable item');
    check(await page.locator('.search-result').filter({hasText: 'Topic: Cloud editable item'}).count() === 1 && (await page.locator('.search-results').innerText()).includes('semantic search unavailable'), 'text retrieval remains available with deterministic embedding transport down');
    await page.locator('.search-results').getByRole('button', {name: 'Close', exact: true}).click();
    passed.push('Independent semantic-only archive result and textual search during embedding outage');

    await location('Inbox'); await select(f.topic, 'Cloud editable item');
    await page.locator('#topic-title').fill(f.savedTitle);
    await page.locator('#final-content').fill(f.savedContent);
    check(await page.getByRole('button', {name: 'Review', exact: true}).isDisabled(), 'unsaved draft protects navigation');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText('Saved. Manual edits do not start AI processing.', {exact: true}).waitFor();
    await signal('assert-saved');
    // A full document/circuit reload is stronger than redisplaying the editor's saved local state.
    await page.reload(); await page.waitForSelector('.console[data-interactive="true"]');
    await location('Inbox'); await select(f.topic, f.savedTitle);
    check(await page.locator('#final-content').inputValue() === f.savedContent, 'title and FinalContent durable after a fresh browser circuit');
    await page.locator('#topic-title').fill('Unsaved conflicting title');
    await page.locator('#final-content').fill('Unsaved conflicting note');
    await signal('concurrent-save');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText(/This topic changed elsewhere/).waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Unsaved conflicting title' && await page.locator('#final-content').inputValue() === 'Unsaved conflicting note', 'stale save retains both unsaved fields');
    await signal('assert-conflict');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await page.getByRole('button', {name: 'Refresh', exact: true}).click();
    await select(f.topic, 'Other presenter title');
    check(await page.locator('#final-content').inputValue() === '## Concurrent article\nOther presenter durable note.', 'discard/refresh retrieves concurrent durable content');
    passed.push('Manual title/content Save survives reload; stale conflicting Save retains draft and cannot overwrite Storage');

    const attachment = await context.request.get(f.origin + attachmentPath + '?download=true');
    check(attachment.status() === 200 && hash(await attachment.body()) === f.sha256 && attachment.headers()['cache-control'] === 'no-store' && attachment.headers()['content-disposition'].includes('attachment'), 'authenticated private download hash and response protection');
    check((await context.request.get(f.origin + `/topics/${f.running}/attachments/${f.attachment}`)).status() === 404, 'attachment access requires its actual Topic identity');
    const [download] = await Promise.all([page.waitForEvent('download'), page.locator('.attachment-download').click()]);
    check(await download.failure() === null && hash(fs.readFileSync(await download.path())) === f.sha256, 'actual Chromium attachment link downloads exact Blob bytes');
    await page.screenshot({path: path.join(f.evidence, 'cloud-console-editor.png'), fullPage: true});

    await actions(); await page.getByRole('button', {name: 'Add to current episode', exact: true}).click();
    await page.getByText('Action completed. The view has been refreshed.', {exact: true}).waitFor();
    await page.waitForFunction(() => document.querySelector('.location-header h1')?.textContent === 'Current episode');
    check((await ids()).join(',') === [f.running, f.topic].join(','), 'add to current appends the existing Topic identity');
    await page.getByRole('button', {name: 'Move Other presenter title up', exact: true}).click();
    await page.getByText('Order saved.', {exact: true}).waitFor();
    await signal('assert-order');
    await page.getByRole('button', {name: 'Refresh', exact: true}).click();
    check((await ids()).join(',') === [f.topic, f.running].join(','), 'Cloud episode ordering survives refresh');
    await page.locator('#episode-date').fill('2026-11-12');
    await page.locator('#episode-theme').fill('Cloud browser programme');
    await page.getByLabel('Episode aired').check();
    await page.getByRole('button', {name: 'Save episode', exact: true}).click();
    await page.getByText('Episode aired. A new current episode is ready.', {exact: true}).waitFor();
    check(await page.getByText('Virtual empty episode', {exact: true}).count() === 1 && (await ids()).length === 0, 'airing immediately rolls to virtual empty successor');
    await page.getByRole('button', {name: /12 Nov 2026/}).click();
    await page.waitForFunction(id => document.querySelector(`.topic-card[data-topic-id="${id}"]`) !== null && document.querySelector('.feed')?.getAttribute('aria-busy') === 'false', f.topic);
    check((await ids()).join(',') === [f.topic, f.running].join(',') && await page.getByLabel('Episode aired').isChecked(), 'aired historical identity preserves running order');
    await page.getByRole('button', {name: 'Remove Other presenter title to Inbox', exact: true}).click();
    await page.getByText('Topic moved to Inbox.', {exact: true}).waitFor();
    check((await ids()).join(',') === f.running, 'historical removal does not copy or retain the moved Topic');
    await location('Inbox'); await select(f.topic, 'Other presenter title');
    await signal('assert-final');
    passed.push('Current append/reorder, dated airing/virtual rollover and historical-to-Inbox movement persist with one identity');
    check(hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'original attachment remains intact after editorial moves');
    await page.getByRole('button', {name: 'Sign out', exact: true}).click();
    await page.getByText('Signed out.', {exact: false}).waitFor();
    check((await context.request.get(f.origin + attachmentPath, {maxRedirects: 0})).status() === 302 && (await context.request.get(f.origin + '/', {maxRedirects: 0})).status() === 302, 'real antiforgery sign-out revokes access to console and private attachments');
    passed.push('DOM attachment download SHA-256, Topic ownership and anonymous/signed-out access protection');
    check(errors.length === 0, 'no browser exceptions: ' + errors.join('; '));
    check(unexpectedNetwork.length === 0, 'no live identity/inference/third-party requests');
    fs.writeFileSync(path.join(f.evidence, 'browser-results.json'), JSON.stringify({passed, browserErrors: errors, unexpectedNetwork}, null, 2));
    console.log('PASS real Chromium Cloud console journeys:\n- ' + passed.join('\n- '));
  } catch (error) {
    if (page) await page.screenshot({path: path.join(f.evidence, 'failure.png'), fullPage: true}).catch(() => {});
    fs.writeFileSync(path.join(f.evidence, 'browser-results.json'), JSON.stringify({passed, failure: error.message, browserErrors: errors, unexpectedNetwork}, null, 2));
    throw error;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
