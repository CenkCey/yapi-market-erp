import { Injectable, InjectionToken, inject } from '@angular/core';
import { Preferences } from '@capacitor/preferences';

/** ADR-052 S6: one record per shipment, written BEFORE the POST. No secret inside, so Capacitor Preferences (not Keychain, not localStorage). */
export interface PendingReceive {
  v: 1;
  userId: string;
  shipmentId: number;
  key: string;
  /** Canonical quantity ("8.000") so the same body is resent. */
  receivedQuantity: string;
  ifMatch: string;
  createdAt: number;
}

export const PENDING_RECEIVE_TTL_MS = 24 * 60 * 60 * 1000;
const STORAGE_KEY = 'yapi.pendingReceive.v1';

/** Minimal key-value slice of @capacitor/preferences (native UserDefaults; WKWebView localStorage can be purged). Injectable for tests. */
export interface PendingKv {
  get(key: string): Promise<string | null>;
  set(key: string, value: string): Promise<void>;
}
export const PENDING_KV = new InjectionToken<PendingKv>('PENDING_KV', {
  providedIn: 'root',
  factory: () => ({
    get: async (key) => (await Preferences.get({ key })).value,
    set: (key, value) => Preferences.set({ key, value }),
  }),
});

/**
 * Async store; writes are serialized so read-modify-write never loses a record. Other users' records are kept but never
 * offered. Reinstall wipes the app's preferences, so nothing extra is needed for "reinstall wipe".
 */
@Injectable({ providedIn: 'root' })
export class PendingReceiveStore {
  private readonly kv = inject(PENDING_KV);
  private chain: Promise<unknown> = Promise.resolve();

  private async read(): Promise<PendingReceive[]> {
    let all: unknown;
    try {
      all = JSON.parse((await this.kv.get(STORAGE_KEY)) ?? '[]');
    } catch {
      return [];
    }
    const list = Array.isArray(all) ? all : [];
    const now = Date.now();
    const valid = list.filter(
      (r): r is PendingReceive => !!r && r.v === 1 && typeof r.userId === 'string' && Number.isSafeInteger(r.shipmentId) && typeof r.key === 'string' && typeof r.receivedQuantity === 'string' && typeof r.ifMatch === 'string' && typeof r.createdAt === 'number' && now - r.createdAt < PENDING_RECEIVE_TTL_MS,
    );
    if (valid.length !== list.length) await this.kv.set(STORAGE_KEY, JSON.stringify(valid)).catch(() => undefined);
    return valid;
  }

  /** Runs `fn` after all earlier operations; a rejection does not poison the chain but is returned to the caller. */
  private serial<T>(fn: () => Promise<T>): Promise<T> {
    const run = this.chain.then(fn, fn);
    this.chain = run.catch(() => undefined);
    return run;
  }

  async forUser(userId: string | undefined): Promise<PendingReceive[]> {
    return userId ? this.serial(async () => (await this.read()).filter((r) => r.userId === userId)) : [];
  }

  async get(userId: string | undefined, shipmentId: number): Promise<PendingReceive | null> {
    return (await this.forUser(userId)).find((r) => r.shipmentId === shipmentId) ?? null;
  }

  /** Resolves only once the record is durably written; the caller must await it BEFORE sending. Rejects when the write fails. */
  put(rec: PendingReceive): Promise<void> {
    return this.serial(async () => {
      const rest = (await this.read()).filter((r) => !(r.shipmentId === rec.shipmentId && r.userId === rec.userId));
      await this.kv.set(STORAGE_KEY, JSON.stringify([...rest, rec]));
    });
  }

  remove(userId: string, shipmentId: number): Promise<void> {
    return this.serial(async () => {
      const rest = (await this.read()).filter((r) => !(r.shipmentId === shipmentId && r.userId === userId));
      await this.kv.set(STORAGE_KEY, JSON.stringify(rest));
    });
  }
}
