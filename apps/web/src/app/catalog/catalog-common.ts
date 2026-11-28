import { ApiClient, ApiError, ListOptionsQuery, Page, Shelf } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';

export type Conflict = 'duplicate' | 'stale' | 'inUse' | null;
export interface CatalogFailure extends Failure {
  conflict: Conflict;
}

/** Catalog-write specific 409/428 codes first, everything else through the shared mapper. */
export function describeCatalogFailure(error: unknown): CatalogFailure {
  if (error instanceof ApiError) {
    const base = { kind: 'other' as const, fieldErrors: error.fieldErrors };
    if (error.code === 'DUPLICATE_VALUE') {
      return { ...base, conflict: 'duplicate', message: 'Bu değer zaten kayıtlı. Farklı bir değer girin.' };
    }
    if (error.code === 'IN_USE') {
      return { ...base, conflict: 'inUse', message: 'Bu değişiklik mevcut kayıtlarla çakışıyor (hareket veya açık belge var). Değişiklik yapılamadı.' };
    }
    if (error.code === 'STALE_VERSION' || error.code === 'PRECONDITION_REQUIRED' || error.status === 428) {
      return { ...base, conflict: 'stale', message: 'Kayıt başka biri tarafından değiştirilmiş olabilir. Güncel hali yükleyin, ardından tekrar deneyin.' };
    }
  }
  return { ...describeFailure(error), conflict: null };
}

/** The API keys body errors by plain member name (`sku`, `salesPrice`); also tolerate `request.salesPrice`, `Name[0]` and PascalCase. */
export function fieldMessage(errors: Record<string, string[]>, name: string): string | null {
  const last = (k: string) => (k.split('.').pop() ?? k).replace(/\[\d*\]$/, '').toLowerCase();
  const key = Object.keys(errors).find((k) => last(k) === name.toLowerCase());
  return key ? (errors[key][0] ?? null) : null;
}

const OPTION_PAGE_SIZE = 100;
const OPTION_MAX_PAGES = 50;

export async function loadAllOptions<T>(fetchPage: (query: ListOptionsQuery) => Promise<Page<T>>): Promise<T[]> {
  const items: T[] = [];
  for (let page = 1; page <= OPTION_MAX_PAGES; page++) {
    const result = await fetchPage({ page, pageSize: OPTION_PAGE_SIZE, sort: 'name' });
    items.push(...result.items);
    if (result.items.length === 0 || items.length >= result.totalCount) break;
  }
  return items;
}

/** Local precheck only (server is authoritative): digits with at most 2 decimals, greater than zero. Returns the canonical string or null. */
export function normalizeMoney(input: string): string | null {
  const text = input.trim().replace(',', '.');
  if (!/^\d+(\.\d{1,2})?$/.test(text) || !/[1-9]/.test(text)) return null;
  const [whole, frac = ''] = text.split('.');
  return `${whole}.${frac.padEnd(2, '0')}`;
}

/** All shelves (active and inactive), by code. */
export async function loadAllShelves(api: ApiClient): Promise<Shelf[]> {
  const items: Shelf[] = [];
  for (let page = 1; page <= OPTION_MAX_PAGES; page++) {
    const result = await api.listShelves({ page, pageSize: OPTION_PAGE_SIZE, sort: 'code' });
    items.push(...result.items);
    if (result.items.length === 0 || items.length >= result.totalCount) break;
  }
  return items;
}

/** Local precheck only: non-negative, at most 3 decimals; integral units reject any fraction. Returns canonical "12.500", or null when invalid. String operations only. */
export function normalizeQuantity(input: string, allowsFraction: boolean): string | null {
  const text = input.trim().replace(',', '.');
  if (!/^\d+(\.\d{1,3})?$/.test(text)) return null;
  const [whole, frac = ''] = text.split('.');
  const padded = frac.padEnd(3, '0');
  if (!allowsFraction && /[1-9]/.test(padded)) return null;
  return `${whole}.${padded}`;
}

/** "10.000" to "10", "2.500" to "2.5" for editing. */
export function trimQuantity(q: string): string {
  return q.includes('.') ? q.replace(/\.?0+$/, '') : q;
}
