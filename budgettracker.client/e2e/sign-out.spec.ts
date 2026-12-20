import { expect, test, type Page } from '@playwright/test';
import { mockApi, signIn } from './support/session';

/** Real Amplify, so these prove both ways out reach the cleanup; AuthContext.test.tsx covers the query cache. */
const DRAFT_KEY = 'bt:budget-builder:draft';
const savedDraft = (page: Page) => page.evaluate((key) => localStorage.getItem(key), DRAFT_KEY);

const startABudget = async (page: Page) => {
  await signIn(page);
  await mockApi(page);
  await page.goto('/budget/guide');
  await page.getByRole('button', { name: 'Start', exact: true }).click();
  await expect.poll(() => savedDraft(page)).not.toBeNull();
};

test('signing out removes a half-finished budget from the device', async ({ page }) => {
  await startABudget(page);

  await page.getByRole('button', { name: 'Open navigation menu' }).click();
  await page.getByRole('button', { name: 'Sign out' }).click();

  await expect(page).toHaveURL(/\/login$/);
  expect(await savedDraft(page)).toBeNull();
});

test('a rejected session removes it too', async ({ page }) => {
  await startABudget(page);
  await page.route('**/api/transactions/**', (route) => route.fulfill({ status: 401 }));

  await page.getByRole('button', { name: 'Open navigation menu' }).click();
  await page.getByRole('link', { name: 'Transactions' }).click();

  // The app reloads on /login here and signIn() seeds the session again, so only the draft is checked. A read that
  // lands mid-reload loses its page context and throws, which would end the poll, so it counts as "not yet" instead.
  await expect.poll(() => savedDraft(page).catch(() => 'reloading')).toBeNull();
});
