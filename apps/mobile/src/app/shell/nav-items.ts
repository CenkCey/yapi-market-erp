import type { CurrentUser } from '@yapi/shared-client';
import type { IconName } from '../shared/icon';

export interface NavItem {
  label: string;
  route: string;
  icon: IconName;
  /** Permission from /auth/me; UX only, the backend returns 403 regardless. */
  permission: string | readonly string[];
}

/**
 * Dock items (ADR-053 labels: one word, never wrapping). Add an item only when its route exists (no dead tabs);
 * permissions per .
 */
export const NAV_ITEMS: readonly NavItem[] = [
  { label: 'Ana', route: '/ana', icon: 'home', permission: 'Stock.Read' },
  { label: 'Talep', route: '/talepler', icon: 'list', permission: 'Stock.Read' },
  { label: 'Ürün', route: '/sorgula', icon: 'hash', permission: 'Catalog.Read' },
  { label: 'Teslim', route: '/teslim-al', icon: 'truck', permission: 'Replenishment.Receive' },
  { label: 'Sayım', route: '/sayim', icon: 'clip', permission: ['Stock.Count.Shelf', 'Stock.Count.Warehouse'] },
];

export function visibleNavItems(user: Pick<CurrentUser, 'permissions'> | null, items: readonly NavItem[] = NAV_ITEMS): NavItem[] {
  return user ? items.filter((i) => [i.permission].flat().some((p) => user.permissions.includes(p))) : [];
}

/** Pushed screens (detail, request, receive form, new count) hide the dock and show a back control instead. */
export const isPushedRoute = (url: string): boolean => /^\/((urun|talep|teslim-al|sayim)\/[^/?#]|destek|sifre(\/|$|\?|#))/.test(url);
