const TZ = 'Europe/Istanbul';

export const STATUS_LABEL: Record<string, string> = {
  OPEN: 'Açık',
  IN_PROGRESS: 'İşlemde',
  WAITING_ON_CUSTOMER: 'Müşteriden yanıt bekleniyor',
  RESOLVED: 'Çözüldü',
  CLOSED: 'Kapalı',
};
export const STATUS_ICON: Record<string, string> = { OPEN: '○', IN_PROGRESS: '◐', WAITING_ON_CUSTOMER: '…', RESOLVED: '✓', CLOSED: '■' };
export const STATUS_TONE: Record<string, string> = { OPEN: 'open', IN_PROGRESS: 'prog', WAITING_ON_CUSTOMER: 'wait', RESOLVED: 'done', CLOSED: 'closed' };
export const PRIORITY_LABEL: Record<string, string> = { LOW: 'Düşük', NORMAL: 'Normal', HIGH: 'Yüksek' };
export const CATEGORY_LABEL: Record<string, string> = { ERROR: 'Hata bildirimi', QUESTION: 'Soru', REQUEST: 'İstek', OTHER: 'Diğer' };
export const BANNER: Record<string, string> = {
  OPEN: 'Yeni talep. Henüz kimse işleme almadı.',
  IN_PROGRESS: 'İşlemde.',
  WAITING_ON_CUSTOMER: "Müşterinin yanıtı bekleniyor. Müşteri yazarsa talep otomatik 'İşlemde' olur.",
  RESOLVED: 'Çözüldü olarak işaretlendi. Müşteri yazarsa yeniden açılır; kapatmayı müşteri yapar.',
  CLOSED: 'Kapatıldı. Yanıt yazılamaz ve durum değiştirilemez.',
};

export const statusLabel = (s: string | null) => (s ? (STATUS_LABEL[s] ?? s) : '');
export const priorityLabel = (p: string | null) => (p ? (PRIORITY_LABEL[p] ?? p) : '');
/** Shape cue so priority is never colour only; text always follows. */
export const PRIORITY_GLYPH: Record<string, string> = { HIGH: '▲', NORMAL: '', LOW: '▽' };
export const categoryLabel = (c: string) => CATEGORY_LABEL[c] ?? c;

/** Who holds the ball in the admin view; null for CLOSED and unknown values. */
export function ball(status: string): 'Destek' | 'Müşteri' | null {
  if (status === 'OPEN' || status === 'IN_PROGRESS') return 'Destek';
  if (status === 'WAITING_ON_CUSTOMER' || status === 'RESOLVED') return 'Müşteri';
  return null;
}

export const fmtDateTime = (iso: string) =>
  new Date(iso).toLocaleString('tr-TR', { timeZone: TZ, day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
export const fmtTime = (iso: string) => new Date(iso).toLocaleTimeString('tr-TR', { timeZone: TZ, hour: '2-digit', minute: '2-digit' });

export function relative(iso: string, now = Date.now()): string {
  const s = Math.max(0, Math.floor((now - new Date(iso).getTime()) / 1000));
  if (s < 60) return 'şimdi';
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} dk`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h} sa`;
  return `${Math.floor(h / 24)} gün`;
}

export function waitText(seconds: number | null): string {
  const n = seconds ?? 60;
  return n < 120 ? `${n} saniye` : `${Math.ceil(n / 60)} dakika`;
}

/** Allow-list for the `donus` query: a path under /talepler only, no query, no host. */
export function safeReturn(v: string | null | undefined): string | null {
  if (!v || !v.startsWith('/talepler') || v.startsWith('//') || /[?#\\]/.test(v)) return null;
  return v;
}
