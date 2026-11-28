import { KeychainAccess, SecureStorage } from '@aparajita/capacitor-secure-storage';
import type { StoredTokens, TokenStore } from '@yapi/shared-client';

/** The slice of the secure-storage plugin we use (lets tests inject a fake). */
export interface SecureKv {
  get(key: string): Promise<unknown>;
  set(key: string, value: string): Promise<void>;
  remove(key: string): Promise<unknown>;
}

const KEY = 'session';
const INSTALL_FLAG = 'yapi.installed';
const EPOCH = new Date(0).toISOString();

/** Native Keychain-backed kv: this-device-only, no iCloud sync, prefixed (ADR-052). */
export async function nativeSecureKv(): Promise<SecureKv> {
  await SecureStorage.setKeyPrefix('yapi_');
  await SecureStorage.setSynchronize(false);
  return {
    get: (key) => SecureStorage.get(key, false, false),
    set: (key, value) => SecureStorage.set(key, value, false, false, KeychainAccess.whenUnlockedThisDeviceOnly),
    remove: (key) => SecureStorage.remove(key, false),
  };
}

/**
 * ADR-052: Keychain holds only the refresh token; the access token lives in memory. Cold start returns an access token
 * that is already expired so the client refreshes first. A Keychain write failure keeps the tokens in memory. Nothing is
 * ever logged.
 */
export class KeychainTokenStore implements TokenStore {
  private memory: StoredTokens | null = null;
  private coldDone = false;
  private cold: Promise<void> | null = null;
  private ready: Promise<void> | null = null;

  constructor(
    private readonly kv: SecureKv | Promise<SecureKv>,
    private readonly flags: Pick<Storage, 'getItem' | 'setItem'> = localStorage,
    private readonly now: () => number = () => Date.now(),
  ) {}

  /** First launch after reinstall: iOS keeps Keychain items across uninstall, so wipe once (flag lives in app storage). */
  private init(): Promise<void> {
    this.ready ??= (async () => {
      if (this.flags.getItem(INSTALL_FLAG)) {
        return;
      }
      try {
        await (await this.kv).remove(KEY);
        this.flags.setItem(INSTALL_FLAG, '1'); // only after a successful wipe: a failed wipe retries next launch
      } catch {
        // Keychain unavailable
      }
    })();
    return this.ready;
  }

  async load(): Promise<StoredTokens | null> {
    await this.init();
    if (!this.memory && !this.coldDone) {
      this.cold ??= this.readCold().finally(() => (this.cold = null)); // concurrent loads share one read
      await this.cold;
    }
    return this.memory ? { ...this.memory } : null;
  }

  /** A read failure is not cached: coldDone stays false so the next load() retries. */
  private async readCold(): Promise<void> {
    try {
      const raw = await (await this.kv).get(KEY);
      if (raw == null) {
        this.coldDone = true;
        return;
      }
      const saved = typeof raw === 'string' ? JSON.parse(raw) : (raw as Record<string, unknown>);
      const refreshToken = saved?.['refreshToken'];
      const expiresAt = saved?.['refreshTokenExpiresAt'];
      if (typeof refreshToken !== 'string' || typeof expiresAt !== 'string' || Date.parse(expiresAt) <= this.now()) {
        await this.removeQuietly();
      } else if (!this.memory) {
        this.memory = { accessToken: '', accessTokenExpiresAt: EPOCH, refreshToken, refreshTokenExpiresAt: expiresAt };
      }
      this.coldDone = true;
    } catch {
      // transient: leave coldDone false
    }
  }

  async save(tokens: StoredTokens | null): Promise<void> {
    await this.init();
    this.coldDone = true;
    this.memory = tokens ? { ...tokens } : null;
    if (!tokens) {
      await this.removeQuietly();
      return;
    }
    try {
      await (await this.kv).set(
        KEY,
        JSON.stringify({ refreshToken: tokens.refreshToken, refreshTokenExpiresAt: tokens.refreshTokenExpiresAt }),
      );
    } catch {
      await this.removeQuietly(); // never leave a stale (already rotated) refresh token behind
    }
  }

  private async removeQuietly(): Promise<void> {
    try {
      await (await this.kv).remove(KEY);
    } catch {
      // best effort
    }
  }
}
