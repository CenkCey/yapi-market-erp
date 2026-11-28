import { ApiError, NetworkError } from '@yapi/shared-client';
import { recordTrace } from '../support/support-context';

export type FailureKind = 'busy' | 'unauthenticated' | 'forbidden' | 'notFound' | 'rateLimited' | 'network' | 'validation' | 'other';

export interface Failure {
  kind: FailureKind;
  message: string;
  fieldErrors: Record<string, string[]>;
}

/** Maps any thrown value to a user-facing Turkish message. Branches on `code`, then falls back to HTTP status (ADR-030). */
export function describeFailure(error: unknown): Failure {
  recordTrace(error);
  if (error instanceof NetworkError) {
    return { kind: 'network', message: 'Sunucuya ulaşılamadı. Bağlantınızı kontrol edip tekrar deneyin.', fieldErrors: {} };
  }
  if (error instanceof ApiError) {
    const fieldErrors = error.fieldErrors;
    switch (error.code) {
      case 'INVALID_CREDENTIALS':
      case 'ACCOUNT_LOCKED':
        // Same text for both: never reveal whether the account exists or is locked.
        return { kind: 'unauthenticated', message: 'Kullanıcı adı veya şifre hatalı ya da hesap geçici olarak kilitli.', fieldErrors };
      case 'ACCOUNT_DISABLED':
        return { kind: 'forbidden', message: 'Bu hesap devre dışı bırakılmış. Yöneticinize başvurun.', fieldErrors };
      case 'RATE_LIMITED':
        return { kind: 'rateLimited', message: rateLimitText(error.retryAfterSeconds), fieldErrors };
      case 'VALIDATION_FAILED':
        return { kind: 'validation', message: 'Girilen bilgiler geçersiz. Lütfen alanları kontrol edin.', fieldErrors };
      case 'VARIANT_NOT_FOUND':
        return { kind: 'notFound', message: 'Bu Varyant No ile kayıtlı ürün bulunamadı.', fieldErrors };
      case 'FORBIDDEN':
        return forbidden(fieldErrors);
      case 'SERVICE_BUSY':
        // 503: nothing was changed; retrying is safe (ADR-042 D-2).
        return { kind: 'busy', message: 'Sunucu şu an yoğun. Birkaç saniye sonra tekrar deneyin.', fieldErrors };
      default:
        break;
    }
    switch (error.status) {
      case 400:
        return { kind: 'validation', message: 'İstek geçersiz. Lütfen girdileri kontrol edin.', fieldErrors };
      case 401:
        return { kind: 'unauthenticated', message: 'Oturumunuz bulunamadı. Lütfen giriş yapın.', fieldErrors };
      case 403:
        return forbidden(fieldErrors);
      case 404:
        return { kind: 'notFound', message: 'Kayıt bulunamadı.', fieldErrors };
      case 429:
        return { kind: 'rateLimited', message: rateLimitText(error.retryAfterSeconds), fieldErrors };
      default:
        return { kind: 'other', message: 'Beklenmeyen bir sunucu hatası oluştu. Lütfen tekrar deneyin.', fieldErrors };
    }
  }
  return { kind: 'other', message: 'Beklenmeyen bir hata oluştu.', fieldErrors: {} };
}

function forbidden(fieldErrors: Record<string, string[]>): Failure {
  return { kind: 'forbidden', message: 'Bu işlem için yetkiniz yok.', fieldErrors };
}

function rateLimitText(seconds?: number): string {
  return seconds
    ? `Çok fazla deneme yapıldı. ${seconds} saniye sonra tekrar deneyin.`
    : 'Çok fazla deneme yapıldı. Biraz sonra tekrar deneyin.';
}
