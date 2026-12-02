const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const {chromium} = require('../../.local/browser-tools/node_modules/playwright');
const {dragTopic, ids: cardIds, row, waitOrder} = require('./topic-order.cjs');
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
    const leadUrl = f.readyUrl;
    check(leadUrl === new URL('/?topic=' + f.topic, f.origin).href, 'generated ready link targets the fixture Web host and exact Topic');
    async function startLeadSignIn(session, code) {
      const entry = await session.request.get(leadUrl, {maxRedirects: 0});
      check(entry.status() === 302 && !(await entry.text()).includes('Cloud editable item'), 'anonymous lead link challenges without Topic data');
      const login = new URL(entry.headers().location, f.origin);
      check(login.origin === f.origin && login.pathname === '/auth/sign-in' && login.searchParams.get('ReturnUrl') === leadUrl.slice(f.origin.length), 'same-origin sign-in preserves the exact lead return query');
      const start = await session.request.get(login.href, {maxRedirects: 0});
      check(start.status() === 302, 'actual Google challenge redirect');
      const challenge = new URL(start.headers().location);
      check(challenge.hostname === 'accounts.google.com' && challenge.searchParams.get('redirect_uri') === f.origin + '/signin-google', 'real Google middleware challenge with exact TLS callback');
      const state = challenge.searchParams.get('state');
      check(state && state.length > 20, 'real protected OAuth state');
      return f.origin + '/signin-google?' + new URLSearchParams({code, state});
    }
    const outsider = await browser.newContext({ignoreHTTPSErrors: true});
    try {
      const denied = await outsider.request.get(await startLeadSignIn(outsider, 'outsider'), {maxRedirects: 0});
      check(denied.status() === 302 && denied.headers().location === '/auth/denied', 'unapproved Google identity is denied even with exact link');
      check(!(await outsider.cookies(f.origin)).some(c => c.name === '__Host-RadioManager'), 'denied identity gets no console session');
      const retried = await outsider.request.get(leadUrl, {maxRedirects: 0});
      check(retried.status() === 302 && !(await retried.text()).includes('Cloud editable item'), 'denied identity still gets no Topic data on the exact link');
    } finally { await outsider.close(); }
    await page.goto(await startLeadSignIn(context, 'controlled-code'));
    await page.waitForSelector('.console[data-interactive="true"]');
    const cookie = (await context.cookies(f.origin)).find(c => c.name === '__Host-RadioManager');
    check(cookie?.secure && cookie.httpOnly && cookie.sameSite === 'Lax', 'real secure approved session cookie, not browser-injected auth');
    check((await page.locator('.topbar .profile').innerText()).includes('Cloud Presenter'), 'Google user-info profile rendered');
    check(page.url() === leadUrl, 'approved callback returns to the generated link');
    const linkedCard = page.locator(`.topic-card.selected[data-topic-id="${f.topic}"]`);
    await linkedCard.waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Cloud editable item' &&
      await page.locator('.location-header h1').innerText() === 'Inbox', 'approved callback selects exactly that lead in Inbox');
    await signal('assert-opened');
    check(await page.getByRole('button', {name: /^Reorder /}).count() === 3, 'all three Inbox cards offer drag grips');
    passed.push('Generated lead link: anonymous challenge, denied identity, approved callback and exact hydrated Inbox selection, no stored change');

    const regenerate = page.locator('.editor-heading').getByRole('button', {name: 'Regenerate lead text and title', exact: true});
    check(await regenerate.isVisible() && await regenerate.isEnabled(), 'Regenerate lead text and title is available beside Save without opening Topic actions');

    await page.locator('#topic-title').fill('Keep this lead draft');
    await page.locator('#final-content').fill('Unfinished editor notes');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).waitFor();
    check(await regenerate.isDisabled(), 'regeneration cannot discard a dirty lead');
    await page.evaluate(url => Blazor.navigateTo(url), f.reviewUrl);
    await page.getByRole('status').filter({hasText: 'Finish the current action or discard edits'}).waitFor();
    check(page.url() === leadUrl && await linkedCard.count() === 1 && await page.locator('#topic-title').inputValue() === 'Keep this lead draft' &&
      await page.locator('#final-content').inputValue() === 'Unfinished editor notes', 'interactive query navigation cannot replace an unsaved draft or selection');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await page.getByText(/Changes discarded/).waitFor();
    check(await linkedCard.count() === 1 && await page.locator('#topic-title').inputValue() === 'Cloud editable item', 'discard does not automatically reapply the blocked link');
    await page.evaluate(url => Blazor.navigateTo(url), f.reviewUrl);
    await page.locator(`.topic-card.selected[data-topic-id="${f.review}"]`).waitFor();
    check(page.url() === f.reviewUrl && await page.locator('#topic-title').inputValue() === 'Cloud review item', 'deliberately reopening after discard selects the other exact lead');

    const invalid = 'This lead link is invalid.';
    for (const [url, notice] of [
      [new URL('/?topic=not-a-guid', f.origin).href, invalid],
      [new URL('/?topic=', f.origin).href, invalid],
      [new URL('/?topic=00000000-0000-0000-0000-000000000000', f.origin).href, invalid],
      [leadUrl + '&topic=' + f.review, invalid],
      [f.missingUrl, 'This topic no longer exists. Search again.']
    ]) {
      await page.goto(url);
      await page.getByText(notice, {exact: true}).waitFor();
      check(await page.locator('.topic-card.selected, #topic-title').count() === 0, 'bad link cannot select or show an unrelated Topic: ' + notice);
    }
    await page.goto(f.origin);
    await page.waitForSelector('.console[data-interactive="true"]');
    await page.locator(`.feed[aria-busy="false"] .topic-card[data-topic-id="${f.running}"]`).waitFor();
    check(await page.locator(`.topic-card[data-topic-id="${f.running}"]`).count() === 1 && await page.locator('.topic-card.selected').count() === 0 &&
      await page.locator('.location-header h1').innerText() === 'Current episode', 'plain root opens the Cloud current episode with no selected Topic');
    passed.push('Interactive query change preserves draft and selection; malformed/missing links never substitute; plain root still opens Current episode');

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
    const inbox = await ids();
    check(inbox.length === 3, 'three distinct stories in Inbox');
    const keyboardGrip = row(page, inbox[1]).getByRole('button', {name: /^Reorder /});
    await keyboardGrip.press('ArrowUp'); await waitOrder(page, [inbox[1], inbox[0], inbox[2]]);
    check(await keyboardGrip.evaluate(button => button === document.activeElement), 'keyboard reordering keeps focus on the moved grip');
    await page.keyboard.press('ArrowDown'); await waitOrder(page, inbox);
    const arranged = [inbox[2], inbox[0], inbox[1]];
    const other = await context.newPage();
    try {
      await other.goto(leadUrl); await other.locator('.topic-card.selected').waitFor();
      await dragTopic(page, inbox[2], inbox[0], false, true);
      check((await ids()).join() === inbox.join() && await linkedCard.count() === 1, 'cancelling the drag leaves order and selection alone');
      await dragTopic(page, inbox[2], inbox[0], false);
      await waitOrder(page, arranged); await page.getByText('Order saved.', {exact: true}).waitFor();
      check(await linkedCard.count() === 1, 'dragging across two Inbox cards preserves the open editor');
      await dragTopic(other, inbox[0], inbox[1], true);
      await other.getByRole('status').filter({hasText: /Inbox changed elsewhere/}).waitFor();
      await other.reload(); await waitOrder(other, arranged);
      check((await cardIds(other)).join() === arranged.join(), 'a fresh circuit sees the shared order; a stale drag could not overwrite it');
    } finally { await other.close(); }
    passed.push('Inbox drag across multiple cards, cancellation, retained selection, stale-session refusal and shared order after reload');
    await page.locator('#topic-title').fill(f.savedTitle);
    await page.locator('#final-content').fill(f.savedContent);
    check(await page.getByRole('button', {name: 'Review', exact: true}).isDisabled(), 'unsaved draft protects navigation');
    check(await row(page, f.topic).getByRole('button', {name: /^Reorder /}).isDisabled(), 'unsaved draft disables Inbox reordering');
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
    await regenerate.click();
    await page.getByText('The topic or episode changed elsewhere. Refresh before trying again.', {exact: true}).waitFor();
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
    check(await page.getByRole('button', {name: /^Move .* (up|down)$/}).count() === 0 && await page.getByText('Remove to Inbox', {exact: true}).count() === 0, 'episode cards have no old reorder arrows or footer button');
    const notes = page.locator('#final-content');
    const lateDraft = (await notes.inputValue()) + '\nLast-minute presenter note.';
    // Both events leave the browser before Blazor can render the busy state.
    const typeAtDrop = draft => page.evaluate(text => document.addEventListener('pointerup', () => {
      const field = document.querySelector('#final-content');
      if (field.disabled) throw new Error('draft race requires an editable field');
      field.value = text;
      field.dispatchEvent(new Event('input', {bubbles: true}));
    }, {once: true}), draft);
    await typeAtDrop(lateDraft);
    await dragTopic(page, f.topic, f.running, false);
    await page.getByText('Order saved.', {exact: true}).waitFor();
    check(await notes.inputValue() === lateDraft && await page.getByRole('button', {name: 'Save', exact: true}).isEnabled(), 'episode drop keeps notes typed before the busy render as an unsaved draft');
    await signal('assert-order');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText('Saved. Manual edits do not start AI processing.', {exact: true}).waitFor();
    await page.getByRole('button', {name: 'Refresh', exact: true}).click();
    await select(f.topic, 'Other presenter title');
    check(await notes.inputValue() === lateDraft, 'the draft can be saved using the revision after the reorder');
    check((await ids()).join(',') === [f.topic, f.running].join(','), 'Cloud episode ordering survives refresh');
    await page.locator('#episode-date').fill('2026-11-12');
    await page.locator('#episode-theme').fill('Cloud browser programme');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).waitFor();
    check(await row(page, f.running).getByRole('button', {name: /^Reorder /}).isDisabled() &&
      await row(page, f.topic).getByRole('button', {name: /^Return .* to Inbox$/}).isDisabled(), 'an unsaved episode draft blocks drag and return');
    await page.getByLabel('Episode aired').check();
    await page.getByRole('button', {name: 'Save episode', exact: true}).click();
    await page.getByText('Episode aired. A new current episode is ready.', {exact: true}).waitFor();
    check(await page.getByText('Virtual empty episode', {exact: true}).count() === 1 && (await ids()).length === 0, 'airing immediately rolls to virtual empty successor');
    await page.getByRole('button', {name: 'Generate report for aired episode', exact: true}).click();
    const includeHeadline = page.getByRole('button', {name: 'Use reviewed summary and headline', exact: true});
    await includeHeadline.waitFor();
    const summaryReview = page.getByLabel('Summary to review', {exact: true});
    check(await summaryReview.inputValue() === 'Cloud running order item\nCurrent programme notes.' &&
      await page.getByRole('button', {name: 'Copy report', exact: true}).count() === 0, 'the full legacy summary must be reviewed before its headline can enter copyable text');
    await page.getByRole('button', {name: 'Use reviewed summary only', exact: true}).click();
    const summaryOnly = page.getByLabel('Report text', {exact: true}); await summaryOnly.waitFor();
    check((await summaryOnly.inputValue()).includes('Current programme notes.') && !(await summaryOnly.inputValue()).includes('Cloud running order item'), 'omitting the older headline keeps its summary');
    await page.getByRole('button', {name: 'Close report', exact: true}).click();
    await page.getByRole('button', {name: 'Generate news report', exact: true}).click();
    await includeHeadline.click();
    const report = page.getByLabel('Report text', {exact: true}); await report.waitFor();
    const recap = await report.inputValue();
    check(recap.includes('Other presenter durable note.') && recap.includes('Cloud running order item\nCurrent programme notes.') &&
      recap.indexOf('Cloud running order item') === recap.lastIndexOf('Cloud running order item') &&
      recap.indexOf('Other presenter title') < recap.indexOf('Cloud running order item') && !recap.includes('Cloud original') && !recap.includes('Archived astronomy bulletin.'),
      'rollover shortcut generates only the just-aired stories from the current Storage snapshot');
    await page.screenshot({path: path.join(f.evidence, 'episode-news-report.png'), fullPage: true});
    await page.getByRole('button', {name: 'Close report', exact: true}).click();
    await page.getByRole('button', {name: /01 Nov 2026/}).click();
    await page.getByRole('button', {name: 'Generate news report', exact: true}).click();
    await summaryReview.waitFor();
    check(await summaryReview.inputValue() === 'Archived astronomy bulletin.' && await report.count() === 0 &&
      await page.getByRole('button', {name: 'Copy report', exact: true}).count() === 0, 'changed private provenance requires review of the actual summary before there is a report to copy');
    await page.getByRole('button', {name: 'Cancel report', exact: true}).click();
    await summaryReview.waitFor({state: 'hidden'});
    check(await report.count() === 0, 'cancelling summary review leaves no listener report');
    await page.getByRole('button', {name: 'Generate news report', exact: true}).click();
    await page.getByRole('button', {name: 'Use reviewed summary only', exact: true}).click();
    await report.waitFor();
    check((await report.inputValue()).includes('Archived astronomy bulletin.') && !(await report.inputValue()).includes('Archive cloud item') &&
      !(await report.inputValue()).includes('Call the producer'), 'summary-only decision includes no old or new headline');
    await page.getByRole('button', {name: 'Close report', exact: true}).click();
    passed.push('A changed private headline requires review of the current listener summary before copying');
    await page.getByRole('button', {name: /12 Nov 2026/}).click();
    await page.waitForFunction(id => document.querySelector(`.topic-card[data-topic-id="${id}"]`) !== null && document.querySelector('.feed')?.getAttribute('aria-busy') === 'false', f.topic);
    check((await ids()).join(',') === [f.topic, f.running].join(',') && await page.getByLabel('Episode aired').isChecked(), 'aired historical identity preserves running order');
    await page.goto(leadUrl);
    await page.waitForSelector('.console[data-interactive="true"]');
    await linkedCard.waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Other presenter title' && (await page.locator('.topic-meta').innerText()).includes('12 Nov 2026') &&
      (await ids()).join(',') === [f.topic, f.running].join(','), 'same generated link resolves renamed Topic in its current historical location');
    passed.push('Same generated link selects the renamed Topic after Inbox-to-historical move');
    passed.push('Airing shortcut opens a copyable, ordered news report for the correct episode');
    await select(f.running, 'Cloud running order item');
    const episodeCard = row(page, f.topic);
    const doc = await episodeCard.locator('.card-heading svg').boundingBox();
    const ret = episodeCard.getByRole('button', {name: 'Return Other presenter title to Inbox', exact: true});
    const button = await ret.boundingBox(), card = await episodeCard.locator('.topic-card').boundingBox();
    check(button.y >= doc.y + doc.height && Math.abs(button.x + button.width / 2 - doc.x - doc.width / 2) <= 1 && button.x > card.x + 0.75 * card.width && button.y + button.height <= card.y + card.height, 'return control sits directly below the document icon inside the card at the right');
    await page.screenshot({path: path.join(f.evidence, 'episode-cards.png')});
    await signal('edit-running');
    await typeAtDrop('My as-yet unsaved notes.');
    await dragTopic(page, f.running, f.topic, false);
    await page.getByText('Order saved. The open topic changed elsewhere. Refresh before saving edits.', {exact: true}).waitFor();
    check((await ids()).join(',') === [f.running, f.topic].join(','), 'historical drag reorders even when the open story was edited elsewhere');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText(/^This topic changed elsewhere\. Your unsaved text/).waitFor();
    check(await notes.inputValue() === 'My as-yet unsaved notes.', 'a drop must not rebase a stale draft over a concurrent editorial save');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await page.getByRole('button', {name: 'Refresh', exact: true}).click(); await select(f.running, 'Cloud running order item');
    check(await notes.inputValue() === 'Updated by another presenter.', 'the concurrent edit survives the reorder and stale Save');
    passed.push('Episode drops preserve in-flight typing without saving it or overwriting another presenter’s edit');
    await ret.click();
    await page.getByText('Topic moved to Inbox.', {exact: true}).waitFor();
    check((await ids()).join(',') === f.running && await page.locator('#topic-title').inputValue() === 'Cloud running order item', 'returning an unselected card leaves the other Topic open');
    await location('Inbox'); await select(f.topic, 'Other presenter title');
    await signal('assert-final');
    passed.push('Current append/reorder, dated airing/virtual rollover and historical-to-Inbox movement persist with one identity');
    check(hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'original attachment remains intact after editorial moves');
    await regenerate.click();
    await page.getByText('Queued to regenerate the lead text and title.', {exact: true}).waitFor();
    await page.goto(leadUrl);
    await linkedCard.waitFor();
    check(await page.locator('.location-header h1').innerText() === 'AI Processing' && await regenerate.isDisabled() &&
      await page.locator('#topic-title').inputValue() === '' && await page.locator('#final-content').inputValue() === '' &&
      await page.locator('#original-content').inputValue() === 'Cloud original https://news.example.test/report' &&
      hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'same lead reopens queued with both fields cleared and its original text and attachment intact');
    passed.push('One-click regeneration clears both saved fields, preserves originals and rejects dirty, stale and already-processing actions');
    await page.getByRole('button', {name: 'Sign out', exact: true}).click();
    await page.getByText('Signed out.', {exact: false}).waitFor();
    check((await context.request.get(f.origin + attachmentPath, {maxRedirects: 0})).status() === 302 && (await context.request.get(leadUrl, {maxRedirects: 0})).status() === 302 &&
      (await context.request.get(f.origin + '/', {maxRedirects: 0})).status() === 302, 'real antiforgery sign-out revokes access to the lead, console and private attachments');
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
