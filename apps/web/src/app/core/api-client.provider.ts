import { Injector, Provider } from '@angular/core';
import { ApiClient } from '@yapi/shared-client';
import { SessionService } from './session.service';

export function readCsrfToken(cookie: string = document.cookie): string | undefined {
  for (const part of cookie.split(';')) {
    const [name, ...rest] = part.trim().split('=');
    if (name === '__Host-XSRF-TOKEN') {
      return decodeURIComponent(rest.join('='));
    }
  }
  return undefined;
}

/** Same-origin cookie-channel client; any 401 outside login / me ends the session locally. */
export function provideApiClient(): Provider {
  return {
    provide: ApiClient,
    deps: [Injector],
    useFactory: (injector: Injector) =>
      new ApiClient({
        baseUrl: '',
        credentials: 'same-origin',
        readCsrfToken,
        fetch: async (input, init) => {
          const response = await fetch(input, init);
          const url = String(input);
          if (response.status === 401 && !url.includes('/auth/me') && !url.includes('/auth/login')) {
            injector.get(SessionService).expire();
          }
          if (response.status === 403 && !url.includes('/auth/password') && !url.includes('/auth/logout')) {
            const body = await response.clone().json().catch(() => null);
            if (body?.code === 'PASSWORD_CHANGE_REQUIRED') void injector.get(SessionService).passwordChangeRequired();
          }
          return response;
        },
      }),
  };
}
