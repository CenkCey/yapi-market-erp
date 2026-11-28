import { Component, ElementRef, HostListener, Injector, afterNextRender, computed, effect, inject, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import {
  NavigationCancel,
  NavigationEnd,
  NavigationError,
  NavigationSkipped,
  Router,
  RouterLink,
  RouterLinkActive,
  RouterOutlet,
} from '@angular/router';
import { ApiClient, parseVariantId } from '@yapi/shared-client';
import { roleLabel } from './core/roles';
import { NgTemplateOutlet } from '@angular/common';
import { ProcurementBus } from './procurement/procurement-common';
import { SessionService } from './core/session.service';
import { ThemeService, themeLabel } from './core/theme.service';
import { hasLayout, trapTarget, visibleFocusable } from './shell/focus-utils';
import { navIconPaths, userInitials } from './shell/nav-icons';
import { NAV_GROUPS, collectRoutePaths, visibleNavGroups } from './shell/nav.config';

/** Below this width the sidebar is an off-canvas drawer (matches the 1024px CSS breakpoint). */
const DRAWER_BELOW = 1024;
/** From this width the sidebar is always expanded (no rail, no collapse toggle). */
const EXPANDED_FROM = 1280;

type FocusTarget = 'trigger' | 'main' | 'keep';
/** Which trigger opened the user menu: the topbar chip (< 1280) or the sidebar user card (>= 1280). */
type UserMenuSource = 'topbar' | 'sidebar';

@Component({
  imports: [NgTemplateOutlet, RouterOutlet, RouterLink, RouterLinkActive, FormsModule],
  selector: 'app-root',
  templateUrl: './app.html',
})
export class App {
  protected readonly session = inject(SessionService);
  protected readonly theme = inject(ThemeService); // injected so the theme is applied from app start
  protected readonly themeStatus = computed(() => `Tema: ${themeLabel(this.theme.resolved())}`);
  /** Names the action (target theme); the icon shows the current theme. */
  protected readonly themeButtonLabel = computed(() => (this.theme.resolved() === 'dark' ? 'Açık temaya geç' : 'Koyu temaya geç'));
  private readonly router = inject(Router);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  private readonly drawerToggle = viewChild<ElementRef<HTMLButtonElement>>('drawerToggle');
  private readonly userButton = viewChild<ElementRef<HTMLButtonElement>>('userButton');
  private readonly userCardButton = viewChild<ElementRef<HTMLButtonElement>>('userCardButton');
  private pendingMainFocus = false;

  protected readonly viewportWidth = signal(window.innerWidth);
  protected readonly drawerOpen = signal(false);
  protected readonly collapsed = signal(false);
  protected readonly userMenuOpen = signal(false);
  protected readonly userMenuSource = signal<UserMenuSource>('topbar');
  protected searchText = '';
  protected readonly searchError = signal<string | null>(null);

  /** True once the first navigation ended (no shell flash before the route is known). */
  private readonly navSettled = signal(false);
  /** True when the active route opts out of the shell (`data: { shell: false }`, e.g. /giris). */
  private readonly publicRoute = signal(false);
  /** The shell (sidebar, topbar, finder, user menu) needs a session AND a non-public active route. */
  // A forced password change uses the login layout: no sidebar to click into 403 walls (W16 8.1).
  protected readonly showShell = computed(() => this.session.isAuthenticated() && this.navSettled() && !this.publicRoute() && !this.session.currentUser()?.mustChangePassword);

  /** From this width the user chip moves from the topbar (hidden by CSS) into the sidebar footer card. */
  protected readonly showUserCard = computed(() => this.showShell() && this.viewportWidth() >= EXPANDED_FROM);

  /** The collapse toggle exists only in the 1024-1279 rail range (never in drawer mode). */
  protected readonly canCollapse = computed(() => this.viewportWidth() >= DRAWER_BELOW && this.viewportWidth() < EXPANDED_FROM);
  /** Rail is shown only when actually collapsible and collapsed. */
  protected readonly railActive = computed(() => this.canCollapse() && this.collapsed());

  protected readonly navGroups = computed(() => {
    const known = new Set(collectRoutePaths(this.router.config));
    return visibleNavGroups(NAV_GROUPS, this.session.currentUser()?.permissions ?? [], (path) => known.has(path));
  });

  protected readonly mainGroups = computed(() => this.navGroups().filter((g) => !g.pinned));
  protected readonly pinnedGroups = computed(() => this.navGroups().filter((g) => g.pinned));

  protected readonly initials = computed(() => userInitials(this.session.currentUser()?.displayName));

  protected readonly iconPaths = navIconPaths;

  private readonly api = inject(ApiClient);
  /** W10 nav badge: IN_TRANSIT (Receive holders) plus DISCREPANCY (Resolve holders) totals; read on route entry only, never polled. */
  protected readonly teslimBadge = signal(0);

  /** W10 nav badge: pending procurement requests; read on route entry and after a procurement write, never polled. */
  protected readonly procBadge = signal(0);
  private readonly procBus = inject(ProcurementBus);

  private async refreshProcBadge(): Promise<void> {
    if (!this.session.currentUser()?.permissions.includes('Stock.Read') || !collectRoutePaths(this.router.config).includes('/tedarik/talepler')) return;
    try {
      this.procBadge.set((await this.api.listProcurementRequests({ status: 'PENDING_APPROVAL', pageSize: 1 })).totalCount);
    } catch {
      this.procBadge.set(0);
    }
  }

  private async refreshTeslimBadge(): Promise<void> {
    const perms = this.session.currentUser()?.permissions ?? [];
    const want = [perms.includes('Replenishment.Receive') && 'IN_TRANSIT', perms.includes('Discrepancy.Resolve') && 'DISCREPANCY'].filter((s): s is 'IN_TRANSIT' | 'DISCREPANCY' => !!s);
    if (!perms.includes('Stock.Read') || want.length === 0 || !collectRoutePaths(this.router.config).includes('/stok/teslimler')) return;
    try {
      const pages = await Promise.all(want.map((status) => this.api.listReplenishmentShipments({ status: [status], pageSize: 1 })));
      this.teslimBadge.set(pages.reduce((n, p) => n + p.totalCount, 0));
    } catch {
      this.teslimBadge.set(0); // a failed count shows no badge
    }
  }

  constructor() {
    // Shell hidden (public route or signed out): reset drawer and user menu state.
    effect(() => {
      if (!this.showShell()) {
        untracked(() => {
          this.drawerOpen.set(false);
          this.userMenuOpen.set(false);
          this.searchText = '';
          this.searchError.set(null);
        });
      }
    });
    effect(() => {
      if (this.procBus.version() > 0 && this.session.isAuthenticated()) untracked(() => void this.refreshProcBadge());
    });
    void this.session.restore();
    this.router.events.pipe(takeUntilDestroyed()).subscribe((event) => {
      if (event instanceof NavigationEnd) {
        this.publicRoute.set(this.activeRouteIsPublic());
        this.navSettled.set(true);
        if (this.session.isAuthenticated() && !this.publicRoute()) { void this.refreshTeslimBadge(); void this.refreshProcBadge(); }
        this.closeUserMenu();
        const wasOpen = this.drawerOpen();
        this.closeDrawer(wasOpen || this.pendingMainFocus ? 'main' : 'keep');
        this.pendingMainFocus = false;
      } else if (
        event instanceof NavigationCancel ||
        event instanceof NavigationSkipped ||
        event instanceof NavigationError
      ) {
        this.pendingMainFocus = false;
      }
    });
  }

  private activeRouteIsPublic(): boolean {
    let route = this.router.routerState.snapshot.root;
    while (route.firstChild) route = route.firstChild;
    return route.data['shell'] === false;
  }

  protected roleText(): string {
    return (this.session.currentUser()?.roles ?? []).map(roleLabel).join(', ');
  }

  // ---- Drawer ------------------------------------------------------------------------------

  protected openDrawer(): void {
    this.closeUserMenu();
    this.drawerOpen.set(true);
    afterNextRender(
      () => {
        const nav = this.sidenav();
        if (!nav) return;
        (visibleFocusable(nav)[0] ?? nav).focus();
      },
      { injector: this.injector },
    );
  }

  /** The single close path: Escape, scrim, link click, route change and resize all end here. */
  protected closeDrawer(target: FocusTarget): void {
    if (!this.drawerOpen()) {
      if (target === 'main') this.focusMainAfterRender();
      return;
    }
    this.drawerOpen.set(false);
    if (target === 'trigger') this.focusTriggerAfterRender();
    else if (target === 'main') this.focusMainAfterRender();
  }

  protected onNavLinkClick(event: MouseEvent, path: string): void {
    // Modified or non-primary clicks keep native behaviour (new tab/window); the drawer and focus stay untouched.
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    const sameUrl = this.router.serializeUrl(this.router.createUrlTree([path])) === this.router.url;
    // Only a real navigation may claim focus later; a same-URL click emits no NavigationEnd and must not leave a stale flag.
    this.pendingMainFocus = !sameUrl;
    if (this.drawerOpen()) this.closeDrawer('main');
  }

  @HostListener('document:keydown', ['$event'])
  protected onKeydown(event: KeyboardEvent): void {
    if (event.key !== 'Tab' || !this.drawerOpen()) return;
    const nav = this.sidenav();
    if (!nav) return;
    const target = trapTarget(visibleFocusable(nav), document.activeElement, event.shiftKey, nav);
    if (target) {
      event.preventDefault();
      target.focus();
    }
  }

  @HostListener('document:keydown.escape')
  protected onEscape(): void {
    if (this.userMenuOpen()) {
      this.userMenuOpen.set(false);
      this.userTrigger()?.nativeElement.focus();
    } else {
      this.closeDrawer('trigger');
    }
  }

  @HostListener('window:resize')
  protected onResize(): void {
    this.viewportWidth.set(window.innerWidth);
    // The trigger that opened the user menu disappears (topbar chip >= 1280, sidebar card < 1280): close the menu.
    if (this.userMenuOpen() && (this.userMenuSource() === 'sidebar') !== (window.innerWidth >= EXPANDED_FROM)) {
      this.userMenuOpen.set(false);
    }
    if (this.drawerOpen() && window.innerWidth >= DRAWER_BELOW) {
      const nav = this.sidenav();
      const focusInside = !!nav && nav.contains(document.activeElement);
      this.closeDrawer(focusInside ? 'main' : 'keep');
    }
  }

  private sidenav(): HTMLElement | null {
    return this.host.nativeElement.querySelector<HTMLElement>('#sidenav');
  }

  private focusTriggerAfterRender(): void {
    afterNextRender(
      () => {
        const trigger = this.drawerToggle()?.nativeElement;
        // The trigger is hidden at >= 1024px; fall back to main so focus never lands on nothing.
        if (trigger && hasLayout(trigger)) trigger.focus();
        else this.focusMain();
      },
      { injector: this.injector },
    );
  }

  private focusMainAfterRender(): void {
    afterNextRender(() => this.focusMain(), { injector: this.injector });
  }

  /** Moves focus to the page heading (or main) of the current page; used after navigation and by the skip link. */
  protected focusMain(): void {
    const root = this.host.nativeElement;
    const target =
      root.querySelector<HTMLElement>('.content main h1') ??
      root.querySelector<HTMLElement>('.content main') ??
      root.querySelector<HTMLElement>('.content');
    if (!target) return;
    if (!target.hasAttribute('tabindex')) target.setAttribute('tabindex', '-1');
    target.focus();
  }

  protected onSkipLink(event: Event): void {
    event.preventDefault(); // a bare "#main" would resolve against <base href="/"> and leave the page
    this.focusMain();
  }

  // ---- User menu ---------------------------------------------------------------------------

  protected userMenuOpenFor(source: UserMenuSource): boolean {
    return this.userMenuOpen() && this.userMenuSource() === source;
  }

  private userTrigger(): ElementRef<HTMLButtonElement> | undefined {
    return this.userMenuSource() === 'sidebar' ? this.userCardButton() : this.userButton();
  }

  protected toggleUserMenu(source: UserMenuSource = 'topbar'): void {
    const open = !this.userMenuOpenFor(source);
    this.userMenuSource.set(source);
    this.userMenuOpen.set(open);
    if (open) {
      afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('#user-menu [role^="menuitem"]')?.focus(), {
        injector: this.injector,
      });
    }
  }

  // ---- Theme toggle ------------------------------------------------------------------------

  /** Flips the currently resolved theme (also from "system") and persists the explicit choice. */
  protected toggleTheme(): void {
    this.theme.setPreference(this.theme.resolved() === 'dark' ? 'light' : 'dark'); // the live region announces it
  }

  /** Roving focus for the menu items: Arrow Up/Down wrap, Home/End jump. Escape is handled globally. */
  protected onMenuKeydown(event: KeyboardEvent, menuId: string): void {
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
    const menu = this.host.nativeElement.querySelector<HTMLElement>('#' + menuId);
    if (!menu) return;
    const items = Array.from(menu.querySelectorAll<HTMLElement>('[role^="menuitem"]'));
    if (items.length === 0) return;
    const current = items.indexOf(document.activeElement as HTMLElement);
    let next: number;
    if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = items.length - 1;
    else if (event.key === 'ArrowDown') next = current < 0 ? 0 : (current + 1) % items.length;
    else next = current < 0 ? items.length - 1 : (current - 1 + items.length) % items.length;
    event.preventDefault();
    items[next].focus();
  }

  private closeUserMenu(): void {
    this.userMenuOpen.set(false);
  }

  @HostListener('document:click', ['$event'])
  protected onDocumentClick(event: Event): void {
    if (this.userMenuOpen()) {
      const menu = this.host.nativeElement.querySelector(this.userMenuSource() === 'sidebar' ? '.sidebar-user' : '.user-menu');
      if (menu && !menu.contains(event.target as Node)) this.userMenuOpen.set(false);
    }
  }

  /**
   * Focus left the menu to another element: close. A null relatedTarget (click on non-focusable area, Safari
   * button clicks) is left to the outside-click handler so the menu item click is not swallowed.
   */
  protected onUserMenuFocusOut(event: FocusEvent): void {
    const next = event.relatedTarget as Node | null;
    const menu = event.currentTarget as HTMLElement | null; // the topbar .user-menu or the .sidebar-user that owns the focus
    if (next && menu && !menu.contains(next)) this.closeUserMenu();
  }

  // ---- Finder / session --------------------------------------------------------------------

  protected async quickSearch(): Promise<void> {
    const id = parseVariantId(this.searchText);
    if (id === null) {
      this.searchError.set('Geçerli bir Varyant No girin (1 ile 2147483647 arası, yalnızca rakam).');
      return;
    }
    this.searchError.set(null);
    this.searchText = '';
    this.closeDrawer('keep');
    await this.router.navigate(['/urunler', id]);
  }

  protected async logout(): Promise<void> {
    this.closeDrawer('keep');
    this.closeUserMenu();
    await this.session.logout();
  }
}
