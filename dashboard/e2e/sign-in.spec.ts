import { expect, test } from './fixtures';

test('a wrong key is refused, and a correct key opens the dashboard', async ({ page, tenant }) => {
  await page.goto('/');
  // The second key has a character that cannot be in a header.
  for (const key of ['hk_wrong', 'hk_é']) {
    await page.reload();
    await page.getByLabel('API key').fill(key);
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.getByRole('alert')).toHaveText('The API refused this key.');
  }

  await page.getByLabel('API key').fill(tenant.key);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Deliveries' })).toBeVisible();
  await expect(page.getByText('No endpoints yet.')).toBeVisible();

  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByLabel('API key')).toBeVisible();
  await page.reload();
  await expect(page.getByLabel('API key')).toBeVisible();
});

test('the browser permits all parts of the page, and does not keep an old page', async ({ signedIn: page }) => {
  const problems: string[] = [];
  page.on('console', (m) => m.type() === 'error' && problems.push(m.text()));
  const answer = await page.goto('/');
  expect(answer!.headers()['cache-control']).toBe('no-cache');
  expect(answer!.headers()['content-security-policy']).toContain("frame-ancestors 'none'");
  await expect(page.getByRole('heading', { name: 'Deliveries' })).toBeVisible();
  // The style sheet works: the header is a flex container.
  await expect(page.locator('.top')).toHaveCSS('display', 'flex');
  expect(problems).toEqual([]);
});

test('a late answer for an old key does not end the new session', async ({ page, tenant }) => {
  let refuse = () => {};
  const late = new Promise<void>((resolve) => (refuse = resolve));
  await page.route('**/v1/**', async (route) => {
    if (route.request().headers()['authorization'] !== 'Bearer hk_old') return route.continue();
    await late;
    await route.fulfill({ status: 401, body: '' }).catch(() => {});
  });
  await page.goto('/');
  for (const key of ['hk_old', tenant.key]) {
    await page.getByLabel('API key').fill(key);
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.getByRole('heading', { name: 'Deliveries' })).toBeVisible();
    if (key === 'hk_old') await page.getByRole('button', { name: 'Sign out' }).click();
  }
  refuse();
  await page.waitForTimeout(500);
  await expect(page.getByRole('heading', { name: 'Deliveries' })).toBeVisible();
});

test('each page has its own title', async ({ signedIn: page, tenant }) => {
  const id = await tenant.send('order.paid');
  for (const [path, title] of [['deliveries', 'Deliveries'], ['endpoints', 'Endpoints'], [`events/${id}`, 'Event']]) {
    await page.goto(`/#/${path}`);
    await expect(page).toHaveTitle(`${title} · Hookline`);
  }
});
