import { Injector, Provider } from '@angular/core';
import { Capacitor } from '@capacitor/core';
import { ApiClient } from '@yapi/shared-client';
import { configuredApiBaseUrl } from './api-config';
import { ConnectivityService } from './connectivity';
import { KeychainTokenStore, nativeSecureKv } from './keychain-token-store';
import { MemoryTokenStore } from './memory-token-store';
import { SessionService } from './session.service';

/**
 * Bearer-channel client. Credentials are 'omit' (tokens are explicit). When no valid HTTPS base URL is configured the
 * client is still constructed, but screens must check `configuredApiBaseUrl` and never call it.
 */
export function provideApiClient(): Provider {
  return {
    provide: ApiClient,
    deps: [Injector],
    useFactory: (injector: Injector) =>
      new ApiClient({
        baseUrl: configuredApiBaseUrl ?? '',
        credentials: 'omit',
        fetch: injector.get(ConnectivityService).wrapFetch(configuredApiBaseUrl ?? ''),
        // User decision 2026-11-28: no network means a fast "unreachable" and a cancelled operation; the abort also stops
        // iOS from sending a held request later (ADR-052 amendment).
        timeoutMs: 5000,
        tokenStore: // Browser dev builds have no Keychain (the plugin web fallback would use localStorage): memory only.
        Capacitor.isNativePlatform() ? new KeychainTokenStore(nativeSecureKv()) : new MemoryTokenStore(),
        onSessionExpired: () => injector.get(SessionService).expire(),
      }),
  };
}
