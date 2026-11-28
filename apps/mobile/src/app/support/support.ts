import { ApiError, NetworkError, SupportCategory, SupportEvent, SupportPriority, SupportStatus } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import type { IconName } from '../shared/icon';

import { version } from '../../../package.json';

/** `version` of apps/mobile/package.json at build time; sent as `appVersion` (technical context only, never user data). */
export const APP_VERSION: string = version;

export const CATEGORIES: readonly { value: SupportCategory; label: string }[] = [
  { value: 'ERROR', label: 'Hata bildirimi' },
  { value: 'QUESTION', label: 'Soru' },
  { value: 'REQUEST', label: 'İstek / öneri' },
  { value: 'OTHER', label: 'Diğer' },
];
export const PRIORITIES: readonly { value: SupportPriority; label: string }[] = [
  { value: 'LOW', label: 'Düşük' },
  { value: 'NORMAL', label: 'Normal' },
  { value: 'HIGH', label: 'Yüksek' },
];
export const STATUS_FILTERS: readonly { value: SupportStatus | ''; label: string }[] = [
  { value: '', label: 'Tümü' },
  { value: 'OPEN', label: 'Açık' },
  { value: 'IN_PROGRESS', label: 'İşlemde' },
  { value: 'WAITING_ON_CUSTOMER', label: 'Yanıtınız bekleniyor' },
  { value: 'RESOLVED', label: 'Çözüldü' },
  { value: 'CLOSED', label: 'Kapalı' },
];

export const categoryText = (c: string): string => CATEGORIES.find((x) => x.value === c)?.label ?? 'Diğer';
export const statusText = (s: string, own = true): string =>
  s === 'WAITING_ON_CUSTOMER' && !own ? 'Talep sahibi bekleniyor' : (STATUS_FILTERS.find((x) => x.value === s)?.label ?? s);

const TONE: Record<string, [string, IconName]> = {
  OPEN: ['off', 'info'],
  IN_PROGRESS: ['info', 'refresh'],
  WAITING_ON_CUSTOMER: ['warn', 'warn'],
  RESOLVED: ['ok', 'check'],
  CLOSED: ['off', 'lock'],
};
export const statusTone = (s: string): [string, IconName] => TONE[s] ?? ['off', 'info'];

/** One plain sentence about whose turn it is (design section 6). */
export function statusSentence(s: SupportStatus, own: boolean): string {
  switch (s) {
    case 'OPEN':
      return own ? 'Talebiniz alındı, destek ekibi bakacak.' : 'Talep alındı, destek ekibi bakacak.';
    case 'IN_PROGRESS':
      return 'Destek ekibi üzerinde çalışıyor.';
    case 'WAITING_ON_CUSTOMER':
      return own ? 'Destek ekibi sizden bilgi bekliyor. Aşağıdan yanıtlayın.' : 'Talep sahibinden bilgi bekleniyor.';
    case 'RESOLVED':
      return own ? 'Destek ekibi çözüldü olarak işaretledi. Sorun sürüyorsa yanıtlayın, bittiyse kapatın.' : 'Destek ekibi çözüldü olarak işaretledi.';
    default:
      return own ? 'Bu talep kapatıldı. Yeni sorun için yeni talep açın.' : 'Bu talep kapatıldı.';
  }
}

/** History line for one event; VIEWED never reaches here (filtered), unknown types read "Güncelleme". */
export function eventText(e: SupportEvent): string {
  switch (e.eventType) {
    case 'CREATED':
      return 'Talep oluşturuldu';
    case 'CLOSED':
      return 'Talep kapatıldı';
    case 'PRIORITY_CHANGED':
      return 'Öncelik değişti';
    case 'STATUS_CHANGED':
      return e.toStatus ? `Durum: ${statusText(e.toStatus)}` : 'Durum değişti';
    default:
      return 'Güncelleme';
  }
}
export const visibleEvents = (events: SupportEvent[]): SupportEvent[] => events.filter((e) => e.eventType !== 'VIEWED');

export interface SupportFailure { kind: FailureKind; message: string; traceId: string | null; status: number; code?: string }

/** Trace id only when it fits the contract's `lastTraceId` charset. */
const traceOf = (e: unknown): string | null => {
  const t = e instanceof ApiError ? e.problem?.traceId : undefined;
  return t && /^[A-Za-z0-9._:-]{1,64}$/.test(t) ? t : null;
};

export function retryMinutes(seconds?: number): number {
  return Math.max(1, Math.ceil((seconds ?? 60) / 60));
}

/** Reads and generic writes; 429 is worded per action by the caller (create vs reply). */
export function supportFailure(e: unknown): SupportFailure {
  const f = describeFailure(e);
  const api = e instanceof ApiError ? e : null;
  const base = { kind: f.kind, traceId: traceOf(e), status: api?.status ?? 0, code: api?.code };
  if (e instanceof NetworkError || f.kind === 'other') {
    return { ...base, message: 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.' };
  }
  return { ...base, message: f.kind === 'notFound' ? 'Talep bulunamadı.' : f.message };
}

/** "Bugün" / "Dün" / "12 Kas" separator for the thread. */
export function dayLabel(iso: string, now = new Date()): string {
  const d = new Date(iso);
  const y = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
  if (d.toDateString() === now.toDateString()) return 'Bugün';
  if (d.toDateString() === y.toDateString()) return 'Dün';
  return d.toLocaleDateString('tr-TR', { day: 'numeric', month: 'short' });
}
export const hhmm = (iso: string): string => new Date(iso).toLocaleTimeString('tr-TR', { hour: '2-digit', minute: '2-digit', hour12: false });
export const fullDate = (iso: string): string => {
  const d = new Date(iso);
  return isNaN(d.getTime()) ? iso : `${d.toLocaleDateString('tr-TR', { day: 'numeric', month: 'short', year: 'numeric' })} ${hhmm(iso)}`;
};

/** Keeps the focused field above the native keyboard (no Keyboard plugin, design decision 5). */
export const reveal = (e: Event): void => {
  const t = e.target as HTMLElement | null;
  setTimeout(() => t?.scrollIntoView?.({ block: 'center' }), 300);
};
