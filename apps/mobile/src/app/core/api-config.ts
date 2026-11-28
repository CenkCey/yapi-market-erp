import { InjectionToken } from '@angular/core';
import { environment } from '../../environments/environment';

/** Returns the normalised base URL (no trailing slash) when it is an absolute https URL, otherwise null. */
export function validApiBaseUrl(value: string): string | null {
  const text = value.trim();
  if (!text) {
    return null;
  }
  try {
    const url = new URL(text);
    if (url.protocol !== 'https:' || !url.hostname) {
      return null;
    }
    return text.replace(/\/+$/, '');
  } catch {
    return null;
  }
}

export const configuredApiBaseUrl: string | null = validApiBaseUrl(environment.apiBaseUrl);

/** Injectable so tests (and future build variants) can supply the validated base URL. */
export const API_BASE_URL = new InjectionToken<string | null>('API_BASE_URL', {
  providedIn: 'root',
  factory: () => configuredApiBaseUrl,
});
