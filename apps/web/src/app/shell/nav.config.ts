import type { Routes } from '@angular/router';
import type { Permission } from '@yapi/shared-client';

export interface NavItem {
  label: string;
  /** Absolute router path, e.g. '/urunler'. */
  path: string;
  /** UI-only icon name, mapped to an inline SVG in nav-icons.ts. */
  icon?: string;
  /** UI convenience only; the backend stays authoritative. */
  requires?: Permission;
  /** Highlight only on this exact URL (another item lives below this path). */
  exact?: boolean;
}

export interface NavGroup {
  label: string;
  items: NavItem[];
  /** Rendered in a footer outside the scrolling nav list so it stays reachable on short viewports. */
  pinned?: boolean;
}

/** Only entries whose route exists and whose permission is held are rendered. */
export const NAV_GROUPS: NavGroup[] = [
  { label: 'Genel', items: [{ label: 'Panel', path: '/panel', icon: 'grid', requires: 'Stock.Read' }] },
  {
    label: 'Katalog',
    items: [
      { label: 'Ürünler', path: '/urunler', icon: 'box', requires: 'Catalog.Read' },
      { label: 'Kategoriler', path: '/kategoriler', icon: 'tag', requires: 'Catalog.Read' },
      { label: 'Raflar', path: '/raflar', icon: 'shelf', requires: 'Catalog.Read' },
    ],
  },
  {
    label: 'Stok',
    items: [
      { label: 'Stok durumu', path: '/stok', icon: 'bars', requires: 'Stock.Read', exact: true },
      { label: 'Stok hareketleri', path: '/stok/hareketler', icon: 'arrows', requires: 'Stock.Read' },
      { label: 'Açılış stoğu', path: '/stok/acilis', icon: 'clipcheck', requires: 'Stock.Read' },
      { label: 'Sayımlar', path: '/stok/sayim', icon: 'tally', requires: 'Stock.Read' },
      { label: 'İkmal talepleri', path: '/stok/ikmal', icon: 'truck-shelf', requires: 'Stock.Read' },
      { label: 'Teslimler', path: '/stok/teslimler', icon: 'box-down', requires: 'Stock.Read' },
    ],
  },
  {
    label: 'Satış',
    items: [
      { label: 'Satış girişi', path: '/satis/yeni', icon: 'plus', requires: 'Sales.Create' },
      { label: 'Satışlar', path: '/satis', icon: 'receipt', requires: 'Stock.Read', exact: true },
      { label: 'Raporlar', path: '/raporlar', icon: 'chart', requires: 'Reports.View' },
    ],
  },
  { label: 'Raf ve Depo', items: [] },
  { label: 'Tedarik', items: [{ label: 'Satın alma talepleri', path: '/tedarik/talepler', icon: 'inbox-check', requires: 'Stock.Read' }, { label: 'Satın alma siparişleri', path: '/tedarik/siparisler', icon: 'receipt', requires: 'Stock.Read' }, { label: 'Tedarikçiler', path: '/tedarikciler', icon: 'building', requires: 'Catalog.Read' }] },
  {
    label: 'Yönetim',
    items: [
      { label: 'Kullanıcılar', path: '/yonetim/kullanicilar', icon: 'users', requires: 'Users.Manage' },
      { label: 'Denetim kaydı', path: '/yonetim/denetim', icon: 'history', requires: 'Audit.View' },
    ],
  },
  { label: 'Yardım', pinned: true, items: [{ label: 'Destek', path: '/destek', icon: 'help', requires: 'Support.Submit' }] },
];

/** Absolute paths of all real (non-redirect, non-wildcard) routes, including nested children. */
export function collectRoutePaths(routes: Routes, prefix = ''): string[] {
  const paths: string[] = [];
  for (const route of routes) {
    const segment = route.path ?? '';
    if (segment === '**') continue;
    const full = segment ? `${prefix}/${segment}` : prefix;
    if (!route.redirectTo && (route.component || route.loadComponent || !route.children)) {
      paths.push(full || '/');
    }
    if (route.children) paths.push(...collectRoutePaths(route.children, full));
  }
  return paths;
}

/** Filters groups by route existence and held permissions; drops groups left empty. */
export function visibleNavGroups(
  groups: readonly NavGroup[],
  permissions: readonly string[],
  routeExists: (path: string) => boolean,
): NavGroup[] {
  return groups
    .map((group) => ({
      ...group,
      items: group.items.filter(
        (item) => routeExists(item.path) && (!item.requires || permissions.includes(item.requires)),
      ),
    }))
    .filter((group) => group.items.length > 0);
}
