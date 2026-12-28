import { writeFileSync, mkdirSync } from 'node:fs';
import { expect, test, type Page, type TestInfo } from '@playwright/test';
import { mockApi, signIn } from './support/session';

/** Every signed-in page (BUD-29). `ready` is text that only shows once the page has its data. */
const PAGES = [
  { path: '/', name: 'Home', ready: 'Household plan' },
  { path: '/budget', name: 'Budget', ready: 'Household plan' },
  { path: '/budget/guide', name: 'Budget guide', ready: 'Change your monthly budget' },
  { path: '/transactions', name: 'Transactions', ready: 'Groceries' },
  { path: '/investments', name: 'Investments', ready: 'Holdings' },
  { path: '/investments?tab=trades', name: 'Investments trades', ready: 'Closed trades' },
  { path: '/settings', name: 'Settings', ready: 'Rules' },
] as const;

/** Option rows that scroll sideways must not also scroll vertically (an overhanging hit area once made them wobble). */
const verticallyScrollingRows = (page: Page) =>
  page.evaluate(() =>
    Array.from(document.querySelectorAll<HTMLElement>('[role="radiogroup"], [role="group"], [role="tablist"]'))
      .filter((el) => ['auto', 'scroll'].includes(getComputedStyle(el).overflowY) && el.scrollHeight > el.clientHeight)
      .map((el) => `${el.getAttribute('aria-label') ?? el.getAttribute('role')} ${el.scrollHeight}>${el.clientHeight}`),
  );

// clientWidth, not innerWidth: on a phone, content wider than the screen zooms the page out and
// innerWidth grows to match it, so the old check could never fail.
const horizontalOverflow = (page: Page) =>
  page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);

/**
 * Text cut short: ellipsized or clipped by its own box, cut by a line clamp, spilling out of its box,
 * or clipped by a parent. Rows that scroll sideways on purpose (option rows) aren't counted.
 */
const clippedText = (page: Page) =>
  page.evaluate(() => {
    const found: string[] = [];
    const range = document.createRange();
    for (const el of Array.from(document.querySelectorAll<HTMLElement>('body *'))) {
      if (el.closest('.sr-only, [aria-hidden="true"], .tsqd-parent-container')) continue;
      const texts = Array.from(el.childNodes).filter((n) => n.nodeType === Node.TEXT_NODE && n.textContent!.trim());
      const box = el.getBoundingClientRect();
      if (!texts.length || box.width === 0 || box.height === 0) continue;
      const style = getComputedStyle(el);
      const label = `"${el.textContent!.trim().slice(0, 40)}"`;
      if (style.overflowX !== 'visible' && el.scrollWidth > el.clientWidth + 1) {
        found.push(`${label} cut off`);
        continue;
      }
      if (style.webkitLineClamp !== 'none' && style.webkitLineClamp && el.scrollHeight > el.clientHeight + 1) {
        found.push(`${label} clamped`);
        continue;
      }
      let left = Infinity;
      let right = -Infinity;
      for (const text of texts) {
        range.selectNodeContents(text);
        const r = range.getBoundingClientRect();
        if (r.width === 0) continue;
        left = Math.min(left, r.left);
        right = Math.max(right, r.right);
      }
      if (right === -Infinity) continue;
      if (right > box.right + 2 || left < box.left - 2) found.push(`${label} spills out of its box`);
      for (let parent = el.parentElement; parent && parent !== document.body; parent = parent.parentElement) {
        const overflow = getComputedStyle(parent).overflowX;
        if (overflow === 'visible') continue;
        const clip = parent.getBoundingClientRect();
        if (overflow !== 'auto' && overflow !== 'scroll' && (right > clip.right + 2 || left < clip.left - 2)) {
          found.push(`${label} clipped by a parent`);
        }
        break;
      }
    }
    return found;
  });

/** Visible controls smaller than 44×44, for the audit. */
const smallTapTargets = (page: Page) =>
  page.evaluate(() =>
    Array.from(document.querySelectorAll<HTMLElement>('button, a[href], input, select, [role="button"], [role="combobox"], [role="tab"], [role="checkbox"], [role="radio"]'))
      .map((el) => {
        const r = el.getBoundingClientRect();
        // touch-target gives a 44×44 hit area on touch screens without changing the visible box.
        const min = el.classList.contains('touch-target') ? 44 : 0;
        return { el, r: { width: Math.max(r.width, min), height: Math.max(r.height, min), visible: r.width > 0 && r.height > 0 } };
      })
      .filter(({ el }) => !el.closest('.tsqd-parent-container') && el.getAttribute('aria-label') !== 'Open Tanstack query devtools')
      .filter(({ r }) => r.visible && (r.width < 44 || r.height < 44))
      .map(({ el, r }) => `${el.getAttribute('aria-label') || el.textContent?.trim().slice(0, 30) || el.tagName} ${Math.round(r.width)}x${Math.round(r.height)}`),
  );

/**
 * Lets entrance animations settle: a card still mid rise-in (translateY) reports its controls at
 * 43.9998px, so the check passed or failed on timing. Infinite ones (spinners) never finish, so skip them.
 */
const settle = (page: Page) =>
  page.evaluate(() =>
    Promise.all(
      document
        .getAnimations()
        .filter((a) => Number.isFinite(a.effect?.getComputedTiming().endTime))
        .map((a) => a.finished.catch(() => undefined)),
    ),
  );

/** Screenshot and tap-target list for the audit; also written to E2E_AUDIT_DIR when set, for review outside the report. */
const record = async (page: Page, testInfo: TestInfo, label: string) => {
  // Measure first: in Chromium a full-page screenshot resets the touch emulation, so (pointer: coarse) stops
  // matching for the rest of the test and touch-target sizes would read as their visual size.
  await settle(page);
  const small = await smallTapTargets(page);
  const taps = small.join('\n');
  const shot = await page.screenshot({ fullPage: true });
  await testInfo.attach(`${label}.png`, { body: shot, contentType: 'image/png' });
  await testInfo.attach(`${label}-small-tap-targets.txt`, { body: taps, contentType: 'text/plain' });
  const dir = process.env.E2E_AUDIT_DIR;
  if (dir) {
    mkdirSync(dir, { recursive: true });
    const name = `${testInfo.project.name}-${label}`.replace(/[^\w-]+/g, '_');
    writeFileSync(`${dir}/${name}.png`, shot);
    writeFileSync(`${dir}/${name}.txt`, taps);
  }
  return small;
};

for (const target of PAGES) {
  test(`${target.name} fits the screen`, async ({ page }, testInfo) => {
    await signIn(page);
    await mockApi(page);
    await page.goto(target.path);
    await expect(page.getByText(target.ready).first()).toBeVisible();
    await expect(page.getByRole('status', { name: 'Loading page' })).toHaveCount(0);

    await settle(page);
    const overflow = await horizontalOverflow(page);
    const wobbling = await verticallyScrollingRows(page);
    const clipped = await clippedText(page);
    const small = await record(page, testInfo, target.name);

    expect(overflow).toBeLessThanOrEqual(0);
    expect(wobbling).toEqual([]);
    expect(small).toEqual([]);
    expect(clipped).toEqual([]);
  });
}

for (const view of ['List', 'Calendar'] as const) {
  test(`Transactions ${view} view fits the screen`, async ({ page }, testInfo) => {
    await signIn(page);
    await mockApi(page);
    await page.goto('/transactions');
    await page.getByRole('radio', { name: view }).or(page.getByRole('tab', { name: view })).first().click();
    await expect(view === 'List' ? page.getByText('WHOLE FOODS MARKET #10234 KATY TX').first() : page.getByRole('grid').first()).toBeVisible();
    await settle(page);
    const overflow = await horizontalOverflow(page);
    const clipped = await clippedText(page);
    const small = await record(page, testInfo, `Transactions-${view}`);

    expect(overflow).toBeLessThanOrEqual(0);
    expect(small).toEqual([]);
    expect(clipped).toEqual([]);
  });
}

for (const { path, name, button } of [
  { path: '/login', name: 'Login', button: /sign in/i },
  { path: '/signup', name: 'Sign up', button: /create account/i },
  { path: '/forgot', name: 'Forgot password', button: /send reset code/i },
]) {
  test(`${name} fits the screen`, async ({ page }, testInfo) => {
    await mockApi(page);
    await page.goto(path);
    await expect(page.getByRole('button', { name: button })).toBeVisible();
    const overflow = await horizontalOverflow(page);
    const small = await record(page, testInfo, name);
    expect(overflow).toBeLessThanOrEqual(0);
    expect(small).toEqual([]);
  });
}

test('Nav bar follows the theme', async ({ page }, testInfo) => {
  await signIn(page);
  await mockApi(page);
  await page.goto('/');
  const nav = page.getByRole('navigation', { name: 'Main navigation' });
  await expect(nav).toBeVisible();

  const dark = await page.evaluate(() => document.documentElement.classList.contains('dark'));
  const [r, g, b] = (await nav.evaluate((el) => getComputedStyle(el).backgroundColor)).match(/[\d.]+/g)!.map(Number);

  expect(dark).toBe(testInfo.project.name.endsWith('-dark'));
  // A light pill in light mode, a dark one in dark mode.
  expect((r + g + b) / 3 > 128).toBe(!dark);
});
