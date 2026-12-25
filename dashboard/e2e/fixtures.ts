import { APIRequestContext, Page, test as base, expect } from '@playwright/test';
import { ADMIN_KEY, RECEIVER_URL } from './settings.mjs';

export { expect };
export const HEALTHY = `${RECEIVER_URL}/hook`;
export const BROKEN = `${RECEIVER_URL}/hook?fail=1`;

/** A tenant of one test. It prepares data with the public API, like a producer does. */
export class Tenant {
  constructor(
    private readonly request: APIRequestContext,
    readonly key: string,
  ) {}

  private async post<T>(path: string, data: object): Promise<T> {
    const response = await this.request.post(path, { data, headers: { Authorization: `Bearer ${this.key}` } });
    expect(response.ok(), `${path}: ${response.status()} ${await response.text()}`).toBe(true);
    return response.json();
  }

  async addEndpoint(url: string, options: { eventTypes?: string[]; maxConcurrency?: number } = {}): Promise<string> {
    return (await this.post<{ endpoint: { id: string } }>('/v1/endpoints', { url, ...options })).endpoint.id;
  }

  async changeEndpoint(id: string, data: object) {
    const response = await this.request.patch(`/v1/endpoints/${id}`, { data, headers: { Authorization: `Bearer ${this.key}` } });
    expect(response.ok()).toBe(true);
    return response.json();
  }

  async send(type: string, payload: unknown = {}): Promise<string> {
    return (await this.post<{ id: string }>('/v1/events', { type, payload })).id;
  }

  /** The text goes out as it is. JSON.stringify changes large numbers. */
  async sendText(body: string): Promise<string> {
    const headers = { Authorization: `Bearer ${this.key}`, 'Content-Type': 'application/json' };
    const response = await this.request.post('/v1/events', { data: Buffer.from(body), headers });
    expect(response.status()).toBe(202);
    return (await response.json()).id;
  }

  /** An endpoint that failed three times: one delivery is dead, one waits, and the endpoint is paused. */
  async addPausedEndpoint(): Promise<string> {
    // One request at a time makes the order of the attempts the same in each run.
    const id = await this.addEndpoint(BROKEN, { eventTypes: ['order.refunded'], maxConcurrency: 1 });
    await this.send('order.refunded');
    await this.send('order.refunded');
    await expect
      .poll(async () => {
        const response = await this.request.get('/v1/endpoints', { headers: { Authorization: `Bearer ${this.key}` } });
        const e = (await response.json()).find((x: { id: string }) => x.id === id);
        return [e.circuit, e.pendingCount, e.deadCount];
      }, { timeout: 15_000 })
      .toEqual(['open', 1, 1]);
    return id;
  }
}

export const test = base.extend<{ tenant: Tenant; signedIn: Page }>({
  tenant: async ({ request }, use) => {
    const response = await request.post('/admin/tenants', { data: { name: 'e2e' }, headers: { 'X-Admin-Key': ADMIN_KEY } });
    expect(response.status()).toBe(201);
    await use(new Tenant(request, (await response.json()).apiKey));
  },
  /** A page that has the key of the tenant already. A script error in the page fails the test. */
  signedIn: async ({ page, tenant }, use) => {
    const errors: string[] = [];
    page.on('pageerror', (e) => errors.push(e.message));
    await page.addInitScript((key) => sessionStorage.setItem('hookline-key', key), tenant.key);
    await use(page);
    expect(errors).toEqual([]);
  },
});

/** The row of a delivery or an endpoint that has this text. */
export const row = (page: Page, text: string | RegExp) => page.locator('tbody tr, .endpoints > li').filter({ hasText: text });
