import { AuditChange, AuditEvent } from '@yapi/shared-client';
import { ROLE_LABELS, roleLabel } from '../core/roles';
import { USER_ID_RE } from '../users/user-common';

export type AuditCategory = 'Kullanıcı' | 'Katalog' | 'Tedarikçi';

/** W16 7.3: the closed set of 14 types. Unknown types are shown raw by the template. */
export const EVENT_INFO: Record<string, { label: string; category: AuditCategory }> = {
  UserCreated: { label: 'Kullanıcı oluşturuldu', category: 'Kullanıcı' },
  UserDisplayNameChanged: { label: 'Görünen ad değiştirildi', category: 'Kullanıcı' },
  UserRolesChanged: { label: 'Roller değiştirildi', category: 'Kullanıcı' },
  UserDeactivated: { label: 'Kullanıcı pasife alındı', category: 'Kullanıcı' },
  UserReactivated: { label: 'Kullanıcı yeniden etkinleştirildi', category: 'Kullanıcı' },
  UserPasswordReset: { label: 'Şifre sıfırlandı', category: 'Kullanıcı' },
  UserSessionsRevoked: { label: 'Oturumlar sonlandırıldı', category: 'Kullanıcı' },
  OwnPasswordChanged: { label: 'Kendi şifresini değiştirdi', category: 'Kullanıcı' },
  VariantPriceChanged: { label: 'Fiyat değiştirildi', category: 'Katalog' },
  StockPolicyChanged: { label: 'Stok politikası değiştirildi', category: 'Katalog' },
  VariantActivationChanged: { label: 'Varyant durumu değiştirildi', category: 'Katalog' },
  VariantUnitChanged: { label: 'Birim değiştirildi', category: 'Katalog' },
  SupplierChanged: { label: 'Tedarikçi kaydı değiştirildi', category: 'Tedarikçi' },
  SupplierMappingReplaced: { label: 'Tedarikçi eşlemesi güncellendi', category: 'Tedarikçi' },
};

export const CATEGORIES: AuditCategory[] = ['Kullanıcı', 'Katalog', 'Tedarikçi'];
export const eventsOf = (c: AuditCategory): string[] => Object.keys(EVENT_INFO).filter((k) => EVENT_INFO[k].category === c);

/** Events that by design carry no values. */
export const VALUELESS_EVENTS = ['UserPasswordReset', 'UserSessionsRevoked', 'OwnPasswordChanged'];

export const ENTITY_TYPES: { value: string; label: string }[] = [
  { value: 'User', label: 'Kullanıcı' }, { value: 'Variant', label: 'Varyant' }, { value: 'Supplier', label: 'Tedarikçi' },
];

// Field names emitted by the API audit writers (S2 user fields, S4 catalog fields).
const FIELD_LABELS: Record<string, string> = {
  roles: 'Roller', displayName: 'Görünen ad', userName: 'Kullanıcı adı', isActive: 'Durum', price: 'Fiyat', unit: 'Birim', name: 'Ad', code: 'Kod',
  contactName: 'İlgili kişi', phone: 'Telefon', email: 'E-posta', address: 'Adres',
  salesPrice: 'Satış fiyatı', shelfMinimum: 'Raf minimum', shelfRequestQuantity: 'Raf talep miktarı', warehouseMinimum: 'Depo minimum', targetStock: 'Hedef stok', suppliers: 'Tedarikçiler (* varsayılan)',
};
export const fieldLabel = (field: string): string | null => FIELD_LABELS[field] ?? null;

// Supplier contact fields are audited as markers only (S4): the values never enter the log.
const REDACTED_FIELDS = new Set(['contactName', 'phone', 'address']);
const REDACTED_VALUES: Record<string, string> = { set: 'Girildi', changed: 'Değiştirildi', cleared: 'Silindi' };

/** Display string of one side of a change (W16 7.5); null is "(yok)". Values are shown as sent, except roles and isActive. */
export function formatAuditValue(field: string, value: string | null): string {
  if (value === null) return '(yok)';
  if (field === 'roles') return value.split(',').map((r) => r.trim()).filter(Boolean).map((r) => (r in ROLE_LABELS ? roleLabel(r) : r)).join(', ');
  if (REDACTED_FIELDS.has(field)) { const m = REDACTED_VALUES[value]; if (m) return m; }
  if (field === 'isActive') { const v = value.toLowerCase(); if (v === 'true') return 'Aktif'; if (v === 'false') return 'Pasif'; }
  return value;
}

export const changeSummary = (c: AuditChange): string => `${fieldLabel(c.field) ?? c.field}: ${formatAuditValue(c.field, c.old)} → ${formatAuditValue(c.field, c.new)}`;

export interface EntityView {
  /** Text before the id ("Kullanıcı", "Varyant 12", ...). */
  text: string;
  /** Mono id shown after the text (users: short id; unknown: full id). */
  shortId: string | null;
  link: string[] | null;
  queryParams?: Record<string, string>;
}

const shortId = (id: string): string => (id.length > 9 ? `${id.slice(0, 4)}…${id.slice(-4)}` : id);
const NUMERIC = /^[1-9]\d{0,18}$/;

/** W16 7.4. Links only when the id matches the type's format and the permission allows the target screen. */
export function entityView(e: Pick<AuditEvent, 'entityType' | 'entityId'>, permissions: readonly string[]): EntityView {
  const has = (p: string) => permissions.includes(p);
  if (e.entityType === 'User' && USER_ID_RE.test(e.entityId)) {
    return { text: 'Kullanıcı', shortId: shortId(e.entityId), link: has('Users.Manage') ? ['/yonetim/kullanicilar', e.entityId] : null };
  }
  if (e.entityType === 'Variant' && NUMERIC.test(e.entityId)) return { text: `Varyant ${e.entityId}`, shortId: null, link: ['/urunler', e.entityId] };
  if (e.entityType === 'Supplier' && NUMERIC.test(e.entityId)) {
    const base = { text: `Tedarikçi ${e.entityId}`, shortId: null };
    if (has('Supplier.Manage')) return { ...base, link: ['/tedarikciler'], queryParams: { duzenle: e.entityId } };
    return { ...base, link: has('Catalog.Read') ? ['/tedarikciler'] : null };
  }
  return { text: e.entityType, shortId: e.entityId, link: null };
}

/** Maps the first 400 field error to W16 7.6 text. */
export function auditValidationMessage(fieldErrors: Record<string, string[]>): string {
  const keys = Object.keys(fieldErrors).map((k) => (k.split('.').pop() ?? k).replace(/\[\d*\]$/, '').toLowerCase());
  const k = keys[0];
  if (k === 'entitytype' || k === 'entityid') return 'Varlık türü ve kimliği birlikte girilmeli.';
  if (k === 'actoruserid') return 'Geçersiz kullanıcı.';
  if (k === 'from' || k === 'to') return 'Geçersiz tarih aralığı.';
  if (k === 'eventtype') return 'Geçersiz olay türü.';
  return 'Filtreler geçersiz. Lütfen kontrol edin.';
}

// Istanbul has no DST since 2016: local midnight is 21:00Z of the previous day (UTC+3). Revisit only if the offset law changes.
const ISTANBUL_OFFSET_MS = 3 * 3600_000;
export const isCalendarDate = (s: string): boolean => {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s);
  if (!m) return false;
  const d = new Date(Date.UTC(+m[1], +m[2] - 1, +m[3]));
  return d.getUTCFullYear() === +m[1] && d.getUTCMonth() === +m[2] - 1 && d.getUTCDate() === +m[3];
};
/** yyyy-MM-dd Istanbul midnight (plus whole days) as UTC ISO ending in Z. */
export function istanbulMidnightUtc(date: string, plusDays = 0): string {
  const [y, m, d] = date.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d + plusDays) - ISTANBUL_OFFSET_MS).toISOString().replace('.000Z', 'Z');
}
