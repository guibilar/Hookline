import { BROKEN, expect, row, test } from './fixtures';

test.use({ viewport: { width: 360, height: 740 } });

test('on a phone, the status and the actions are inside the screen', async ({ signedIn: page, tenant }) => {
  await tenant.addPausedEndpoint();
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);

  await page.goto('/#/deliveries?status=dead');
  const delivery = row(page, 'order.refunded');
  await expect(delivery.getByText('Dead')).toBeInViewport({ ratio: 1 });
  await expect(delivery.getByRole('button', { name: 'Replay' })).toBeInViewport({ ratio: 1 });
  expect(await overflow()).toBeLessThanOrEqual(0);
  const eventLink = await delivery.getByRole('link').getAttribute('href');

  await page.goto('/#/endpoints');
  await expect(row(page, BROKEN).getByText('Paused')).toBeInViewport({ ratio: 1 });
  for (const name of ['Edit', 'New secret', 'Disable', 'Replay dead'])
    await expect(page.getByRole('button', { name, exact: true })).toBeInViewport({ ratio: 1 });
  expect(await overflow()).toBeLessThanOrEqual(0);

  await page.goto(`/${eventLink}`);
  await expect(page.getByRole('heading', { name: 'order.refunded' })).toBeVisible();
  await expect(page.locator('section')).toBeVisible();
  expect(await overflow()).toBeLessThanOrEqual(0);
});
