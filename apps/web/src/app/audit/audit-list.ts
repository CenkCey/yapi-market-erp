import { Component, DestroyRef, Injector, afterNextRender, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, AuditEvent, UserSummary } from '@yapi/shared-client';
import { Failure, describeFailure } from '../core/error-messages';
import { formatDateTime } from '../core/format';
import { SessionService } from '../core/session.service';
import { formatClock, formatDay, groupByDay } from '../stock/movement-format';
import {
  CATEGORIES, ENTITY_TYPES, EVENT_INFO, VALUELESS_EVENTS, auditValidationMessage, changeSummary, entityView, eventsOf, fieldLabel, formatAuditValue,
} from './audit-format';
import { AuditFilter, EMPTY_FILTER, ENTITY_ID_RE, isCanonicalAudit, parseAuditQuery, toAuditEventsQuery, toAuditParams } from './audit-query';

export type AuditListState = 'loading' | 'ready' | 'empty' | 'error';

/** `/yonetim/denetim`: append-only audit ledger (W16b). Audit.View is a UI hint; the API is authoritative. */
@Component({ selector: 'app-audit-list', imports: [RouterLink], templateUrl: './audit-list.html' })
export class AuditListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private announceN = 0;
  private readonly typeBtn = viewChild<ElementRef<HTMLButtonElement>>('typeBtn');

  protected readonly categories = CATEGORIES.map((c) => ({ name: c, types: eventsOf(c).map((value) => ({ value, label: EVENT_INFO[value].label })) }));
  protected readonly entityTypes = ENTITY_TYPES;
  protected readonly skeletonRows = [1, 2, 3, 4, 5, 6];
  protected readonly clock = formatClock;
  protected readonly day = formatDay;
  protected readonly dateTime = formatDateTime;
  protected readonly valueless = VALUELESS_EVENTS;
  protected readonly fieldLabel = fieldLabel;
  protected readonly fmt = formatAuditValue;
  protected readonly summary = changeSummary;
  protected readonly info = (type: string) => EVENT_INFO[type] ?? null;
  protected readonly entity = (e: AuditEvent) => entityView(e, this.session.currentUser()?.permissions ?? []);
  protected readonly hasDetail = (e: AuditEvent) => e.changes.length > 0 || e.traceId !== null;
  protected readonly entityName = (type: string) => ENTITY_TYPES.find((t) => t.value === type)?.label ?? type;

  /** No Audit.View: forbidden state without an API call. */
  protected readonly allowed = computed(() => !!this.session.currentUser()?.permissions.includes('Audit.View'));
  protected readonly canListUsers = computed(() => !!this.session.currentUser()?.permissions.includes('Users.Manage'));

  protected readonly state = signal<AuditListState>('loading');
  protected readonly failure = signal<Failure | null>(null);
  protected readonly items = signal<AuditEvent[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loadingMore = signal(false);
  protected readonly moreFailure = signal<Failure | null>(null);
  protected readonly announce = signal({ n: 0, text: '' });
  protected readonly restarted = signal(false);
  protected readonly invalidDropped = signal(false);
  /** Message of a 400 on the first page; the last good page stays visible. */
  protected readonly badFilter = signal<string | null>(null);
  protected readonly expanded = signal<ReadonlySet<number>>(new Set());
  protected readonly filter = signal<AuditFilter>(EMPTY_FILTER);
  protected readonly typeSel = signal<string[]>([]);
  protected readonly typesOpen = signal(false);
  protected readonly entityTypeDraft = signal('');
  protected readonly entityIdDraft = signal('');
  protected readonly entityError = signal<string | null>(null);
  protected readonly fromDraft = signal('');
  protected readonly toDraft = signal('');
  protected readonly dateError = signal<string | null>(null);
  protected readonly users = signal<UserSummary[] | null>(null);
  protected readonly usersTruncated = signal(false);

  /** Active actor filter that is not in the loaded picker list (or the list failed): shown as a fallback option. */
  protected readonly actorUnknown = computed(() => {
    const id = this.filter().actorUserId;
    return id && !(this.users() ?? []).some((u) => u.userId === id) ? id : null;
  });
  protected readonly groups = computed(() => groupByDay(this.items()));
  protected readonly hasFilters = computed(() => {
    const f = this.filter();
    return f.eventTypes.length > 0 || !!f.entityType || !!f.actorUserId || !!f.from || !!f.to;
  });
  protected readonly typeSummary = computed(() => (this.typeSel().length ? `${this.typeSel().length} seçili` : 'Tümü'));

  private appliedKey: string | null = null;
  private loadSeq = 0;
  private typeTimer: ReturnType<typeof setTimeout> | undefined;
  private usersLoaded = false;

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => { this.loadSeq++; clearTimeout(this.typeTimer); });
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      const { filter, invalid } = parseAuditQuery(map);
      if (invalid) this.invalidDropped.set(true);
      if (!isCanonicalAudit(map, filter)) {
        void this.router.navigate([], { relativeTo: this.route, queryParams: toAuditParams(filter), replaceUrl: true });
      }
      const key = JSON.stringify(filter);
      if (key === this.appliedKey) return;
      this.appliedKey = key;
      this.filter.set(filter);
      this.typeSel.set(filter.eventTypes);
      this.entityTypeDraft.set(filter.entityType ?? '');
      this.entityIdDraft.set(filter.entityId ?? '');
      this.fromDraft.set(filter.from ?? '');
      this.toDraft.set(filter.to ?? '');
      this.entityError.set(null);
      this.dateError.set(null);
      this.restarted.set(false);
      void this.load();
    });
    void this.loadUsers();
  }

  /** Actor picker, once; hidden when it fails or the permission is missing. */
  private async loadUsers(): Promise<void> {
    if (this.usersLoaded || !this.allowed() || !this.canListUsers()) return;
    this.usersLoaded = true;
    try {
      const page = await this.api.listUsers({ pageSize: 100, sort: 'displayName' });
      this.users.set(page.items.map((u) => ({ userId: u.userId, displayName: u.displayName })));
      this.usersTruncated.set(page.totalCount > 100);
    } catch { this.users.set(null); }
  }

  protected async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.loadingMore.set(false);
    this.moreFailure.set(null);
    this.badFilter.set(null);
    this.failure.set(null);
    if (!this.allowed()) {
      this.failure.set({ kind: 'forbidden', message: 'Bu sayfayı görüntüleme yetkiniz yok.', fieldErrors: {} });
      this.state.set('error');
      return;
    }
    const lastGood = this.items();
    this.state.set('loading');
    this.expanded.set(new Set());
    try {
      const result = await this.api.listAuditEvents(toAuditEventsQuery(this.filter()));
      if (seq !== this.loadSeq) return;
      this.items.set(result.items);
      this.nextCursor.set(result.nextCursor);
      this.state.set(result.items.length === 0 ? 'empty' : 'ready');
    } catch (error) {
      if (seq !== this.loadSeq) return;
      const f = describeFailure(error);
      if (f.kind === 'validation' && lastGood.length > 0) {
        // Keep the last good page; its cursor belongs to other filters, so paging stops.
        this.badFilter.set(auditValidationMessage(f.fieldErrors));
        this.nextCursor.set(null);
        this.state.set('ready');
        return;
      }
      this.failure.set(f.kind === 'validation' ? { ...f, message: auditValidationMessage(f.fieldErrors) } : f);
      this.state.set('error');
    }
  }

  protected async loadMore(): Promise<void> {
    const cursor = this.nextCursor();
    if (cursor === null || this.loadingMore()) return;
    const seq = this.loadSeq;
    this.loadingMore.set(true);
    this.moreFailure.set(null);
    try {
      const result = await this.api.listAuditEvents(toAuditEventsQuery(this.filter(), cursor));
      if (seq !== this.loadSeq) return;
      const seen = new Set(this.items().map((i) => i.id));
      const fresh = result.items.filter((i) => !seen.has(i.id));
      this.items.update((all) => [...all, ...fresh]);
      this.nextCursor.set(result.nextCursor);
      this.say(`${fresh.length} kayıt daha yüklendi.`);
      this.loadingMore.set(false);
    } catch (error) {
      if (seq !== this.loadSeq) return;
      const f = describeFailure(error);
      this.loadingMore.set(false);
      if (f.kind === 'validation' && f.fieldErrors['cursor']) {
        // Rotated or tampered cursor: restart from the first page, with a note.
        await this.load();
        if (this.state() !== 'error') this.restarted.set(true);
        return;
      }
      this.moreFailure.set(f);
    }
  }

  /** A new counter value re-creates the live-region node, so identical texts are announced again. */
  private say(text: string): void { this.announce.set({ n: ++this.announceN, text }); }

  protected toggleTypes(): void {
    const open = !this.typesOpen();
    this.typesOpen.set(open);
    if (open) afterNextRender(() => document.querySelector<HTMLInputElement>('#audit-types-panel input[type=checkbox]')?.focus(), { injector: this.injector });
  }

  private apply(next: AuditFilter): void {
    this.invalidDropped.set(false);
    void this.router.navigate([], { relativeTo: this.route, queryParams: toAuditParams(next) });
  }

  protected toggleType(value: string, checked: boolean): void {
    const next = checked ? [...this.typeSel(), value] : this.typeSel().filter((t) => t !== value);
    this.typeSel.set(Object.keys(EVENT_INFO).filter((k) => next.includes(k)));
    clearTimeout(this.typeTimer);
    this.typeTimer = setTimeout(() => this.apply({ ...this.filter(), eventTypes: this.typeSel() }), 250);
  }
  protected clearTypes(): void {
    clearTimeout(this.typeTimer);
    this.typeSel.set([]);
    this.apply({ ...this.filter(), eventTypes: [] });
  }
  protected closeTypes(refocus = true): void {
    this.typesOpen.set(false);
    if (refocus) this.typeBtn()?.nativeElement.focus();
  }

  /** Bottom-sheet only: keep Tab inside the open panel. */
  protected trapTab(event: Event): void {
    if (typeof window === 'undefined' || window.innerWidth >= 768) return;
    const panel = document.getElementById('audit-types-panel');
    const els = Array.from(panel?.querySelectorAll<HTMLElement>('input,button') ?? []);
    if (els.length === 0) return;
    const shift = (event as KeyboardEvent).shiftKey;
    const edge = shift ? els[0] : els[els.length - 1];
    if (document.activeElement === edge) { event.preventDefault(); (shift ? els[els.length - 1] : els[0]).focus(); }
  }

  /** `final` is false while the user is still choosing the type: no error until blur or Enter on the id. */
  protected commitEntity(type: string, rawId: string, final = true): void {
    const id = rawId.trim();
    this.entityTypeDraft.set(type);
    this.entityIdDraft.set(id);
    if (!type && !id) {
      this.entityError.set(null);
      if (this.filter().entityType) this.apply({ ...this.filter(), entityType: undefined, entityId: undefined });
      return;
    }
    if (!type || !id) { this.entityError.set(!final ? null : 'Varlık türü ve kimliği birlikte girilmeli.'); return; }
    if (!ENTITY_ID_RE.test(id)) { this.entityError.set('Geçersiz kimlik.'); return; }
    this.entityError.set(null);
    if (type !== this.filter().entityType || id !== this.filter().entityId) this.apply({ ...this.filter(), entityType: type, entityId: id });
  }
  protected removeEntity(): void { this.entityError.set(null); this.apply({ ...this.filter(), entityType: undefined, entityId: undefined }); }

  protected commitDates(from: string, to: string): void {
    this.fromDraft.set(from);
    this.toDraft.set(to);
    if (from && to && to < from) { this.dateError.set('Bitiş tarihi başlangıçtan önce olamaz.'); return; }
    this.dateError.set(null);
    const f = this.filter();
    if ((from || undefined) !== f.from || (to || undefined) !== f.to) this.apply({ ...f, from: from || undefined, to: to || undefined });
  }

  protected setActor(id: string | undefined): void { this.apply({ ...this.filter(), actorUserId: id || undefined }); }
  protected resetFilters(): void { clearTimeout(this.typeTimer); this.apply(EMPTY_FILTER); }

  protected toggleRow(id: number): void {
    this.expanded.update((s) => { const n = new Set(s); if (n.has(id)) n.delete(id); else n.add(id); return n; });
  }

  protected async copy(text: string): Promise<void> {
    try { await navigator.clipboard.writeText(text); this.say('Kopyalandı'); } catch { this.say('Kopyalanamadı'); }
  }
}
