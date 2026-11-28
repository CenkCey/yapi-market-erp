import { ApiError } from '@yapi/shared-client';

/** Server `reasons[]` to Turkish text (W16 6.4). Unknown or empty reasons collapse into one generic line. */
const REASON_TEXT: Record<string, string> = {
  TooShort: 'En az 10 karakter olmalı.',
  TooLong: 'En fazla 128 karakter olabilir.',
  TooCommon: 'Bu şifre çok yaygın. Tahmin edilmesi zor bir şifre seçin.',
  ContainsUserName: 'Şifre kullanıcı adını içermemeli.',
  SameAsCurrent: 'Yeni şifre mevcut şifreyle aynı olamaz.',
};
export const GENERIC_REJECTION = 'Şifre kurallara uymuyor. Daha uzun ve özgün bir şifre deneyin.';

export function passwordRejectionTexts(error: unknown): string[] {
  const reasons = error instanceof ApiError ? error.passwordRejectionReasons : [];
  const known = [...new Set(reasons)].filter((r) => r in REASON_TEXT).map((r) => REASON_TEXT[r]);
  return known.length > 0 ? known : [GENERIC_REJECTION];
}

export const isPasswordRejected = (error: unknown): boolean => error instanceof ApiError && error.code === 'PASSWORD_REJECTED';

/** Local precheck only (the server decides): length 10..128 and not containing the user name. */
export function passwordChecks(password: string, userName: string | null): { length: boolean; userName: boolean } {
  const name = (userName ?? '').trim().toLowerCase();
  return { length: password.length >= 10 && password.length <= 128, userName: !name || !password.toLowerCase().includes(name) };
}

/** Only same-app relative paths (no open redirect). */
export function safeReturnUrl(url: string | null): string | null {
  return url && url.startsWith('/') && !url.startsWith('//') && !url.startsWith('/giris') && !url.startsWith('/hesabim/sifre') ? url : null;
}
