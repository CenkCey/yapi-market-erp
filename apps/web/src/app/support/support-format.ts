import { ApiError, SupportAction, SupportCategory, SupportEvent, SupportPriority, SupportStatus } from '@yapi/shared-client';
import { relativeAge } from '../core/format';

export const CATEGORY_LABELS: Record<SupportCategory, string> = { ERROR: 'Hata bildirimi', QUESTION: 'Soru', REQUEST: 'İstek / öneri', OTHER: 'Diğer' };
export const PRIORITY_LABELS: Record<SupportPriority, string> = { LOW: 'Düşük', NORMAL: 'Normal', HIGH: 'Yüksek' };
export const STATUS_ORDER: SupportStatus[] = ['OPEN', 'IN_PROGRESS', 'WAITING_ON_CUSTOMER', 'RESOLVED', 'CLOSED'];

interface StatusInfo { label: string; badge: string; own: string; other: string }
export const STATUS_INFO: Record<SupportStatus, StatusInfo> = {
  OPEN: { label: 'Açık', badge: 'badge-off', own: 'Talebiniz alındı, destek ekibi bakacak.', other: 'Talep alındı, destek ekibi bakacak.' },
  IN_PROGRESS: { label: 'İşlemde', badge: 'badge-info', own: 'Destek ekibi üzerinde çalışıyor.', other: 'Talep üzerinde çalışılıyor.' },
  WAITING_ON_CUSTOMER: { label: 'Yanıtınız bekleniyor', badge: 'badge-warn', own: 'Destek ekibi sizden bilgi bekliyor. Aşağıdan yanıtlayın.', other: 'Destek ekibi talep sahibinden bilgi bekliyor.' },
  RESOLVED: { label: 'Çözüldü', badge: 'badge-ok', own: 'Destek ekibi çözüldü olarak işaretledi. Sorun sürüyorsa yanıtlayın, bittiyse kapatın.', other: 'Çözüldü olarak işaretlendi. Talep sahibi yanıt vermezse kapatabilirsiniz.' },
  CLOSED: { label: 'Kapalı', badge: 'badge-off', own: 'Bu talep kapatıldı. Yeni bir sorun için yeni talep açın.', other: 'Bu talep kapatıldı. Yeni bir sorun için yeni talep açın.' },
};
export const statusLabel = (s: string): string => STATUS_INFO[s as SupportStatus]?.label ?? s;
export const statusBadge = (s: string): string => STATUS_INFO[s as SupportStatus]?.badge ?? 'badge-off';

/** Timeline and log wording. VIEWED is filtered out by `visibleEvents`; unknown future types become a generic line. */
export function eventText(e: Pick<SupportEvent, 'eventType' | 'fromStatus' | 'toStatus'>): string {
  switch (e.eventType) {
    case 'CREATED': return 'Talep oluşturuldu';
    case 'CLOSED': return 'Kapatıldı';
    case 'PRIORITY_CHANGED': return 'Öncelik değişti';
    case 'STATUS_CHANGED': return e.fromStatus && e.toStatus ? `Önceki: ${statusLabel(e.fromStatus)}, yeni: ${statusLabel(e.toStatus)}` : e.toStatus ? `Durum: ${statusLabel(e.toStatus)}` : 'Durum değişti';
    default: return 'Güncelleme';
  }
}
export const visibleEvents = <T extends { eventType: string }>(events: readonly T[]): T[] => events.filter((e) => e.eventType !== 'VIEWED');
/**
 * Events carry no isOwn flag. On the caller's own request a COMPANY actor whose display name equals the requester's
 * is the caller ("Siz"); any other company actor (e.g. a Manager who closed it) keeps the name.
 */
export const actorText = (e: Pick<SupportEvent | SupportAction, 'actorRealm' | 'actorDisplayName'>, requesterIsCaller?: { requesterDisplayName: string } | false | null): string =>
  e.actorRealm === 'PLATFORM' ? `Destek: ${e.actorDisplayName}` : requesterIsCaller && e.actorDisplayName === requesterIsCaller.requesterDisplayName ? 'Siz' : e.actorDisplayName;

/** Store time (Europe/Istanbul), not the browser zone, so the log reads the same everywhere. */
const STORE_DATE_TIME = new Intl.DateTimeFormat('tr-TR', { timeZone: 'Europe/Istanbul', day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
export const when = (iso: string): string => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : STORE_DATE_TIME.format(d); };
export const ago = (iso: string): string => relativeAge(iso);

/** Whole minutes from Retry-After seconds, at least 1. */
export const retryMinutes = (seconds: number | undefined): number => Math.max(1, Math.ceil((seconds ?? 60) / 60));

export type SupportFailure = { kind: 'rate' | 'notFound' | 'forbidden' | 'network' | 'validation' | 'conflict-stale' | 'conflict-state' | 'other'; minutes?: number; fieldErrors: Record<string, string[]>; code?: string; traceId?: string };

/** Maps a thrown value for the support screens; network (no response) is kept apart so callers never auto-retry. */
export function supportFailure(error: unknown): SupportFailure {
  if (!(error instanceof ApiError)) return { kind: error instanceof Error && (error.name === 'NetworkError' || error.name === 'InvalidResponseError') ? 'network' : 'other', fieldErrors: {} };
  const base = { fieldErrors: error.fieldErrors, code: error.code, traceId: error.problem?.traceId };
  if (error.status === 429) return { ...base, kind: 'rate', minutes: retryMinutes(error.retryAfterSeconds) };
  if (error.status === 404) return { ...base, kind: 'notFound' };
  if (error.status === 403) return { ...base, kind: 'forbidden' };
  if (error.status === 400) return { ...base, kind: 'validation' };
  if (error.code === 'STALE_VERSION') return { ...base, kind: 'conflict-stale' };
  if (error.code === 'INVALID_STATE_TRANSITION') return { ...base, kind: 'conflict-state' };
  return { ...base, kind: 'other' };
}
