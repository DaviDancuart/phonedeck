// The Computer time widget: today's total, the top apps as bars and the last 7 days from /api/computer-time (the demo makes
// the times up), switching the period with a tap, what it says when there is nothing to show, and its settings: the
// ignore list, the recorded apps and Clear.
const { test, expect } = require('@playwright/test');

const config = (options = {}, computerTime = { enabled: true, idleMin: 5, ignore: [] }, size = { w: 6, h: 4 }, display = { language: 'en' }) => ({
  night: { enabled: false }, rules: [], shortcuts: [], display, computerTime,
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'ct', type: 'computer-time', x: 0, y: 0, ...size, options }] }],
});

async function open(page, cfg, path = '/panel/') {
  await page.goto(path);
  await page.evaluate((c) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); }, cfg);
  await page.reload();
}
/** The widget with this answer (or status) from the agent instead of the demo's. */
async function answer(page, body, status = 200) {
  await page.addInitScript(([b, s]) => {
    let real = window.fetch; // the demo puts its own fetch here when it loads
    const fake = (...a) => String(a[0]?.url || a[0]).includes('/api/computer-time') ? Promise.resolve(new Response(JSON.stringify(window.ctBody || b), { status: s, headers: { 'Content-Type': 'application/json' } })) : real(...a);
    Object.defineProperty(window, 'fetch', { configurable: true, get: () => fake, set: (f) => { real = f; } });
  }, [body, status]);
}
const w = (page, sel = '') => page.locator('.w-computer-time ' + sel);

test('today: the total, the top apps longest first with bars against the longest, and 7 days ending today', async ({ page }) => {
  await open(page, config());
  await expect(w(page, '.cpt-total')).toHaveText('3 h 45 min');
  await expect(w(page, '.cpt-name')).toHaveText(['Visual Studio Code', 'Google Chrome', 'Slack', 'Spotify', 'Figma']);
  await expect(w(page, '.cpt-time').first()).toHaveText('2 h 6 min');
  expect(await w(page, '.cpt-bar i').first().evaluate((e) => e.style.width)).toBe('100%');
  expect(parseFloat(await w(page, '.cpt-bar i').nth(1).evaluate((e) => e.style.width))).toBeCloseTo(46, 0);
  await expect(w(page, '.cpt-day')).toHaveCount(7);
  const today = new Intl.DateTimeFormat('en-GB', { weekday: 'short' }).format(new Date());
  await expect(w(page, '.cpt-day').last()).toHaveClass(/today/);
  await expect(w(page, '.cpt-day.today')).toContainText(today);
  await expect(w(page, '.cpt-chart')).toHaveAttribute('aria-label', new RegExp(`${today} 3 h 45 min$`));
});

test('a tap on the period switches to the last 7 days and back; the option chooses the first one', async ({ page }) => {
  await open(page, config());
  await expect(w(page, '.cpt-period')).toContainText('Today');
  await w(page, '.cpt-period').click();
  await expect(w(page, '.cpt-period')).toContainText('7 days');
  await expect(w(page, '.cpt-total')).toHaveText('36 h 30 min'); // hours, not days
  await expect(w(page, '.cpt-name').nth(2)).toHaveText('Hades II');
  await w(page, '.cpt-period').click();
  await expect(w(page, '.cpt-total')).toHaveText('3 h 45 min');
  await open(page, config({ period: 'week', count: 2, chart: false }));
  await expect(w(page, '.cpt-period')).toContainText('7 days');
  await expect(w(page, '.cpt-name')).toHaveCount(2);
  await expect(w(page, '.cpt-chart')).toHaveCount(0);
});

test('off, unsupported, empty and failing each say so instead of showing zeros', async ({ page }) => {
  await open(page, config({}, { enabled: false }));
  await expect(w(page, '.empty')).toHaveText('Turn on Computer time in Settings › General on the computer');
  await expect(w(page, '.cpt-period')).toBeHidden();
  await expect(w(page, '.cpt-body')).toBeHidden();
  for (const [body, status, text] of [
    [{ supported: false, enabled: false }, 200, 'Computer time needs a Windows computer'],
    [{ supported: true, enabled: true, today: { sec: 0, apps: [] }, week: { sec: 0, apps: [] }, days: null }, 200, 'Nothing recorded yet'],
    [{ error: 'x' }, 404, 'Save the settings first, or update PhoneDeck on the computer'],
    [{ error: 'x' }, 500, 'Unavailable'],
  ]) {
    const p = await page.context().newPage();
    await answer(p, body, status);
    await open(p, config());
    await expect(w(p, '.empty')).toHaveText(text);
    await p.close();
  }
});

test('a few seconds are "< 1 min", and only no time at all is "0 min"', async ({ page }) => {
  const apps = [{ name: 'Edge', sec: 60 }, { name: 'Discord', sec: 59 }];
  await answer(page, { supported: true, enabled: true, today: { sec: 0, apps: [] }, week: { sec: 119, apps }, days: null });
  await open(page, config());
  await expect(w(page, '.cpt-total')).toHaveText('0 min');
  await w(page, '.cpt-period').click();
  await expect(w(page, '.cpt-total')).toHaveText('1 min');
  await expect(w(page, '.cpt-time')).toHaveText(['1 min', '< 1 min']);
});

test('an app name is shown as text', async ({ page }) => {
  const apps = [{ name: '<img src=x onerror=alert(1)>', sec: 90 }];
  await answer(page, { supported: true, enabled: true, today: { sec: 90, apps }, week: { sec: 90, apps }, days: null });
  await open(page, config());
  await expect(w(page, '.cpt-name')).toHaveText('<img src=x onerror=alert(1)>');
  await expect(w(page, 'img')).toHaveCount(0);
});

for (const [size, shown] of [[{ w: 3, h: 1 }, ['.cpt-total']], [{ w: 6, h: 2 }, ['.cpt-total', '.cpt-list']], [{ w: 3, h: 6 }, ['.cpt-total', '.cpt-list', '.cpt-chart']],
  [{ w: 12, h: 6 }, ['.cpt-total', '.cpt-list', '.cpt-chart']]]) {
  test(`at ${size.w}x${size.h} what is shown fits inside the widget`, async ({ page }) => {
    await page.setViewportSize({ width: 780, height: 360 });
    await open(page, config({}, undefined, size));
    await expect(w(page, '.cpt-total')).toBeVisible();
    const box = await page.locator('.w-computer-time').boundingBox();
    await w(page, '.cpt-period').click(); // a tap must not scroll the header
    expect(await w(page, '.w-title').evaluate((e) => [e.scrollLeft, e.scrollTop])).toEqual([0, 0]);
    await w(page, '.cpt-period').click();
    const inner = await w(page, '.w-title').boundingBox(), period = await w(page, '.cpt-period').boundingBox();
    expect(period.x + period.width).toBeLessThanOrEqual(inner.x + inner.width + 5); // its touch area reaches 4px past the title
    for (const sel of ['.cpt-total', '.cpt-list', '.cpt-chart']) {
      if (!shown.includes(sel)) { await expect(w(page, sel)).toBeHidden(); continue; }
      const b = await w(page, sel).boundingBox();
      expect(b.height, sel).toBeGreaterThan(8);
      expect(b.y + b.height, sel).toBeLessThanOrEqual(box.y + box.height + 1);
      expect(b.x + b.width, sel).toBeLessThanOrEqual(box.x + box.width + 1);
    }
    expect(await w(page, '.cpt-total').evaluate((e) => e.scrollWidth <= e.clientWidth + 1)).toBe(true);
  });
}

test('it speaks the panel language', async ({ page }) => {
  await open(page, config({}, undefined, undefined, { language: 'it' }));
  await expect(w(page, '.w-title')).toContainText('Tempo al computer');
  await expect(w(page, '.cpt-period')).toContainText('Oggi');
});

test('Settings: a click on a recorded app ignores it, the list is saved, and Clear asks first', async ({ page }) => {
  await open(page, config({}, { enabled: true, idleMin: 5, ignore: ['slack'] }), '/settings/#s/data/computerTime');
  const apps = page.locator('#computerTimeApps button');
  await expect(apps.first()).toContainText('Visual Studio Code');
  await expect(page.locator('#computerTimeApps')).not.toContainText('Slack');
  await apps.filter({ hasText: 'Spotify' }).click();
  await expect(page.locator('#computerTimeIgnore')).toHaveValue('slack\nSpotify');
  await expect(apps.filter({ hasText: 'Spotify' })).toHaveCount(0);
  await page.locator('#computerTimeIdle').fill('20');
  await page.locator('#save').click();
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('pb-demo-config')).computerTime)).toEqual({ enabled: true, idleMin: 20, ignore: ['slack', 'Spotify'] });
  page.once('dialog', (d) => d.dismiss());
  await page.locator('#computerTimeClear').click();
  await expect(apps.first()).toContainText('Visual Studio Code');
  page.once('dialog', (d) => d.accept());
  await page.locator('#computerTimeClear').click();
  await expect(page.locator('#computerTimeApps')).toHaveText('Nothing recorded yet');
  await expect(page.locator('#computerTimeClear')).toBeDisabled();
});

test('Settings: times that cannot be read are not "nothing recorded", and can still be cleared', async ({ page }) => {
  await open(page, config(), '/settings/#s/data/computerTime');
  await expect(page.locator('#computerTimeApps button').first()).toBeVisible();
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = (...a) => String(a[0]).includes('/api/computer-time/apps') ? Promise.resolve(new Response('{"error":"x"}', { status: 503 })) : real(...a);
  });
  await expect(page.locator('#computerTimeApps')).toHaveText('Unavailable'); // the old list does not stay either
  await expect(page.locator('#computerTimeClear')).toBeEnabled();
});

test('Settings: a focused app keeps the focus when the times change, and a list asked for before Clear does not come back', async ({ page }) => {
  await open(page, config(), '/settings/#s/data/computerTime');
  const apps = page.locator('#computerTimeApps button');
  await expect(apps.first()).toBeVisible();
  await page.evaluate(() => {
    const real = window.fetch;
    window.ctList = [{ name: 'Edge', sec: 600 }, { name: 'Discord', sec: 120 }];
    window.fetch = async (...a) => {
      if (!String(a[0]).includes('/api/computer-time/apps')) return real(...a);
      const body = JSON.stringify({ apps: window.ctList });
      if (window.ctHold) await new Promise((r) => { window.ctRelease = r; window.ctHold = false; });
      return new Response(body, { status: 200 });
    };
  });
  await apps.filter({ hasText: 'Discord' }).focus();
  await page.evaluate(() => { window.ctList = [{ name: 'Edge', sec: 600 }, { name: 'Discord', sec: 180 }]; });
  await expect(apps.filter({ hasText: 'Discord' })).toContainText('3 min');
  await expect(apps.filter({ hasText: 'Discord' })).toBeFocused();
  await page.evaluate(() => { window.ctHold = true; });
  await page.waitForFunction(() => window.ctRelease);
  await page.evaluate(() => { window.ctList = []; });
  page.once('dialog', (d) => d.accept());
  await page.locator('#computerTimeClear').click();
  await expect(page.locator('#computerTimeApps')).toHaveText('Nothing recorded yet');
  // at once after the old answer: the next look would hide an old list that came back
  expect(await page.evaluate(async () => { window.ctRelease(); await new Promise((r) => setTimeout(r, 50)); return document.getElementById('computerTimeApps').textContent; })).toBe('Nothing recorded yet');
});

test('Settings saved before this feature open with it off', async ({ page }) => {
  const old = config();
  delete old.computerTime;
  await open(page, old, '/settings/#s/data/computerTime');
  await expect(page.locator('[data-bind="computerTime.enabled"]')).not.toBeChecked();
  await expect(page.locator('#computerTimeIdle')).toHaveValue('5');
});
