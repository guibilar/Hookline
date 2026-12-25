import type { Route } from '@playwright/test';
import { BROKEN, HEALTHY, expect, row, test } from './fixtures';

/** Gives a double click the time to send a second request. */
async function slowly(route: Route) {
  await new Promise((resolve) => setTimeout(resolve, 300));
  await route.continue();
}

test('repair a broken endpoint: change its URL and replay its dead deliveries', async ({ signedIn: page, tenant }) => {
  await tenant.addPausedEndpoint();
  await page.goto('/#/endpoints');
  const broken = row(page, BROKEN);
  await expect(broken).toContainText(/Paused.*3 failures in a row, tries again in/s);
  await expect(broken.getByRole('link', { name: '1 waiting' })).toBeVisible();
  await expect(broken.getByRole('link', { name: '1 dead' })).toBeVisible();

  await broken.getByRole('button', { name: 'Edit' }).click();
  const dialog = page.getByRole('dialog', { name: 'Edit endpoint' });
  await expect(dialog.getByLabel('Event types')).toHaveValue('order.refunded');
  await dialog.getByLabel('URL').fill(HEALTHY);
  await dialog.getByRole('button', { name: 'Save changes' }).click();
  await expect(dialog).toBeHidden();

  // The new URL closes the circuit, so the delivery that waited goes out. The dead one needs the replay.
  const repaired = page.locator('.endpoints > li');
  await expect(repaired).toContainText('Healthy');
  await expect(repaired.getByRole('link', { name: 'waiting' })).toHaveCount(0);
  await repaired.getByRole('button', { name: 'Replay dead' }).click();
  await expect(repaired).toContainText('Nothing waiting');

  await page.getByRole('link', { name: 'Deliveries' }).click();
  await expect(page.locator('tbody .status')).toHaveText(['Delivered', 'Delivered']);
  await expect(page.locator('.notice')).toHaveCount(0);
});

test('add an endpoint: a bad URL shows the problem, and the secret can be copied', async ({ signedIn: page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.goto('/#/endpoints');
  await page.getByRole('button', { name: 'Add endpoint' }).click();
  const form = page.getByRole('dialog', { name: 'Add endpoint' });
  await form.getByLabel('URL').fill('http://10.0.0.1/');
  await form.getByLabel('Event types').fill('order.paid, order.sent');
  await form.getByLabel('Description').fill('Order service');
  await form.getByLabel('Requests at the same time').fill('7');
  await form.getByRole('button', { name: 'Add endpoint' }).click();
  await expect(form.getByRole('alert')).toHaveText('The URL must not use a private address.');

  // The other fields keep their text.
  await form.getByLabel('URL').fill(HEALTHY);
  await form.getByRole('button', { name: 'Add endpoint' }).click();
  const added = page.getByRole('dialog', { name: 'Endpoint added' });
  const secret = await added.locator('code').innerText();
  expect(secret).toMatch(/^whsec_/);
  await added.getByRole('button', { name: 'Copy' }).click();
  await expect(added.getByRole('button', { name: 'Copied' })).toBeVisible();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(secret);
  // The secret is not shown again, so Escape does not close it.
  await page.keyboard.press('Escape');
  await page.keyboard.press('Escape');
  await expect(added).toBeVisible();
  await added.getByRole('button', { name: 'Done' }).click();

  await expect(page.getByRole('dialog')).toBeHidden();
  await expect(row(page, HEALTHY)).toContainText('Order service · order.paid, order.sent · up to 7 at a time');
  await expect(page.getByText(secret)).toHaveCount(0);
});

test('a new secret needs a confirmation', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await page.goto('/#/endpoints');
  let rotations = 0;
  await page.route('**/rotate-secret', slowly);
  page.on('request', (r) => { if (r.url().endsWith('/rotate-secret')) rotations++; });

  await page.getByRole('button', { name: 'New secret' }).click();
  await page.getByRole('dialog', { name: 'Make a new secret?' }).getByRole('button', { name: 'Cancel' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  expect(rotations).toBe(0);

  await page.getByRole('button', { name: 'New secret' }).click();
  await page.getByRole('button', { name: 'Make new secret' }).dblclick();
  await expect(page.getByRole('dialog', { name: 'New secret' }).locator('code')).toHaveText(/^whsec_/);
  expect(rotations).toBe(1);
});

test('a disabled endpoint gets no new events until it is enabled', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await page.goto('/#/endpoints');
  await page.getByRole('button', { name: 'Disable' }).click();
  await expect(row(page, HEALTHY)).toContainText(/Disabled.*gets no new events/s);
  await tenant.send('while.disabled');

  await page.getByRole('button', { name: 'Enable' }).click();
  await expect(row(page, HEALTHY)).toContainText('Healthy');
  await tenant.send('while.enabled');

  await page.getByRole('link', { name: 'Deliveries' }).click();
  await expect(row(page, 'while.enabled')).toContainText('Delivered');
  await expect(row(page, 'while.disabled')).toHaveCount(0);
});

test('a double click adds one endpoint', async ({ signedIn: page }) => {
  await page.route('**/v1/endpoints', slowly);
  await page.goto('/#/endpoints');
  await page.getByRole('button', { name: 'Add endpoint' }).click();
  await page.getByLabel('URL').fill(HEALTHY);
  await page.getByRole('dialog').getByRole('button', { name: 'Add endpoint' }).dblclick();
  await page.getByRole('button', { name: 'Done' }).click();
  await page.reload();
  await expect(row(page, HEALTHY)).toHaveCount(1);
});

test('the error of an API failure goes away when the API answers again', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await page.goto('/#/endpoints');
  await expect(row(page, HEALTHY)).toBeVisible();
  await page.route('**/v1/endpoints', (route) => route.abort());
  await expect(page.getByRole('alert')).toHaveText('The API does not answer.');
  await page.unroute('**/v1/endpoints');
  await expect(page.getByRole('alert')).toHaveCount(0);
});

test('a slow old answer does not replace a newer one', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  let loads = 0;
  let sendOld = () => {};
  const old = new Promise<void>((resolve) => (sendOld = resolve));
  await page.route('**/v1/endpoints', async (route) => {
    const second = ++loads === 2;
    const response = await route.fetch();
    if (second) await old;
    await route.fulfill({ response });
  });
  await page.goto('/#/endpoints');
  await expect.poll(() => loads).toBe(2);
  await page.getByRole('button', { name: 'Disable' }).click();
  await expect(row(page, HEALTHY)).toContainText('Disabled');
  const answer = page.waitForEvent('requestfinished', (r) => r.url().endsWith('/v1/endpoints'));
  sendOld();
  await answer;
  // Less than the time to the next load, which hides the problem.
  for (let i = 0; i < 10; i++) {
    await expect(row(page, HEALTHY)).toContainText('Disabled', { timeout: 100 });
    await page.waitForTimeout(50);
  }
});

test('an edit changes only the fields that the person changed', async ({ signedIn: page, tenant }) => {
  const id = await tenant.addEndpoint(HEALTHY, { eventTypes: ['a', 'b'] });
  await page.goto('/#/endpoints');
  await page.getByRole('button', { name: 'Edit' }).click();
  // The keyboard can start immediately.
  await expect(page.getByLabel('URL')).toBeFocused();
  await tenant.changeEndpoint(id, { maxConcurrency: 99, eventTypes: ['c'] });
  await page.getByLabel('Description').fill('Order service');
  await page.getByRole('button', { name: 'Save changes' }).click();
  await expect(row(page, HEALTHY)).toContainText('Order service · c · up to 99 at a time');

  await page.getByRole('button', { name: 'Edit' }).click();
  await page.getByLabel('Event types').fill('');
  await page.getByLabel('Requests at the same time').fill('5');
  await page.getByRole('button', { name: 'Save changes' }).click();
  await expect(row(page, HEALTHY)).toContainText('Order service · All events · up to 5 at a time');
});

test('Replay dead does not use the clock of the computer', async ({ signedIn: page, tenant }) => {
  await tenant.addPausedEndpoint();
  await page.clock.install({ time: new Date(Date.now() - 26 * 3_600_000) });
  await page.goto('/#/endpoints');
  await page.getByRole('button', { name: 'Replay dead' }).click();
  await expect(page.getByRole('link', { name: '2 waiting' })).toBeVisible();
});

test('a first load that fails does not show "Loading…"', async ({ signedIn: page }) => {
  await page.route('**/v1/endpoints', (route) => route.fulfill({ status: 503, body: '' }));
  await page.goto('/#/endpoints');
  await expect(page.getByRole('alert')).toHaveText('The API answered 503.');
  await expect(page.getByText('Not loaded.')).toBeVisible();
});
