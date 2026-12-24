import { BROKEN, HEALTHY, expect, row, test } from './fixtures';

test('a new delivery appears without a reload', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await page.goto('/#/deliveries');
  await expect(page.getByText('No deliveries yet.')).toBeVisible();

  await tenant.send('order.paid');
  await expect(row(page, 'order.paid')).toContainText('Delivered');
  await expect(row(page, 'order.paid')).toContainText('HTTP 200');
  // The page keeps "Replay" for dead deliveries.
  await expect(page.getByRole('button', { name: 'Replay' })).toHaveCount(0);
});

test('the page shows a paused endpoint and why its deliveries wait', async ({ signedIn: page, tenant }) => {
  await tenant.addPausedEndpoint();
  await page.goto('/#/deliveries');

  const notice = page.locator('.notice');
  await expect(notice).toContainText(`${BROKEN} is paused after 3 failures in a row. 1 delivery waits.`);
  await notice.getByRole('link', { name: 'Show them' }).click();
  await expect(row(page, 'order.refunded')).toHaveCount(1);
  await expect(row(page, 'order.refunded')).toContainText(/Waiting.*endpoint is paused/s);
});

test('the filters are in the URL, and Back returns to the earlier list', async ({ signedIn: page, tenant }) => {
  await tenant.addPausedEndpoint();
  const healthy = await tenant.addEndpoint(HEALTHY, { eventTypes: ['order.paid'] });
  await tenant.send('order.paid');
  await page.goto('/#/deliveries');
  await expect(page.locator('tbody .status')).toHaveCount(3);

  const tabs = page.getByRole('group', { name: 'Status' });
  await expect(tabs.getByRole('link', { name: 'Waiting 1' })).toBeVisible();
  await tabs.getByRole('link', { name: 'Dead 1' }).click();
  await expect(page).toHaveURL(/status=dead/);
  await expect(page.locator('tbody .status')).toHaveText(['Dead']);

  await page.getByLabel('Endpoint').selectOption({ label: HEALTHY });
  await expect(page).toHaveURL(new RegExp(`endpoint=${healthy}`));
  await expect(page.getByText('No dead deliveries.')).toBeVisible();

  // The link alone gives the same list.
  await page.reload();
  await expect(page.getByLabel('Endpoint')).toHaveValue(healthy);
  await expect(page.getByText('No dead deliveries.')).toBeVisible();

  await page.goBack();
  await expect(page.locator('tbody .status')).toHaveText(['Dead']);
  await expect(page.getByLabel('Endpoint')).toHaveValue('');
});

test('a dead delivery can be replayed from the list', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(BROKEN);
  await tenant.send('order.refunded');
  await page.goto('/#/deliveries');
  await expect(row(page, 'order.refunded')).toContainText(/Dead.*HTTP 503.*2 attempts/s);

  await page.getByRole('button', { name: 'Replay' }).click();
  // The endpoint fails a third time, so its circuit opens and the delivery waits.
  await expect(row(page, 'order.refunded')).toContainText(/Waiting.*endpoint is paused/s);
});

test('more than one page of deliveries', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await tenant.send('first.event');
  for (let i = 0; i < 50; i++) await tenant.send('later.event');
  await page.goto('/#/deliveries');
  await expect(page.locator('tbody .status')).toHaveCount(50);
  await expect(row(page, 'first.event')).toHaveCount(0);

  await page.getByRole('button', { name: 'Older' }).click();
  await expect(page.locator('tbody .status')).toHaveCount(1);
  await expect(row(page, 'first.event')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Older' })).toBeDisabled();

  // Back from an event returns to the same page of the list.
  await page.getByRole('link', { name: 'first.event' }).click();
  await page.getByRole('button', { name: 'Back' }).click();
  await expect(page.locator('tbody .status')).toHaveCount(1);

  await page.getByRole('button', { name: 'Newer' }).click();
  await expect(page.locator('tbody .status')).toHaveCount(50);
  await expect(page.getByRole('button', { name: 'Newer' })).toBeDisabled();

  // A filter starts at the first page.
  await page.getByRole('button', { name: 'Older' }).click();
  await expect(page.locator('tbody .status')).toHaveCount(1);
  await page.getByRole('link', { name: 'Delivered' }).click();
  await expect(page.locator('tbody .status')).toHaveCount(50);
});

test('exactly one page of deliveries has no older page', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  for (let i = 0; i < 50; i++) await tenant.send('order.paid');
  await page.goto('/#/deliveries');
  await expect(page.locator('tbody .status')).toHaveCount(50);
  await expect(page.getByRole('button', { name: 'Older' })).toHaveCount(0);
});

test('a filter that does not exist shows a clear message', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await tenant.send('order.paid');
  await page.goto('/#/deliveries?status=lost');
  await expect(page.getByRole('alert')).toHaveText('Use pending, succeeded or dead.');
  await expect(page.locator('tbody')).toHaveText('Not loaded.');
  await page.getByRole('link', { name: 'All', exact: true }).click();
  await expect(row(page, 'order.paid')).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);

  await page.goto('/#/deliveries?endpoint=00000000-0000-0000-0000-000000000000');
  await expect(page.locator('tbody')).toHaveText('This endpoint does not exist.');
  await expect(page.getByLabel('Endpoint').locator('option:checked')).toHaveText('Unknown endpoint');
  await page.getByLabel('Endpoint').selectOption({ label: 'All endpoints' });
  await expect(row(page, 'order.paid')).toBeVisible();
});

test('the error of a replay stays on the page', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(BROKEN);
  await tenant.send('order.refunded');
  await page.route('**/replay', (route) => route.fulfill({ status: 500, body: '' }));
  await page.goto('/#/deliveries');
  await page.getByRole('button', { name: 'Replay' }).click();
  await expect(page.getByRole('alert')).toHaveText('The API answered 500.');
  // Two loads later, the error is still there.
  for (let i = 0; i < 2; i++) await page.waitForResponse('**/v1/deliveries?**');
  await expect(page.getByRole('alert')).toBeVisible();
});

test('Newer goes back one page at a time', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  for (const type of ['page.three', 'page.two', 'page.one']) for (let i = 0; i < 50; i++) await tenant.send(type);
  await page.goto('/#/deliveries');
  const first = page.locator('tbody tr').first();
  for (const [button, type] of [['', 'page.one'], ['Older', 'page.two'], ['Older', 'page.three'], ['Newer', 'page.two'], ['Newer', 'page.one']]) {
    if (button) await page.getByRole('button', { name: button }).click();
    await expect(first).toContainText(type);
  }
});

test('a double click on Replay shows no error', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(BROKEN);
  await tenant.send('order.refunded');
  const answers: number[] = [];
  page.on('response', (r) => r.url().endsWith('/replay') && answers.push(r.status()));
  await page.route('**/replay', async (route) => {
    await new Promise((resolve) => setTimeout(resolve, 200));
    await route.continue();
  });
  await page.goto('/#/deliveries');
  await page.getByRole('button', { name: 'Replay' }).dblclick();
  await expect.poll(() => answers.sort()).toEqual([202, 409]);
  await expect(row(page, 'order.refunded')).toContainText('Waiting');
  await expect(page.getByRole('alert')).toHaveCount(0);
});
