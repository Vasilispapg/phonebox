// The Task board widget: the Trello cards from /api/trello (the demo makes up four: one overdue on Work, one due today
// on Work, one next week on Home, one without a due date on Home), the boards a widget lists, the cards without a due
// date, and a tap that asks the agent to open a card on the PC by its id.
const { test, expect } = require('@playwright/test');

const config = (options = {}, display = { language: 'en' }) => ({
  night: { enabled: false }, rules: [], shortcuts: [], display, trello: { enabled: true },
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'tb', type: 'trello', x: 0, y: 0, w: 6, h: 5, options }] }],
});

async function open(page, cfg) {
  // a fixed morning: the demo's "today" card is due at 17:00, so later in the day it would already be overdue
  const morning = new Date();
  morning.setHours(9, 0, 0, 0);
  await page.clock.setFixedTime(morning);
  await page.goto('/panel/');
  await page.evaluate((c) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify(c));
  }, cfg);
  await page.reload();
}

test('the cards come soonest first, the overdue one marked and counted in the title', async ({ page }) => {
  await open(page, config());
  const rows = page.locator('.w-trello .tb-row');
  await expect(rows).toHaveCount(4);
  await expect(rows.locator('.tb-name')).toHaveText(['Send the invoice', 'Review the release notes', 'Book the dentist', 'Plan the garden']);
  await expect(rows.nth(0)).toHaveClass(/tb-overdue/);
  await expect(rows.nth(1)).toHaveClass(/tb-today/);
  await expect(rows.nth(0).locator('.tb-where')).toHaveText('Work · Doing');
  await expect(page.locator('.w-trello .w-sub')).toHaveText('1 overdue');
});

test('a widget shows only the boards it lists, and can leave out the cards without a due date', async ({ page }) => {
  await open(page, config({ boards: 'home', noDue: false }));
  await expect(page.locator('.w-trello .tb-name')).toHaveText(['Book the dentist']);
});

test('a tap asks the agent to open that card on the PC, by its id only', async ({ page }) => {
  await open(page, config({ open: true }));
  // the demo answers inside the page, so the call is recorded there
  await page.evaluate(() => {
    const real = window.fetch;
    window.__opened = [];
    window.fetch = (url, init) => {
      if (String(url).includes('/trello/open')) window.__opened.push({ query: new URL(String(url), location.href).search, method: init?.method });
      return real(url, init);
    };
  });
  await page.locator('.w-trello button.tb-row').first().click();
  await expect.poll(() => page.evaluate(() => window.__opened)).toEqual([{ query: '?id=' + 'a'.repeat(24) + '&page=one&widget=tb', method: 'POST' }]);
  await expect(page.locator('#toast')).toContainText('Opening on the PC');
});

test('without "Open cards on the PC" the cards are not buttons, even while another widget has it on', async ({ page }) => {
  await open(page, config());
  await expect(page.locator('.w-trello .tb-row')).toHaveCount(4);
  await expect(page.locator('.w-trello button.tb-row')).toHaveCount(0);
  const two = config({ open: false });
  two.pages[0].widgets.push({ id: 'tb2', type: 'trello', x: 6, y: 0, w: 6, h: 5, options: { open: true } });
  await open(page, two);
  await expect(page.locator('.w-trello').nth(0).locator('button.tb-row')).toHaveCount(0);
  await expect(page.locator('.w-trello').nth(1).locator('button.tb-row')).toHaveCount(4);
});

test('a refresh keeps the list where it was scrolled to', async ({ page }) => {
  await open(page, config());
  const list = page.locator('.w-trello .tb-list');
  await expect(page.locator('.w-trello .tb-row')).toHaveCount(4);
  // a body too short for the four cards (it stays when the list is drawn again), so the list scrolls
  await page.locator('.w-trello .tb-body').evaluate((el) => { el.style.maxHeight = '40px'; });
  await list.evaluate((el) => { el.scrollTop = el.scrollHeight; });
  const top = await list.evaluate((el) => el.scrollTop);
  expect(top).toBeGreaterThan(0);
  // the next minute draws the rows again: wait for a new list element, then look at where it is scrolled to
  await list.evaluate((el) => { el.dataset.old = '1'; });
  const later = new Date();
  later.setHours(9, 1, 30, 0);
  await page.clock.setFixedTime(later);
  await expect(page.locator('.w-trello .tb-list[data-old]')).toHaveCount(0, { timeout: 70_000 });
  expect(await list.evaluate((el) => el.scrollTop)).toBe(top);
});

test('it speaks the panel language', async ({ page }) => {
  await open(page, config({}, { language: 'es' }));
  await expect(page.locator('.w-trello .w-title')).toContainText('Tablero de tareas');
  await expect(page.locator('.w-trello .w-sub')).toHaveText('1 vencidas');
});

test('a refresh keeps the focused card focused without scrolling back to it', async ({ page }) => {
  await open(page, config({ open: true }));
  const list = page.locator('.w-trello .tb-list');
  await expect(page.locator('.w-trello button.tb-row')).toHaveCount(4);
  await page.locator('.w-trello .tb-body').evaluate((el) => { el.style.maxHeight = '40px'; });
  // the first card focused, then the list scrolled past it
  await page.locator('.w-trello button.tb-row').first().focus();
  await list.evaluate((el) => { el.scrollTop = el.scrollHeight; el.dataset.old = '1'; });
  const top = await list.evaluate((el) => el.scrollTop);
  expect(top).toBeGreaterThan(0);
  const later = new Date();
  later.setHours(9, 1, 30, 0);
  await page.clock.setFixedTime(later);
  await expect(page.locator('.w-trello .tb-list[data-old]')).toHaveCount(0, { timeout: 70_000 });
  expect(await list.evaluate((el) => el.scrollTop)).toBe(top);
  expect(await page.evaluate(() => document.activeElement?.dataset.card)).toBe('a'.repeat(24));
});
