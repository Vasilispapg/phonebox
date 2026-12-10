const { test, expect } = require('@playwright/test');

test('the network floor affects chart height and preserves live rates and large spikes', async ({ page }) => {
  await page.goto('/panel/');
  const result = await page.evaluate(async () => {
    const { D, hist } = await import('/panel/main.js');
    const { W } = await import('/panel/registry.js');
    document.body.dataset.theme = 'default';
    D.state = { pc: { cpu: 40, netDownBps: 980, netUpBps: 490 } };
    hist.down.splice(0, hist.down.length, 0, 980);
    hist.up.splice(0, hist.up.length, 0, 490);
    hist.cpu.splice(0, hist.cpu.length, 0, 40);

    const draw = (type, o) => {
      const box = document.body.appendChild(document.createElement('div'));
      const widget = W[type].create(box, { o });
      const canvas = box.querySelector('canvas');
      canvas.style.cssText = 'width:200px;height:100px';
      const strokes = [];
      let y;
      const context = {
        clearRect() {}, beginPath() {}, moveTo() {}, lineTo(x, next) { y = next; }, closePath() {},
        createLinearGradient: () => ({ addColorStop() {} }),
        fill() {},
        stroke() {
          if (context.lineWidth > 1) strokes.push((canvas.height - y) / (canvas.height - 4 * devicePixelRatio));
        },
      };
      canvas.getContext = () => context;
      widget.update();
      const reading = box.querySelector(type === 'stat' ? '.t-val' : '.s-main').textContent;
      box.remove();
      return { strokes, reading };
    };

    const automatic = draw('stat', { metric: 'net' });
    const disabled = draw('stat', { metric: 'net', netMinKBps: 0 });
    const floor = draw('stat', { metric: 'net', netMinKBps: 10 });
    const mixed = draw('chart', { metrics: ['down', 'up', 'cpu'], netMinKBps: 10 });
    hist.down.push(20_000);
    D.state.pc.netDownBps = 20_000;
    const spike = draw('stat', { metric: 'net', netMinKBps: 10 });
    return { automatic, disabled, floor, mixed, spike };
  });

  expect(result.disabled).toEqual(result.automatic);
  expect(result.automatic.strokes[0]).toBeCloseTo(1 / 1.15);
  expect(result.floor.strokes[0]).toBeCloseTo(0.098, 3);
  expect(result.floor.reading).toBe(result.automatic.reading);
  expect(result.floor.reading).toMatch(/980\s*B\/s/);
  expect(result.mixed.strokes).toHaveLength(3);
  expect(result.mixed.strokes[0]).toBeCloseTo(0.098, 3);
  expect(result.mixed.strokes[1]).toBeCloseTo(0.049, 3);
  expect(result.mixed.strokes[2]).toBeCloseTo(0.4, 3);
  expect(result.spike.strokes[0]).toBeCloseTo(1 / 1.15);
});

test('settings offer the floor when a widget shows network traffic', async ({ page }) => {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg && cfg.pages);
  const selectWidget = (type, options) => page.evaluate(({ type, options }) => {
    const p = curPage();
    p.widgets.push({ id: type + '-scale-test', type, x: 0, y: 0, w: 6, h: 3, options });
    selWidget = p.widgets.length - 1;
    renderInspector();
  }, { type, options });
  const inspector = page.locator('#inspector');
  const floor = inspector.locator('.field', { hasText: 'Minimum network chart scale' }).locator('input');
  const currentOptions = () => page.evaluate(() => curPage().widgets[selWidget].options);
  await selectWidget('stat', { metric: 'cpu' });
  await expect(floor).toHaveCount(0);
  const metric = inspector.locator('.field', { has: page.getByText('Metric', { exact: true }) }).locator('select');
  await metric.selectOption('net');
  await expect(floor).toHaveValue('0');
  await floor.fill('10');
  await floor.press('Tab');
  await expect.poll(currentOptions).toMatchObject({ metric: 'net', netMinKBps: 10 });
  await metric.selectOption('cpu');
  await expect(floor).toHaveCount(0);
  await metric.selectOption('net');
  await expect(floor).toHaveValue('10');

  await selectWidget('chart', { metrics: ['cpu'] });
  await expect(floor).toHaveCount(0);
  const download = inspector.getByRole('checkbox', { name: 'Download', exact: true });
  const upload = inspector.getByRole('checkbox', { name: 'Upload', exact: true });
  await download.press('Space');
  await expect(floor).toHaveValue('0');
  await expect(download).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(upload).toBeFocused();
  await page.keyboard.press('Space');
  await expect(upload).toBeChecked();
  await expect(upload).toBeFocused();
  await download.press('Space');
  await expect(floor).toHaveValue('0');
  await upload.press('Space');
  await expect(floor).toHaveCount(0);
  await expect(upload).toBeFocused();
});
