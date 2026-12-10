// The Depth theme draws cards as translucent glass over a lit room, puts the cards you look at most a layer nearer, and
// steps the pages back while you swipe. These checks look at the computed surfaces, at text contrast where the room is
// brightest, at the Appearance choices that must still win over the theme, and at the page motion.
const { test, expect } = require('@playwright/test');

const RIM_TOP = 'rgba(255, 255, 255, 0.22) 0px 1px 0px 0px inset';
const NEAR = '0px 30px 60px -30px'; // only the nearer layer's shadow reaches this far

const defaultPages = (cpuAppearance) => {
  const cpu = { id: 'cpu', type: 'stat', x: 0, y: 0, w: 4, h: 3, options: { metric: 'cpu' } };
  if (cpuAppearance) cpu.appearance = cpuAppearance;
  return [
    { id: 'one', title: 'One', widgets: [
      cpu,
      { id: 'gauge', type: 'gauge', x: 4, y: 0, w: 4, h: 3, options: { metric: 'gpu' } },
      { id: 'media', type: 'media', x: 8, y: 0, w: 4, h: 6 },
    ] },
    { id: 'two', title: 'Two', widgets: [{ id: 'clock', type: 'clock', x: 0, y: 0, w: 6, h: 3 }] },
    { id: 'three', title: 'Three', widgets: [{ id: 'ram', type: 'stat', x: 0, y: 0, w: 4, h: 3, options: { metric: 'ram' } }] },
  ];
};

async function show(page, display = {}, cpuAppearance, { pages, shortcuts = [] } = {}) {
  await page.goto('/panel/style.css');
  await page.evaluate(({ display, pages, shortcuts }) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts,
      display: { idleReturnSec: 0, theme: 'depth', ...display }, pages }));
  }, { display, pages: pages || defaultPages(cpuAppearance), shortcuts });
  await page.goto('/panel/');
  await expect(page.locator('.w').first()).toBeVisible();
}

const style = (locator, prop) => locator.evaluate((n, p) => getComputedStyle(n)[p], prop);
const gridTransforms = (page) => page.locator('#pager > .page > .grid').evaluateAll((gs) => gs.map((g) => g.style.transform));
/** Runs `step` in the page, then reads the grids' transforms two frames later, once theme-depth.js has drawn its frame. */
const afterFrames = (page, step) => page.evaluate((src) => new Promise((done) => {
  (0, eval)(src)();
  const read = () => done([...document.querySelectorAll('#pager > .page > .grid')].map((g) => g.style.transform));
  requestAnimationFrame(() => requestAnimationFrame(read));
}), step.toString());
const roomSettled = (page) => expect.poll(() => page.evaluate(() => getComputedStyle(document.body, '::before').backgroundColor)).toBe('rgb(12, 14, 17)');

/** WCAG contrast of `--muted` over the brightest pixel the card draws where text sits (its content hidden). */
async function mutedContrastOn(page, card) {
  await page.addStyleTag({ content: '.w * { visibility: hidden !important; }' });
  await roomSettled(page);
  const box = await card.boundingBox();
  const r = parseFloat(await style(card, 'borderTopLeftRadius'));
  // inside the rounded corners, and below the 1px top rim
  const shot = await page.screenshot({ clip: { x: box.x + r, y: box.y + 2, width: box.width - 2 * r, height: box.height - 4 } });
  return page.evaluate(async (b64) => {
    const img = new Image();
    img.src = 'data:image/png;base64,' + b64;
    await img.decode();
    const c = document.createElement('canvas');
    c.width = img.width; c.height = img.height;
    const g = c.getContext('2d');
    g.drawImage(img, 0, 0);
    const d = g.getImageData(0, 0, c.width, c.height).data;
    const lin = (v) => { v /= 255; return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
    const lum = (r, g, b) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
    let bright = 0;
    for (let i = 0; i < d.length; i += 4) bright = Math.max(bright, lum(d[i], d[i + 1], d[i + 2]));
    const hex = getComputedStyle(document.documentElement).getPropertyValue('--muted').trim();
    const n = parseInt(hex.slice(1), 16);
    const text = lum(n >> 16, (n >> 8) & 255, n & 255);
    return (Math.max(text, bright) + 0.05) / (Math.min(text, bright) + 0.05);
  }, shot.toString('base64'));
}

test('the depth theme draws glass cards over a room lit by the accent, media a layer nearer', async ({ page }) => {
  await show(page);
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'depth');
  const card = page.locator('.w-stat').first();
  // smoked glass with a sheen from the top, and a light rim instead of a border
  expect(await style(card, 'backgroundColor')).toBe('rgba(24, 26, 31, 0.78)');
  expect(await style(card, 'backgroundImage')).toContain('linear-gradient');
  expect(await style(card, 'borderTopColor')).toBe('rgba(0, 0, 0, 0)');
  const far = await style(card, 'boxShadow');
  expect(far).toContain(RIM_TOP);
  expect(far).not.toContain(NEAR);
  // the media card sits nearer: a lighter face, with the deeper shadow
  const media = page.locator('.w-media').first();
  expect(await style(media, 'backgroundColor')).toBe('rgba(30, 33, 39, 0.8)');
  expect(await style(media, 'boxShadow')).toContain(NEAR);
  // the room: the light of the accent, or of the album playing (the demo plays one), over the theme's near-black base
  const room = await page.evaluate(() => getComputedStyle(document.body, '::before').backgroundImage);
  expect(room).toMatch(/^radial-gradient\(55% 70% at 82% 16%, rgba\(\d+, \d+, \d+, 0\.26\)/);
  // (the room fades in: style.css gives body::before a background transition)
  await roomSettled(page);
});

test('grey text stays readable on cards where the room is brightest, even with a white accent', async ({ page }) => {
  // the light is centred at the top right; a white accent is the brightest light there is (album colours are capped
  // at 220 a channel by averageColor). Both layers, the far one and the nearer one, are checked there.
  const white = { accent: '#ffffff', artTint: false };
  for (const w of [
    { id: 'far', type: 'stat', x: 8, y: 0, w: 4, h: 3, options: { metric: 'cpu' } },
    { id: 'near', type: 'media', x: 6, y: 0, w: 6, h: 3 },
  ]) {
    await show(page, white, null, { pages: [{ id: 'lit', title: 'Lit', widgets: [w] }] });
    const contrast = await mutedContrastOn(page, page.locator('.w').first());
    expect(contrast, `--muted on the ${w.id} card`).toBeGreaterThanOrEqual(4.5);
  }
});

test('Appearance choices still win over the depth defaults', async ({ page }) => {
  await show(page, { appearance: { gap: 6 } }, { shadow: false, radius: 4, border: true });
  const card = page.locator('.w-stat').first();
  expect(await style(card, 'borderTopLeftRadius')).toBe('4px');
  expect(await style(card, 'borderTopWidth')).toBe('1px');
  // shadow off: the card keeps its rim, and only its rim
  const shadow = await style(card, 'boxShadow');
  expect(shadow).toContain(RIM_TOP);
  expect(shadow).not.toContain('-10px');
  expect(await page.locator('.grid').first().evaluate((n) => getComputedStyle(n).rowGap)).toBe('6px');
  // a surface chosen in Appearance keeps its own look
  await show(page, {}, { style: 'flat' });
  expect(await style(page.locator('.w-stat').first(), 'backgroundImage')).toBe('none');
});

test('a key keeps its rim with the shadow off, unless its widget chose the Glass surface', async ({ page }) => {
  const key = (id) => ({ id, type: 'button', x: id === 'plain' ? 0 : 4, y: 0, w: 4, h: 3, options: { id: 'lamp' } });
  const plain = key('plain'), glass = key('glass');
  plain.appearance = { shadow: false };
  glass.appearance = { style: 'glass', shadow: false };
  await show(page, {}, null, {
    pages: [{ id: 'keys', title: 'Keys', widgets: [plain, glass] }],
    shortcuts: [{ id: 'lamp', label: 'Lamp', icon: '💡', color: '#e11d48' }],
  });
  const keys = page.locator('.w-button .key');
  await expect(keys).toHaveCount(2);
  expect(await style(keys.nth(0), 'boxShadow')).toContain(RIM_TOP);
  // Glass with its shadow off clears the key's whole shadow, rim included (appearance.css); Depth leaves that alone
  expect(await style(keys.nth(1), 'boxShadow')).toBe('none');
});

test('with Disable shadows on, a depth card keeps a hairline, and e-ink drops the glass', async ({ page }) => {
  await show(page, { noShadows: true });
  const card = page.locator('.w-stat').first();
  expect(await style(card, 'boxShadow')).toBe('none');
  expect(await card.evaluate((n) => { const s = getComputedStyle(n); return [s.borderTopWidth, s.borderTopColor]; }))
    .toEqual(['1px', 'rgba(255, 255, 255, 0.12)']);

  await show(page, { eInk: true });
  const inked = page.locator('.w-stat').first();
  expect(await style(inked, 'boxShadow')).toBe('none');
  expect(await style(inked, 'backgroundImage')).toBe('none');
});

test('only a swipe steps pages back, and only the ones on screen', async ({ page }) => {
  await show(page);
  // at rest nothing is scaled, so taps and widgets that measure themselves read the real sizes
  await expect.poll(() => gridTransforms(page)).toEqual(['', '', '']);
  // a resize (rotating the phone) or a rebuild of the pages is not a swipe: nothing is scaled, on screen or off
  await page.setViewportSize({ width: 820, height: 380 });
  expect(await afterFrames(page, () => {})).toEqual(['', '', '']);
  expect(await afterFrames(page, () => window.dispatchEvent(new Event('resize')))).toEqual(['', '', '']);
  // halfway to the next page both pages in view are stepped back; the third, out of sight, is left at its real size
  expect(await afterFrames(page, () => {
    const p = document.getElementById('pager');
    p.style.scrollSnapType = 'none';
    p.scrollLeft = p.clientWidth / 2;
  })).toEqual([expect.stringMatching(/^scale\(0\.9[0-9]+\)$/), expect.stringMatching(/^scale\(0\.9[0-9]+\)$/), '']);
  // switching to another theme mid-swipe (a save on the computer) takes the motion and its scaling away with it
  await page.evaluate(() => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config'));
    cfg.display.theme = 'graphite';
    localStorage.setItem('pb-demo-config', JSON.stringify(cfg));
    localStorage.setItem('pb-demo-version', JSON.stringify(JSON.parse(localStorage.getItem('pb-demo-version') || '1') + 1));
  });
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'graphite', { timeout: 15_000 });
  expect(await gridTransforms(page)).toEqual(['', '', '']);
  await page.locator('#pager').evaluate((p) => { p.scrollLeft = p.clientWidth / 3; });
  await page.waitForTimeout(150);
  expect(await gridTransforms(page)).toEqual(['', '', '']);
});
