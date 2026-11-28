import { ApiError, NetworkError, UserDetail, UserSort } from '@yapi/shared-client';
import { describeFailure } from '../core/error-messages';
import { isPasswordRejected, passwordRejectionTexts } from '../core/password';
import { ROLE_ORDER, sortRoles } from '../core/roles';

export const USER_PAGE_SIZE = 25;
export const USER_ID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export const USER_NAME_RE = /^[A-Za-z0-9._-]{1,64}$/;
export const KNOWN_ROLES = ROLE_ORDER as readonly string[];

/** URL sort token to contract sort (whitelist only): yeni = newest first, -yeni = oldest first. */
export const SORT_PARAMS: Record<string, UserSort> = { kullanici: 'userName', '-kullanici': '-userName', ad: 'displayName', '-ad': '-displayName', yeni: '-createdAt', '-yeni': 'createdAt' };
export const SORT_LABELS: [string, string][] = [
  ['kullanici', 'Kullanıcı adı A-Z'], ['-kullanici', 'Kullanıcı adı Z-A'], ['ad', 'Ad A-Z'], ['-ad', 'Ad Z-A'], ['yeni', 'En yeni'], ['-yeni', 'En eski'],
];

export const ROLE_FILTERS = KNOWN_ROLES;

export function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean);
  return ((parts[0]?.[0] ?? '?') + (parts.length > 1 ? parts[1][0] : '')).toLocaleUpperCase('tr');
}

/** Stable decorative tint from the user id (W11 six-colour set). */
export function userTint(userId: string): string {
  let h = 0;
  for (const ch of userId) h = (h * 31 + ch.charCodeAt(0)) >>> 0;
  return 'tint-' + (h % 6);
}

export type UserFailureKind =
  | 'stale' | 'lastManager' | 'selfLockout' | 'invalidState' | 'duplicate' | 'passwordRejected' | 'passwordChangeRequired'
  | 'forbidden' | 'notFound' | 'busy' | 'network' | 'validation' | 'unauthenticated' | 'other';

export interface UserFailure {
  kind: UserFailureKind;
  message: string;
  fieldErrors: Record<string, string[]>;
  /** Turkish texts of a PASSWORD_REJECTED, in server order. */
  reasons: string[];
}

const BUSY = 'Sistem meşgul. Hiçbir şey kaydedilmedi, tekrar deneyin.';

/** W16 6.5 error table. `network` text depends on the action (create vs write vs repeatable). */
export function describeUserFailure(error: unknown, action: 'write' | 'create' | 'repeatable' = 'write'): UserFailure {
  const mk = (kind: UserFailureKind, message: string, fieldErrors: Record<string, string[]> = {}, reasons: string[] = []): UserFailure => ({ kind, message, fieldErrors, reasons });
  if (error instanceof NetworkError) {
    const message =
      action === 'create' ? 'Bağlantı koptu. Kullanıcının oluşturulup oluşturulmadığı belli değil; listeyi kontrol edin.'
      : action === 'repeatable' ? 'Bağlantı koptu. Tamamlandığı belli değil. Tekrar denemek güvenlidir.'
      : 'Bağlantı koptu. Kaydedilip kaydedilmediği belli değil; sayfayı yenileyip kontrol edin.';
    return mk('network', message);
  }
  if (error instanceof ApiError) {
    const fe = error.fieldErrors;
    if (isPasswordRejected(error)) return mk('passwordRejected', 'Şifre kurallara uymuyor.', fe, passwordRejectionTexts(error));
    switch (error.code) {
      case 'STALE_VERSION': return mk('stale', 'Bu kullanıcı siz düzenlerken değişti.', fe);
      case 'LAST_MANAGER': return mk('lastManager', "Bu işlem sistemdeki son etkin Yönetici'yi etkiler. En az bir etkin Yönetici kalmalı. Önce başka bir kullanıcıya Yönetici rolü verin.", fe);
      case 'SELF_LOCKOUT': return mk('selfLockout', 'Kendi hesabınızı pasife alamaz ya da kendi Yönetici rolünüzü kaldıramazsınız. Bunu başka bir Yönetici yapabilir.', fe);
      case 'INVALID_STATE_TRANSITION': return mk('invalidState', 'Kullanıcı zaten bu durumda.', fe);
      case 'DUPLICATE_VALUE': return mk('duplicate', 'Bu kullanıcı adı zaten kullanılıyor.', fe);
      case 'PASSWORD_CHANGE_REQUIRED': return mk('passwordChangeRequired', 'Önce şifrenizi değiştirmelisiniz.', fe);
      case 'VALIDATION_FAILED': return mk('validation', 'Girilen bilgiler geçersiz. Lütfen alanları kontrol edin.', fe);
      case 'FORBIDDEN': return mk('forbidden', 'Bu işlem için yetkiniz yok.', fe);
      case 'NOT_FOUND': return mk('notFound', 'Kullanıcı bulunamadı.', fe);
      case 'SERVICE_BUSY': return mk('busy', BUSY, fe);
    }
    if (error.status === 428) return mk('stale', 'Bu kullanıcı siz düzenlerken değişti.', fe);
    if (error.status === 401) return mk('unauthenticated', 'Oturumunuz bulunamadı. Lütfen giriş yapın.', fe);
    if (error.status === 403) return mk('forbidden', 'Bu işlem için yetkiniz yok.', fe);
    if (error.status === 404) return mk('notFound', 'Kullanıcı bulunamadı.', fe);
    if (error.status === 400) return mk('validation', describeFailure(error).message, fe);
    if (error.status === 503) return mk('busy', BUSY, fe);
  }
  return mk('other', 'Beklenmeyen bir hata oluştu. Hiçbir şey kaydedilmedi; yeniden deneyin.');
}

/** Message under a form field for a 400 VALIDATION_FAILED key, tolerant of casing and `request.` prefixes. */
export function userFieldError(fieldErrors: Record<string, string[]>, name: string): string | null {
  const key = Object.keys(fieldErrors).find((k) => (k.split('.').pop() ?? k).replace(/\[\d*\]$/, '').toLowerCase() === name.toLowerCase());
  return key ? 'Geçerli bir değer girin.' : null;
}

export function sameSet(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && sortRoles(a).every((r, i) => r === sortRoles(b)[i]);
}

export const isOwn = (meId: string | undefined, user: Pick<UserDetail, 'userId'>): boolean => !!meId && meId === user.userId;
