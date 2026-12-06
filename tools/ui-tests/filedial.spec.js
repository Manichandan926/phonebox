// File dial: browse a made-up tree on the dial, walk down to a file, and the per-widget switches; against the web demo.
const { test, expect } = require('@playwright/test');

async function show(page, options) {
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'p', title: 'Files', widgets: [{ id: 'f', type: 'filedial', x: 0, y: 0, w: 6, h: 6, options }] }],
    }));
  }, options);
  await page.goto('/panel/');
  const w = page.locator('.w-filedial');
  await expect(w).toBeVisible();
  return w;
}

test('off by default: the dial says what to turn on and lists nothing', async ({ page }) => {
  const w = await show(page, {});
  await expect(w.locator('.fd-more')).toContainText('browse files');
  await expect(w.locator('.fd-item')).toHaveCount(0);
});

test('turning the dial selects, the centre enters folders down to a file', async ({ page }) => {
  const w = await show(page, { browse: true, allowPreview: true });
  await expect(w.locator('.fd-item')).toHaveCount(2); // Home and /
  await expect(w.locator('.fd-hub')).toContainText('Home');
  await w.locator('.fd-hub').click(); // into Home
  await expect(w.locator('.fd-path')).toContainText('This computer › Home');
  await expect(w.locator('.fd-item')).toHaveCount(3);
  await w.locator('.fd-ring').focus();
  await page.keyboard.press('ArrowRight'); // Documents -> Downloads is sorted by the demo's order: Documents, Pictures, Downloads
  await expect(w.locator('.fd-item.on .fd-name')).toHaveText('Pictures');
  await page.keyboard.press('ArrowLeft');
  await w.locator('.fd-hub').click(); // Documents
  await w.locator('.fd-item', { hasText: 'notes.txt' }).click(); // already selected: tapping it opens the file's panel
  await expect(w.locator('.fd-title')).toHaveText('notes.txt');
  await w.getByRole('button', { name: 'Read' }).click();
  await expect(w.locator('.fd-text')).toContainText('Shopping list');
  await w.getByRole('button', { name: 'Back' }).click();
  await expect(w.locator('.fd-panel')).toBeHidden();
  await w.locator('.fd-back').click(); // up
  await expect(w.locator('.fd-path')).toHaveText('This computer › Home');
});

test('open and run each need their own option', async ({ page }) => {
  const w = await show(page, { browse: true, allowOpen: true });
  await w.locator('.fd-hub').click(); // Home
  await w.locator('.fd-item', { hasText: 'Downloads' }).click();
  await w.locator('.fd-hub').click();
  await w.locator('.fd-item', { hasText: 'setup.exe' }).click(); // the first entry is selected: this opens its panel
  await w.getByRole('button', { name: 'Run' }).click();
  await expect(page.getByText('Let the phone run programs').first()).toBeVisible(); // Run is off: the toast says what to turn on
  await w.getByRole('button', { name: 'Open on PC' }).click();
  await expect(page.getByText('not programs').or(page.getByText('use Run, not Open')).first()).toBeVisible(); // a program is never opened
});

test('a file name is shown as text, never as markup', async ({ page }) => {
  const w = await show(page, { browse: true });
  await expect(w.locator('.fd-item img, .fd-item script')).toHaveCount(0);
});
