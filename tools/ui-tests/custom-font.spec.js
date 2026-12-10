const { test, expect } = require('@playwright/test');
const fs = require('fs');
const path = require('path');

// The custom font (Appearance › Font), against the demo (which passes a config's customFont through; the file is
// mocked with a font the panel ships).
const FONT = fs.readFileSync(path.resolve(__dirname, '..', '..', 'android', 'app', 'src', 'main', 'assets', 'www', 'fonts', 'JetBrainsMono.ttf'));
const loaded = (page) => page.evaluate(() => [...document.fonts].some((f) => f.family.replace(/"/g, '') === 'PB Custom' && f.status === 'loaded'));

async function show(page, config = {}) {
  await page.goto('/panel/style.css');
  await page.evaluate((config) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'p', title: 'P', widgets: [
        { id: 'note', type: 'note', x: 0, y: 0, w: 6, h: 6, options: { text: 'Font sample' } },
        { id: 'plain', type: 'note', x: 6, y: 0, w: 6, h: 6, options: { text: 'Original' }, appearance: { font: 'default' } }] }],
      ...config, display: { idleReturnSec: 0, ...(config.display || {}) } }));
  }, config);
  await page.goto('/panel/');
  await expect(page.locator('.w-note').first()).toBeVisible();
}

test('without an uploaded font, Custom font keeps the original font and asks for nothing', async ({ page }) => {
  const asked = [];
  await page.route('**/agent/api/font*', (route) => { asked.push(route.request().url()); route.fulfill({ status: 404 }); });
  await show(page, { display: { appearance: { font: 'custom' } } });
  const note = page.locator('.w-note').first();
  await expect(note).toHaveClass(/has-custom-font/);
  // nothing overrides the widget's own font until a font has loaded
  expect(await note.evaluate((el) => getComputedStyle(el).fontFamily)).not.toContain('PB Custom');
  expect(await note.evaluate((el) => getComputedStyle(el).fontFamily)).toBe(await page.locator('.w-note').nth(1).evaluate((el) => getComputedStyle(el).fontFamily));
  expect(await loaded(page)).toBe(false);
  expect(asked).toEqual([]);
});

test('an uploaded font is fetched with its revision and the panel header, and used where Font is Custom', async ({ page }) => {
  const asked = [];
  await page.route('**/agent/api/font*', (route) => { asked.push(route.request()); route.fulfill({ body: FONT, contentType: 'font/ttf' }); });
  // a revision past 2^53, and negative: it is text, as a JavaScript number its last digits would be lost
  await show(page, { customFont: { rev: '-9019088123725100162', variable: true }, display: { appearance: { font: 'custom' } } });
  await expect.poll(() => loaded(page)).toBe(true);
  expect(asked).toHaveLength(1);
  expect(asked[0].url()).toContain('/agent/api/font?v=-9019088123725100162');
  expect(asked[0].headers()['x-phonebox-panel']).toBe('1');
  // a variable font covers every weight, so bold is not drawn from the regular one
  expect(await page.evaluate(() => [...document.fonts].find((f) => f.family.replace(/"/g, '') === 'PB Custom').weight)).toBe('1 1000');
  expect(await page.locator('.w-note').first().evaluate((el) => getComputedStyle(el).fontFamily)).toMatch(/^"?PB Custom"?, Roboto/);
  // a widget with a font of its own keeps it
  await expect(page.locator('.w-note').nth(1)).not.toHaveClass(/has-widget-font|has-custom-font/);
  expect(await page.locator('.w-note').nth(1).evaluate((el) => getComputedStyle(el).fontFamily)).not.toContain('PB Custom');
});

test('a font that is not variable is registered as one regular weight', async ({ page }) => {
  await page.route('**/agent/api/font*', (route) => route.fulfill({ body: FONT, contentType: 'font/ttf' }));
  await show(page, { customFont: { rev: '7', variable: false }, display: { appearance: { font: 'custom' } } });
  await expect.poll(() => loaded(page)).toBe(true);
  expect(await page.evaluate(() => [...document.fonts].find((f) => f.family.replace(/"/g, '') === 'PB Custom').weight)).toBe('normal');
});

test('a font that cannot be read leaves the original font', async ({ page }) => {
  await page.route('**/agent/api/font*', (route) => route.fulfill({ body: Buffer.from('not a font'), contentType: 'font/ttf' }));
  await show(page, { customFont: { rev: '8', variable: false }, display: { appearance: { font: 'custom' } } });
  await expect(page.locator('.w-note').first()).toHaveClass(/has-custom-font/);
  await page.waitForTimeout(500);
  expect(await loaded(page)).toBe(false);
  expect(await page.locator('.w-note').first().evaluate((el) => getComputedStyle(el).fontFamily)).not.toContain('PB Custom');
});

test('an uploaded font is downloaded only when a widget uses Custom font', async ({ page }) => {
  const asked = [];
  await page.route('**/agent/api/font*', (route) => { asked.push(route.request().url()); route.fulfill({ body: FONT, contentType: 'font/ttf' }); });
  await show(page, { customFont: { rev: '14', variable: false } });
  await page.waitForTimeout(500);
  expect(asked).toEqual([]);
  expect(await loaded(page)).toBe(false);
});

test('a widget left off the landscape layout does not make the phone download the font', async ({ page }) => {
  const asked = [];
  await page.route('**/agent/api/font*', (route) => { asked.push(route.request().url()); route.fulfill({ body: FONT, contentType: 'font/ttf' }); });
  await show(page, { customFont: { rev: '14', variable: false }, pages: [{ id: 'p', title: 'P', widgets: [
    { id: 'off', type: 'note', x: 0, y: 0, w: 6, h: 6, options: { text: 'Hidden' }, landscapeHidden: true, appearance: { font: 'custom' } },
    { id: 'on', type: 'note', x: 6, y: 0, w: 6, h: 6, options: { text: 'Shown' } }] }] });
  await page.waitForTimeout(500);
  expect(asked).toEqual([]);
});

test('another font file replaces the loaded one at once, so one that fails leaves the original font', async ({ page }) => {
  await page.route('**/agent/api/font*', (route) => route.request().url().includes('v=7')
    ? route.fulfill({ body: FONT, contentType: 'font/ttf' }) : route.fulfill({ status: 500 }));
  await show(page, { customFont: { rev: '7', variable: false }, display: { appearance: { font: 'custom' } } });
  const note = page.locator('.w-note').first();
  await expect.poll(() => loaded(page)).toBe(true);
  await page.evaluate(async () => {
    const c = JSON.parse(localStorage.getItem('pb-demo-config'));
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...c, customFont: { rev: '8', variable: false } }));
    await (await import('/panel/main.js')).loadConfig();
  });
  await expect.poll(() => loaded(page)).toBe(false);
  expect(await note.evaluate((el) => getComputedStyle(el).fontFamily)).not.toContain('PB Custom');
});

test('with the terminal theme, Custom font keeps the theme font until it loads, and falls back to it', async ({ page }) => {
  let answer;
  const ready = new Promise((resolve) => { answer = resolve; });
  await page.route('**/agent/api/font*', async (route) => { await ready; route.fulfill({ body: FONT, contentType: 'font/ttf' }); });
  await show(page, { customFont: { rev: '14', variable: true }, display: { theme: 'terminal', appearance: { font: 'custom' } } });
  const note = page.locator('.w-note').first();
  expect(await note.evaluate((el) => getComputedStyle(el).fontFamily)).toMatch(/^"?PB Term"?/);
  answer();
  await expect.poll(() => note.evaluate((el) => getComputedStyle(el).fontFamily)).toMatch(/^"?PB Custom"?, "?PB Term"?/);
});

test('a font chosen while a save is under way waits for it, with the version it returned', async ({ page }) => {
  await page.goto('/settings/#general');
  await expect(page.locator('#save')).toBeVisible();
  const sent = await page.evaluate(async () => {
    const order = [];
    let finishSave;
    const demoFetch = window.fetch;
    window.fetch = (input, init = {}) => {
      if (String(input).endsWith('/api/settings/font') && init.method === 'POST') {
        order.push('font ' + new Headers(init.headers).get('X-Config-Version'));
        return Promise.resolve(new Response('{"version":"3"}'));
      }
      return demoFetch(input, init);
    };
    cfgVersion = '1';
    // a save that is still running: the font must wait behind it
    queuePicture(() => new Promise((resolve) => { finishSave = () => { order.push('save'); cfgVersion = '2'; resolve(); }; }));
    const font = sendCustomFont('POST', new Blob([new Uint8Array(16)]));
    await new Promise((r) => setTimeout(r, 200));
    finishSave();
    await font;
    return order;
  });
  expect(sent).toEqual(['save', 'font 2']);
});

test('choosing Custom font shows the file picker right under Font', async ({ page }) => {
  await page.goto('/settings/#general');
  await expect(page.locator('#save')).toBeVisible();
  const editor = page.locator('#appearanceSettings');
  await expect(editor.locator('.custom-font-controls')).toHaveCount(0);
  const font = editor.getByRole('combobox', { name: 'Font', exact: true });
  await font.selectOption('custom');
  await expect(editor.getByRole('combobox', { name: 'Font', exact: true })).toHaveValue('custom');
  const controls = editor.locator('.custom-font-controls');
  await expect(controls.getByRole('button', { name: 'Choose a font file…', exact: true })).toBeVisible();
  // the demo has no font: nothing to remove, and it says so
  await expect(controls.locator('.custom-font-remove')).toBeHidden();
  await expect(controls.locator('.custom-font-none')).toBeVisible();
  // another font needs no file
  await editor.getByRole('combobox', { name: 'Font', exact: true }).selectOption('mono');
  await expect(editor.locator('.custom-font-controls')).toHaveCount(0);
});

// The installed fonts (Local Font Access API), with a made-up list in place of the computer's own.
async function openCustomFont(page, fonts) {
  if (fonts) await page.addInitScript(fonts);
  await page.goto('/settings/#general');
  await expect(page.locator('#save')).toBeVisible();
  const editor = page.locator('#appearanceSettings');
  await editor.getByRole('combobox', { name: 'Font', exact: true }).selectOption('custom');
  return editor.locator('.custom-font-controls');
}

const installedFonts = () => {
  // a table directory is all the page reads: the signature, then one 16-byte record per table
  const file = (size, tags = ['glyf'], signature = 0x00010000) => {
    const bytes = new Uint8Array(Math.max(size, 12 + tags.length * 16));
    const view = new DataView(bytes.buffer);
    view.setUint32(0, signature);
    view.setUint16(4, tags.length);
    tags.forEach((tag, i) => { for (let j = 0; j < 4; j++) bytes[12 + i * 16 + j] = tag.charCodeAt(j); });
    return new Blob([bytes]);
  };
  const face = (family, style, blob) => ({ family, style, fullName: family + ' ' + style, postscriptName: (family + '-' + style).replace(/ /g, ''), blob: async () => blob });
  // Kappa's file reads at once for the background check, then waits for window.kappaGate when chosen
  let kappaReads = 0;
  const kappa = { ...face('Kappa', 'Regular'), blob: async () => { if (++kappaReads > 1) await window.kappaGate; return file(90); } };
  const variable = file(60, ['glyf', 'fvar']);
  window.queryLocalFonts = async () => [
    face('Alpha', 'Bold Italic', file(42)), face('Alpha', 'Bold', file(41)), face('Alpha', 'Regular', file(40)),
    face('Beta VF', 'Black', variable), face('Beta VF', 'Light', variable),
    face('Delta', 'Italic', file(51)), face('Delta', 'Medium', file(50)),
    face('Gamma', 'Regular', file(70, [], 0x74746366)),
    face('Huge', 'Regular', file(4 * 1024 * 1024 + 1)),
    kappa,
    face('Zeta', 'Black', file(81)), face('Zeta', 'Light', file(80)),
  ];
};

test('installed fonts are listed by family, searched, and the chosen one is sent like an uploaded file', async ({ page }) => {
  const controls = await openCustomFont(page, installedFonts);
  const editor = page.locator('#appearanceSettings');
  const box = editor.locator('.local-fonts');
  await expect(box).toBeHidden();
  await controls.getByRole('button', { name: 'Installed fonts…', exact: true }).click();
  await expect(box).toBeVisible();
  const rows = box.locator('.local-font-row');
  await expect(rows.locator('.local-font-name')).toHaveText(['Alpha', 'Beta VF', 'Delta', 'Gamma', 'Huge', 'Kappa', 'Zeta']);
  // each row is drawn in its own family
  expect(await rows.nth(1).locator('.local-font-name').evaluate((el) => getComputedStyle(el).fontFamily)).toMatch(/^"?Beta VF"?,/);
  // what the agent would refuse is greyed out with the reason; a variable font says so
  await expect(rows.nth(1).locator('.local-font-note')).toHaveText('Variable');
  await expect(rows.nth(3)).toBeDisabled();
  await expect(rows.nth(3).locator('.local-font-note')).toHaveText('Font collection (.ttc), not supported');
  await expect(rows.nth(4)).toBeDisabled();
  await expect(rows.nth(4).locator('.local-font-note')).toHaveText('Larger than 4 MB');
  await expect(rows.nth(0)).toBeEnabled();

  const search = box.getByRole('searchbox', { name: 'Search installed fonts' });
  await search.fill('bETA');
  await expect(rows.filter({ visible: true }).locator('.local-font-name')).toHaveText(['Beta VF']);
  await search.fill('zzz');
  await expect(rows.filter({ visible: true })).toHaveCount(0);
  await expect(box.getByText('No font matches.')).toBeVisible();
  await search.fill('');

  await page.evaluate(() => {
    window.sentFonts = [];
    const demoFetch = window.fetch;
    window.fetch = (input, init = {}) => {
      if (String(input).endsWith('/api/settings/font') && init.method === 'POST')
        window.sentFonts.push({ size: init.body.size, type: new Headers(init.headers).get('Content-Type') });
      return demoFetch(input, init);
    };
  });
  // Delta has no Regular: its upright face stands for it, not the italic
  await rows.nth(2).click();
  await expect(box).toBeHidden();
  await expect.poll(() => page.evaluate(() => window.sentFonts)).toEqual([{ size: 50, type: 'application/octet-stream' }]);
  // the list is kept: opening it again asks the browser nothing, and Regular wins over the bold faces
  await page.evaluate(() => { window.queryLocalFonts = () => { throw new Error('asked again'); }; });
  await editor.locator('.custom-font-controls').getByRole('button', { name: 'Installed fonts…', exact: true }).click();
  await editor.locator('.local-font-row').first().click();
  await expect.poll(() => page.evaluate(() => window.sentFonts.map((f) => f.size))).toEqual([50, 40]);

  // Kappa is still being read when Zeta is chosen: Zeta wins, and Kappa is not sent once its read ends.
  // Zeta has no Regular either: Light is nearer to it than Black, whichever is listed first.
  await page.evaluate(() => { window.kappaGate = new Promise((r) => { window.openKappa = r; }); });
  await editor.locator('.custom-font-controls').getByRole('button', { name: 'Installed fonts…', exact: true }).click();
  await editor.locator('.local-font-row').nth(5).click();
  await editor.locator('.local-font-row').nth(6).click();
  await expect.poll(() => page.evaluate(() => window.sentFonts.map((f) => f.size))).toEqual([50, 40, 80]);
  await page.evaluate(() => { window.openKappa(); return new Promise((r) => setTimeout(r, 300)); });
  expect(await page.evaluate(() => window.sentFonts.map((f) => f.size))).toEqual([50, 40, 80]);

  // a file chosen while Kappa is still being read wins too: Kappa is not sent after it once its read ends
  await page.evaluate(() => { window.kappaGate = new Promise((r) => { window.openKappa = r; }); });
  await editor.locator('.custom-font-controls').getByRole('button', { name: 'Installed fonts…', exact: true }).click();
  await editor.locator('.local-font-row').nth(5).click();
  await page.locator('#customFontFile').setInputFiles({ name: 'mine.ttf', mimeType: 'font/ttf', buffer: Buffer.alloc(33) });
  await expect.poll(() => page.evaluate(() => window.sentFonts.map((f) => f.size))).toEqual([50, 40, 80, 33]);
  await page.evaluate(() => { window.openKappa(); return new Promise((r) => setTimeout(r, 300)); });
  expect(await page.evaluate(() => window.sentFonts.map((f) => f.size))).toEqual([50, 40, 80, 33]);
});

test('a browser without the Local Font Access API offers only the file', async ({ page }) => {
  const controls = await openCustomFont(page, () => { delete Window.prototype.queryLocalFonts; delete window.queryLocalFonts; });
  await expect(controls.getByRole('button', { name: 'Choose a font file…', exact: true })).toBeVisible();
  await expect(controls.locator('.custom-font-local')).toHaveCount(0);
  await expect(page.locator('#appearanceSettings .local-fonts')).toHaveCount(0);
});

test('when the browser refuses the installed fonts, the list stays shut and the file button stays', async ({ page }) => {
  const controls = await openCustomFont(page, () => {
    window.fontPermission = 'prompt';
    window.queryLocalFonts = async () => { throw new DOMException('denied', 'NotAllowedError'); };
    const query = navigator.permissions.query.bind(navigator.permissions);
    navigator.permissions.query = (d) => (d.name === 'local-fonts' ? Promise.resolve({ state: window.fontPermission }) : query(d));
  });
  const installed = controls.getByRole('button', { name: 'Installed fonts…', exact: true });
  // a prompt that was only dismissed can be asked again
  await installed.click();
  await expect(page.locator('#toast')).toContainText('The browser did not share the installed fonts.');
  await expect(page.locator('#appearanceSettings .local-fonts')).toBeHidden();
  await expect(installed).toBeVisible();
  // once it is denied for good, asking is pointless
  await page.evaluate(() => { window.fontPermission = 'denied'; });
  await installed.click();
  await expect(installed).toBeHidden();
  await expect(controls.getByRole('button', { name: 'Choose a font file…', exact: true })).toBeVisible();
});
