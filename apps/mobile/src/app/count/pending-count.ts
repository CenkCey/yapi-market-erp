import { Injectable, inject } from '@angular/core';
import { COUNT_LOCATIONS, CountLocationCode, STOCK_COUNT_REASONS, StockCountReason } from '@yapi/shared-client';
import { PENDING_KV, PENDING_RECEIVE_TTL_MS } from '../receive/pending-receive';

/** ADR-052 pattern (S6) for createStockCount: one record per user, written BEFORE the POST. No secret inside, so Capacitor Preferences. */
export interface PendingCount {
  v: 1;
  userId: string;
  key: string;
  /** The exact line that is resent (canonical quantity, trimmed note) so the body never changes. */
  line: { variantId: number; location: CountLocationCode; countedQuantity: string; reason: StockCountReason; note?: string };
  /** Display only. */
  sku: string;
  createdAt: number;
}

const STORAGE_KEY = 'yapi.pendingCount.v1';

/** One pending count per user (the screen blocks a second one while an outcome is unknown). Writes are serialized; other users' records are kept, never offered. */
@Injectable({ providedIn: 'root' })
export class PendingCountStore {
  private readonly kv = inject(PENDING_KV);
  private chain: Promise<unknown> = Promise.resolve();

  private async read(): Promise<PendingCount[]> {
    const raw = (await this.kv.get(STORAGE_KEY)) ?? '[]';
    let all: unknown;
    try {
      all = JSON.parse(raw);
    } catch {
      all = null;
    }
    if (!Array.isArray(all)) {
      // Unreadable value: keep a copy before any later put() overwrites it, so nothing is destroyed silently.
      await this.kv.set(STORAGE_KEY + '.corrupt', raw).catch(() => undefined);
      return [];
    }
    const list = all;
    const now = Date.now();
    const valid = list.filter(
      (r): r is PendingCount =>
        !!r && r.v === 1 && typeof r.userId === 'string' && typeof r.key === 'string' && typeof r.sku === 'string' && typeof r.createdAt === 'number' && now - r.createdAt < PENDING_RECEIVE_TTL_MS &&
        !!r.line && Number.isSafeInteger(r.line.variantId) && typeof r.line.countedQuantity === 'string' &&
        (COUNT_LOCATIONS as readonly unknown[]).includes(r.line.location) && (STOCK_COUNT_REASONS as readonly unknown[]).includes(r.line.reason) && (r.line.note === undefined || typeof r.line.note === 'string'),
    );
    if (valid.length !== list.length) await this.kv.set(STORAGE_KEY, JSON.stringify(valid)).catch(() => undefined);
    return valid;
  }

  private serial<T>(fn: () => Promise<T>): Promise<T> {
    const run = this.chain.then(fn, fn);
    this.chain = run.catch(() => undefined);
    return run;
  }

  async get(userId: string | undefined): Promise<PendingCount | null> {
    return userId ? this.serial(async () => (await this.read()).find((r) => r.userId === userId) ?? null) : null;
  }

  /** Resolves only once durably written; callers await it BEFORE sending. */
  put(rec: PendingCount): Promise<void> {
    return this.serial(async () => {
      const rest = (await this.read()).filter((r) => r.userId !== rec.userId);
      await this.kv.set(STORAGE_KEY, JSON.stringify([...rest, rec]));
    });
  }

  remove(userId: string): Promise<void> {
    return this.serial(async () => {
      await this.kv.set(STORAGE_KEY, JSON.stringify((await this.read()).filter((r) => r.userId !== userId)));
    });
  }
}
