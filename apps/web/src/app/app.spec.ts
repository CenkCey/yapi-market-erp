import { Component, ElementRef, afterNextRender, inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, Routes, provideRouter } from '@angular/router';
import { ApiClient } from '@yapi/shared-client';
import { App } from './app';
import { routes as appRoutes } from './app.routes';
import { SessionService } from './core/session.service';
import { NAV_GROUPS, collectRoutePaths, visibleNavGroups } from './shell/nav.config';

@Component({ selector: 'test-page', template: '<main id="main"><h1>Sayfa</h1></main>' })
class Page {}

@Component({ selector: 'test-counting-page', template: '<main id="main"><h1>Sayfa</h1></main>' })
class CountingPage {
  constructor() {
    void inject(ApiClient).listVariants({} as never);
  }
}

/** Mimics LoginComponent: focuses #userName after render. */
@Component({
  selector: 'test-login-like',
  template: '<main id="main"><h1>Giriş</h1><input id="userName" /></main>',
})
class LoginLike {
  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef);
    afterNextRender(() => host.nativeElement.querySelector<HTMLInputElement>('#userName')?.focus());
  }
}

const user = { userId: '1', userName: 'ayse', displayName: 'Ayşe Yılmaz', roles: ['Manager'], permissions: ['Catalog.Read'] };
const routes: Routes = [
  { path: 'giris', component: Page },
  { path: 'urunler', component: Page },
  { path: 'urunler/:variantId', component: Page },
];

describe('visibleNavGroups', () => {
  const exists = () => true;

  it('shows an item when the permission is held', () => {
    const groups = visibleNavGroups(NAV_GROUPS, ['Catalog.Read'], exists);
    expect(groups.map((g) => g.label)).toEqual(['Katalog', 'Tedarik']);
    expect(groups[0].items[0].path).toBe('/urunler');
  });

  it('shows Stok durumu, Stok hareketleri and Açılış stoğu and Sayımlar under Stok for Stock.Read', () => {
    const groups = visibleNavGroups(NAV_GROUPS, ['Stock.Read'], exists);
    expect(groups.map((g) => [g.label, g.items.map((i) => i.path)])).toEqual([['Genel', ['/panel']], ['Stok', ['/stok', '/stok/hareketler', '/stok/acilis', '/stok/sayim', '/stok/ikmal', '/stok/teslimler']], ['Satış', ['/satis']], ['Tedarik', ['/tedarik/talepler', '/tedarik/siparisler']]]);
  });

  it('hides an item when the permission is missing', () => {
    expect(visibleNavGroups(NAV_GROUPS, [], exists)).toEqual([]);
  });

  it('hides an item whose route does not exist', () => {
    expect(visibleNavGroups(NAV_GROUPS, ['Catalog.Read'], () => false)).toEqual([]);
  });

  it('keeps the Yardım group pinned and permission-gated', () => {
    const g = visibleNavGroups(NAV_GROUPS, ['Support.Submit'], () => true);
    expect(g.filter((x) => x.pinned).map((x) => x.items[0].path)).toEqual(['/destek']);
    expect(visibleNavGroups(NAV_GROUPS, [], () => true).some((x) => x.pinned)).toBe(false);
  });

  it('finds routes nested in children and ignores redirects and wildcards', () => {
    const paths = collectRoutePaths([
      { path: '', pathMatch: 'full', redirectTo: 'a' },
      { path: 'katalog', children: [{ path: 'urunler', component: Page }, { path: '', component: Page }] },
      { path: '**', redirectTo: 'a' },
    ]);
    expect(paths).toContain('/katalog/urunler');
    expect(paths).toContain('/katalog');
    expect(paths).not.toContain('/');
    expect(paths).not.toContain('/**');
    const nested = [{ path: 'katalog', children: [{ path: 'urunler', component: Page }] }];
    const known = new Set(collectRoutePaths(nested));
    const group = [{ label: 'K', items: [{ label: 'Ü', path: '/katalog/urunler' }] }];
    expect(visibleNavGroups(group, [], (p) => known.has(p))).toHaveLength(1);
  });
});

describe('App shell', () => {
  let originalWidth: number;

  beforeEach(() => {
    originalWidth = window.innerWidth;
    // jsdom has no layout: report layout for everything except [hidden] / display:none elements.
    vi.spyOn(Element.prototype, 'getClientRects').mockImplementation(function (this: Element) {
      const hidden = this.closest('[hidden]') || (this as HTMLElement).style?.display === 'none';
      return (hidden ? [] : [{}]) as unknown as DOMRectList;
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    window.innerWidth = originalWidth;
    window.localStorage.clear();
    document.documentElement.removeAttribute('data-theme');
    document.documentElement.style.colorScheme = '';
  });

  interface SetupOptions {
    permissions?: string[];
    width?: number;
    anonymous?: boolean;
    logout?: ReturnType<typeof vi.fn>;
    url?: string | null;
    routeConfig?: Routes;
    listVariants?: ReturnType<typeof vi.fn>;
  }

  async function setup(options: SetupOptions = {}) {
    window.innerWidth = options.width ?? 800;
    const api = {
      getCurrentUser: options.anonymous
        ? vi.fn().mockRejectedValue(new Error('401'))
        : vi.fn().mockResolvedValue({ ...user, permissions: options.permissions ?? ['Catalog.Read'] }),
      login: vi.fn().mockResolvedValue(user),
      logout: options.logout ?? vi.fn().mockResolvedValue(undefined),
      listVariants: options.listVariants ?? vi.fn().mockResolvedValue({ items: [], totalCount: 0 }),
    };
    TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter(options.routeConfig ?? routes), { provide: ApiClient, useValue: api }],
    });
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    fixture.detectChanges();
    const router = TestBed.inject(Router);
    if (options.url !== null) {
      await router.navigateByUrl(options.url ?? (options.anonymous ? '/giris' : '/urunler'));
      await fixture.whenStable();
      fixture.detectChanges();
    }
    return { fixture, el: fixture.nativeElement as HTMLElement, api, router };
  }

  type Ctx = Awaited<ReturnType<typeof setup>>;

  async function settle(ctx: Ctx) {
    await ctx.fixture.whenStable();
    ctx.fixture.detectChanges();
  }

  async function click(ctx: Ctx, selector: string) {
    ctx.el.querySelector<HTMLElement>(selector)!.click();
    await settle(ctx);
  }

  async function search(ctx: Ctx, text: string) {
    const input = ctx.el.querySelector<HTMLInputElement>('#quick-variant')!;
    input.value = text;
    input.dispatchEvent(new Event('input'));
    ctx.el.querySelector('form.quick-search')!.dispatchEvent(new Event('submit'));
    await settle(ctx);
  }

  function press(key: string, shiftKey = false): KeyboardEvent {
    const event = new KeyboardEvent('keydown', { key, shiftKey, bubbles: true, cancelable: true });
    document.dispatchEvent(event);
    return event;
  }

  const sidenav = (el: HTMLElement) => el.querySelector<HTMLElement>('#sidenav')!;
  const navLink = (el: HTMLElement) => el.querySelector<HTMLAnchorElement>('#sidenav a')!;
  const closeBtn = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('#sidenav .drawer-close')!;

  // ---- Basics ----------------------------------------------------------------------------

  it('shows user name, initials and role when signed in', async () => {
    const { el } = await setup();
    expect(el.textContent).toContain('Ayşe Yılmaz');
    expect(el.textContent).toContain('Yönetici');
    expect(el.querySelector('.avatar')?.textContent?.trim()).toBe('AY');
  });

  it('renders the Katalog group and Ürünler link with an aria-hidden thin-line icon', async () => {
    const { el } = await setup();
    expect(navLink(el).textContent).toContain('Ürünler');
    expect(el.querySelector('.nav-group-label')?.textContent).toContain('Katalog');
    const icon = navLink(el).querySelector('svg')!;
    expect(icon.getAttribute('aria-hidden')).toBe('true');
    expect(icon.getAttribute('stroke-width')).toBe('1.6');
    expect(icon.querySelector('path')).not.toBeNull();
  });

  it('hides the Ürünler link without permission', async () => {
    const { el } = await setup({ permissions: [] });
    expect(el.querySelector('#sidenav a')).toBeNull();
  });

  it('renders no shell for an unauthenticated user, only the routed page', async () => {
    const { el } = await setup({ anonymous: true });
    expect(el.querySelector('.shell')).toBeNull();
    expect(el.querySelector('#sidenav')).toBeNull();
    expect(el.querySelector('header')).toBeNull();
    expect(el.querySelector('main')).not.toBeNull();
  });

  it('skip link targets #main, moves focus to the page heading without leaving the route, and there is exactly one main', async () => {
    const { el, router } = await setup();
    const skip = el.querySelector<HTMLAnchorElement>('.skip-link')!;
    expect(skip.getAttribute('href')).toBe('#main');
    expect(el.querySelectorAll('main')).toHaveLength(1);
    expect(el.querySelector('main')!.id).toBe('main');
    const event = new MouseEvent('click', { bubbles: true, cancelable: true });
    skip.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(el.querySelector('main h1'));
    expect(router.url).toBe('/urunler');
  });

  it('keeps landmarks: one header, one navigation named Ana menü', async () => {
    const { el } = await setup();
    expect(el.querySelectorAll('header')).toHaveLength(1);
    expect(el.querySelector('nav')!.getAttribute('aria-label')).toBe('Ana menü');
  });

  // ---- Active state ----------------------------------------------------------------------

  it('marks the link active with aria-current for the route and for child routes', async () => {
    const ctx = await setup({ url: '/urunler' });
    expect(navLink(ctx.el).getAttribute('aria-current')).toBe('page');
    expect(navLink(ctx.el).classList).toContain('active');
    await ctx.router.navigateByUrl('/urunler/5');
    await settle(ctx);
    expect(navLink(ctx.el).getAttribute('aria-current')).toBe('page');
  });

  it('is not active on an unrelated route', async () => {
    const ctx = await setup({ url: '/giris' });
    expect(navLink(ctx.el).getAttribute('aria-current')).toBeNull();
  });

  it('shows the link when its route is nested under a parent route', async () => {
    const { el } = await setup({
      routeConfig: [{ path: 'urunler', children: [{ path: '', component: Page }] }],
      url: '/urunler',
    });
    expect(navLink(el)).not.toBeNull();
  });

  // ---- Drawer ----------------------------------------------------------------------------

  it('opens as a modal dialog: role, aria-modal, label, inert header/content, focus on the Kapat button', async () => {
    const ctx = await setup();
    const { el } = ctx;
    const toggle = el.querySelector<HTMLButtonElement>('.menu-toggle')!;
    expect(sidenav(el).getAttribute('role')).toBeNull();
    await click(ctx, '.menu-toggle');
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(sidenav(el).classList).toContain('open');
    expect(sidenav(el).getAttribute('role')).toBe('dialog');
    expect(sidenav(el).getAttribute('aria-modal')).toBe('true');
    expect(sidenav(el).getAttribute('aria-label')).toBe('Menü');
    expect(sidenav(el).querySelector('nav')!.getAttribute('aria-label')).toBe('Ana menü');
    expect(el.querySelector('.main-col')!.hasAttribute('inert')).toBe(true);
    expect(el.querySelector('.skip-link')!.hasAttribute('inert')).toBe(true);
    expect(sidenav(el).closest('[inert]')).toBeNull();
    expect(document.activeElement).toBe(closeBtn(el));
  });

  it('clears dialog semantics and inert on close', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    press('Escape');
    ctx.fixture.detectChanges();
    expect(sidenav(ctx.el).getAttribute('role')).toBeNull();
    expect(sidenav(ctx.el).getAttribute('aria-modal')).toBeNull();
    expect(ctx.el.querySelector('.main-col')!.hasAttribute('inert')).toBe(false);
    expect(ctx.el.querySelector('.skip-link')!.hasAttribute('inert')).toBe(false);
    expect(ctx.el.querySelector('.menu-toggle')!.getAttribute('aria-expanded')).toBe('false');
  });

  it('closes with Escape and returns focus to the trigger', async () => {
    const ctx = await setup();
    const toggle = ctx.el.querySelector<HTMLButtonElement>('.menu-toggle')!;
    await click(ctx, '.menu-toggle');
    press('Escape');
    ctx.fixture.detectChanges();
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(ctx.el.querySelector('.scrim')).toBeNull();
    expect(document.activeElement).toBe(toggle);
  });

  it('closes on scrim click and returns focus to the trigger', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    await click(ctx, '.scrim');
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(document.activeElement).toBe(ctx.el.querySelector('.menu-toggle'));
  });

  it('closes on link click and moves focus to the page heading, not the trigger', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    await click(ctx, '#sidenav a');
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(document.activeElement).toBe(ctx.el.querySelector('main h1'));
  });

  it('closes on a route change (e.g. finder) and focuses the page heading', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    await ctx.router.navigateByUrl('/urunler/7');
    await settle(ctx);
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(document.activeElement).toBe(ctx.el.querySelector('main h1'));
  });

  it('closes when the viewport grows to >= 1024 and moves focus out of the closed drawer', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    expect(document.activeElement).toBe(closeBtn(ctx.el));
    window.innerWidth = 1300;
    window.dispatchEvent(new Event('resize'));
    await settle(ctx);
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(document.activeElement).toBe(ctx.el.querySelector('main h1'));
  });

  it('does not move focus on resize when focus is outside the drawer', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    ctx.el.querySelector<HTMLInputElement>('#quick-variant')!.focus();
    window.innerWidth = 1300;
    window.dispatchEvent(new Event('resize'));
    await settle(ctx);
    expect(document.activeElement).toBe(ctx.el.querySelector('#quick-variant'));
  });

  it('wraps Tab and Shift+Tab between the Kapat button (first) and the last link', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    const close = closeBtn(ctx.el);
    const link = navLink(ctx.el);
    expect(document.activeElement).toBe(close);
    expect(press('Tab').defaultPrevented).toBe(false); // close -> link is native
    link.focus();
    expect(press('Tab').defaultPrevented).toBe(true); // last -> first
    expect(document.activeElement).toBe(close);
    expect(press('Tab', true).defaultPrevented).toBe(true); // first -> last
    expect(document.activeElement).toBe(link);
    expect(press('Tab', true).defaultPrevented).toBe(false); // link -> close is native
  });

  it('pulls focus back into the drawer when it has escaped', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    const input = ctx.el.querySelector<HTMLInputElement>('#quick-variant')!;
    input.focus();
    press('Tab');
    expect(document.activeElement).toBe(closeBtn(ctx.el));
    input.focus();
    press('Tab', true);
    expect(document.activeElement).toBe(navLink(ctx.el));
  });

  // ---- Kapat button ----------------------------------------------------------------------

  it('Kapat is a type=button with visible text and an aria-hidden icon, first in the dialog, only while open', async () => {
    const ctx = await setup();
    expect(closeBtn(ctx.el)).toBeNull();
    await click(ctx, '.menu-toggle');
    const close = closeBtn(ctx.el);
    expect(close.getAttribute('type')).toBe('button');
    expect(close.textContent).toContain('Kapat');
    expect(close.querySelector('svg')!.getAttribute('aria-hidden')).toBe('true');
    expect(sidenav(ctx.el).querySelector('button, a')).toBe(close);
    await click(ctx, '.drawer-close');
    expect(closeBtn(ctx.el)).toBeNull();
  });

  it('Kapat closes through the central path and returns focus to the trigger', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    await click(ctx, '.drawer-close');
    expect(sidenav(ctx.el).classList).not.toContain('open');
    expect(ctx.el.querySelector('.scrim')).toBeNull();
    expect(ctx.el.querySelector('.main-col')!.hasAttribute('inert')).toBe(false);
    expect(document.activeElement).toBe(ctx.el.querySelector('.menu-toggle'));
  });

  it('Kapat is absent in desktop (non-drawer) mode', async () => {
    const ctx = await setup({ width: 1400 });
    expect(closeBtn(ctx.el)).toBeNull();
  });

  // ---- Link click: modifiers, same URL ---------------------------------------------------

  it.each([
    ['ctrl', { ctrlKey: true }],
    ['meta', { metaKey: true }],
    ['shift', { shiftKey: true }],
    ['alt', { altKey: true }],
    ['middle button', { button: 1 }],
  ])('%s-click on a nav link keeps the drawer open and does not move focus', async (_n, init) => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    const close = closeBtn(ctx.el);
    navLink(ctx.el).dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ...init }));
    await settle(ctx);
    expect(sidenav(ctx.el).classList).toContain('open');
    expect(document.activeElement).toBe(close);
  });

  it('a modified click with the drawer closed does not move focus to the heading', async () => {
    const ctx = await setup({ width: 1400, url: '/giris' });
    const input = ctx.el.querySelector<HTMLInputElement>('#quick-variant')!;
    input.focus();
    navLink(ctx.el).dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ctrlKey: true }));
    await settle(ctx);
    expect(document.activeElement).toBe(input);
  });

  it('a plain click on the current page link with the drawer closed does not move focus', async () => {
    const ctx = await setup({ width: 1400 });
    const input = ctx.el.querySelector<HTMLInputElement>('#quick-variant')!;
    input.focus();
    await click(ctx, '#sidenav a');
    expect(document.activeElement).toBe(input);
  });

  it('a plain click to another page with the drawer closed focuses the new heading', async () => {
    const ctx = await setup({ width: 1400, url: '/giris' });
    await click(ctx, '#sidenav a');
    expect(ctx.router.url).toBe('/urunler');
    expect(document.activeElement).toBe(ctx.el.querySelector('main h1'));
  });

  // ---- Stale pendingMainFocus ------------------------------------------------------------

  type Flagged = { pendingMainFocus: boolean };

  it('a same-URL click leaves no flag that could steal focus from the login field later', async () => {
    const ctx = await setup({
      width: 1400,
      routeConfig: [
        { path: 'giris', component: LoginLike },
        { path: 'urunler', component: Page },
      ],
    });
    await click(ctx, '#sidenav a'); // same URL: no NavigationEnd
    expect((ctx.fixture.componentInstance as unknown as Flagged).pendingMainFocus).toBe(false);
    await ctx.router.navigateByUrl('/giris');
    await settle(ctx);
    expect(document.activeElement).toBe(ctx.el.querySelector('#userName'));
  });

  it('a cancelled navigation (guard) clears the flag so a later navigation does not steal focus', async () => {
    const ctx = await setup({
      width: 1400,
      url: '/giris',
      routeConfig: [
        { path: 'giris', component: Page },
        { path: 'baska', component: LoginLike },
        { path: 'urunler', component: Page, canActivate: [() => false] },
      ],
    });
    await click(ctx, '#sidenav a'); // real navigation attempt, rejected by the guard
    expect(ctx.router.url).toBe('/giris');
    expect((ctx.fixture.componentInstance as unknown as Flagged).pendingMainFocus).toBe(false);
    await ctx.router.navigateByUrl('/baska');
    await settle(ctx);
    expect(document.activeElement).toBe(ctx.el.querySelector('#userName'));
  });

  it('a navigation error clears the flag', async () => {
    const ctx = await setup({
      width: 1400,
      routeConfig: [
        { path: 'giris', component: LoginLike },
        { path: 'urunler', component: Page },
        { path: 'bozuk', component: Page, canActivate: [() => { throw new Error('boom'); }] },
      ],
    });
    const comp = ctx.fixture.componentInstance as unknown as Flagged;
    comp.pendingMainFocus = true;
    await ctx.router.navigateByUrl('/bozuk').catch(() => undefined);
    await settle(ctx);
    expect(comp.pendingMainFocus).toBe(false);
    await ctx.router.navigateByUrl('/giris');
    await settle(ctx);
    expect(document.activeElement).toBe(ctx.el.querySelector('#userName'));
  });

  it('a skipped navigation clears the flag', async () => {
    const ctx = await setup({ width: 1400 });
    const comp = ctx.fixture.componentInstance as unknown as Flagged;
    comp.pendingMainFocus = true;
    await ctx.router.navigateByUrl('/urunler'); // same URL: NavigationSkipped
    expect(comp.pendingMainFocus).toBe(false);
  });

  it('a real navigation from a nav link focuses the new heading and consumes the flag', async () => {
    const ctx = await setup({ width: 1400, url: '/giris' });
    await click(ctx, '#sidenav a');
    expect((ctx.fixture.componentInstance as unknown as Flagged).pendingMainFocus).toBe(false);
    expect(document.activeElement).toBe(ctx.el.querySelector('main h1'));
  });

  it('stops reacting to router events after the component is destroyed', async () => {
    const ctx = await setup();
    const spy = vi.spyOn(App.prototype as unknown as { closeDrawer: () => void }, 'closeDrawer');
    ctx.fixture.destroy();
    await ctx.router.navigateByUrl('/urunler/9');
    expect(spy).not.toHaveBeenCalled();
  });

  it('does not trap Tab while the drawer is closed', async () => {
    const ctx = await setup();
    expect(press('Tab').defaultPrevented).toBe(false);
  });

  it('does not render the collapse toggle in drawer mode, so it cannot be a focus candidate', async () => {
    const ctx = await setup();
    await click(ctx, '.menu-toggle');
    expect(ctx.el.querySelector('.collapse-toggle')).toBeNull();
    expect(navLink(ctx.el).getAttribute('aria-label')).toBeNull();
  });

  it('with no nav items the drawer shows an empty-state text, focuses Kapat, and Tab stays on it', async () => {
    const ctx = await setup({ permissions: [] });
    await click(ctx, '.menu-toggle');
    expect(sidenav(ctx.el).querySelector('.nav-empty')?.textContent).toContain('menü öğesi yok');
    expect(document.activeElement).toBe(closeBtn(ctx.el));
    expect(press('Tab').defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(closeBtn(ctx.el));
  });

  // ---- Collapse / rail -------------------------------------------------------------------

  it('collapse toggle has a constant label and only aria-pressed changes; rail labels links', async () => {
    const ctx = await setup({ width: 1100 });
    const toggle = ctx.el.querySelector<HTMLButtonElement>('.collapse-toggle')!;
    expect(toggle.getAttribute('aria-label')).toBe('Menüyü daralt');
    expect(toggle.getAttribute('aria-pressed')).toBe('false');
    expect(navLink(ctx.el).getAttribute('aria-label')).toBeNull();
    await click(ctx, '.collapse-toggle');
    expect(toggle.getAttribute('aria-label')).toBe('Menüyü daralt');
    expect(toggle.getAttribute('aria-pressed')).toBe('true');
    expect(ctx.el.querySelector('.shell')!.classList).toContain('rail');
    expect(navLink(ctx.el).getAttribute('aria-label')).toBe('Ürünler');
    expect(navLink(ctx.el).getAttribute('title')).toBe('Ürünler');
  });

  it('shows no collapse toggle and no rail labels at >= 1280, even if collapsed earlier', async () => {
    const ctx = await setup({ width: 1100 });
    await click(ctx, '.collapse-toggle');
    window.innerWidth = 1400;
    window.dispatchEvent(new Event('resize'));
    await settle(ctx);
    expect(ctx.el.querySelector('.collapse-toggle')).toBeNull();
    expect(ctx.el.querySelector('.shell')!.classList).not.toContain('rail');
    expect(navLink(ctx.el).getAttribute('aria-label')).toBeNull();
  });

  // ---- User menu -------------------------------------------------------------------------

  it('user menu: aria-expanded/aria-controls consistent, Escape returns focus to the button', async () => {
    const ctx = await setup();
    const button = ctx.el.querySelector<HTMLButtonElement>('.user-button')!;
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(button.hasAttribute('aria-controls')).toBe(false);
    await click(ctx, '.user-button');
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(button.getAttribute('aria-controls')).toBe('user-menu');
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
    expect(document.activeElement).toBe(ctx.el.querySelector('#user-menu [role^="menuitem"]'));
    expect(document.activeElement?.getAttribute('role')).toBe('menuitem');

    press('Escape');
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(button.hasAttribute('aria-controls')).toBe(false);
    expect(document.activeElement).toBe(button);
  });

  it('user menu closes on an outside click but not on an inside click', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    ctx.el.querySelector<HTMLElement>('.menu')!.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  it('user menu closes when focus leaves it, and stays open when focus moves within it', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    const item = ctx.el.querySelector<HTMLElement>('#user-menu [role="menuitem"]')!;
    item.dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: ctx.el.querySelector('.user-button') }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
    item.dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: ctx.el.querySelector('#quick-variant') }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  it('focusout with a null relatedTarget keeps the user menu open; an outside click then closes it', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    ctx.el
      .querySelector<HTMLElement>('#user-menu button[role="menuitem"]')!
      .dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: null }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  it('user menu closes on a route change', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    await ctx.router.navigateByUrl('/urunler/3');
    await settle(ctx);
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  // ---- Sidebar user card (>= 1280) -----------------------------------------------------------
  // The breakpoint is CSS for the topbar chip (display:none from 1280, not testable in jsdom) and a viewport signal for
  // the card, so below 1280 there is exactly one user trigger in the DOM and from 1280 both exist.

  const card = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('#sidenav #user-card-button')!;

  it('renders the user card in the sidebar footer only from 1280, keeping the topbar chip in the DOM for CSS to hide', async () => {
    const narrow = await setup({ width: 1279 });
    expect(narrow.el.querySelector('.sidebar-user')).toBeNull();
    expect(narrow.el.querySelector('.topbar .user-button')).not.toBeNull();
    TestBed.resetTestingModule();

    const wide = await setup({ width: 1400 });
    const el = wide.el;
    expect(card(el)).not.toBeNull();
    expect(el.querySelector('.topbar .user-button')).not.toBeNull();
    expect(card(el).querySelector('.avatar')?.textContent?.trim()).toBe('AY');
    expect(card(el).querySelector('.user-name')?.textContent).toContain('Ayşe Yılmaz');
    expect(card(el).querySelector('.user-role')?.textContent).toContain('Yönetici');
    expect(card(el).getAttribute('aria-haspopup')).toBe('menu');
    expect(card(el).getAttribute('aria-expanded')).toBe('false');
    expect(card(el).hasAttribute('aria-controls')).toBe(false);
    expect(card(el).querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');
    expect(el.querySelector('.sidenav-footer')).toBeNull(); // no collapse toggle, no empty footer block
  });

  it('no user card on the login page', async () => {
    const ctx = await setup({ anonymous: true, width: 1400, routeConfig: appRoutes });
    expect(ctx.el.querySelector('.sidebar-user')).toBeNull();
  });

  it('the card opens the same menu inside the sidebar (CSS places it upward), focuses Çıkış and Escape returns focus to the card', async () => {
    const ctx = await setup({ width: 1400 });
    await click(ctx, '#user-card-button');
    expect(card(ctx.el).getAttribute('aria-expanded')).toBe('true');
    expect(card(ctx.el).getAttribute('aria-controls')).toBe('user-menu');
    const menu = ctx.el.querySelector('.sidebar-user #user-menu')!;
    expect(menu.getAttribute('role')).toBe('menu');
    expect(menu.getAttribute('aria-labelledby')).toBe('user-card-button');
    expect(ctx.el.querySelectorAll('#user-menu').length).toBe(1);
    expect(ctx.el.querySelector<HTMLElement>('.topbar .user-button')!.getAttribute('aria-expanded')).toBe('false');
    expect(Array.from(menu.querySelectorAll('[role^="menuitem"]')).map((i) => i.textContent?.trim())).toEqual(['Şifremi değiştir', 'Çıkış']);
    expect(document.activeElement).toBe(menu.querySelector('[role="menuitem"]'));

    press('Escape');
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
    expect(card(ctx.el).getAttribute('aria-expanded')).toBe('false');
    expect(document.activeElement).toBe(card(ctx.el));
  });

  it('the card toggles closed, closes on an outside click and when focus tabs out, and supports arrow keys', async () => {
    const ctx = await setup({ width: 1400 });
    await click(ctx, '#user-card-button');
    const item = ctx.el.querySelector<HTMLElement>('#user-menu button[role="menuitem"]')!;
    expect(arrow(item, 'ArrowDown').defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(item);
    ctx.el.querySelector<HTMLElement>('#user-menu')!.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull(); // inside click keeps it open
    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();

    await click(ctx, '#user-card-button');
    ctx.el
      .querySelector<HTMLElement>('#user-menu button[role="menuitem"]')!
      .dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: ctx.el.querySelector('#quick-variant') }));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();

    await click(ctx, '#user-card-button');
    await click(ctx, '#user-card-button');
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  it('only one user menu is open at a time (card and topbar chip)', async () => {
    const ctx = await setup({ width: 1400 });
    await click(ctx, '#user-card-button');
    await click(ctx, '.topbar .user-button');
    expect(ctx.el.querySelectorAll('#user-menu').length).toBe(1);
    expect(ctx.el.querySelector('.topbar #user-menu')).not.toBeNull();
    expect(card(ctx.el).getAttribute('aria-expanded')).toBe('false');
    await click(ctx, '#user-card-button');
    expect(ctx.el.querySelector('.sidebar-user #user-menu')).not.toBeNull();
    expect(ctx.el.querySelector('.topbar #user-menu')).toBeNull();
  });

  it('logout from the sidebar card signs out and goes to /giris', async () => {
    const ctx = await setup({ width: 1400 });
    await click(ctx, '#user-card-button');
    await click(ctx, '#user-menu button[role="menuitem"]');
    expect(ctx.api.logout).toHaveBeenCalled();
    expect(ctx.router.url).toBe('/giris');
    expect(ctx.el.querySelector('.sidebar-user')).toBeNull();
  });

  it('shrinking below 1280 removes the card and closes a menu it opened; the topbar chip then serves', async () => {
    const ctx = await setup({ width: 1400 });
    await click(ctx, '#user-card-button');
    window.innerWidth = 1100;
    window.dispatchEvent(new Event('resize'));
    await settle(ctx);
    expect(ctx.el.querySelector('.sidebar-user')).toBeNull();
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
    await click(ctx, '.topbar .user-button');
    expect(ctx.el.querySelector('.topbar #user-menu')).not.toBeNull();
  });

  it('a menu opened from the topbar chip stays open when the viewport changes within its range', async () => {
    const ctx = await setup({ width: 1100 });
    await click(ctx, '.user-button');
    window.innerWidth = 1200;
    window.dispatchEvent(new Event('resize'));
    await settle(ctx);
    expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
  });

  // ---- Theme toggle button -----------------------------------------------------------------

  const arrow = (target: Element, key: string) => {
    const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
    target.dispatchEvent(event);
    return event;
  };
  const themeBtn = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('#theme-button')!;
  const themeStatus = (el: HTMLElement) => el.querySelector('.theme-menu [role="status"]')!;

  it('theme button sits between the finder and the user chip as a direct button with a decorative icon', async () => {
    const ctx = await setup();
    const btn = themeBtn(ctx.el);
    expect(btn).not.toBeNull();
    expect(btn.getAttribute('aria-label')).toBe('Koyu temaya geç');
    expect(btn.getAttribute('title')).toBe('Koyu temaya geç');
    expect(btn.getAttribute('aria-haspopup')).toBeNull();
    expect(btn.getAttribute('aria-expanded')).toBeNull();
    expect(btn.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');
    expect(ctx.el.querySelector('#theme-menu')).toBeNull();
    const bar = ctx.el.querySelector('.topbar')!;
    const order = Array.from(bar.children).map((c) => c.className.split(' ')[0]);
    expect(order.indexOf('quick-search')).toBeLessThan(order.indexOf('theme-menu'));
    expect(order.indexOf('theme-menu')).toBe(order.indexOf('user-menu') - 1);
  });

  it('one click flips light to dark and back, persists the explicit choice and announces it', async () => {
    const ctx = await setup();
    expect(themeStatus(ctx.el).getAttribute('aria-live')).toBe('polite');
    expect(themeStatus(ctx.el).textContent).toContain('Tema: Açık');
    expect(themeBtn(ctx.el).querySelector('circle')).not.toBeNull(); // sun = current light

    await click(ctx, '#theme-button');
    expect(document.documentElement.getAttribute('data-theme')).toBe('dark');
    expect(window.localStorage.getItem('ym-theme')).toBe('dark');
    expect(themeStatus(ctx.el).textContent).toContain('Tema: Koyu');
    expect(themeBtn(ctx.el).getAttribute('aria-label')).toBe('Açık temaya geç');
    expect(themeBtn(ctx.el).querySelector('circle')).toBeNull(); // moon

    await click(ctx, '#theme-button');
    expect(document.documentElement.getAttribute('data-theme')).toBe('light');
    expect(window.localStorage.getItem('ym-theme')).toBe('light');
    expect(themeBtn(ctx.el).getAttribute('aria-label')).toBe('Koyu temaya geç');
  });

  it('user menu holds only Çıkış, with no theme items', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    const items = Array.from(ctx.el.querySelectorAll<HTMLElement>('#user-menu [role^="menuitem"]'));
    expect(items.map((i) => i.textContent?.trim())).toEqual(['Şifremi değiştir', 'Çıkış']);
    expect(arrow(items[0], 'ArrowDown').defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(items[1]);
  });

  it('clicking the theme button leaves an open user menu to the outside-click rule', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    await click(ctx, '#theme-button');
    expect(ctx.el.querySelector('#user-menu')).toBeNull();
  });

  it('shows no theme control on the login page', async () => {
    const ctx = await setup({ anonymous: true, routeConfig: appRoutes });
    expect(ctx.el.querySelector('.user-menu')).toBeNull();
    expect(ctx.el.querySelector('#theme-button')).toBeNull();
  });

  // ---- Logout ----------------------------------------------------------------------------

  it('logout via Çıkış calls the API, drops the shell and goes to /giris', async () => {
    const ctx = await setup();
    await click(ctx, '.user-button');
    await click(ctx, '#user-menu button[role="menuitem"]');
    expect(ctx.api.logout).toHaveBeenCalled();
    expect(ctx.router.url).toBe('/giris');
    expect(ctx.el.querySelector('.shell')).toBeNull();
  });

  it('logout still signs out locally when the API call fails', async () => {
    const ctx = await setup({ logout: vi.fn().mockRejectedValue(new Error('500')) });
    await click(ctx, '.user-button');
    await click(ctx, '#user-menu button[role="menuitem"]');
    expect(ctx.api.logout).toHaveBeenCalled();
    expect(TestBed.inject(SessionService).isAuthenticated()).toBe(false);
    expect(ctx.router.url).toBe('/giris');
    expect(ctx.el.querySelector('.shell')).toBeNull();
  });

  // ---- Shell visibility depends on the route ------------------------------------------------

  describe('shell on public routes', () => {
    it('authenticated session on /giris renders the login page without any shell', async () => {
      const ctx = await setup({ url: '/giris', routeConfig: appRoutes });
      expect(TestBed.inject(SessionService).isAuthenticated()).toBe(true);
      expect(appRoutes.find((r) => r.path === 'giris')?.data).toEqual({ shell: false });
      expect(ctx.el.querySelector('.sidenav')).toBeNull();
      expect(ctx.el.querySelector('.topbar')).toBeNull();
      expect(ctx.el.querySelector('form.quick-search')).toBeNull();
      expect(ctx.el.querySelector('.user-menu')).toBeNull();
      expect(ctx.el.querySelector('.scrim')).toBeNull();
      expect(ctx.el.querySelector('.login-page h1')).not.toBeNull();
      expect(ctx.el.querySelector('.app-frame')!.classList.contains('shell')).toBe(false);
      expect(ctx.el.querySelector('.content')!.classList.contains('bare')).toBe(true);
    });

    it('authenticated session on /urunler renders the shell, finder and user menu', async () => {
      const ctx = await setup({ url: '/urunler', routeConfig: appRoutes });
      expect(ctx.el.querySelector('.app-frame')!.classList.contains('shell')).toBe(true);
      expect(ctx.el.querySelector('.sidenav')).not.toBeNull();
      expect(ctx.el.querySelector('form.quick-search')).not.toBeNull();
      expect(ctx.el.querySelector('.user-menu')).not.toBeNull();
    });

    it('anonymous /giris renders no shell', async () => {
      const ctx = await setup({ anonymous: true, routeConfig: appRoutes });
      expect(ctx.el.querySelector('.shell')).toBeNull();
      expect(ctx.el.querySelector('.topbar')).toBeNull();
    });

    it('logout from /urunler goes to /giris and removes the shell', async () => {
      const ctx = await setup({ url: '/urunler', routeConfig: appRoutes });
      await click(ctx, '.user-button');
      await click(ctx, '#user-menu button[role="menuitem"]');
      expect(ctx.router.url).toBe('/giris');
      expect(ctx.el.querySelector('.sidenav')).toBeNull();
      expect(ctx.el.querySelector('form.quick-search')).toBeNull();
    });

    it('anonymous direct /urunler still redirects to /giris with returnUrl', async () => {
      const ctx = await setup({ anonymous: true, url: '/urunler', routeConfig: appRoutes });
      expect(ctx.router.url).toContain('/giris');
      expect(ctx.router.url).toContain('returnUrl');
      expect(ctx.el.querySelector('.shell')).toBeNull();
    });

    it('renders no shell before the first navigation ended', async () => {
      const ctx = await setup({ url: null, routeConfig: appRoutes });
      expect(TestBed.inject(SessionService).isAuthenticated()).toBe(true);
      expect(ctx.el.querySelector('.topbar')).toBeNull();
      expect(ctx.el.querySelector('.sidenav')).toBeNull();
    });

    it('resets the drawer when the shell is hidden', async () => {
      const ctx = await setup({ url: '/urunler', routeConfig: appRoutes, width: 800 });
      await click(ctx, '.menu-toggle');
      expect(ctx.el.querySelector('#sidenav.open')).not.toBeNull();
      expect(ctx.el.querySelector('.main-col')!.hasAttribute('inert')).toBe(true);
      await ctx.router.navigateByUrl('/giris');
      await settle(ctx);
      expect(ctx.el.querySelector('.scrim')).toBeNull();
      expect(ctx.el.querySelector('.sidenav')).toBeNull();
      expect(ctx.el.querySelector('.main-col')!.hasAttribute('inert')).toBe(false);
      await ctx.router.navigateByUrl('/urunler');
      await settle(ctx);
      expect(ctx.el.querySelector('#sidenav.open')).toBeNull();
      expect(ctx.el.querySelector('.scrim')).toBeNull();
    });

    it('resets the user menu when the shell is hidden', async () => {
      const ctx = await setup({ url: '/urunler', routeConfig: appRoutes, width: 800 });
      await click(ctx, '.user-button');
      expect(ctx.el.querySelector('#user-menu')).not.toBeNull();
      await ctx.router.navigateByUrl('/giris');
      await settle(ctx);
      expect(ctx.el.querySelector('.user-menu')).toBeNull();
      await ctx.router.navigateByUrl('/urunler');
      await settle(ctx);
      expect(ctx.el.querySelector('#user-menu')).toBeNull();
    });

    it('does not leak finder text or error to the next user after logout', async () => {
      const ctx = await setup({ url: '/urunler', routeConfig: appRoutes });
      await search(ctx, '12x');
      expect(ctx.el.querySelector('#quick-err')).not.toBeNull();
      await click(ctx, '.user-button');
      await click(ctx, '#user-menu button[role="menuitem"]');
      expect(ctx.router.url).toBe('/giris');
      await TestBed.inject(SessionService).login('bob', 'pw');
      await ctx.router.navigateByUrl('/urunler');
      await settle(ctx);
      expect(ctx.el.querySelector<HTMLInputElement>('#quick-variant')!.value).toBe('');
      expect(ctx.el.querySelector('#quick-err')).toBeNull();
    });
  });

  // ---- Finder ----------------------------------------------------------------------------

  it('finder navigates for a valid VariantId', async () => {
    const ctx = await setup();
    const nav = vi.spyOn(ctx.router, 'navigate').mockResolvedValue(true);
    await search(ctx, '42');
    expect(nav).toHaveBeenCalledWith(['/urunler', 42]);
  });

  it.each([
    ['empty', ''],
    ['non-numeric', '12x'],
    ['overflow', '2147483648'],
    ['zero', '0'],
  ])('finder rejects %s input inline without navigating, then clears on input', async (_name, text) => {
    const ctx = await setup();
    const nav = vi.spyOn(ctx.router, 'navigate');
    await search(ctx, text);
    expect(nav).not.toHaveBeenCalled();
    expect(ctx.el.querySelector('#quick-err')?.textContent).toContain('Geçerli bir Varyant No');
    expect(ctx.el.querySelector('#quick-variant')!.getAttribute('aria-describedby')).toBe('quick-err');
    expect(ctx.el.querySelector('#quick-variant')!.getAttribute('aria-invalid')).toBe('true');

    const input = ctx.el.querySelector<HTMLInputElement>('#quick-variant')!;
    input.value = '12';
    input.dispatchEvent(new Event('input'));
    ctx.fixture.detectChanges();
    expect(ctx.el.querySelector('#quick-err')).toBeNull();
    expect(input.hasAttribute('aria-describedby')).toBe(false);
    expect(ctx.el.querySelector('#quick-help')).toBeNull();
  });

  it('finder rejects non-numeric text such as abc', async () => {
    const ctx = await setup();
    const nav = vi.spyOn(ctx.router, 'navigate');
    await search(ctx, 'abc');
    expect(nav).not.toHaveBeenCalled();
    expect(ctx.el.querySelector('#quick-err')?.getAttribute('role')).toBe('alert');
  });

  it('finder shows its visible label, no helper text and no aria-describedby without an error', async () => {
    const { el } = await setup();
    expect(el.querySelector('label[for="quick-variant"]')?.textContent).toContain('Varyant No ile Git');
    expect(el.querySelector('#quick-help')).toBeNull();
    expect(el.textContent).not.toContain('Yalnızca rakam');
    expect(el.querySelector('#quick-variant')!.hasAttribute('aria-describedby')).toBe(false);
    expect(el.querySelector('form.quick-search .finder-row button.btn-primary')?.textContent).toContain('Git');
  });

  // ---- Hypothesis: double product-list request on login -> products ---------------------------

  it('activates the routed page once when the shell swaps in after login (no duplicate list request)', async () => {
    const listVariants = vi.fn().mockResolvedValue({ items: [], totalCount: 0 });
    const ctx = await setup({
      anonymous: true,
      listVariants,
      routeConfig: [
        { path: 'giris', component: Page },
        { path: 'urunler', component: CountingPage },
      ],
    });
    expect(ctx.el.querySelector('.shell')).toBeNull();
    // Same order as LoginComponent.submit(): session.login(), then navigate without an explicit change detection in between.
    await TestBed.inject(SessionService).login('ayse', 'pw');
    await ctx.router.navigateByUrl('/urunler');
    await ctx.fixture.whenStable();
    ctx.fixture.detectChanges();
    await ctx.fixture.whenStable();
    expect(ctx.el.querySelector('.shell')).not.toBeNull();
    expect(listVariants).toHaveBeenCalledTimes(1);
  });
});
