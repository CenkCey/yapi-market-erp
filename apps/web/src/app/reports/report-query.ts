import { ParamMap, Params } from '@angular/router';
import { ReportGranularity, SalesGroupDimension, ShelfCoverSort, TopVariantSort } from '@yapi/shared-client';
import { addDays, dayDiff, storeToday } from '../core/format';

export type ReportView = 'ozet' | 'urunler' | 'grup' | 'raf';
export const VIEWS: { value: ReportView; label: string }[] = [
  { value: 'ozet', label: 'Satış özeti' },
  { value: 'urunler', label: 'En çok satanlar' },
  { value: 'grup', label: 'Kategori ve marka' },
  { value: 'raf', label: 'Raf yeterliliği' },
];
export const RQP = { view: 'gorunum', from: 'from', to: 'to', gran: 'g', sort: 'sirala', cat: 'kategori', brand: 'marka', dim: 'grup', limit: 'limit', page: 'sayfa' } as const;
export const MAX_RANGE_DAYS = 366;
export const LIMITS = [10, 20, 50, 100] as const;

/** Range as the user sees it: both ends inclusive store dates. The API gets `to` + 1 day. */
export interface Range { from: string; to: string }
export type PresetId = 'today' | '7' | '30' | 'month' | 'lastMonth' | '90' | 'custom';
export const PRESETS: { id: PresetId; label: string }[] = [
  { id: 'today', label: 'Bugün' }, { id: '7', label: 'Son 7 gün' }, { id: '30', label: 'Son 30 gün' }, { id: 'month', label: 'Bu ay' },
  { id: 'lastMonth', label: 'Geçen ay' }, { id: '90', label: 'Son 90 gün' }, { id: 'custom', label: 'Özel' },
];

export function presetRange(id: Exclude<PresetId, 'custom'>, today: string): Range {
  const first = `${today.slice(0, 8)}01`;
  switch (id) {
    case 'today': return { from: today, to: today };
    case '7': return { from: addDays(today, -6), to: today };
    case '30': return { from: addDays(today, -29), to: today };
    case '90': return { from: addDays(today, -89), to: today };
    case 'month': return { from: first, to: today };
    case 'lastMonth': { const end = addDays(first, -1); return { from: `${end.slice(0, 8)}01`, to: end }; }
  }
}
export const DEFAULT_PRESET = '30' as const;
export const defaultRange = (today: string): Range => presetRange(DEFAULT_PRESET, today);

export function presetOf(r: Range, today: string): PresetId {
  const ids = ['today', '7', '30', 'month', 'lastMonth', '90'] as const;
  return ids.find((id) => { const p = presetRange(id, today); return p.from === r.from && p.to === r.to; }) ?? 'custom';
}

/** Local precheck only; the API's VALIDATION_FAILED stays authoritative. */
export function rangeError(from: string, to: string): string | null {
  const n = dayDiff(from, to);
  if (n === null) return 'Geçerli bir tarih girin.';
  if (n < 0) return 'Bitiş tarihi başlangıçtan önce olamaz.';
  if (n + 1 > MAX_RANGE_DAYS) return 'En fazla 366 günlük aralık seçilebilir.';
  return null;
}
export const rangeDays = (r: Range): number => (dayDiff(r.from, r.to) ?? 0) + 1;

/** <= 31 days day, <= 120 days week, else month. */
export function autoGranularity(r: Range): ReportGranularity {
  const n = rangeDays(r);
  return n <= 31 ? 'day' : n <= 120 ? 'week' : 'month';
}

export interface ReportState {
  view: ReportView;
  range: Range;
  granularity: ReportGranularity | null; // null = auto
  sort: TopVariantSort;
  categoryId: number | undefined;
  brandId: number | undefined;
  dimension: SalesGroupDimension;
  limit: number;
  coverSort: ShelfCoverSort;
  page: number;
}

const ID_RE = /^[1-9]\d{0,9}$/;
/** Untrusted URL to state; invalid parts fall back to defaults. Never throws. */
export function parseReportQuery(map: ParamMap, today: string): ReportState {
  const view = (VIEWS.find((v) => v.value === map.get(RQP.view))?.value ?? 'ozet') as ReportView;
  const f = map.get(RQP.from), t = map.get(RQP.to);
  const range = f && t && rangeError(f, t) === null ? { from: f, to: t } : defaultRange(today);
  const g = map.get(RQP.gran);
  const lim = Number(map.get(RQP.limit));
  const id = (k: string) => { const v = map.get(k); return v && ID_RE.test(v) ? Number(v) : undefined; };
  return {
    view, range,
    granularity: g === 'day' || g === 'week' || g === 'month' ? g : null,
    sort: map.get(RQP.sort) === 'ciro' ? '-revenue' : '-quantity',
    categoryId: id(RQP.cat), brandId: id(RQP.brand),
    dimension: map.get(RQP.dim) === 'marka' ? 'brand' : 'category',
    limit: (LIMITS as readonly number[]).includes(lim) ? lim : 20,
    coverSort: COVER_SORT_IN[map.get(RQP.sort) ?? ''] ?? 'daysOfCover',
    page: id(RQP.page) ?? 1,
  };
}

/** Canonical params: defaults are omitted (null clears them from the URL). */
export function toReportParams(s: ReportState, today: string): Params {
  const d = defaultRange(today);
  const custom = s.range.from !== d.from || s.range.to !== d.to;
  return {
    [RQP.view]: s.view === 'ozet' ? null : s.view,
    [RQP.from]: custom ? s.range.from : null,
    [RQP.to]: custom ? s.range.to : null,
    [RQP.gran]: s.view === 'ozet' ? s.granularity : null,
    [RQP.sort]: s.view === 'urunler' ? (s.sort === '-revenue' ? 'ciro' : null) : s.view === 'raf' ? (COVER_SORT_OUT[s.coverSort] ?? null) : null,
    [RQP.cat]: s.view === 'urunler' || s.view === 'raf' ? (s.categoryId ?? null) : null,
    [RQP.brand]: s.view === 'urunler' ? (s.brandId ?? null) : null,
    [RQP.dim]: s.view === 'grup' && s.dimension === 'brand' ? 'marka' : null,
    [RQP.limit]: s.view === 'urunler' && s.limit !== 20 ? s.limit : null,
    [RQP.page]: s.view === 'raf' && s.page > 1 ? s.page : null,
  };
}

export function isCanonicalReport(map: ParamMap, s: ReportState, today: string): boolean {
  const c = toReportParams(s, today);
  return Object.values(RQP).every((name) => {
    const all = map.getAll(name);
    const e = c[name] as string | number | null;
    return e === null ? all.length === 0 : all.length === 1 && all[0] === String(e);
  });
}

/** API range: inclusive end shown to the user becomes the exclusive `to`. */
export const apiRange = (r: Range) => ({ from: r.from, to: addDays(r.to, 1) });

/** Money sum in integer cents (strings only, never floats). */
export function sumMoney(amounts: readonly string[]): string {
  let cents = 0n;
  for (const a of amounts) {
    const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(a);
    if (!m) continue;
    const c = BigInt(m[2]) * 100n + BigInt(((m[3] ?? '') + '00').slice(0, 2));
    cents += m[1] ? -c : c;
  }
  const abs = cents < 0n ? -cents : cents;
  return `${cents < 0n ? '-' : ''}${abs / 100n}.${String(abs % 100n).padStart(2, '0')}`;
}

/** Display-only: "12 B ₺" style compact axis label. */
export function compactMoney(v: number): string {
  if (v >= 1e6) return `${trim(v / 1e6)} Mn ₺`;
  if (v >= 1e3) return `${trim(v / 1e3)} B ₺`;
  return `${trim(v)} ₺`;
}
const trim = (n: number) => new Intl.NumberFormat('tr-TR', { maximumFractionDigits: 1 }).format(n);

/** Rounded axis maximum and 4 equal steps (display only). */
export function niceAxis(max: number): { top: number; ticks: number[] } {
  if (!(max > 0)) return { top: 1, ticks: [0, 0.25, 0.5, 0.75, 1] };
  const raw = max / 4, mag = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 2, 2.5, 5, 10].map((m) => m * mag).find((s) => s >= raw) ?? raw;
  return { top: step * 4, ticks: [0, 1, 2, 3, 4].map((i) => step * i) };
}

/** "%3,2" from the 0..1 cancel rate. */
export const percent = (fraction: number): string => (fraction > 0 && fraction < 0.0005 ? "<%0,1" : `%${new Intl.NumberFormat("tr-TR", { minimumFractionDigits: 1, maximumFractionDigits: 1 }).format(fraction * 100)}`);

const COVER_SORT_IN: Record<string, ShelfCoverSort> = { '-gun': '-daysOfCover', satilan: 'soldQuantity', '-satilan': '-soldQuantity', sku: 'sku', '-sku': '-sku' };
const COVER_SORT_OUT: Record<string, string> = { '-daysOfCover': '-gun', soldQuantity: 'satilan', '-soldQuantity': '-satilan', sku: 'sku', '-sku': '-sku' };
export const SHELF_PAGE_SIZE = 25;

/** D4: danger under 3 days, warn under 7; null cover (nothing sold) has no status. */
export type CoverTone = 'danger' | 'warn' | 'ok' | 'none';
export const coverTone = (days: number | null): CoverTone => (days === null ? 'none' : days < 3 ? 'danger' : days < 7 ? 'warn' : 'ok');

/** Meter scale (display only): logarithmic, full at 90 days, so 7, 30 and 90 days all look different. */
export const COVER_SCALE_DAYS = 90;
const pos = (days: number): number => Math.min(Math.log1p(Math.max(days, 0)) / Math.log1p(COVER_SCALE_DAYS), 1);
export const coverFill = (days: number | null): number => (days === null ? 0 : pos(days));
/** Tick where cover would equal the shelf minimum; dropped when off the scale (> 90 days), no sales or no minimum. */
export function minimumTick(shelfMinimum: string | null, averagePerDay: string | null): number | null {
  const min = Number(shelfMinimum), avg = Number(averagePerDay);
  if (shelfMinimum === null || averagePerDay === null || !(avg > 0) || !(min > 0)) return null;
  return min / avg >= COVER_SCALE_DAYS ? null : pos(min / avg);
}
export const belowMinimum = (onHand: string, min: string | null): boolean => min !== null && Number(onHand) <= Number(min);
