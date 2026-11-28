/** Wire role to Turkish label, ADR-026 order (shared by header, user list, role picker, audit). */
export const ROLE_ORDER = ['Manager', 'Purchasing', 'Warehouse', 'Shelf', 'Sales'] as const;

export const ROLE_LABELS: Record<string, string> = {
  Manager: 'Yönetici',
  Purchasing: 'Satın alma',
  Warehouse: 'Depo',
  Shelf: 'Reyon',
  Sales: 'Satış',
};

export const ROLE_DESCRIPTIONS: Record<string, string> = {
  Manager: 'Katalog, kullanıcılar, onaylar ve tüm işlemler',
  Purchasing: 'Tedarikçiler ve satın alma onayı',
  Warehouse: 'İkmal hazırlama, mal kabul, depo sayımı',
  Shelf: 'Raf talepleri, teslim alma, raf sayımı',
  Sales: 'Simüle satış girişi',
};

export const roleLabel = (role: string): string => ROLE_LABELS[role] ?? role;

/** ADR-026 order, unknown future roles last (alphabetical). */
export function sortRoles(roles: readonly string[]): string[] {
  const rank = (r: string) => {
    const i = (ROLE_ORDER as readonly string[]).indexOf(r);
    return i < 0 ? ROLE_ORDER.length : i;
  };
  return [...roles].sort((a, b) => rank(a) - rank(b) || a.localeCompare(b));
}
