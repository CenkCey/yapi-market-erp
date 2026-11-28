import { expect, Page } from '@playwright/test';

export const hasCreds = !!(process.env.E2E_USER && process.env.E2E_PASSWORD);
export const SKIP_MSG = 'E2E_USER and E2E_PASSWORD env vars not set';

let cookies: Awaited<ReturnType<ReturnType<Page['context']>['cookies']>> | null = null;

/** Signs in once per run (the API rate-limits logins) and reuses the cookies; returns console errors / failed requests collected afterwards. */
export async function login(page: Page) {
  const problems: string[] = [];
  if (cookies) {
    await page.context().addCookies(cookies);
  } else {
    await page.goto('/giris');
    await page.locator('#userName').fill(process.env.E2E_USER!);
    await page.locator('#password').fill(process.env.E2E_PASSWORD!);
    await page.locator('button[type=submit]').click();
    await expect(page).not.toHaveURL(/\/giris/);
    cookies = await page.context().cookies();
  }
  // Listen only after sign-in: the anonymous /auth/me probe 401 is expected.
  page.on('console', (m) => m.type() === 'error' && problems.push(`console: ${m.text()}`));
  page.on('response', (r) => r.status() >= 400 && problems.push(`${r.status()} ${r.url()}`));
  return problems;
}

export async function checkPage(page: Page, problems: string[], heading: string | RegExp) {
  await expect(page.locator('h1').first()).toHaveText(heading);
  await page.waitForLoadState('networkidle');
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
  expect(overflow, 'horizontal page scroll').toBe(false);
  expect(problems).toEqual([]);
}
