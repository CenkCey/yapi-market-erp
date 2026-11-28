/** Formats a canonical MoneyAmount string ("245.50") as TRY ("245,50 ₺") using string operations only (never floats). */
export function formatTry(amount: string): string {
  const match = /^(-?)(\d+)(?:\.(\d+))?$/.exec(amount.trim());
  if (!match) {
    return amount;
  }
  const sign = match[1];
  const integer = match[2];
  const fraction = match[3] ?? '';
  const grouped = integer.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
  const decimals = (fraction + '00').slice(0, Math.max(2, fraction.length));
  return `${sign}${grouped},${decimals} ₺`;
}

const DATE_TIME = new Intl.DateTimeFormat('tr-TR', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
const TIME = new Intl.DateTimeFormat('tr-TR', { hour: '2-digit', minute: '2-digit' });

/** UTC instant string to the browser's local "7 Kas 2026 09:12"; unparseable input is returned unchanged. */
export function formatDateTime(iso: string | null | undefined): string {
  const date = iso ? new Date(iso) : null;
  return date && !Number.isNaN(date.getTime()) ? DATE_TIME.format(date) : (iso ?? '');
}

/** Local "14:02". */
export function formatTime(date: Date): string {
  return TIME.format(date);
}

/** Store day (Europe/Istanbul) as yyyy-MM-dd; shared by the dashboard and the PO shipment strip. */
export function storeToday(now: Date = new Date()): string {
  return new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Istanbul', year: 'numeric', month: '2-digit', day: '2-digit' }).format(now);
}

const DAY_MS = 86_400_000;
const dateOnlyMs = (s: string): number | null => {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s);
  if (!m) return null;
  const t = Date.UTC(+m[1], +m[2] - 1, +m[3]);
  return new Date(t).toISOString().slice(0, 10) === s ? t : null; // rejects 2026-02-31
};
/** Whole days from a to b for yyyy-MM-dd values (never via local Date parsing); null when either is not a real date. */
export function dayDiff(a: string, b: string): number | null {
  const x = dateOnlyMs(a), y = dateOnlyMs(b);
  return x === null || y === null ? null : Math.round((y - x) / DAY_MS);
}
/** yyyy-MM-dd shifted by whole days. */
export function addDays(s: string, n: number): string {
  const t = dateOnlyMs(s);
  return t === null ? s : new Date(t + n * DAY_MS).toISOString().slice(0, 10);
}
const DATE_ONLY = new Intl.DateTimeFormat('tr-TR', { timeZone: 'UTC', day: 'numeric', month: 'short', year: 'numeric', weekday: 'short' });
const DATE_SHORT = new Intl.DateTimeFormat('tr-TR', { timeZone: 'UTC', day: 'numeric', month: 'short' });
/** "3 Ara 2026 Per"; withYear=false gives "3 Ara". */
export function formatDateOnly(s: string, withYear = true): string {
  const t = dateOnlyMs(s);
  return t === null ? s : (withYear ? DATE_ONLY : DATE_SHORT).format(new Date(t));
}

/** "az önce", "5 dk önce", "3 saat önce", "2 gün önce" from a UTC instant; display only. Unparseable input is returned unchanged. */
export function relativeAge(iso: string, now: Date = new Date()): string {
  const t = new Date(iso).getTime();
  if (Number.isNaN(t)) return iso;
  const min = Math.floor((now.getTime() - t) / 60_000);
  if (min < 1) return 'az önce';
  if (min < 60) return `${min} dk önce`;
  if (min < 1440) return `${Math.floor(min / 60)} saat önce`;
  return `${Math.floor(min / 1440)} gün önce`;
}
