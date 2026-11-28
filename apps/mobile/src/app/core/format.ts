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

const toMilli = (q: string): number | null => {
  const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(q.trim());
  return m ? (m[1] ? -1 : 1) * (Number(m[2]) * 1000 + Number((m[3] ?? '').padEnd(3, '0').slice(0, 3))) : null;
};

/** Compares canonical quantity strings by thousandths (no float math on fractions); null when unparseable. */
export function compareQty(a: string, b: string): number | null {
  const x = toMilli(a);
  const y = toMilli(b);
  return x === null || y === null ? null : Math.sign(x - y);
}

export const isZeroQty = (q: string): boolean => compareQty(q, '0') === 0;

/** "12.000" -> "12"; fractional units keep significant decimals with a comma ("12.500" -> "12,5"). */
export function formatQty(q: string, allowsFraction: boolean): string {
  const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(q.trim());
  if (!m) {
    return q;
  }
  const frac = allowsFraction ? (m[3] ?? '').replace(/0+$/, '') : '';
  return `${m[1]}${m[2].replace(/\B(?=(\d{3})+(?!\d))/g, '.')}${frac ? ',' + frac : ''}`;
}

/** ISO timestamp to human Turkish local time: "bugün 16:31", "dün 17:48", "19 Kas 17:26" (design section 7). */
export function formatDateTime(iso: string, now = new Date()): string {
  const d = new Date(iso);
  if (isNaN(d.getTime())) return iso;
  const hm = d.toLocaleTimeString('tr-TR', { hour: '2-digit', minute: '2-digit', hour12: false });
  const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
  if (d.toDateString() === now.toDateString()) return `bugün ${hm}`;
  if (d.toDateString() === yesterday.toDateString()) return `dün ${hm}`;
  return `${d.toLocaleDateString('tr-TR', { day: 'numeric', month: 'short' })} ${hm}`;
}

/** "4 dk önce" style age (home rows, support lists). */
export function relativeSince(iso: string, now: number): string {
  const min = Math.floor((now - Date.parse(iso)) / 60000);
  if (Number.isNaN(min) || min < 1) return 'şimdi';
  if (min < 60) return `${min} dk önce`;
  if (min < 1440) return `${Math.floor(min / 60)} sa önce`;
  return `${Math.floor(min / 1440)} gün önce`;
}
