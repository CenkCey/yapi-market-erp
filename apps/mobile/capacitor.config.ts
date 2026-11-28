import type { CapacitorConfig } from '@capacitor/cli';

// iOS/Android native projects are added later (`cap add`); webDir matches the Angular application builder output.
const config: CapacitorConfig = {
  appId: 'com.yapimarket.erp',
  appName: 'Yapı Market ERP',
  webDir: 'dist/yapi-mobile/browser',
  // Native logging off: token-bearing requests must never reach the device log. No CapacitorHttp.
  loggingBehavior: 'none',
};

export default config;
