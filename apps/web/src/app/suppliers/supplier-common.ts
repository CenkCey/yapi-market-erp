import { ApiClient, Supplier, SupplierRequest, SupplierSort, SupplierSummary } from '@yapi/shared-client';
import { CatalogFailure, describeCatalogFailure } from '../catalog/catalog-common';

export const MAX_MAPPED = 50;

/** Case, diacritic and Turkish dotless-i insensitive key for client-side search. */
export function searchKey(text: string | null | undefined): string {
  return (text ?? '')
    .replace(/İ/g, 'i')
    .replace(/I/g, 'i')
    .replace(/ı/g, 'i')
    .toLocaleLowerCase('tr')
    .normalize('NFD')
    .replace(/[̀-ͯ]/g, '')
    .replace(/ı/g, 'i');
}

export function matchesSupplier(s: Supplier, query: string): boolean {
  const q = searchKey(query.trim());
  if (!q) return true;
  return [s.name, s.code, s.contactName, s.phone, s.email].some((v) => searchKey(v).includes(q));
}

/** Blank optional values are sent as null (contract). */
export function toSupplierRequest(f: { code: string; name: string; contactName: string; phone: string; email: string; address: string }): SupplierRequest {
  const opt = (v: string) => (v.trim() === '' ? null : v.trim());
  return { code: f.code.trim(), name: f.name.trim(), contactName: opt(f.contactName), phone: opt(f.phone), email: opt(f.email), address: opt(f.address) };
}

/** URL sort token to contract sort. */
export const SORT_PARAMS: Record<string, SupplierSort> = { kod: 'code', '-kod': '-code', ad: 'name', '-ad': '-name' };
export const SORT_LABELS: [string, string][] = [['kod', 'Kod A-Z'], ['-kod', 'Kod Z-A'], ['ad', 'Ad A-Z'], ['-ad', 'Ad Z-A']];

export function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean);
  return ((parts[0]?.[0] ?? '?') + (parts.length > 1 ? parts[1][0] : '')).toLocaleUpperCase('tr');
}

export const tint = (supplierId: number): string => 'tint-' + (Math.abs(supplierId) % 6);

/** All pages of a supplier list (pageSize 100; a hardware store has tens). */
export async function loadAllSuppliers(api: ApiClient, isActive: boolean | undefined, sort: SupplierSort): Promise<Supplier[]> {
  const items: Supplier[] = [];
  for (let page = 1; page <= 50; page++) {
    const r = await api.listSuppliers({ page, pageSize: 100, sort, ...(isActive === undefined ? {} : { isActive }) });
    items.push(...r.items);
    if (r.items.length === 0 || items.length >= r.totalCount) break;
  }
  return items;
}

/** Supplier-specific wording on top of the catalog failure mapper. */
export function describeSupplierFailure(error: unknown): CatalogFailure {
  const f = describeCatalogFailure(error);
  if (f.conflict === 'duplicate') return { ...f, message: 'Bu kod başka bir tedarikçide kullanılıyor. Farklı bir kod yazın.' };
  if (f.conflict === 'stale') return { ...f, message: 'Tedarikçi siz düzenlerken değişti.' };
  if (f.kind === 'busy') return { ...f, message: 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.' };
  if (f.kind === 'network') return { ...f, message: 'Bağlantı koptu. Kaydın yapılıp yapılmadığı belli değil; listeyi kontrol edin.' };
  return f;
}

// ---- Variant mapping draft ----

export interface MapRow {
  supplier: SupplierSummary;
  isNew: boolean;
  removed: boolean;
}

export interface MapPayloadItem {
  supplierId: number;
  isDefault: boolean;
}

export function payloadOf(rows: readonly MapRow[], defaultId: number | null): MapPayloadItem[] {
  return rows.filter((r) => !r.removed).map((r) => ({ supplierId: r.supplier.supplierId, isDefault: r.supplier.supplierId === defaultId }));
}

/** Order-insensitive signature of a payload, for the dirty check. */
export function payloadKey(p: readonly MapPayloadItem[]): string {
  return JSON.stringify([...p].sort((a, b) => a.supplierId - b.supplierId));
}

export interface DraftIntent {
  added: SupplierSummary[];
  removedIds: number[];
  /** The new default when it differs from the base, else undefined. */
  defaultId: number | null | undefined;
}

export function intentOf(baseRows: readonly MapRow[], baseDefault: number | null, rows: readonly MapRow[], defaultId: number | null): DraftIntent {
  const baseIds = new Set(baseRows.map((r) => r.supplier.supplierId));
  const added = rows.filter((r) => !r.removed && !baseIds.has(r.supplier.supplierId)).map((r) => r.supplier);
  const removedIds = rows.filter((r) => r.removed && baseIds.has(r.supplier.supplierId)).map((r) => r.supplier.supplierId);
  const effectiveDefault = rows.some((r) => !r.removed && r.supplier.supplierId === defaultId) ? defaultId : null;
  return { added, removedIds, defaultId: effectiveDefault === baseDefault ? undefined : effectiveDefault };
}

/** Re-applies a draft over a fresh server list (stale flow). Never saves; the user presses Kaydet. */
export function reapply(fresh: readonly MapRow[], freshDefault: number | null, intent: DraftIntent): { rows: MapRow[]; defaultId: number | null; skipped: string[] } {
  const rows = fresh.map((r) => ({ ...r }));
  const skipped: string[] = [];
  for (const s of intent.added) {
    if (rows.some((r) => r.supplier.supplierId === s.supplierId)) continue;
    if (!s.isActive) skipped.push(`${s.name} eklenemedi: pasif.`);
    else rows.push({ supplier: s, isNew: true, removed: false });
  }
  for (const id of intent.removedIds) {
    const row = rows.find((r) => r.supplier.supplierId === id);
    if (row) row.removed = true;
  }
  let defaultId = freshDefault;
  if (intent.defaultId !== undefined) defaultId = intent.defaultId;
  if (!rows.some((r) => !r.removed && r.supplier.supplierId === defaultId)) defaultId = null;
  return { rows, defaultId, skipped };
}

export function describeIntent(intent: DraftIntent, nameOf: (id: number) => string): string {
  const parts = [
    ...intent.added.map((s) => `+ ${s.name} eklendi`),
    ...intent.removedIds.map((id) => `- ${nameOf(id)} kaldırıldı`),
    ...(intent.defaultId === undefined ? [] : [`Varsayılan: ${intent.defaultId === null ? 'yok' : nameOf(intent.defaultId)}`]),
  ];
  return parts.join(' · ');
}
