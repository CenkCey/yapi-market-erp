import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiClient, NetworkError, Supplier } from '@yapi/shared-client';
import { CatalogFailure, describeCatalogFailure, fieldMessage } from '../catalog/catalog-common';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { SORT_LABELS, SORT_PARAMS, describeSupplierFailure, initials, loadAllSuppliers, matchesSupplier, tint, toSupplierRequest } from './supplier-common';

export const SUPPLIER_PAGE_SIZE = 25;
type Lane = 'aktif' | 'pasif' | 'tumu';
type Dlg = { kind: 'form'; supplier: Supplier | null } | { kind: 'view'; supplier: Supplier } | { kind: 'deactivate'; supplier: Supplier };
const FIELDS = ['code', 'name', 'contactName', 'phone', 'email', 'address'] as const;
type Field = (typeof FIELDS)[number];
const FIELD_LABELS: Record<Field, string> = { code: 'Kod', name: 'Firma adı', contactName: 'İlgili kişi', phone: 'Telefon', email: 'E-posta', address: 'Adres' };
const MAX: Record<Field, number> = { code: 32, name: 200, contactName: 100, phone: 50, email: 254, address: 500 };
const blank = (): Record<Field, string> => ({ code: '', name: '', contactName: '', phone: '', email: '', address: '' });

/** `/tedarikciler`: supplier directory. Supplier.Manage is a UI hint; the API is authoritative. */
@Component({ selector: 'app-supplier-list', imports: [ModalDirective], templateUrl: './supplier-list.html' })
export class SupplierListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private seq = 0;

  protected readonly initials = initials;
  protected readonly tint = tint;
  protected readonly sortLabels = SORT_LABELS;
  protected readonly fields = FIELDS;
  protected readonly labels = FIELD_LABELS;
  protected readonly max = MAX;
  protected readonly pageSize = SUPPLIER_PAGE_SIZE;

  private readonly hasManage = computed(() => !!this.session.currentUser()?.permissions.includes('Supplier.Manage'));
  private readonly forbidden = signal(false);
  protected readonly canManage = computed(() => this.hasManage() && !this.forbidden());

  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly all = signal<Supplier[]>([]);
  protected readonly lane = signal<Lane>('aktif');
  protected readonly sort = signal('kod');
  protected readonly query = signal('');
  protected readonly page = signal(1);
  protected readonly invalidParam = signal(false);
  protected readonly notice = signal<string | null>(null);

  protected readonly filtered = computed(() => this.all().filter((s) => matchesSupplier(s, this.query())));
  protected readonly totalPages = computed(() => Math.max(1, Math.ceil(this.filtered().length / SUPPLIER_PAGE_SIZE)));
  protected readonly showContactName = computed(() => this.rows().some((s) => !!s.contactName));
  protected readonly showAddress = computed(() => this.rows().some((s) => !!s.address));
  protected readonly rows = computed(() => this.filtered().slice((this.page() - 1) * SUPPLIER_PAGE_SIZE, this.page() * SUPPLIER_PAGE_SIZE));

  // dialog
  protected readonly dialog = signal<Dlg | null>(null);
  protected readonly dialogLoading = signal(false);
  protected readonly dialogMissing = signal(false);
  protected readonly values = signal<Record<Field, string>>(blank());
  private readonly baseValues = signal<Record<Field, string>>(blank());
  private etag = '';
  protected readonly submitting = signal(false);
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly retryAfterNetwork = signal(false);
  protected readonly localErrors = signal<Record<string, string>>({});
  protected readonly confirmDiscard = signal(false);

  protected readonly dirty = computed(() => this.dialog()?.kind === 'form' && FIELDS.some((f) => this.values()[f] !== this.baseValues()[f]));
  protected readonly emailHint = computed(() => this.values().email.trim() !== '' && !this.values().email.includes('@'));

  hasUnsaved(): boolean {
    return this.dirty() && !this.submitting();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    this.route.queryParamMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((q) => {
      const durum = q.get('durum');
      const sirala = q.get('sirala');
      const sayfa = q.get('sayfa');
      let invalid = false;
      if (durum !== null && durum !== 'aktif' && durum !== 'pasif' && durum !== 'tumu') invalid = true;
      if (sirala !== null && !(sirala in SORT_PARAMS)) invalid = true;
      if (sayfa !== null && !/^[1-9]\d{0,5}$/.test(sayfa)) invalid = true;
      const lane: Lane = durum === 'pasif' || durum === 'tumu' ? durum : 'aktif';
      const nextSort = sirala !== null && sirala in SORT_PARAMS ? sirala : 'kod';
      const reload = this.state() === 'loading' || lane !== this.lane() || nextSort !== this.sort();
      this.lane.set(lane);
      this.sort.set(nextSort);
      this.query.set(q.get('ara') ?? '');
      this.page.set(sayfa !== null && /^[1-9]\d{0,5}$/.test(sayfa) ? Number(sayfa) : 1);
      this.invalidParam.set(invalid);
      if (reload) void this.load(q.get('duzenle'), q.get('yeni') === '1');
      else this.openFromParams(q.get('duzenle'), q.get('yeni') === '1');
    });
  }

  private async openFromParams(edit: string | null, create: boolean): Promise<void> {
    if (create && this.hasManage()) {
      if (!this.dialog()) this.openForm(null);
    } else if (edit && /^\d+$/.test(edit)) {
      const id = Number(edit);
      const known = this.all().find((s) => s.supplierId === id);
      if (this.dialog() && 'supplier' in this.dialog()! && (this.dialog() as { supplier: Supplier | null }).supplier?.supplierId === id) return;
      if (known) return this.openEdit(known, false);
      this.dialog.set({ kind: 'form', supplier: null });
      this.dialogLoading.set(true);
      this.dialogMissing.set(false);
      try {
        const r = await this.api.getSupplier(id);
        this.openEdit({ ...r.value, etag: r.etag }, false);
      } catch {
        this.dialogMissing.set(true);
      } finally {
        this.dialogLoading.set(false);
      }
    }
  }

  protected async load(edit: string | null = null, create = false): Promise<void> {
    const seq = ++this.seq;
    this.state.set('loading');
    this.loadFailure.set(null);
    try {
      const lane = this.lane();
      const list = await loadAllSuppliers(this.api, lane === 'tumu' ? undefined : lane === 'aktif', SORT_PARAMS[this.sort()]);
      if (seq !== this.seq) return;
      this.all.set(list);
      this.state.set('ready');
      void this.openFromParams(edit, create);
    } catch (error) {
      if (seq !== this.seq) return;
      const f = describeCatalogFailure(error);
      this.loadFailure.set(f.kind === 'forbidden' ? { ...f, message: 'Bu sayfayı görüntüleme yetkiniz yok.' } : { ...f, message: 'Tedarikçiler yüklenemedi.' });
      this.state.set('error');
    }
  }

  private nav(params: Record<string, string | null>): void {
    void this.router.navigate([], { queryParams: params, queryParamsHandling: 'merge', replaceUrl: true });
  }

  protected setLane(lane: Lane): void {
    this.nav({ durum: lane === 'aktif' ? null : lane, sayfa: null });
  }
  protected setSort(value: string): void {
    this.nav({ sirala: value === 'kod' ? null : value, sayfa: null });
  }
  protected setQuery(value: string): void {
    this.nav({ ara: value.trim() === '' ? null : value, sayfa: null });
  }
  protected goToPage(p: number): void {
    this.nav({ sayfa: p <= 1 ? null : String(Math.min(p, this.totalPages())) });
  }
  protected clearFilters(): void {
    this.nav({ ara: null, durum: null, sayfa: null });
  }
  protected onLaneKey(event: KeyboardEvent): void {
    const order: Lane[] = ['aktif', 'pasif', 'tumu'];
    const d = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : event.key === 'ArrowLeft' || event.key === 'ArrowUp' ? -1 : 0;
    if (!d) return;
    event.preventDefault();
    this.setLane(order[(order.indexOf(this.lane()) + d + 3) % 3]);
  }

  // ---- dialog ----
  protected openForm(supplier: Supplier | null): void {
    const v = blank();
    if (supplier) for (const f of FIELDS) v[f] = supplier[f] ?? '';
    this.values.set(v);
    this.baseValues.set({ ...v });
    this.etag = supplier?.etag ?? '';
    this.resetDialogState();
    this.dialog.set({ kind: 'form', supplier });
    if (!supplier) this.nav({ yeni: '1', duzenle: null });
  }

  protected openEdit(supplier: Supplier, updateUrl = true): void {
    if (!this.hasManage()) {
      this.resetDialogState();
      this.dialog.set({ kind: 'view', supplier });
      return;
    }
    this.openForm(supplier);
    if (updateUrl) this.nav({ duzenle: String(supplier.supplierId), yeni: null });
  }

  private resetDialogState(): void {
    this.failure.set(null);
    this.localErrors.set({});
    this.retryAfterNetwork.set(false);
    this.confirmDiscard.set(false);
    this.dialogMissing.set(false);
    this.notice.set(null);
  }

  protected setValue(field: Field, value: string): void {
    this.values.update((v) => ({ ...v, [field]: value }));
  }

  /** Esc, backdrop, Vazgeç, close button. A dirty form asks first. */
  protected requestClose(): void {
    if (this.submitting()) return;
    if (this.hasUnsaved()) this.confirmDiscard.set(true);
    else this.closeDialog();
  }

  protected closeDialog(): void {
    this.confirmDiscard.set(false);
    this.dialog.set(null);
    this.failure.set(null);
    this.dialogMissing.set(false);
    this.nav({ yeni: null, duzenle: null });
  }

  protected err(field: Field): string | null {
    return this.localErrors()[field] ?? fieldMessage(this.failure()?.fieldErrors ?? {}, field) ?? (this.failure()?.conflict === 'duplicate' ? (field === 'code' ? this.failure()!.message : null) : null);
  }

  protected formAlert(): CatalogFailure | null {
    const f = this.failure();
    return f && f.conflict !== 'duplicate' && (f.kind !== 'validation' || Object.keys(f.fieldErrors).length === 0) ? f : null;
  }

  protected onSearch(value: string): void {
    this.query.set(value);
    this.page.set(1);
  }

  protected duplicateSuffix(): boolean {
    return this.failure()?.conflict === 'duplicate' && this.retryAfterNetwork();
  }

  protected searchForCode(): void {
    const code = this.values().code.trim();
    this.dialog.set(null);
    this.nav({ ara: code, yeni: null, duzenle: null });
    void this.load();
  }

  protected async save(event: Event): Promise<void> {
    event.preventDefault();
    const d = this.dialog();
    if (this.submitting() || !this.canManage() || d?.kind !== 'form') return;
    this.failure.set(null);
    const errors: Record<string, string> = {};
    const v = this.values();
    if (!v.code.trim()) errors['code'] = 'Kodu yazın.';
    else if (v.code.trim().length > MAX.code) errors['code'] = 'Kod en çok 32 karakter olabilir.';
    if (!v.name.trim()) errors['name'] = 'Firma adını yazın.';
    for (const f of FIELDS) if (!errors[f] && v[f].trim().length > MAX[f]) errors[f] = `${FIELD_LABELS[f]} en çok ${MAX[f]} karakter olabilir.`;
    this.localErrors.set(errors);
    if (Object.keys(errors).length > 0) return this.focusField(Object.keys(errors)[0]);
    this.submitting.set(true);
    try {
      const body = toSupplierRequest(v);
      if (d.supplier) await this.api.updateSupplier(d.supplier.supplierId, body, this.etag);
      else await this.api.createSupplier(body);
      this.baseValues.set({ ...v });
      this.closeDialog();
      this.notice.set(d.supplier ? 'Tedarikçi güncellendi.' : 'Tedarikçi eklendi.');
      if (!d.supplier && this.lane() === 'pasif') this.nav({ durum: null });
      else await this.load();
      if (!d.supplier) setTimeout(() => document.querySelector<HTMLElement>(`[data-code="${CSS.escape(body.code)}"]`)?.focus());
    } catch (error) {
      const f = describeSupplierFailure(error);
      this.failure.set(f);
      if (error instanceof NetworkError && !d.supplier) {
        this.failure.set({ ...f, message: 'Bağlantı koptu. Kaydın yapılıp yapılmadığı belli değil; listeyi kontrol edin.' });
        this.retryAfterNetwork.set(true);
      } else if (error instanceof NetworkError) {
        this.failure.set({ ...f, message: 'Bağlantı koptu. Kaydedilmedi; tekrar deneyin.' });
      }
      if (f.conflict === 'duplicate') this.focusField('code');
      else if (f.kind === 'forbidden') this.forbidden.set(true);
      else if (f.kind === 'notFound' && d.supplier) {
        this.closeDialog();
        this.notice.set('Tedarikçi bulunamadı. Liste yenilendi.');
        void this.load();
      }
    } finally {
      this.submitting.set(false);
    }
  }

  private focusField(field: string): void {
    setTimeout(() => document.getElementById('sup-' + field)?.focus());
  }

  /** Güncel hali yükle (drop typed values) or keep typed values and only take the fresh ETag. */
  protected async refreshStale(keepTyped: boolean): Promise<void> {
    const d = this.dialog();
    if (d?.kind !== 'form' || !d.supplier) return;
    try {
      const r = await this.api.getSupplier(d.supplier.supplierId);
      this.etag = r.etag;
      const fresh = { ...r.value, etag: r.etag };
      const v = blank();
      for (const f of FIELDS) v[f] = fresh[f] ?? '';
      this.baseValues.set(v);
      if (!keepTyped) this.values.set({ ...v });
      this.dialog.set({ kind: 'form', supplier: fresh });
      this.failure.set(null);
      this.all.update((l) => l.map((s) => (s.supplierId === fresh.supplierId ? fresh : s)));
    } catch (error) {
      this.failure.set(describeSupplierFailure(error));
    }
  }

  protected askDeactivate(supplier: Supplier): void {
    if (this.submitting() || !this.canManage() || this.hasUnsaved()) return;
    this.resetDialogState();
    this.dialog.set({ kind: 'deactivate', supplier });
  }

  protected async deactivate(supplier: Supplier): Promise<void> {
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    this.submitting.set(true);
    try {
      await this.api.deactivateSupplier(supplier.supplierId, supplier.etag);
      this.dialog.set(null);
      this.nav({ yeni: null, duzenle: null });
      this.notice.set(`${supplier.name} pasife alındı.`);
      await this.load();
    } catch (error) {
      const f = describeSupplierFailure(error);
      if (f.conflict === 'stale') {
        this.dialog.set(null);
        this.notice.set('Tedarikçi siz işlem yaparken değişti. Güncel hali yüklendi; kontrol edip tekrar deneyin.');
        void this.load();
      } else {
        this.failure.set(f);
        if (f.kind === 'forbidden') this.forbidden.set(true);
        if (f.kind === 'notFound') {
          this.dialog.set(null);
          this.notice.set('Tedarikçi bulunamadı. Liste yenilendi.');
          void this.load();
        }
      }
    } finally {
      this.submitting.set(false);
    }
  }

  protected deactivateFromForm(): void {
    const d = this.dialog();
    if (d?.kind === 'form' && d.supplier) this.askDeactivate(d.supplier);
  }
}
