import { BROKEN, HEALTHY, expect, test } from './fixtures';

test('the event page shows each attempt, and can send the event again', async ({ signedIn: page, tenant }) => {
  await tenant.addEndpoint(HEALTHY);
  await tenant.addEndpoint(BROKEN);
  const id = await tenant.send('order.paid', { orderId: 42 });
  await page.goto('/#/deliveries?status=dead');
  await page.getByRole('link', { name: 'order.paid' }).click();
  await expect(page).toHaveURL(new RegExp(`/events/${id}$`));

  const healthy = page.locator('section').filter({ hasText: 'Delivered' });
  const broken = page.locator('section').filter({ hasText: 'Dead' });
  await expect(healthy.locator('li')).toHaveCount(1);
  await expect(broken.locator('li')).toHaveText([/^1\s*HTTP 503/, /^2\s*HTTP 503/]);
  await expect(page.locator('pre')).toContainText('"orderId": 42');
  await expect(page.getByText(id)).toBeVisible();

  // The receiver knows the event ID already, so it answers "duplicate".
  await healthy.getByRole('button', { name: 'Send again' }).click();
  await expect(healthy.locator('li')).toHaveCount(2);
  await expect(healthy.locator('li').last()).toContainText('duplicate');

  await page.getByRole('button', { name: 'Back' }).click();
  await expect(page).toHaveURL(/deliveries\?status=dead$/);
});

test('an unknown event shows a clear message', async ({ signedIn: page }) => {
  await page.goto('/#/events/00000000-0000-0000-0000-000000000000');
  await expect(page.getByRole('alert')).toHaveText('This event does not exist.');
});
