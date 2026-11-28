import { Component, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, ReplenishmentRequestListItem } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { formatDateTime, formatQty } from '../core/format';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';
import { NavBadgesService } from '../shell/nav-badges';
import { OPEN_STATUSES, statusText, statusTone } from './status';

/** M05 list "Açık talepler". Trigger/progress lines are detail-only: the list item has no such fields. The whole row is the target. */
@Component({
  selector: 'app-requests-list',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent],
  host: { class: 'pg' },
  template: `
    <header class="hdr">
      <h1>Talepler<span class="sub">Açık @if (items(); as l) { · {{ l.length }} }</span></h1>
      <button type="button" class="hact refresh" [disabled]="loading()" (click)="load(true)"><svg icon="refresh"></svg><span>Yenile</span></button>
    </header>
    <ion-content>
      <ion-refresher slot="fixed" (ionRefresh)="pull($event)"><ion-refresher-content></ion-refresher-content></ion-refresher>
      <main class="screen">
        @if (notice(); as n) { <p class="banner banner-info" role="status"><svg icon="info"></svg><span>{{ n }}</span></p> }
        @if (error(); as e) {
          <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e.message }}</span></p>
          @if (e.kind !== 'forbidden' && e.kind !== 'unauthenticated') {
            <button type="button" class="btn2" (click)="load()"><svg icon="refresh"></svg>Tekrar dene</button>
          } @else {
            <a class="btn2" routerLink="/ana">Ana sayfaya dön</a>
          }
        }
        @if (loading() && !items()) {
          <div role="status" aria-label="Talepler yükleniyor" class="list"><span class="skel"></span><span class="skel"></span><span class="skel"></span></div>
        } @else if (items(); as list) {
          @if (list.length === 0 && !error()) {
            <div class="empty" role="status">
              <div class="ring ok"><svg icon="check"></svg></div>
              <p class="s24 b">Açık talep yok</p>
              <p class="muted">Raf asgari altına düşünce talep kendiliğinden açılır.</p>
            </div>
          }
          <div class="list two">
            @for (r of list; track r.replenishmentRequestId) {
              @let tone = statusTone(r.status);
              <a class="row req-card" [routerLink]="['/talep', r.replenishmentRequestId]">
                <span class="t">{{ r.productFamilyName }}</span>
                <span class="m">SKU: <span class="mono">{{ r.sku }}</span> · No <span class="mono">{{ r.variantId }}</span></span>
                <span class="q">{{ formatQty(r.quantity, r.unit.allowsFractionalQuantity) }}<small>{{ r.unit.name }}</small></span>
                <svg icon="chev" class="cv"></svg>
                <span class="ft"><span [class]="'st ' + tone[0]"><svg [icon]="tone[1]"></svg>{{ statusText(r.status) }}</span>
                  <time class="s13 muted" [attr.datetime]="r.createdAt">{{ formatDateTime(r.createdAt) }}</time></span>
              </a>
            }
          </div>
        }
      </main>
    </ion-content>
  `,
})
export class RequestsListComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly badges = inject(NavBadgesService);
  protected readonly items = signal<ReplenishmentRequestListItem[] | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly notice = signal<string | null>((inject(Router).getCurrentNavigation()?.extras.state?.['notice'] as string | undefined) ?? null);
  protected readonly formatQty = formatQty;
  protected readonly formatDateTime = formatDateTime;
  protected readonly statusText = statusText;
  protected readonly statusTone = statusTone;

  constructor() {
    void this.load();
  }

  protected async pull(event: Event): Promise<void> {
    await this.load(true);
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  protected async load(_refresh = false): Promise<void> {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set(null);
    try {
      const page = await this.api.listReplenishmentRequests({ status: [...OPEN_STATUSES], sort: '-createdAt', pageSize: 100 });
      this.items.set(page.items);
      this.badges.openRequests.set(page.totalCount);
    } catch (e) {
      const f = describeFailure(e);
      this.error.set({ kind: f.kind, message: f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.loading.set(false);
    }
  }
}
