const { test, expect } = require('@playwright/test');

test('Now playing saves Artwork fit and uses it only on the configured widget', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    const config = {
      display: { language: 'en' }, rules: [], shortcuts: [],
      pages: [{
        id: 'media-page', title: 'Media', enabled: true, widgets: [
          { id: 'fill', type: 'media', x: 0, y: 0, w: 6, h: 4 },
          { id: 'fit', type: 'media', x: 6, y: 0, w: 6, h: 4 },
        ],
      }],
    };
    localStorage.setItem('pb-demo-config', JSON.stringify(config));
  });

  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg && cfg.pages?.[0]?.id === 'media-page');
  await page.evaluate(() => { selWidget = 1; renderInspector(); });
  const fitSelect = page.locator('#inspector .field', { hasText: 'Artwork fit' }).locator('select');
  await expect(fitSelect).toHaveValue('fill');
  await expect(fitSelect.locator('option')).toHaveText(['Fill (crop)', 'Fit (show whole image)']);
  await fitSelect.selectOption('fit');
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);

  await page.goto('/panel/');
  const media = page.locator('.w-media .art');
  await expect(media).toHaveCount(2);
  const fill = media.nth(0);
  const fit = media.nth(1);
  await expect(fill).toHaveCSS('object-fit', 'cover');
  await expect(fit).toHaveCSS('object-fit', 'contain');
  for (const [width, height] of [[320, 180], [180, 180]]) {
    await media.evaluateAll(async (images, size) => {
      const [w, h] = size;
      const canvas = document.createElement('canvas');
      canvas.width = w;
      canvas.height = h;
      canvas.getContext('2d').fillRect(0, 0, w, h);
      const src = canvas.toDataURL();
      await Promise.all(images.map(async (img) => { img.src = src; await img.decode(); }));
    }, [width, height]);
    await expect(fill).toHaveJSProperty('naturalWidth', width);
    await expect(fit).toHaveJSProperty('naturalHeight', height);
    expect(await fill.boundingBox()).toMatchObject({ width: (await fit.boundingBox()).width });
  }
});
