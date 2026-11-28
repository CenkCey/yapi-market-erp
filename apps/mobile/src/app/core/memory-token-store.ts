import type { StoredTokens, TokenStore } from '@yapi/shared-client';

/** In-memory TokenStore for browser dev builds and tests only (the shipped app uses KeychainTokenStore). */
export class MemoryTokenStore implements TokenStore {
  private tokens: StoredTokens | null = null;

  async load(): Promise<StoredTokens | null> {
    return this.tokens ? { ...this.tokens } : null;
  }

  async save(tokens: StoredTokens | null): Promise<void> {
    this.tokens = tokens ? { ...tokens } : null;
  }
}
