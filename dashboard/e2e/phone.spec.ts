import { BROKEN, HEALTHY, expect, row, test } from './fixtures';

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

test('long names do not make the page wider than the screen', async ({ signedIn: page, tenant }) => {
  const type = 'billing.customer_subscription.' + 'payment_method_updated'.repeat(3);
  await tenant.addEndpoint(HEALTHY + '?' + 'x'.repeat(300), { eventTypes: [type] });
  const id = await tenant.send(type);
  for (const width of [320, 360, 800, 881, 1100]) {
    await page.setViewportSize({ width, height: 740 });
    for (const path of ['deliveries', 'endpoints', `events/${id}`]) {
      await page.goto(`/#/${path}`);
      await expect(page.getByText(type).first()).toBeVisible();
      // The system font is different on each computer. More space between the letters is the same as a wide font.
      await page.addStyleTag({ content: '* { letter-spacing: 0.08em; }' });
      expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), `${path} at ${width}`).toBeLessThanOrEqual(0);
    }
  }
});
