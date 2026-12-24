import { defineConfig, devices } from '@playwright/test';
import { API_URL } from './e2e/settings.mjs';

export default defineConfig({
  testDir: 'e2e',
  // Each test makes its own tenant, so the tests can run at the same time on one system.
  fullyParallel: true,
  forbidOnly: !!process.env['CI'],
  // No retries: a test that fails sometimes shows a problem.
  retries: 0,
  reporter: process.env['CI'] ? [['list'], ['html', { open: 'never' }]] : 'list',
  use: { ...devices['Desktop Chrome'], baseURL: API_URL, trace: 'retain-on-failure' },
  webServer: {
    command: 'node e2e/system.mjs',
    url: `${API_URL}/health`,
    reuseExistingServer: false,
    stdout: 'ignore',
    stderr: 'pipe',
    gracefulShutdown: { signal: 'SIGTERM', timeout: 10_000 },
  },
});
