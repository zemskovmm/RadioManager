const cards = page => page.locator('.feed .topic-card');
const ids = page => cards(page).evaluateAll(elements => elements.map(card => card.dataset.topicId));
const row = (page, id) => page.locator('.feed-item').filter({has: page.locator(`[data-topic-id="${id}"]`)});

async function waitOrder(page, expected) {
  await page.waitForFunction(order => {
    const cards = [...document.querySelectorAll('.feed .topic-card')];
    return cards.length === order.length && cards.every((c, i) => c.dataset.topicId === order[i] && !c.disabled);
  }, expected);
}

// Real pointer input: cross the grip's threshold, inspect the indicated insertion edge, then drop or cancel.
async function dragTopic(page, from, to, after, cancel = false) {
  const grip = row(page, from).getByRole('button', {name: /^Reorder /});
  const target = row(page, to);
  await grip.scrollIntoViewIfNeeded();
  const a = await grip.boundingBox(), b = await target.boundingBox();
  await page.mouse.move(a.x + a.width / 2, a.y + a.height / 2);
  await page.mouse.down();
  try {
    await page.mouse.move(b.x + b.width / 2, b.y + b.height * (after ? 0.75 : 0.25), {steps: 8});
    await page.locator(`[data-drop-edge="${after ? 'after' : 'before'}"]`).waitFor();
    if (cancel) await page.keyboard.press('Escape');
  } finally { await page.mouse.up(); }
}

module.exports = {dragTopic, ids, row, waitOrder};
