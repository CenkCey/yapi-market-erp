import { Injectable, signal } from '@angular/core';

/** Probe interval and timeout while offline (matches the 5 s API timeout, product decision 2026-11-28). */
export const PROBE_MS = 5000;

/**
 * Server reachability for the whole app (product decision 2026-11-28): any HTTP response means online, a failed or
 * timed-out request means offline. While offline the shell shows a band and write actions are disabled; reading and
 * moving between screens stay possible. Recovery is detected by a cheap unauthenticated probe every 5 s.
 * navigator.onLine is only a hint: with Wi-Fi off and cellular on it stays true although the LAN API is unreachable.
 */
@Injectable({ providedIn: 'root' })
export class ConnectivityService {
  private readonly offlineSignal = signal(false);
  readonly offline = this.offlineSignal.asReadonly();
  private timer: ReturnType<typeof setInterval> | null = null;
  private probeUrl = '';
  private baseFetch: typeof fetch = (...a) => globalThis.fetch(...a);

  constructor() {
    globalThis.addEventListener?.('offline', () => this.markOffline());
    globalThis.addEventListener?.('online', () => void this.probe());
  }

  /** Wraps fetch for the ApiClient; `baseUrl` is the configured API base (empty: no probing). */
  wrapFetch(baseUrl: string, inner: typeof fetch = this.baseFetch): typeof fetch {
    this.baseFetch = inner;
    this.probeUrl = baseUrl ? `${baseUrl}/api/v1/auth/me` : '';
    return async (input, init) => {
      try {
        const res = await inner(input, init);
        this.markOnline();
        return res;
      } catch (e) {
        this.markOffline();
        throw e;
      }
    };
  }

  /** One unauthenticated request; a 401 still proves the server is reachable. */
  async probe(): Promise<void> {
    if (!this.probeUrl) return;
    const ctl = new AbortController();
    const t = setTimeout(() => ctl.abort(), PROBE_MS);
    try {
      await this.baseFetch(this.probeUrl, { method: 'GET', credentials: 'omit', signal: ctl.signal });
      this.markOnline();
    } catch {
      this.markOffline();
    } finally {
      clearTimeout(t);
    }
  }

  private markOffline(): void {
    this.offlineSignal.set(true);
    this.timer ??= setInterval(() => void this.probe(), PROBE_MS);
  }

  private markOnline(): void {
    this.offlineSignal.set(false);
    if (this.timer !== null) {
      clearInterval(this.timer);
      this.timer = null;
    }
  }
}
