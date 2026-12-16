const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const {chromium} = require('../../.local/browser-tools/node_modules/playwright');
const {dragTopic, ids: cardIds, row, waitOrder} = require('./topic-order.cjs');
const {publicEpisodesJourney} = require('./public-episodes-browser.cjs');
const fixturePath = process.argv[2], f = JSON.parse(fs.readFileSync(fixturePath));
const passed = [];
function check(value, label) { if (!value) throw new Error(label); }
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');

async function assertRail(tile, episode, reorder) {
  const rail = tile.locator('.card-rail'), card = await tile.locator('.topic-card').boundingBox();
  const controls = ['.card-document', '.card-marker-toggle', ...(episode ? ['.card-return'] : []), ...(reorder ? ['.card-grip'] : [])];
  const boxes = await Promise.all(controls.map(s => rail.locator(s).boundingBox()));
  check(boxes.every(Boolean), 'expected card rail controls exist');
  const center = b => b.x + b.width / 2;
  check(boxes.every(b => Math.abs(center(b) - center(boxes[0])) <= 1 && center(b) > card.x + 0.75 * card.width &&
    b.y >= card.y && b.y + b.height <= card.y + card.height), 'one right-hand control column inside the card face');
  check(boxes.slice(1).every((b, i) => b.y >= boxes[i].y + boxes[i].height - 1), 'document, options, return, grip: top to bottom without overlap');
  check(await rail.locator('.card-return').count() === Number(episode) && await rail.locator('.card-grip').count() === Number(reorder),
    'only episode cards offer Return; only orderable cards offer a grip');
}

async function assertAttachment(tile, present) {
  const face = tile.locator('.topic-card'), icon = face.locator('.card-status').getByRole('img', {name: 'Has attachments', exact: true});
  check(await icon.count() === Number(present) && (!present || await icon.innerText() === '' && await icon.getAttribute('title') === 'Has attachments') && !/\d+ attachments?\b/i.test(await face.innerText()),
    'attachment presence is one labeled icon without a count, or nothing');
}

(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE ||
      (fs.existsSync('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome') ? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' : undefined),
    headless: true
  });
  let page;
  const errors = [], unexpectedNetwork = [];
  try {
    passed.push(await publicEpisodesJourney(browser, f));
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
    check(anonymous.status() === 302 && anonymous.headers().location === '/episodes', 'visitors land on the read-only episode listing');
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
    await assertRail(row(page, f.topic), false, true);
    check(await page.locator('#topic-title').inputValue() === 'Cloud editable item' &&
      await page.locator('.location-header h1').innerText() === 'Inbox', 'approved callback selects exactly that lead in Inbox');
    check(await page.locator('.editor textarea').count() === 1 && await page.locator('#final-content').isEditable() &&
      await page.locator('details.original, #original-content').count() === 0, 'the saved story has one body editor and no Original material panel');
    const useSubmitted = page.locator('.topic-actions button').filter({hasText: /^Use submitted text$/});
    check(await useSubmitted.count() === 0, 'a bare submitted URL is not a written story to recover');
    await signal('assert-opened');
    const markedCard = page.locator('.topic-card:not(.selected)').first();
    const markedId = await markedCard.getAttribute('data-topic-id');
    const markedTitle = await markedCard.locator('.card-heading strong').innerText();
    const rainbow = ['Red', 'Orange', 'Yellow', 'Green', 'Blue', 'Indigo', 'Violet'];
    const markerControl = id => row(page, id).getByRole('button', {name: /^Card options for /});
    const palette = page.getByRole('group', {name: 'Card options', exact: true});
    check(await markerControl(markedId).count() === 1, 'an unselected news card has its own color control');
    async function setMarker(id, color) {
      await markerControl(id).click();
      await palette.getByRole('button', {name: color ?? 'Clear marker', exact: true}).click();
      await page.waitForFunction(({id, color}) => {
        const c = document.querySelector(`.topic-card[data-topic-id="${id}"]`);
        return c && !c.disabled && (c.dataset.marker ?? null) === color;
      }, {id, color});
    }
    const demoIcon = tile => tile.getByRole('img', {name: 'Needs demo', exact: true});
    async function setDemo(id, value) {
      await markerControl(id).click();
      const toggle = palette.getByRole('button', {name: 'Needs demo', exact: true});
      check(await toggle.count() === 1, 'card options have a separate manual Needs demo toggle');
      check(await toggle.getAttribute('aria-pressed') === String(!value), 'demo control reflects the stored state');
      await toggle.click();
      await demoIcon(row(page, id).locator('.topic-card')).waitFor({state: value ? 'visible' : 'detached'});
      await page.locator(`button.topic-card[data-topic-id="${id}"]:enabled`).waitFor();
    }
    const faceColor = id => row(page, id).locator('.topic-card').evaluate(c => getComputedStyle(c).backgroundColor);
    const surfaces = new Set([await faceColor(markedId)]);
    for (const color of rainbow) { await setMarker(markedId, color); surfaces.add(await faceColor(markedId)); }
    check(surfaces.size === 8 && await linkedCard.isVisible() && await linkedCard.getAttribute('data-marker') === null, 'seven choices tint only the chosen card and leave the open editor alone');
    await markerControl(markedId).click();
    const swatches = palette.locator('.marker-swatches');
    check(await swatches.getByRole('button', {pressed: true}).getAttribute('aria-label') === 'Violet' && await swatches.locator('button[aria-pressed="false"]').count() === 6, 'the palette names all seven choices and identifies the current marker');
    await page.screenshot({path: path.join(f.evidence, 'card-marker.png')});
    await page.keyboard.press('Escape');
    await palette.waitFor({state: 'hidden'});
    const folderNames = () => page.locator('.navigation .nav-row:not(.episode):visible').evaluateAll(rows => rows.map(r => r.getAttribute('aria-label')));
    const more = page.getByRole('button', {name: 'More folders', exact: true});
    const fewer = page.getByRole('button', {name: 'Fewer folders', exact: true});
    const historyToggle = page.getByRole('button', {name: 'Episodes', exact: true});
    const historicalRows = page.locator('.navigation .historical:visible');
    const currentRow = page.getByRole('button', {name: 'Current episode', exact: true});
    check((await folderNames()).join() === 'Raw Input,Processing,Inbox' && await historicalRows.count() === 0 && await currentRow.isVisible(), 'default sidebar shows just the three primary folders and the current episode');
    await more.click();
    await fewer.waitFor();
    check((await folderNames()).join() === 'Raw Input,Processing,Inbox,Review,Duplicates,Parsing Errors,Rejected' && await historicalRows.count() === 0, 'More folders reveals every secondary folder without opening episode history');
    await historyToggle.click();
    await historicalRows.first().waitFor();
    await fewer.click();
    await more.waitFor();
    check((await folderNames()).length === 3 && await historicalRows.count() === 3, 'hiding the extra folders does not collapse episode history');
    await historyToggle.click();
    await historicalRows.first().waitFor({state: 'hidden'});
    check(await currentRow.isVisible() && await linkedCard.isVisible(), 'collapsing Episodes leaves the current episode and selection accessible');
    passed.push('Independent folder and episode disclosures keep the three primary folders and current episode visible');
    await checkFolderCards('Inbox');
    async function checkSender(present) {
      const meta = page.locator('.topic-meta'), sources = page.locator('.sources-panel');
      for (const identity of [meta.locator('.topic-sender'), sources.locator('.source-name')]) {
        check(await identity.count() === Number(present) && (!present || await identity.innerText() === '@nightdesk'), 'story details show the verified username alone or omit the byline');
      }
      for (const surface of [meta, sources, page.locator('.topic-list')])
        check(!/Fixture presenter|private-producer@example\.test/i.test(await surface.evaluate(el => el.outerHTML)), 'no raw attribution in story markup or tooltips');
    }
    await checkSender(true); await assertAttachment(row(page, f.topic), true); await assertAttachment(row(page, markedId), false);
    const headingDemo = demoIcon(page.locator('.editor-heading'));
    check(await demoIcon(page.locator('.topic-list')).count() === 0, 'neither attachment nor color automatically requests a demo');
    const doc = await row(page, markedId).locator('.card-document').boundingBox();
    await page.mouse.click(doc.x + doc.width / 2, doc.y + doc.height / 2);
    await page.waitForFunction(title => document.querySelector('#topic-title')?.value === title, markedTitle);
    await setDemo(f.topic, true); await setMarker(f.topic, 'Orange');
    check(await headingDemo.count() === 0 && await page.locator('#topic-title').inputValue() === markedTitle, 'marking an unselected story leaves the open story and its cues untouched');
    await select(f.topic, 'Cloud editable item'); await headingDemo.waitFor();
    check(await page.getByRole('button', {name: /^Reorder /}).count() === 3, 'all three Inbox cards offer drag grips');
    passed.push('Generated lead link: anonymous challenge, denied identity, approved callback and exact hydrated Inbox selection, no stored change');

    const regenerate = page.locator('.editor-heading').getByRole('button', {name: 'Regenerate lead text and title', exact: true});
    const add = page.locator('.editor-heading > button').filter({hasText: 'Add to current episode'});
    const count = async name => parseInt(await page.getByRole('button', {name, exact: true}).locator('.folder-count').textContent());
    check(await regenerate.count() === 0 && await add.isEnabled() && await count('Inbox') === 3 && await count('Processing') === 0, 'Inbox exposes Add beside Save and shows real counts including zero');
    const newStory = page.getByRole('button', {name: 'New story', exact: true});
    check(await newStory.isVisible(), 'Inbox offers direct story creation');

    await page.locator('#topic-title').fill('Keep this lead draft');
    await page.locator('#final-content').fill('Unfinished editor notes');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).waitFor();
    check(await newStory.isDisabled() && await add.isDisabled() && await markerControl(markedId).isDisabled() && await regenerate.count() === 0, 'creating, adding and marking cannot discard a dirty lead and regeneration is not offered');
    await more.click(); await fewer.click(); await historyToggle.click(); await historicalRows.first().waitFor();
    await historyToggle.click(); await historicalRows.first().waitFor({state: 'hidden'});
    check(await linkedCard.isVisible() && await page.locator('#topic-title').inputValue() === 'Keep this lead draft' &&
      await page.locator('#final-content').inputValue() === 'Unfinished editor notes', 'sidebar disclosures leave an unsaved draft intact');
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
      if (['Review', 'Duplicates', 'Parsing Errors', 'Rejected'].includes(name) && await more.isVisible()) await more.click();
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
      await page.waitForFunction(query => document.querySelector('.feed-filter-status strong')?.textContent === 'Filter: ' + query && !document.querySelector('.search-form button[type=submit]')?.disabled, query);
    }
    async function actions() {
      const menu = page.locator('.topic-actions');
      if (!(await menu.evaluate(element => element.open))) await menu.locator('summary').click();
    }
    const ids = () => page.locator('.topic-card').evaluateAll(elements => elements.map(e => e.dataset.topicId));
    async function checkDeparture(from, id, notice = 'Action completed. The view has been refreshed.') {
      await page.getByText(notice, {exact: true}).waitFor();
      check(await page.locator('.location-header h1').innerText() === from && !(await ids()).includes(id)
        && await page.locator('.topic-card.selected, #topic-title').count() === 0,
        `moving the selected story keeps ${from} open and clears the departed story`);
    }
    async function checkFolderCards(name) {
      const cards = await page.locator('.topic-card').evaluateAll(nodes => nodes.map(c => ({id: c.dataset.topicId, n: c.querySelector('.card-position')?.textContent,
        byline: c.querySelector('.card-source')?.textContent, rawTooltip: c.querySelector('.card-source')?.hasAttribute('title')})));
      check(cards.length && cards.every(({id, n, byline, rawTooltip}, i) => Number(n) === i + 1 && byline && !rawTooltip && !/Fixture|\b\d{4}\b/.test(byline)
        && (id === f.topic ? /^[^@·]+ · @nightdesk$/.test(byline) : !/[@·]/.test(byline))), name + ' shows position, date, and only the verified submitting username');
    }
    await location('Review'); await select(f.review, 'Cloud review item');
    await checkFolderCards('Review');
    await assertRail(row(page, f.review), false, false); await checkSender(false);
    check((await page.locator('.topic-meta').innerText()).includes('Review'), 'interactive folder/Topic selection reads Cloud location');
    check(await page.locator('.diagnostic-error').count() === 0, 'a successful retry does not display its old failure as a current error');
    await page.getByText('Workflow diagnostics', {exact: true}).click();
    await page.getByText('Previous error: ImageUnderstandingUnavailable', {exact: true}).waitFor();
    const candidates = page.getByRole('region', {name: 'Possible duplicate of', exact: true});
    const candidate = candidates.getByRole('link', {name: /Archive cloud item/});
    check(await candidate.count() === 1 && await candidates.getByRole('link', {name: /Cloud editable item/}).count() === 1 && await candidates.getByRole('link').count() === 2, 'Review links both recorded possibilities, not the unrelated retrieval hit');
    check(await candidate.getAttribute('href') === '/?topic=' + f.archive, 'candidate has a protected link to the immutable original');
    await page.locator('#topic-title').fill('Review draft in progress');
    const [comparison] = await Promise.all([context.waitForEvent('page'), candidate.click()]);
    await comparison.locator(`.topic-card.selected[data-topic-id="${f.archive}"]`).waitFor();
    check(await comparison.locator('#topic-title').inputValue() === 'Archive cloud item' && await page.locator('#topic-title').inputValue() === 'Review draft in progress', 'comparison opens the right story and leaves the Review draft intact');
    await comparison.close();
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await actions(); await page.getByRole('button', {name: 'Reject as duplicate', exact: true}).click();
    const picker = page.getByRole('region', {name: 'Choose original story', exact: true});
    await picker.waitFor();
    check(await page.locator('.location-header h1').innerText() === 'Review', 'ambiguous rejection does not file the item without a choice');
    await picker.getByRole('button', {name: /Link to Archive cloud item/}).click();
    await checkDeparture('Review', f.review);
    await location('Duplicates'); await select(f.review, 'Cloud review item');
    const original = page.getByRole('region', {name: 'Duplicate of', exact: true}).getByRole('link', {name: /Archive cloud item/});
    await original.waitFor();
    await checkFolderCards('Duplicates');
    check(await original.getAttribute('href') === '/?topic=' + f.archive && await page.getByRole('region', {name: 'Duplicate of', exact: true}).getByRole('link').count() === 1 && await page.locator('.location-header h1').innerText() === 'Duplicates', 'rejection keeps only the chosen original on the Duplicate');
    passed.push('Review compares the recorded candidate in a separate tab and rejection retains the original link');
    const locationBeforeSearch = await page.locator('.location-header h1').innerText();
    await search('semanticneedle');
    check(await page.locator('.search-results, .search-result').count() === 0
      && await page.locator('.location-header h1').innerText() === locationBeforeSearch,
      'semantic search filters the existing location without a separate result list or automatic navigation');
    check((await page.locator('.feed-filter-status').innerText()).includes('Text and semantic matches.'), 'semantic availability is disclosed');
    if (!await historicalRows.first().isVisible()) await historyToggle.click();
    const archivedRow = historicalRows.filter({hasText: 'Cloud archive theme'});
    await archivedRow.waitFor();
    check(/1\s*\/\s*1/.test(await archivedRow.locator('.filtered-count').innerText()), 'semantic-only topic contributes to the actual historical episode count');
    await archivedRow.click();
    await row(page, f.archive).locator('.topic-card').waitFor();
    check((await ids()).join() === f.archive && await page.locator('.card-grip').count() === 0
      && await page.locator('#search-query').inputValue() === 'semanticneedle',
      'navigating to the matching episode keeps the global filter and hides reordering');
    await select(f.archive, 'Archive cloud item');
    check((await page.locator('.topic-meta').innerText()).includes('01 Nov 2026'), 'semantic match opens the normal editor in its real historical episode');
    await signal('embedding-outage');
    await search('editable');
    check(await page.locator('.topic-card').count() === 0
      && (await page.locator('.feed-filter-status').innerText()).includes('semantic search unavailable')
      && await page.getByText('No matching topics.', {exact: true}).count() === 1,
      'a text-only search during embedding outage leaves the current location selected with its filtered empty state');
    const inboxCount = page.getByRole('button', {name: 'Inbox', exact: true}).locator('.filtered-count');
    check(/1\s*\/\s*3/.test(await inboxCount.innerText()), 'Inbox displays matching and total counts while another location is selected');
    await location('Inbox');
    check((await ids()).join() === f.topic && await page.locator('.card-grip').count() === 0
      && await page.locator('#search-query').inputValue() === 'editable',
      'Inbox uses the normal card feed and the same active search');
    await select(f.topic, 'Cloud editable item');
    await page.getByRole('button', {name: 'Refresh', exact: true}).click();
    await linkedCard.waitFor();
    check(await page.locator('#search-query').inputValue() === 'editable'
      && /1\s*\/\s*3/.test(await inboxCount.innerText()), 'refresh recomputes the active filter and retains the matching selection');
    await page.locator('#topic-title').fill('Protected search draft');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).waitFor();
    check(await page.locator('#search-query').isDisabled()
      && await page.getByRole('button', {name: 'Clear search', exact: true}).isDisabled()
      && await page.locator('#topic-title').inputValue() === 'Protected search draft',
      'changing or clearing a filter cannot discard an unsaved draft');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await page.getByRole('button', {name: 'Clear search', exact: true}).click();
    await page.waitForFunction(() => document.querySelectorAll('.topic-card').length === 3 && !document.querySelector('.filtered-count'));
    check(await page.locator('#search-query').inputValue() === '' && await page.locator('.card-grip').count() === 3
      && await count('Inbox') === 3 && await linkedCard.count() === 1,
      'clearing search restores complete feed, ordinary counters, reordering and matching selection');
    passed.push('Global search filters normal feeds, retains locations and order, exposes counts, handles embedding outage and protects drafts');

    await location('Inbox'); await select(f.topic, 'Cloud editable item');
    await checkFolderCards('Inbox');
    const inbox = await ids();
    const positions = p => p.locator('.topic-card .card-position').allTextContents();
    check(inbox.length === 3 && (await positions(page)).join() === '1,2,3', 'three Inbox stories have contiguous visible positions');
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
      check((await cardIds(other)).join() === arranged.join() && (await positions(other)).join() === '1,2,3', 'a fresh circuit sees the shared order with recalculated card numbers; a stale drag could not overwrite it');
    } finally { await other.close(); }
    passed.push('Inbox drag across multiple cards, cancellation, retained selection, stale-session refusal and shared order after reload');
    await page.locator('#topic-title').fill(f.savedTitle);
    await page.locator('#final-content').fill(f.savedContent);
    check(await page.getByRole('button', {name: 'Review', exact: true}).isDisabled(), 'unsaved draft protects navigation');
    check(await row(page, f.topic).getByRole('button', {name: /^Reorder /}).isDisabled(), 'unsaved draft disables Inbox reordering');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText('Saved. Manual edits do not start processing.', {exact: true}).waitFor();
    await signal('assert-saved');
    // A full document/circuit reload is stronger than redisplaying the editor's saved local state.
    await page.reload(); await page.waitForSelector('.console[data-interactive="true"]');
    await location('Inbox'); await select(f.topic, f.savedTitle);
    check(await page.locator('#final-content').inputValue() === f.savedContent, 'title and FinalContent durable after a fresh browser circuit');
    await page.getByRole('button', {name: 'Preview', exact: true}).click();
    const preview = page.getByRole('article', {name: 'Markdown preview'});
    await preview.getByRole('heading', {name: 'Browser article'}).waitFor();
    check(await preview.locator('strong').innerText() === 'cloud', 'the single saved body still renders Markdown');
    await page.getByRole('button', {name: 'Edit', exact: true}).click();
    await page.locator('#topic-title').fill('Unsaved conflicting title');
    await page.locator('#final-content').fill('Unsaved conflicting note');
    await signal('concurrent-save');
    await page.getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText(/This topic changed elsewhere/).waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Unsaved conflicting title' && await page.locator('#final-content').inputValue() === 'Unsaved conflicting note', 'stale save retains both unsaved fields');
    await signal('assert-conflict');
    await page.getByRole('button', {name: 'Discard changes', exact: true}).click();
    await add.click();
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

    await add.click();
    await checkDeparture('Inbox', f.topic);
    check((await ids()).join() === arranged.filter(id => id !== f.topic).join() && (await positions(page)).join() === '1,2', 'remaining Inbox cards close the numbering gap after a departure');
    await location('Current episode'); await select(f.topic, 'Other presenter title');
    check((await ids()).join(',') === [f.running, f.topic].join(',') && await count('Inbox') === 2 && await regenerate.count() === 0, 'Add appends the existing Topic, updates the Inbox count and exposes no regeneration in the episode');
    await assertRail(row(page, f.topic), true, true); await checkFolderCards('Current episode'); await checkSender(true);
    await assertAttachment(row(page, f.running), true);
    check(await demoIcon(linkedCard).count() === 1 && await headingDemo.count() === 1 && await demoIcon(row(page, f.running)).count() === 0 &&
      await linkedCard.getAttribute('data-marker') === 'Orange', 'only the manually flagged story carries its independent demo and color into the episode');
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
    await page.getByText('Saved. Manual edits do not start processing.', {exact: true}).waitFor();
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
    const report = page.getByLabel('Report text', {exact: true}); await report.waitFor();
    await context.grantPermissions(['clipboard-read', 'clipboard-write'], {origin: f.origin});
    async function checkCopy(expected) {
      await report.waitFor();
      check(await report.inputValue() === expected, 'preview has the exact saved programme');
      await page.getByRole('button', {name: 'Copy report', exact: true}).click();
      await page.getByText('Report copied.', {exact: true}).waitFor();
      check(await page.evaluate(() => navigator.clipboard.readText()) === expected,
        'clipboard contains only ordered title bullets and article links, without summary, notes, sender or Settings wording');
    }
    await checkCopy('• Other presenter title — https://news.example.org/report\n• Cloud running order item');
    await page.screenshot({path: path.join(f.evidence, 'episode-news-report.png'), fullPage: true});
    await page.getByRole('button', {name: 'Close report', exact: true}).click();
    const generate = page.getByRole('button', {name: 'Generate news report', exact: true});
    check(await historicalRows.count() === 0, 'airing and opening a historical report do not silently expand the sidebar');
    await historyToggle.click();
    for (const [date, edition] of [[/06 Apr 2031/, 'Harbour'], [/07 Apr 2031/, 'Valley']]) {
      await page.getByRole('button', {name: date}).click();
      const firstStory = page.locator('.topic-card').filter({hasText: `${edition} bulletin 1`});
      await firstStory.waitFor();
      const bullets = Array.from({length: 7}, (_, i) => `• ${edition} bulletin ${i + 1}` +
        (i % 2 === 1 ? ` — https://news.example.org/${edition.toLowerCase()}/${i + 1}` : ''));
      bullets[1] += ` https://bulletin.example.org/${edition.toLowerCase()}/update`;
      if (edition === 'Valley') bullets[2] += ' — https://github.com/radio-fixture/story-source';
      await generate.click(); await checkCopy(bullets.join('\n'));
      await page.getByRole('button', {name: 'Close report', exact: true}).click();
      if (edition === 'Harbour') {
        const title = 'Harbour bulletin 4';
        const id = await page.locator('.topic-card').filter({hasText: title}).getAttribute('data-topic-id');
        const human = 'Lead with the afternoon sailing.\n\n## Presenter notes\nInternal note.';
        const submitted = 'This is the article for the show: https://news.example.org/harbour/4';
        const discard = page.getByRole('button', {name: 'Discard changes', exact: true});
        await select(id, title); await actions();
        check(await notes.inputValue() === human && await useSubmitted.isVisible(), 'the saved presenter body opens unchanged and offers explicit submitted-text recovery');
        await page.locator('#episode-theme').fill('Unfinished episode change'); await discard.waitFor();
        check(await useSubmitted.isDisabled(), 'an unsaved episode edit also locks story recovery');
        await discard.click(); await discard.waitFor({state: 'hidden'});
        await notes.fill('Unfinished presenter draft'); await discard.waitFor();
        check(await useSubmitted.isDisabled(), 'recovery cannot overwrite a dirty draft');
        await discard.click(); await discard.waitFor({state: 'hidden'}); await actions();
        await signal('before-recovery');
        const url = page.url();
        await useSubmitted.click(); await discard.waitFor();
        check(page.url() === url && await page.locator('#topic-title').inputValue() === title && await notes.inputValue() === submitted,
          'recovery loads only the body on the open story');
        await signal('assert-recovery-draft');
        await discard.click(); await discard.waitFor({state: 'hidden'});
        const reopen = async () => {
          await page.goto(new URL('/?topic=' + id, f.origin).href);
          await page.locator(`.topic-card.selected[data-topic-id="${id}"]`).waitFor();
        };
        await reopen();
        check(await notes.inputValue() === human, 'discarding the recovered draft preserves the saved human edit on reopening');
        await generate.click(); await checkCopy(bullets.join('\n')); await page.getByRole('button', {name: 'Close report', exact: true}).click();
        await actions(); await useSubmitted.click(); await discard.waitFor();
        await page.getByRole('button', {name: 'Save', exact: true}).click();
        await page.getByText('Saved. Manual edits do not start processing.', {exact: true}).waitFor();
        await reopen();
        check(await notes.inputValue() === submitted && await useSubmitted.count() === 0, 'only explicit Save replaces the human edit; identical text is not offered again');
        await generate.click(); await checkCopy(bullets.join('\n')); await page.getByRole('button', {name: 'Close report', exact: true}).click();
        if (await historyToggle.getAttribute('aria-expanded') === 'false') await historyToggle.click();
        passed.push('Submitted-text recovery is draft-only; discard and explicit Save preserve the historical report and its links');
      }
      if (edition === 'Valley') {
        await firstStory.click();
        await page.waitForFunction(() => document.querySelector('#topic-title')?.value === 'Valley bulletin 1');
        await page.locator('#topic-title').fill('Revised Valley timetable');
        await page.getByRole('button', {name: 'Save', exact: true}).click();
        await page.getByText('Saved. Manual edits do not start processing.', {exact: true}).waitFor();
        bullets[0] = '• Revised Valley timetable';
        await generate.click(); await checkCopy(bullets.join('\n'));
        await page.getByRole('button', {name: 'Close report', exact: true}).click();
        await location('Current episode'); await page.getByRole('button', {name: date}).click();
        await page.locator('.topic-card').filter({hasText: 'Revised Valley timetable'}).waitFor();
        await generate.click(); await checkCopy(bullets.join('\n'));
        await page.getByRole('button', {name: 'Close report', exact: true}).click();
      }
    }
    passed.push('Both newly aired seven-story programmes copy every bullet in order; a repeated campaign link stays once on its own story after reopening');
    await page.getByRole('button', {name: /12 Nov 2026/}).click();
    await page.waitForFunction(id => document.querySelector(`.topic-card[data-topic-id="${id}"]`) !== null && document.querySelector('.feed')?.getAttribute('aria-busy') === 'false', f.topic);
    check((await ids()).join(',') === [f.topic, f.running].join(',') && await page.getByLabel('Episode aired').isChecked(), 'aired historical identity preserves running order');
    await page.goto(leadUrl);
    await page.waitForSelector('.console[data-interactive="true"]');
    await linkedCard.waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Other presenter title' && (await page.locator('.topic-meta').innerText()).includes('12 Nov 2026') &&
      (await ids()).join(',') === [f.topic, f.running].join(','), 'same generated link resolves renamed Topic in its current historical location');
    await checkFolderCards('historical episode'); await checkSender(true);
    check(await headingDemo.count() === 1 && await demoIcon(linkedCard).count() === 1 && await linkedCard.getAttribute('data-marker') === 'Orange',
      'demo and color survive reorder, airing, and reopening through the same link');
    passed.push('Same generated link selects the renamed Topic after Inbox-to-historical move');
    passed.push('Airing shortcut opens a copyable, ordered news report for the correct episode');
    await setMarker(f.topic, 'Orange');
    const episodeTint = await faceColor(f.topic);
    await select(f.running, 'Cloud running order item');
    check(await faceColor(f.topic) === episodeTint, 'an episode card keeps its tint independently of blue selection');
    const episodeCard = row(page, f.topic);
    const ret = episodeCard.getByRole('button', {name: 'Return Other presenter title to Inbox', exact: true});
    await assertRail(episodeCard, true, true);
    await page.screenshot({path: path.join(f.evidence, 'episode-cards.png')});
    await page.setViewportSize({width: 390, height: 844});
    await episodeCard.scrollIntoViewIfNeeded(); await assertRail(episodeCard, true, true);
    check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'narrow card view has no horizontal page scroll');
    await page.screenshot({path: path.join(f.evidence, 'episode-cards-narrow.png')});
    await page.setViewportSize({width: 1512, height: 982});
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
    await headingDemo.waitFor(); await setDemo(f.topic, false);
    check(await headingDemo.count() === 0 && await linkedCard.getAttribute('data-marker') === 'Orange', 'clearing Needs demo removes the opened-story cue without clearing its color');
    passed.push('A manual demo cue follows one story through reorder, movement and reopening; clearing it keeps the color');
    passed.push('Current append/reorder, dated airing/virtual rollover and historical-to-Inbox movement persist with one identity');
    check(hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'original attachment remains intact after editorial moves');
    await actions(); await page.getByRole('button', {name: 'Regenerate: clear FinalContent and start AI', exact: true}).click();
    await checkDeparture('Inbox', f.topic);
    await location('Processing'); await select(f.topic, 'Other presenter title');
    await regenerate.click();
    await page.getByText('Queued to regenerate the lead text and title.', {exact: true}).waitFor();
    await page.goto(leadUrl);
    await linkedCard.waitFor();
    check(await page.locator('.location-header h1').innerText() === 'Processing' && await regenerate.isVisible() &&
      await page.locator('#topic-title').inputValue() === '' && await page.locator('#final-content').inputValue() === '' &&
      await page.locator('.sources-panel a[href="https://news.example.org/report"]').isVisible() &&
      hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'same lead reopens queued with both fields cleared and its submitted link and attachment intact');
    await signal('no-headline'); await page.reload(); await linkedCard.waitFor();
    await page.locator('.preparation-status').filter({hasText: 'Needs your title — no retry scheduled'}).waitFor();
    await actions();
    check(await page.locator('.location-header h1').innerText() === 'Processing' && await count('Processing') === 1 && await page.locator('#final-content').inputValue() === 'Saved preparation.' && await page.locator('#move-destination option[value="current"]').isDisabled() && await page.locator('#move-destination option[value="folder:Inbox"]').isDisabled(), 'no headline: the retained story cannot be sent to Inbox or the current episode');
    await regenerate.click(); await page.getByText('Queued to regenerate the lead text and title.', {exact: true}).waitFor();
    await signal('new-headline'); await page.reload(); await linkedCard.waitFor();
    check(await page.locator('#topic-title').inputValue() === 'Ferry service resumes' && await count('Processing') === 0 && await regenerate.count() === 0 && await add.isEnabled(), 'retry with a headline: story reaches Inbox and can be added to the show');
    passed.push('A missing title holds the story in Processing; explicit retry retains originals and releases only a titled result');

    await actions(); await page.getByRole('button', {name: 'Regenerate: clear FinalContent and start AI', exact: true}).click();
    await checkDeparture('Inbox', f.topic);
    await location('Processing'); await select(f.topic, 'Ferry service resumes');
    await regenerate.click(); await page.getByText('Queued to regenerate the lead text and title.', {exact: true}).waitFor();
    await signal('hold-for-comparison'); await page.goto(leadUrl); await linkedCard.waitFor();
    await page.getByText('Fallback at source fidelity check:', {exact: true}).waitFor();
    await page.getByLabel('Missing title', {exact: true}).fill("Presenter's comparison title");
    await page.getByRole('button', {name: 'Save title and continue', exact: true}).click();
    await page.getByText('Title saved. Story filed in Review.', {exact: true}).waitFor();
    await page.reload(); await linkedCard.waitFor();
    check(await page.locator('.location-header h1').innerText() === 'Review' && await page.locator('#final-content').inputValue() === 'Retained comparison copy.' &&
      await page.getByRole('region', {name: 'Possible duplicate of'}).getByRole('link', {name: /Archive cloud item/}).count() === 1 &&
      hash(await (await context.request.get(f.origin + attachmentPath)).body()) === f.sha256, 'title supply retains the copy, comparison link and original attachment bytes on reload');
    await signal('assert-title-filed');
    passed.push('Presenter supplies the missing title without rerunning; durable Review target, original attempt, body and attachment survive');
    await page.goto(f.reviewUrl); await original.waitFor();
    const [beforeMove] = await Promise.all([context.waitForEvent('page'), original.click()]);
    await beforeMove.getByRole('button', {name: 'Return Archive cloud item to Inbox', exact: true}).click();
    await beforeMove.getByText('Topic moved to Inbox.', {exact: true}).waitFor(); await beforeMove.close();
    const [afterMove] = await Promise.all([context.waitForEvent('page'), original.click()]);
    await afterMove.locator(`.topic-card.selected[data-topic-id="${f.archive}"]`).waitFor();
    check(await afterMove.locator('.location-header h1').innerText() === 'Inbox' && await afterMove.locator('#topic-title').inputValue() === 'Archive cloud item', 'the already-displayed Duplicate link follows the original into its new folder');
    await afterMove.close();

    async function reject(id, previous) {
      const title = await page.locator('#topic-title').inputValue();
      await actions();
      await page.getByRole('button', {name: 'Move to Rejected', exact: true}).click();
      await checkDeparture(previous, id, 'Story moved to Rejected.');
      await location('Rejected'); await select(id, title);
      check(await page.locator('.location-header h1').innerText() === 'Rejected' && await page.locator(`.topic-card.selected[data-topic-id="${id}"]`).isVisible(), previous + ' moves the same story into Rejected');
      await checkFolderCards('Rejected');
    }
    await reject(f.review, 'Duplicates');
    await location('Inbox'); await select(markedId, markedTitle);
    await reject(markedId, 'Inbox');
    await page.goto(new URL('/?topic=' + markedId, f.origin).href);
    await row(page, markedId).locator('.topic-card.selected[data-marker="Violet"]').waitFor();
    await more.click();
    check(await count('Rejected') === 2, 'both rejected stories and the saved tint survive reopening');
    await actions(); await page.locator('#move-destination').selectOption('folder:ParsingErrors');
    await page.getByRole('button', {name: 'Move', exact: true}).click();
    await checkDeparture('Rejected', markedId);
    await location('Parsing Errors'); await select(markedId, markedTitle);
    await checkFolderCards('Parsing Errors');
    check(await count('Rejected') === 1 && await count('Parsing Errors') === 1, 'filing updates both counts');
    await reject(markedId, 'Parsing Errors');
    await setMarker(markedId, null);
    check(await count('Rejected') === 2 && await count('Parsing Errors') === 0, 'rejecting a parsing error is a move, not a retry');
    passed.push('Seven distinct card tints persist across moves and reload; Inbox, Duplicates and Parsing Errors each file stories in Rejected');

    await signal('retain-picture');
    const picture = JSON.parse(fs.readFileSync(path.join(f.evidence, 'retain-picture-data')));
    const pictureUrl = new URL('/?topic=' + picture.id, f.origin).href;
    const picturePath = `/topics/${picture.id}/attachments/${picture.attachment}`;
    const pictureCard = page.locator(`.topic-card.selected[data-topic-id="${picture.id}"]`);
    await page.goto(pictureUrl);
    await page.waitForSelector('.console[data-interactive="true"]');
    await pictureCard.waitFor();
    const pictureHelp = page.getByText('Picture saved. Add text to the story body, save, then regenerate to prepare a story.', {exact: true});
    await pictureHelp.waitFor();
    await checkFolderCards('Raw Input');
    const previewPicture = page.locator(`img[src="${picturePath}"]`);
    await previewPicture.waitFor();
    await page.waitForFunction(path => [...document.images].some(img => img.getAttribute('src') === path && img.complete && img.naturalWidth > 0), picturePath);
    check(await page.locator('.location-header h1').innerText() === 'Raw Input' && await page.locator('#topic-title').inputValue() === '' &&
      await page.locator('#final-content').inputValue() === '' && await page.locator('#final-content').isEnabled() &&
      await page.locator('.preparation-panel.status-neutral .preparation-status').innerText() === 'Waiting for text' &&
      hash(await (await context.request.get(f.origin + picturePath)).body()) === picture.sha256, 'the quiet Raw Input story is editable and shows the original picture, not generated copy or an error');
    await page.screenshot({path: path.join(f.evidence, 'picture-held.png')});
    async function movePicture(destination) {
      const from = await page.locator('.location-header h1').innerText();
      await actions();
      await page.locator('#move-destination').selectOption(destination);
      await page.locator('.move-controls').getByRole('button', {name: /^Move( and cancel AI)?$/}).click();
      await checkDeparture(from, picture.id);
      await page.goto(pictureUrl);
      await pictureCard.waitFor();
    }
    await movePicture('episode:' + f.archiveEpisode);
    await page.getByText('Previous attempt retained the picture without preparing a story', {exact: true}).waitFor();
    check(await pictureHelp.count() === 0, 'outside Raw Input the prior picture retention is historical, not a current instruction');
    await movePicture('folder:RawInput');
    await pictureHelp.waitFor();
    await page.locator('#final-content').fill(picture.lead);
    await page.locator('.editor-heading').getByRole('button', {name: 'Save', exact: true}).click();
    await page.getByText('Saved. Manual edits do not start processing.', {exact: true}).waitFor();
    await signal('assert-picture-saved');
    await page.reload();
    await page.waitForSelector('.console[data-interactive="true"]');
    await pictureCard.waitFor();
    await pictureHelp.waitFor();
    check(await page.locator('#final-content').inputValue() === picture.lead && await useSubmitted.count() === 0,
      'the reopened body retains the exact picture lead; the original filename is not a submitted story');
    await actions();
    await page.getByRole('button', {name: 'Regenerate: clear FinalContent and start AI', exact: true}).click();
    await checkDeparture('Raw Input', picture.id);
    await page.goto(pictureUrl);
    await pictureCard.waitFor();
    check(await page.locator('.location-header h1').innerText() === 'Processing' && await pictureHelp.count() === 0, 'normal regeneration moves the same story into Processing and withdraws the waiting-text guidance');
    await signal('assert-picture-regenerated');
    await checkFolderCards('Processing');
    check(await useSubmitted.count() === 0, 'a read-only Processing story has no draft recovery action');
    await setMarker(picture.id, 'Green');
    await setDemo(picture.id, true);
    check(await page.locator('#final-content').isDisabled() && await headingDemo.count() === 1, 'manual Processing annotations leave its body read-only');
    await movePicture('folder:RawInput');
    check(await page.locator('#final-content').isEditable() && await useSubmitted.count() === 0, 'the presenter’s supplementary picture input is not offered as original submitted prose');
    passed.push('Picture retention: protected original renders in Raw Input; previous and current guidance differ; Save is quiet until explicit regeneration');

    await location('Inbox');
    const prior = await ids();
    const saveStory = page.getByRole('button', {name: 'Save', exact: true});
    await newStory.click();
    await page.locator('#topic-title').fill('   ');
    await page.locator('#final-content').fill('Discard this draft');
    check(await saveStory.isDisabled() && await add.count() === 0 && await currentRow.isDisabled(), 'an untitled draft cannot be saved, moved or lost to navigation');
    await page.getByRole('button', {name: 'Cancel', exact: true}).click();
    await page.locator('#topic-title').waitFor({state: 'detached'});
    check((await ids()).join() === prior.join(), 'cancelling leaves the feed alone');
    await search('reopens');
    check((await ids()).length === 0 && await newStory.isEnabled(), 'an empty feed still offers New story');
    await newStory.click();
    const headline = 'Pier reopens on Friday', body = 'The ferry returns.\n\n**First departure:** 08:00.';
    await page.locator('#topic-title').fill(headline);
    await page.locator('#final-content').fill(body);
    await page.screenshot({path: path.join(f.evidence, 'inbox-new-story.png')});
    await saveStory.click();
    await page.locator('.topic-card.selected').filter({hasText: headline}).waitFor();
    const created = await page.locator('.topic-card.selected').getAttribute('data-topic-id');
    check((await ids()).join() === created && await page.locator('#search-query').inputValue() === 'reopens', 'creation refreshes the active filter and selects the matching story');
    await page.locator('.clear-search').click();
    await page.locator('.filtered-count').first().waitFor({state: 'detached'});
    check(await count('Inbox') === prior.length + 1 && (await ids()).filter(id => id !== created).join() === prior.join(), 'one new story, preserving the existing Inbox order');
    await page.reload(); await page.waitForSelector('.console[data-interactive="true"]');
    await location('Inbox'); await select(created, headline);
    check(await page.locator('#final-content').inputValue() === body && await add.isEnabled() && await count('Inbox') === prior.length + 1, 'a new story reopens as an ordinary editable Inbox story');
    await add.click(); await checkDeparture('Inbox', created);
    await location('Current episode'); await select(created, headline);
    check(await page.locator('#final-content').inputValue() === body, 'episode contains the same manual story');
    passed.push('Direct Inbox creation: guarded draft, cancellation, title validation, one durable Markdown story and episode selection');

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
