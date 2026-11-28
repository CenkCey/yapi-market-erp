import { Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { IonContent } from '@ionic/angular';
import { ApiClient, SupportRequestSummary, SupportStatus } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { relativeSince } from '../core/format';
import { IconComponent } from '../shared/icon';
import { PagePoller } from './poll';
import { STATUS_FILTERS, SupportFailure, categoryText, fullDate, statusText, statusTone, supportFailure } from './support';

const PAGE_SIZE = 20;

/** P6 list: own requests (Manager: scope toggle), one status filter, 20 per page, polled every 60 s while the screen is active. */
@Component({
  selector: 'app-support-list',
  imports: [RouterLink, IonContent, IconComponent],
  host: { class: 'pg kpg' },
  template: `
    <header class="hdr">
      <a class="bk" routerLink="/ana" aria-label="Geri: Ana"><svg icon="back"></svg><span>Ana</span></a>
      <h1>Destek<span class="sub">Sorun ve önerilerinizi yazın.</span></h1>
      <button type="button" class="hact refresh" aria-label="Yenile" [disabled]="loading()" (click)="load()"><svg icon="refresh"></svg></button>
    </header>
    <ion-content>
      <main class="screen" [attr.aria-busy]="loading()">
        @if (canViewAll()) {
          <div class="seg two" role="group" aria-label="Kapsam">
            <button type="button" [class.on]="scope() === 'own'" [attr.aria-pressed]="scope() === 'own'" (click)="setScope('own')">@if (scope() === 'own') {<svg icon="check"></svg>}Benim</button>
            <button type="button" [class.on]="scope() === 'all'" [attr.aria-pressed]="scope() === 'all'" (click)="setScope('all')">@if (scope() === 'all') {<svg icon="check"></svg>}Tümü</button>
          </div>
        }
        <div class="chips scroll" role="group" aria-label="Durum süzgeci">
          @for (f of filters; track f.value) {
            <button type="button" class="chip" [attr.aria-pressed]="status() === f.value" (click)="setStatus(f.value)">@if (status() === f.value) {<svg icon="check"></svg>}{{ f.label }}</button>
          }
        </div>
        @if (error(); as e) {
          <p class="banner banner-error" role="alert"><svg icon="warn"></svg><span>{{ e.message }}</span></p>
          @if (e.traceId) { <p class="s13 muted">Kod: {{ e.traceId }}</p> }
          @if (e.kind !== 'forbidden' && e.kind !== 'unauthenticated') { <button type="button" class="btn2" (click)="load()"><svg icon="refresh"></svg>Tekrar dene</button> }
        }
        @if (loading() && !items()) {
          <div role="status" aria-label="Talepler yükleniyor" class="list"><span class="skel"></span><span class="skel"></span><span class="skel"></span><span class="skel"></span><span class="skel"></span></div>
        } @else if (items(); as list) {
          @if (list.length === 0 && !error()) {
            <div class="empty" role="status">
              @if (status() !== '') {
                <p class="s24 b">Bu durumda talep yok.</p>
                <button type="button" class="txtbtn" (click)="setStatus('')">Filtreyi temizle</button>
              } @else if (scope() === 'all') {
                <p class="s24 b">Şirkette henüz destek talebi yok.</p>
              } @else {
                <p class="s24 b">Henüz destek talebiniz yok.</p>
                <p class="muted">Bir sorunla karşılaşırsanız bize yazın.</p>
              }
            </div>
          }
          <ul class="list">
            @for (r of list; track r.supportRequestId) {
              @let tn = tone(r.status);
              <li>
                <a class="row" [routerLink]="['/destek', r.supportRequestId]">
                  <span class="t" [class.clamp]="true" [style.font-weight]="r.status === 'WAITING_ON_CUSTOMER' && r.isOwn ? 800 : 700">{{ r.title }}</span>
                  <span class="m" [attr.title]="full(r.createdAt)">#{{ r.number }} · {{ cat(r.category) }} · {{ since(r.updatedAt, now()) }}@if (scope() === 'all') { · {{ r.isOwn ? 'Siz' : r.requesterDisplayName }} }</span>
                  <svg icon="chev" class="cv"></svg>
                  <span class="ft"><span [class]="'st ' + tn[0]"><svg [icon]="tn[1]"></svg>{{ text(r.status, r.isOwn) }}</span>@if (r.priority === 'HIGH') {<span class="web-tag">Yüksek</span>}</span>
                </a>
              </li>
            }
          </ul>
          @if (hasMore()) {
            <button type="button" class="btn2" [disabled]="loading()" (click)="more()">Daha fazla</button>
          }
        }
      </main>
    </ion-content>
    <div class="foot">
      <a class="act primary-link" routerLink="/destek/yeni"><span>Yeni talep</span><svg icon="arrow"></svg></a>
    </div>
  `,
})
export class SupportListComponent {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  protected readonly filters = STATUS_FILTERS;
  protected readonly items = signal<SupportRequestSummary[] | null>(null);
  protected readonly total = signal(0);
  protected readonly loading = signal(false);
  protected readonly error = signal<SupportFailure | null>(null);
  protected readonly status = signal<SupportStatus | ''>('');
  protected readonly scope = signal<'own' | 'all'>('own');
  /** A 403 on scope=all hides the toggle for the rest of the visit (falls back to own). */
  private readonly denied = signal(false);
  protected readonly canViewAll = computed(() => !this.denied() && !!this.session.currentUser()?.permissions.includes('Support.ViewAll'));
  protected readonly hasMore = computed(() => (this.items()?.length ?? 0) < this.total());
  protected readonly now = signal(Date.now());
  protected readonly since = relativeSince;
  protected readonly cat = categoryText;
  protected readonly text = statusText;
  protected readonly tone = statusTone;
  protected readonly full = fullDate;
  private seq = 0;
  private readonly poller = new PagePoller(
    () => (this.items() && this.items()!.length > PAGE_SIZE ? undefined : this.load(true)),
    () => 60_000,
  );

  constructor() {
    void this.load();
  }

  ionViewDidEnter(): void {
    this.poller.enter();
  }

  ionViewWillLeave(): void {
    this.poller.leave();
  }

  protected setStatus(s: SupportStatus | ''): void {
    this.status.set(s);
    this.items.set(null);
    void this.load();
  }

  protected setScope(s: 'own' | 'all'): void {
    this.scope.set(s);
    this.items.set(null);
    void this.load();
  }

  protected more(): Promise<void> {
    return this.fetch(Math.floor((this.items()?.length ?? 0) / PAGE_SIZE) + 1, true);
  }

  /** Page 1; `quiet` (polling) keeps the list and an earlier error out of the way. */
  protected load(quiet = false): Promise<void> {
    return this.fetch(1, false, quiet);
  }

  private async fetch(page: number, append: boolean, quiet = false): Promise<void> {
    if (this.loading() && !quiet) return;
    const mine = ++this.seq;
    if (!quiet) { this.loading.set(true); this.error.set(null); }
    try {
      const res = await this.api.listSupportRequests({ page, pageSize: PAGE_SIZE, ...(this.status() ? { status: this.status() as SupportStatus } : {}), scope: this.scope() });
      if (mine !== this.seq) return; // a newer filter/scope request superseded this one
      this.items.set(append ? [...(this.items() ?? []), ...res.items] : res.items);
      this.total.set(res.totalCount);
      this.now.set(Date.now());
      if (quiet) this.error.set(null);
    } catch (e) {
      if (mine !== this.seq || quiet) return; // polling failures are silent; the manual refresh shows them
      const f = supportFailure(e);
      if (f.kind === 'unauthenticated') this.session.expire();
      if (f.kind === 'forbidden' && this.scope() === 'all') {
        this.denied.set(true);
        this.scope.set('own');
        this.items.set(null);
        this.loading.set(false);
        void this.load();
        return void this.error.set(f);
      }
      this.error.set(f);
    } finally {
      if (mine === this.seq) this.loading.set(false);
    }
  }
}
