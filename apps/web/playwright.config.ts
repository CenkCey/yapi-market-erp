import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: 'e2e',
  workers: 1,
  use: { baseURL: 'http://localhost:4200', channel: 'chrome', viewport: { width: 1280, height: 800 } },
});
