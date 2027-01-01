import { expect, test } from '@playwright/test';
import { mockApi, signIn } from './support/session';

/** Installing the site on a phone. An iPhone can't be driven here, so its app is stood in for by `navigator.standalone`. */
const statusBar = 'meta[name="theme-color"]';

test('Chrome would install it', async ({ playwright, baseURL }) => {
  // The full browser with its own profile: the headless shell the other tests use passes any manifest, and an
  // incognito context can't install anything.
  const context = await playwright.chromium.launchPersistentContext('', { channel: 'chromium' });
  const page = await context.newPage();
  await page.goto(`${baseURL}/login`);
  const client = await context.newCDPSession(page);

  const { url, errors } = await client.send('Page.getAppManifest');
  const { installabilityErrors } = await client.send('Page.getInstallabilityErrors');
  await context.close();

  expect(url).toBe(`${baseURL}/manifest.webmanifest`);
  expect(errors).toEqual([]);
  expect(installabilityErrors).toEqual([]);
});

test('the iPhone icon is a real image', async ({ page }) => {
  await page.goto('/login');
  const href = await page.locator('link[rel="apple-touch-icon"]').getAttribute('href');
  const response = await page.request.get(href!);
  expect(response.headers()['content-type']).toBe('image/png');
});

test('the status bar follows the theme', async ({ page }) => {
  await signIn(page);
  await mockApi(page);
  await page.goto('/');
  const pageColor = () =>
    page.evaluate((selector) => {
      const probe = document.createElement('i');
      probe.style.color = document.querySelector(selector)!.getAttribute('content')!;
      document.body.append(probe);
      const bar = getComputedStyle(probe).color;
      probe.remove();
      return { bar, page: getComputedStyle(document.body).backgroundColor };
    }, statusBar);

  const before = await pageColor();
  expect(before.bar).toBe(before.page);

  await page.getByRole('button', { name: /^Switch to (light|dark) theme$/ }).click();

  await expect.poll(async () => (await pageColor()).page).not.toBe(before.page);
  const after = await pageColor();
  expect(after.bar).toBe(after.page);
});

test('the iPhone app says to link banks in Safari', async ({ page }) => {
  await page.addInitScript(() => Object.defineProperty(navigator, 'standalone', { value: true }));
  await signIn(page);
  await mockApi(page);
  await page.goto('/settings');
  await expect(page.getByText('Open BudgetTracker in Safari to link or reconnect a bank.')).toBeVisible();
});
