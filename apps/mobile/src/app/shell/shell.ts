import { Component, computed, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterLink, RouterLinkActive } from '@angular/router';
import { IonRouterOutlet, NavController } from '@ionic/angular';
import { filter, map } from 'rxjs';
import { SessionService } from '../core/session.service';
import { ConnectivityService } from '../core/connectivity';
import { IconComponent } from '../shared/icon';
import { NavBadgesService } from './nav-badges';
import { isPushedRoute, visibleNavItems } from './nav-items';

/**
 * Authenticated shell: routed screen plus a role-based floating glass tab bar (portrait) / rail (landscape, CSS only), with
 * open-work badges on Talep and Teslim from already-loaded data. Hidden when it
 * would hold a single action and on pushed screens. Styles live in src/styles.scss.
 */
@Component({
  selector: 'app-shell',
  imports: [IonRouterOutlet, RouterLink, RouterLinkActive, IconComponent],
  template: `
    @if (offline()) {
      <p class="offline-band" role="status"><svg icon="warn"></svg><span>Sunucuya ulaşılamıyor. Bağlantı gelene kadar işlem yapılamaz.</span></p>
    }
    <ion-router-outlet />
    @if (showDock()) {
      <nav class="dock" aria-label="Ana gezinme">
        @for (item of items(); track item.route) {
          <a class="tab" [routerLink]="item.route" (click)="nav.setDirection('root', false)" routerLinkActive="on" ariaCurrentWhenActive="page"
            ><svg [icon]="item.icon"></svg><span>{{ item.label }}</span>@if (badges.forRoute(item.route); as n) {<span class="bd" aria-hidden="true">{{ n > 99 ? '99+' : n }}</span><span class="sr">{{ n }} açık</span>}</a
          >
        }
      </nav>
    }
  `,
  host: { '[class.has-dock]': 'showDock()', '[class.is-offline]': 'offline()' },
})
export class ShellComponent {
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  /** Dock tabs switch roots without the iOS push slide (ADR-053 device run: the slide showed half of the old page in landscape). */
  protected readonly nav = inject(NavController);
  protected readonly badges = inject(NavBadgesService);
  protected readonly offline = inject(ConnectivityService).offline;
  private readonly url = toSignal(this.router.events.pipe(filter((e) => e instanceof NavigationEnd), map((e) => e.urlAfterRedirects)), { initialValue: this.router.url });
  protected readonly items = computed(() => visibleNavItems(this.session.currentUser()));
  protected readonly showDock = computed(() => this.items().length > 1 && !isPushedRoute(this.url()));
}
