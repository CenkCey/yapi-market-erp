import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiClient, SupportAction } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { visibleEvents, eventText, supportFailure, when } from './support-format';

export const ACTIONS_PAGE_SIZE = 25;

/** `/destek/islemler`: Manager-only read-only action log (keyset paging). Support.ViewAll is a UI hint. */
@Component({ selector: 'app-support-actions', imports: [RouterLink], templateUrl: './support-actions.html' })
export class SupportActionsComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  protected readonly eventText = eventText;
  protected readonly when = when;
  protected readonly skeleton = [1, 2, 3, 4, 5];
  protected readonly allowed = computed(() => !!this.session.currentUser()?.permissions.includes('Support.ViewAll'));
  protected readonly items = signal<SupportAction[]>([]);
  protected readonly cursor = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly loadingMore = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly announce = signal('');
  private inFlight = false;

  ngOnInit(): void { void this.load(false); }

  protected async load(more: boolean): Promise<void> {
    if (!this.allowed() || this.inFlight) return;
    this.inFlight = true;
    this.error.set(null);
    (more ? this.loadingMore : this.loading).set(true);
    try {
      const r = await this.api.listSupportActions({ pageSize: ACTIONS_PAGE_SIZE, ...(more && this.cursor() ? { cursor: this.cursor()! } : {}) });
      const rows = visibleEvents(r.items); // VIEWED never shown
      // Server order (newest first, keyset) is kept across pages; a repeated eventId is dropped.
      this.items.update((cur) => (more ? [...cur, ...rows.filter((r) => !cur.some((c) => c.eventId === r.eventId))] : rows));
      this.cursor.set(r.nextCursor);
      if (more) this.announce.set(`${rows.length} kayıt daha yüklendi.`);
    } catch (e) {
      const f = supportFailure(e);
      this.error.set(f.kind === 'forbidden' ? 'Bu işlem için yetkiniz yok.' : 'Şu an işlem yapılamıyor. Biraz sonra tekrar deneyin.');
    } finally {
      this.inFlight = false;
      this.loading.set(false);
      this.loadingMore.set(false);
    }
  }
}
