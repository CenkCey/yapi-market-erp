import { Component, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, ReplenishmentShipmentDetail } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { formatDateTime, formatQty } from '../core/format';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';
import { NavBadgesService } from '../shell/nav-badges';
import { PendingReceive, PendingReceiveStore } from './pending-receive';
import type { QueuedShipment } from './receive';

/** M06 list: IN_TRANSIT shipments plus own unknown-outcome receives (those may no longer be IN_TRANSIT on the server). */
@Component({
  selector: 'app-receive-list',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent],
  host: { class: 'pg' },
  template: `
    <header class="hdr">
      <h1>Teslim al<span class="sub">Yolda @if (items(); as l) { · {{ l.length }} sevkiyat }</span></h1>
      <button type="button" class="hact refresh" [disabled]="loading()" (click)="load()"><svg icon="refresh"></svg><span>Yenile</span></button>
    </header>
    <ion-content>
      <ion-refresher slot="fixed" (ionRefresh)="pull($event)"><ion-refresher-content></ion-refresher-content></ion-refresher>
      <main class="screen">
        @for (p of pending(); track p.shipmentId) {
          <a class="banner banner-warn" role="status" [routerLink]="['/teslim-al', p.shipmentId]"
            ><svg icon="clock"></svg><span>Sevkiyat {{ p.shipmentId }}: Sonucu bilinmiyor - Tekrar gönder</span><svg icon="chev"></svg></a>
        }
        @if (error(); as e) {
          <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e.message }}</span></p>
          @if (e.kind !== 'forbidden' && e.kind !== 'unauthenticated') {
            <button type="button" class="btn2" (click)="load()"><svg icon="refresh"></svg>Tekrar dene</button>
          } @else {
            <a class="btn2" routerLink="/ana">Ana sayfaya dön</a>
          }
        }
        @if (loading() && !items()) {
          <div role="status" aria-label="Sevkiyatlar yükleniyor" class="list"><span class="skel"></span><span class="skel"></span><span class="skel"></span></div>
        } @else if (items(); as list) {
          @if (list.length === 0 && !error()) {
            <div class="empty" role="status">
              <div class="ring ok"><svg icon="check"></svg></div>
              <p class="s24 b">Bekleyen sevkiyat yok</p>
              <p class="muted">Depo gönderdiğinde burada görünür.</p>
            </div>
          }
          <div class="list two">
            @for (s of list; track s.shipmentId; let i = $index) {
              <a class="row ship-card" [class.warn]="isPending(s.shipmentId)" [routerLink]="['/teslim-al', s.shipmentId]" [state]="{ queue: queueAfter(list, i) }">
                <span class="t">{{ s.productFamilyName }}</span>
                <span class="m">SKU: <span class="mono">{{ s.sku }}</span> · No <span class="mono">{{ s.variantId }}</span></span>
                <span class="q">{{ formatQty(s.quantity, s.unit.allowsFractionalQuantity) }}<small>{{ s.unit.name }}</small></span>
                <svg icon="chev" class="cv"></svg>
                <span class="ft">
                  @if (isPending(s.shipmentId)) {
                    <span class="st warn"><svg icon="clock"></svg>Sonucu bilinmiyor</span>
                  } @else {
                    <span class="s13 muted">{{ s.shippedBy.displayName }} · <time [attr.datetime]="s.shippedAt">{{ formatDateTime(s.shippedAt) }}</time></span>
                  }
                </span>
              </a>
            }
          </div>
        }
      </main>
    </ion-content>
  `,
})
export class ReceiveListComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly store = inject(PendingReceiveStore);
  private readonly badges = inject(NavBadgesService);
  protected readonly items = signal<ReplenishmentShipmentDetail[] | null>(null);
  protected readonly pending = signal<PendingReceive[]>([]);
  protected readonly loading = signal(false);
  protected readonly error = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly formatQty = formatQty;
  protected readonly formatDateTime = formatDateTime;

  constructor() {
    void this.load();
  }

  protected isPending(shipmentId: number): boolean {
    return this.pending().some((p) => p.shipmentId === shipmentId);
  }

  /** Rows after the tapped one, then the ones before it: the "Sıradaki teslimat" order on the result screen. */
  protected queueAfter(list: ReplenishmentShipmentDetail[], i: number): QueuedShipment[] {
    return [...list.slice(i + 1), ...list.slice(0, i)].map((s) => ({ shipmentId: s.shipmentId, name: s.productFamilyName, sku: s.sku }));
  }

  protected async pull(event: Event): Promise<void> {
    await this.load();
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  protected async load(): Promise<void> {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set(null);
    this.pending.set(await this.store.forUser(this.session.currentUser()?.userId).catch(() => []));
    try {
      const page = await this.api.listReplenishmentShipments({ status: 'IN_TRANSIT', pageSize: 100 });
      this.items.set(page.items);
      this.badges.inTransit.set(page.totalCount);
    } catch (e) {
      const f = describeFailure(e);
      this.error.set({ kind: f.kind, message: f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.loading.set(false);
    }
  }
}
