import { Component, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { IonContent, IonRefresher, IonRefresherContent } from '@ionic/angular';
import { ApiClient, ApiError, StockCountListItem } from '@yapi/shared-client';
import { FailureKind, describeFailure } from '../core/error-messages';
import { SessionService } from '../core/session.service';
import { ConnectivityService } from '../core/connectivity';
import { IconComponent } from '../shared/icon';
import { countStatusText, countTone } from './count';
import { PendingCount, PendingCountStore } from './pending-count';
import { formatDateTime } from '../core/format';

/**
 * M07 own counts: the server filters by creator (`createdBy=me`, contract 0.5.19); only the newest 100 are listed.
 */
@Component({
  selector: 'app-count-list',
  imports: [RouterLink, IonContent, IonRefresher, IonRefresherContent, IconComponent],
  host: { class: 'pg kpg' },
  template: `
    <header class="hdr">
      <h1>Sayım<span class="sub">Son sayımlarınız</span></h1>
      <button type="button" class="hact refresh" [disabled]="loading()" (click)="load()"><svg icon="refresh"></svg><span>Yenile</span></button>
    </header>
    <ion-content>
      <ion-refresher slot="fixed" (ionRefresh)="pull($event)"><ion-refresher-content></ion-refresher-content></ion-refresher>
      <main class="screen">
        @if (notice(); as n) { <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ n }}</span></p> }
        @if (error(); as e) {
          <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e.message }}</span></p>
          @if (e.kind !== 'forbidden' && e.kind !== 'unauthenticated') { <button type="button" class="btn2" (click)="load()"><svg icon="refresh"></svg>Tekrar dene</button> }
        }
        @if (loading() && !items()) {
          <div role="status" aria-label="Sayımlar yükleniyor" class="list"><span class="skel"></span><span class="skel"></span></div>
        } @else if (items(); as list) {
          @if (list.length === 0 && !error()) { <p class="banner banner-info" role="status"><svg icon="info"></svg><span>Sayımınız yok.</span></p> }
          <div class="list">
            @for (c of list; track c.stockCountId) {
              @let tone = countTone(c.status);
              <article class="row flat">
                <span>
                  <span class="t">Sayım {{ c.stockCountId }}</span>
                  <span class="s13 muted" style="display: block">{{ c.lineCount }} satır · <time [attr.datetime]="c.createdAt">{{ formatDateTime(c.createdAt) }}</time></span>
                  <span class="ft"><span [class]="'st ' + tone[0]"><svg [icon]="tone[1]"></svg>{{ countStatusText(c.status) }}</span></span>
                  @if (c.status === 'SUBMITTED' && confirmId() !== c.stockCountId) {
                    <button type="button" class="txtbtn s danger" [attr.aria-label]="'Sayım ' + c.stockCountId + ' iptal et'" [disabled]="busy()" (click)="confirmId.set(c.stockCountId)">İptal et</button>
                  }
                </span>
              </article>
              @if (confirmId() === c.stockCountId) {
                <div class="card" role="group" [attr.aria-label]="'Sayım ' + c.stockCountId + ' iptal onayı'" style="display: flex; flex-direction: column; gap: 8px">
                  <p class="banner banner-warn"><svg icon="warn"></svg><span>Sayım {{ c.stockCountId }} iptal edilir; yönetici onayına gitmez. Geri alınamaz.</span></p>
                  <div class="row2">
                    <button type="button" class="btn2" [disabled]="busy()" (click)="confirmId.set(null)">Vazgeç</button>
                    <button type="button" class="btn2 dangerfill" [disabled]="busy() || offline()" (click)="cancel(c)">Evet, iptal et</button>
                  </div>
                </div>
              }
            }
          </div>
        }
      </main>
    </ion-content>
    <div class="foot">
      @if (pending(); as p) {
        <a class="banner banner-warn" role="status" routerLink="/sayim/yeni"
          ><svg icon="clock"></svg><span>Varyant {{ p.line.variantId }}: Sonucu bilinmiyor - Tekrar gönder</span><svg icon="chev"></svg></a>
      }
      <a class="act primary-link" routerLink="/sayim/yeni"><span>Yeni sayım</span><svg icon="arrow"></svg></a>
    </div>
  `,
})
export class CountListComponent {
  protected readonly formatDateTime = formatDateTime;
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  /** Write actions are disabled while the server is unreachable (product decision 2026-11-28). */
  protected readonly offline = inject(ConnectivityService).offline;
  private readonly store = inject(PendingCountStore);
  protected readonly items = signal<StockCountListItem[] | null>(null);
  protected readonly pending = signal<PendingCount | null>(null);
  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  /** Count whose cancel waits for the second (confirm) tap. */
  protected readonly confirmId = signal<number | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly error = signal<{ kind: FailureKind; message: string } | null>(null);
  protected readonly countStatusText = countStatusText;
  protected readonly countTone = countTone;

  constructor() {
    void this.load();
  }

  protected async pull(event: Event): Promise<void> {
    await this.load();
    (event.target as { complete?: () => void } | null)?.complete?.();
  }

  protected async load(): Promise<void> {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set(null);
    const me = this.session.currentUser()?.userId;
    this.pending.set(await this.store.get(me).catch(() => null));
    try {
      this.items.set((await this.api.listStockCounts({ createdBy: 'me', pageSize: 100, sort: '-createdAt' })).items);
    } catch (e) {
      const f = describeFailure(e);
      this.error.set({ kind: f.kind, message: f.message });
      if (f.kind === 'unauthenticated') this.session.expire();
    } finally {
      this.loading.set(false);
    }
  }

  /** Cancel needs the current ETag, so it is read right before; a stale or already-closed count just reloads the list. */
  protected async cancel(c: StockCountListItem): Promise<void> {
    if (this.busy() || this.offline()) return;
    this.busy.set(true);
    this.confirmId.set(null);
    this.notice.set(null);
    try {
      const { etag } = await this.api.getStockCount(c.stockCountId);
      await this.api.cancelStockCount(c.stockCountId, etag);
      await this.load();
    } catch (e) {
      const code = e instanceof ApiError ? e.code : undefined;
      this.notice.set(code === 'STALE_VERSION' || code === 'INVALID_STATE_TRANSITION' ? 'Sayım değişti veya artık iptal edilemez. Liste yenilendi.' : describeFailure(e).message);
      if (code === 'STALE_VERSION' || code === 'INVALID_STATE_TRANSITION') await this.load();
    } finally {
      this.busy.set(false);
    }
  }
}
