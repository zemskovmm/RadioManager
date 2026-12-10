const assert = require('node:assert/strict');
const path = require('node:path');

// CloudConsoleTests fixture, before presenter edits. The archive exists even after its aired flag is cleared.
async function publicEpisodesJourney(browser, f) {
  const origin = f.origin;
  assert.match(origin, /^https:\/\/localhost:[1-9]\d{0,4}$/, 'requires the runner-owned loopback TLS origin');
  const endpoint = new URL(origin);
  assert.ok(endpoint.port && endpoint.port !== '7443', 'never use the default or unrelated local server port');
  const context = await browser.newContext({ignoreHTTPSErrors: true, javaScriptEnabled: false, serviceWorkers: 'block',
    viewport: {width: 1440, height: 900},
    // Chromium can follow a redirect without invoking a Playwright route a second time.
    // Bypass the proxy for the fixture; even a mistaken external redirect cannot leave loopback.
    proxy: {server: 'http://127.0.0.1:0', bypass: endpoint.host}});
  try {
    const blocked = [];
    const allowed = request => {
      const url = new URL(request.url());
      return request.method() === 'GET' && url.origin === origin &&
        (url.pathname === '/' || url.pathname === '/favicon.ico' || /^\/episodes(?:\/|$)/.test(url.pathname));
    };
    context.on('request', request => { if (!allowed(request)) blocked.push(request.method() + ' ' + request.url()); });
    await context.route('**/*', route => allowed(route.request()) ? route.continue() : route.abort());
    const page = await context.newPage();
    page.setDefaultTimeout(10000);
    const cards = page.locator('.topic-card[data-topic-id]');
    const linkTo = href => page.getByRole('link').and(page.locator(`a[href="${href}"]`)).first();
    const listing = origin + '/episodes';
    async function follow(link, url) {
      await link.click();
      await page.waitForURL(url, {waitUntil: 'load'});
    }

    async function checkReader() {
      assert.ok(await page.locator('h1').isVisible(), 'the edition has a visible heading');
      const login = page.getByRole('link', {name: 'Sign in to edit', exact: true});
      assert.ok(await login.isVisible());
      assert.equal(await login.getAttribute('href'), '/auth/sign-in?returnUrl=%2F'); // Do not start OAuth.
      assert.equal(await page.locator('script, form, input, textarea, select, button, [contenteditable="true"], .card-grip, .card-return, .card-marker-toggle, a[download], a[href*="/attachments/"], a[href*="?topic="], a[href^="/settings"]').count(), 0,
        'the public reader contains no script, editorial controls, private lead or attachment links');
      const html = await page.content();
      for (const privateValue of [f.topic, f.review, 'Cloud editable item', 'Current original', 'Archive original', 'Fixture presenter', 'Fixture archive', 'Fixture sender', 'Private submission', 'Saved summary.', 'Internal note.', 'desk.example.org/briefings/interview', 'team@example.test', 'cloud-original.txt', 'Workflow diagnostics', '<!--Blazor:'])
        assert.ok(!html.includes(privateValue), `visitor markup exposes private fixture material: ${privateValue}`);
      assert.ok(await page.locator('link[rel~="stylesheet"][href="/episodes/cards.css"]').evaluate(link => link.sheet?.cssRules.length > 0), 'Chromium parsed the public card stylesheet');
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'the edition fits the viewport without horizontal scrolling');
    }

    async function readStory(card, title) {
      const id = await card.getAttribute('data-topic-id'), hash = '#story-' + id;
      assert.equal(await card.getAttribute('href'), hash, 'the card is a native link to its own story');
      await follow(card, new URL(hash, page.url()).href);
      const story = page.locator(hash);
      const box = await story.locator('h2').filter({hasText: title}).boundingBox();
      assert.ok(box && box.y < page.viewportSize().height && box.y + box.height > 0, 'the fragment brings the named story heading into view');
      return story;
    }

    const root = await page.goto(origin + '/');
    assert.equal(page.url(), listing, 'anonymous GET / lands on the episode listing without sign-in');
    assert.equal(root.status(), 200);
    assert.equal(root.request().redirectedFrom()?.url(), origin + '/', 'the listing follows a server redirect from /');
    await checkReader();
    const tile = await cards.first().boundingBox();
    assert.ok(tile && tile.width >= 260 && tile.width <= 316, 'a lone desktop story uses the shared feed width, not the entire article column');
    assert.equal(await cards.first().getByRole('img', {name: 'Has attachments', exact: true}).count(), 1, 'several private files yield one public presence icon');
    assert.equal(await page.locator('a[href$="/report"]').count(), 0, 'the current unaired edition offers no report');
    const current = await readStory(cards.and(page.locator(`[data-topic-id="${f.running}"]`)), 'Cloud running order item');
    const body = current.locator('.public-body');
    assert.equal(await body.innerText(), f.publicRunningBody ?? 'Cloud running order item\nCurrent programme notes.', 'the reader displays the complete saved body, including its last line and line break');
    assert.ok(await body.evaluate(el => el.scrollHeight <= el.clientHeight + 1 || /^(auto|scroll)$/.test(getComputedStyle(el).overflowY)), 'the full body is not clipped like a card teaser');
    if (f.evidence) await page.screenshot({path: path.join(f.evidence, 'public-reader-desktop.png')});

    await page.setViewportSize({width: 390, height: 844});
    await follow(linkTo('/episodes/' + f.archiveEpisode), listing + '/' + f.archiveEpisode);
    await checkReader();
    const archive = await readStory(cards.and(page.locator(`[data-topic-id="${f.archive}"]`)), 'Archive cloud item');
    assert.equal(await archive.locator('.public-body').innerText(), 'Archived astronomy bulletin.');
    assert.equal(await page.locator('a[href$="/report"]').count(), 0, 'an unaired historical edition is discoverable without offering its report');
    assert.equal(await cards.first().getByRole('img', {name: 'Needs demo', exact: true}).count(), 1, 'a presenter-set demo cue is visible without offering the visitor a toggle');

    await page.goto(listing);
    const harbour = page.getByRole('link', {name: /Harbour/});
    const href = await harbour.getAttribute('href');
    assert.match(href, /^\/episodes\/[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i);
    await follow(harbour, origin + href);
    await checkReader();
    const titles = Array.from({length: 7}, (_, i) => `Harbour bulletin ${i + 1}`);
    assert.equal(await cards.count(), titles.length);
    for (const [i, title] of titles.entries())
      assert.ok(await cards.nth(i).getByText(title, {exact: true}).isVisible(), `archive position ${i + 1} shows its saved title`);
    const withheld = await readStory(cards.nth(1), titles[1]);
    assert.ok(await withheld.getByText('Body not available publicly', {exact: false}).isVisible(), 'a withheld body is explained at its story');
    for (const url of ['https://news.example.org/harbour/2', 'https://bulletin.example.org/harbour/update'])
      assert.ok(await withheld.locator(`a[href="${url}"]`).isVisible(), 'an eligible citation survives withholding; do not visit it');
    if (f.evidence) await page.screenshot({path: path.join(f.evidence, 'public-reader-narrow.png')});

    await follow(linkTo(href + '/report'), origin + href + '/report');
    const bullets = titles.map((title, i) => '• ' + title + (i % 2 ? ` — https://news.example.org/harbour/${i + 1}` : ''));
    bullets[1] += ' https://bulletin.example.org/harbour/update';
    assert.equal(await page.locator('body').innerText(), bullets.join('\n'), 'the reader opens the exact aired listener text');
    assert.deepEqual(blocked, [], 'no visitor writes or off-origin requests');
    return 'Signed-out Chromium (scripts off, 1440px/390px): current and past episodes, an unaired archive with a demo cue but no report, full and withheld bodies, CSS and exact aired report';
  } finally { await context.close(); }
}

module.exports = {publicEpisodesJourney};
