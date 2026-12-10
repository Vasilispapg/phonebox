const { test, expect } = require('@playwright/test');

// Play/pause switches the button at once. The agent answers with the player's state read right after the toggle, and
// a player (Spotify, a browser on Windows) can still report the old state for a moment, as can the next few
// once-a-second states. Those readings must not switch the button back: it keeps what was tapped until a reading
// agrees, or for a few seconds when the player ignored the tap. A failed request shows the real state again at once.
test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => {
    const config = JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{ id: 'media-test', title: 'Media', widgets: [{ id: 'media', type: 'media', x: 0, y: 0, w: 12, h: 6 }] }],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
  });
  await page.clock.install({ time: new Date('2026-01-01T12:00:00Z') });
  await page.goto('/panel/');
  await expect(page.locator('[data-id="media-test"] .w-media')).toBeVisible();
  await page.evaluate(() => {
    window.onAppPause(true); // the demo's own state would replace the media
    // the agent's answer to POST /api/media/playpause: the player's state as read right after the toggle
    window.__reply = null; // { media } to answer with, or 'fail' for a request that does not get through
    window.__failAfter = 0; // how long a failing request takes to fail (ms)
    window.__taps = 0;
    const original = window.fetch;
    window.fetch = (url, opts = {}) => {
      if (String(url).includes('/media/playpause')) {
        window.__taps++;
        if (window.__reply === 'fail') {
          const error = new TypeError('agent unreachable');
          return window.__failAfter ? new Promise((_, fail) => setTimeout(() => fail(error), window.__failAfter)) : Promise.reject(error);
        }
        return Promise.resolve(new Response(JSON.stringify({ ok: true, media: window.__reply?.media ?? null }),
          { headers: { 'Content-Type': 'application/json' } }));
      }
      return original(url, opts);
    };
  });
  await page.clock.pauseAt(new Date('2026-01-01T12:01:00Z')); // time moves only with runFor
});

const track = (playing, extra = {}) => ({ app: 'Spotify', title: 'T', artist: 'A', album: '', playing, posMs: 30000, durMs: 200000, canSeek: true, ageMs: 0, ...extra });
const apply = (page, media) => page.evaluate(async (m) => {
  const main = await import('/panel/main.js');
  main.applyState({ ts: 9e12 + (window.__n = (window.__n || 0) + 1), evSeq: 0, media: m });
}, media);
const widget = (page) => page.locator('[data-id="media-test"] .w-media');
const reply = (page, r) => page.evaluate((r) => { window.__reply = r; }, r);
const tap = async (page) => {
  await widget(page).locator('[data-media="playpause"]').click();
  await expect.poll(() => page.evaluate(() => window.__taps)).toBeGreaterThan(0);
  await page.clock.runFor(50); // the answer is handled
};

test('pausing: an answer that still says playing does not switch the button back', async ({ page }) => {
  await apply(page, track(true));
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
  await reply(page, { media: track(true) }); // Windows has not heard from the player yet
  await tap(page);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  // the next once-a-second state is just as stale
  await page.clock.runFor(1000);
  await apply(page, track(true, { posMs: 31000 }));
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  // the player catches up
  await page.clock.runFor(1000);
  await apply(page, track(false, { posMs: 31000 }));
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
});

test('playing: an answer that still says paused does not switch the button back', async ({ page }) => {
  await apply(page, track(false));
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  await reply(page, { media: track(false) });
  await tap(page);
  await expect(widget(page)).toHaveClass(/\bplaying\b/);

  await page.clock.runFor(1000);
  await apply(page, track(false));
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
});

test('once a reading agrees, the computer is followed again at once', async ({ page }) => {
  await apply(page, track(true));
  await reply(page, { media: track(false) }); // this time the player answered in time
  await tap(page);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  // resumed on the computer itself a second later: shown straight away, not held back
  await page.clock.runFor(1000);
  await apply(page, track(true));
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
});

test('a player that ignored the tap: its real state wins after a few seconds', async ({ page }) => {
  await apply(page, track(true));
  await reply(page, { media: track(true) });
  await tap(page);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  for (let i = 0; i < 4; i++) {
    await page.clock.runFor(1000);
    await apply(page, track(true));
  }
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
});

test('another track during the hold shows its own state', async ({ page }) => {
  await apply(page, track(true));
  await reply(page, { media: track(true) });
  await tap(page);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  await page.clock.runFor(500);
  await apply(page, track(true, { title: 'Next song', posMs: 0 }));
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
});

test('a request that does not get through shows the real state again at once', async ({ page }) => {
  await apply(page, track(true));
  await reply(page, 'fail');
  await tap(page);
  await expect(widget(page)).toHaveClass(/\bplaying\b/); // nothing was paused: the button says so
});

test('another song with the same title during the hold shows its own state', async ({ page }) => {
  await apply(page, track(true, { title: 'Intro' }));
  await reply(page, { media: track(true, { title: 'Intro' }) });
  await tap(page);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);

  // the player moved on to another artist's "Intro", which plays
  await page.clock.runFor(500);
  await apply(page, track(true, { title: 'Intro', artist: 'Someone else', durMs: 180000, posMs: 0 }));
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
});

test('a reading during the hold is shown when the hold ends, even if no other reading follows', async ({ page }) => {
  // the phone's own player, for one, only reports a change: after an ignored tap nothing new may arrive
  await apply(page, track(false));
  await reply(page, { media: track(false) }); // the player ignored the tap and stays paused
  await tap(page);
  await expect(widget(page)).toHaveClass(/\bplaying\b/);

  await page.clock.runFor(3000); // no further reading
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
});

test('when the hold ends the song is back where the player said it was, not counted on', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play: still paused at 0:30
  await tap(page);
  await expect(widget(page)).toHaveClass(/\bplaying\b/);

  await page.clock.runFor(3000); // the hold ends; no further reading
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  const pos = await position();
  expect(pos).toBeGreaterThanOrEqual(30000);
  expect(pos).toBeLessThan(30100); // not the ~32.5 s the bar counted to during the hold
  await page.clock.runFor(1000);
  expect(await position()).toBe(pos); // and it stays there: the song is paused
});

test('a tap just after the hold ran out, before it was cleared, keeps what the player reported', async ({ page }) => {
  // the phone's own player: no answer and no reading, so only the reported state from before the taps is known
  await apply(page, track(false));
  const playing = () => page.evaluate(async () => (await import('/panel/main.js')).media.playing);
  await page.evaluate(async () => (await import('/panel/main.js')).tapPlayPause()); // Play, ignored
  expect(await playing()).toBe(true);
  await page.clock.runFor(2520); // past the 2.5 s deadline, before the hold is cleared at 2.55 s
  await page.evaluate(async () => (await import('/panel/main.js')).tapPlayPause()); // Pause, ignored too
  expect(await playing()).toBe(false);
  await page.clock.runFor(3000); // both holds end
  expect(await playing()).toBe(false); // the player never left paused
});

test('a seek during the hold is kept when the hold ends', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play: still paused at 0:30
  await tap(page);
  await page.clock.runFor(500);
  await widget(page).locator('.bar').focus();
  await page.keyboard.press('Home'); // back to the start of the song
  await page.clock.runFor(400); // the keyboard seek is sent after 350 ms
  await page.clock.runFor(3000); // the play/pause hold ends
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  const pos = await position();
  expect(pos).toBeLessThan(100); // at the start, where it was moved to, not back at 0:30
});

test('a seek during the hold is kept when a stale reading follows it', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play: still paused at 0:30
  await tap(page);
  await page.clock.runFor(500);
  await widget(page).locator('.bar').focus();
  await page.keyboard.press('Home'); // back to the start of the song
  await page.clock.runFor(400); // the keyboard seek is sent after 350 ms
  await apply(page, track(false, { posMs: 30000 })); // a reading from before the seek: paused at 0:30
  await page.clock.runFor(3000); // the play/pause hold ends
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  expect(await position()).toBeLessThan(100); // at the start, where it was moved to, not back at 0:30
});

test('a seek just before the tap is kept when a stale reading follows it', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await widget(page).locator('.bar').focus();
  await page.keyboard.press('Home'); // back to the start of the song
  await page.clock.runFor(400); // the keyboard seek is sent after 350 ms
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play and still says 0:30
  await tap(page);
  await page.clock.runFor(500);
  await apply(page, track(false, { posMs: 30000 })); // another reading from before the seek
  await page.clock.runFor(3000); // the play/pause hold ends
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  expect(await position()).toBeLessThan(100); // at the start, not back at 0:30
});

test('a seek from elsewhere (a lyrics line) during the hold is kept when the hold ends', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play: still paused at 0:30
  await tap(page);
  await page.clock.runFor(500);
  await page.evaluate(async () => (await import('/panel/main.js')).seekMedia(90000)); // what a tap on a lyrics line does
  await page.clock.runFor(3000); // the play/pause hold ends; no further reading
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  expect(await position()).toBe(90000); // where it was moved to, not back at the 0:30 reported before the seek
});

test('a seek on a song played at 2x is counted on at 2x while the hold waits', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  const fast = (extra) => track(true, { playbackRate: 2, ...extra });
  await apply(page, fast({ posMs: 30000 }));
  await page.evaluate(async () => (await import('/panel/main.js')).seekMedia(60000)); // moved to 1:00
  await reply(page, { media: fast({ posMs: 60000 }) }); // the player ignored Pause: still playing, at 1:00
  await tap(page); // 50 ms
  await page.clock.runFor(1950);
  // two seconds at 2x: the player is at 1:04, and that reading is the player catching up, not a stale one
  await apply(page, fast({ posMs: 64000 }));
  await page.clock.runFor(3000); // the play/pause hold ends 550 ms after the reading
  await expect(widget(page)).toHaveClass(/\bplaying\b/);
  expect(await position()).toBe(70000); // 1:04 plus 3 s at 2x, not the 1:08 a 1x count of the seek ends at
});

test('a reading that has the seek already is taken when the hold ends', async ({ page }) => {
  const position = () => page.evaluate(async () => { const m = await import('/panel/main.js'); return Math.round(m.mediaPosMs(m.media)); });
  await apply(page, track(false, { posMs: 30000 }));
  await reply(page, { media: track(false, { posMs: 30000 }) }); // the player ignored Play
  await tap(page);
  await page.clock.runFor(500);
  await widget(page).locator('.bar').focus();
  await page.keyboard.press('Home');
  await page.clock.runFor(400);
  await apply(page, track(false, { posMs: 500 })); // the player moved, still paused: 0:00.5
  await page.clock.runFor(3000);
  await expect(widget(page)).not.toHaveClass(/\bplaying\b/);
  expect(await position()).toBe(500); // the player's own position, not counted on
});

test('two quick taps that both fail show the state the player is really in', async ({ page }) => {
  await apply(page, track(true));
  await page.evaluate(() => { window.__reply = 'fail'; window.__failAfter = 500; });
  const button = widget(page).locator('[data-media="playpause"]');
  await button.click(); // pause
  await button.click(); // play again, before the first one failed
  await expect.poll(() => page.evaluate(() => window.__taps)).toBe(2);
  await expect(widget(page)).toHaveClass(/\bplaying\b/);

  await page.clock.runFor(600); // both requests fail
  await expect(widget(page)).toHaveClass(/\bplaying\b/); // nothing reached the computer: it still plays
});
