import { Component, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { ApiClient, Shelf } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { CatalogFailure, describeCatalogFailure, fieldMessage, loadAllShelves } from '../catalog/catalog-common';

export const DEACTIVATE_SHELF_MESSAGE = 'Pasif raf yeniden etkinleştirilemez ve yeni atamalara kapanır.';

/** `/raflar`: shelf list with create, inline edit and deactivate (Catalog.Manage is a UI hint; the API is authoritative). */
@Component({ selector: 'app-shelf-list', imports: [ModalDirective], templateUrl: './shelf-list.html' })
export class ShelfListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly items = signal<Shelf[]>([]);

  protected readonly newCode = signal('');
  protected readonly newName = signal('');
  protected readonly editingId = signal<number | null>(null);
  protected readonly editCode = signal('');
  protected readonly editName = signal('');

  protected readonly submitting = signal(false);
  protected readonly failure = signal<CatalogFailure | null>(null);
  /** Which form the failure belongs to: 'new' or the shelf id being edited. */
  protected readonly failureFor = signal<'new' | number | null>(null);
  protected readonly localErrors = signal<Record<string, string>>({});
  protected readonly notice = signal<string | null>(null);
  /** One dialog at a time: create / edit share the form, deactivate is a confirm. */
  protected readonly dialog = signal<{ kind: 'create' | 'edit' | 'deactivate'; shelf: Shelf | null } | null>(null);
  protected readonly deactivateMessage = DEACTIVATE_SHELF_MESSAGE;

  hasUnsaved(): boolean {
    if (this.newCode().trim() || this.newName().trim()) return true;
    const edited = this.items().find((s) => s.shelfId === this.editingId());
    return !!edited && (edited.code !== this.editCode().trim() || edited.name !== this.editName().trim());
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  ngOnInit(): void {
    void this.load();
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.failure.set(null);
    try {
      this.items.set(await loadAllShelves(this.api));
      this.editingId.set(null);
      this.dialog.set(null);
      this.state.set('ready');
    } catch (error) {
      this.loadFailure.set(describeCatalogFailure(error));
      this.state.set('error');
    }
  }

  protected err(scope: 'new' | number, field: 'code' | 'name'): string | null {
    const local = this.localErrors()[`${scope}.${field}`];
    if (local) return local;
    return this.failureFor() === scope ? fieldMessage(this.failure()?.fieldErrors ?? {}, field) : null;
  }

  protected formError(scope: 'new' | number): CatalogFailure | null {
    return this.failureFor() === scope ? this.failure() : null;
  }

  private validate(scope: 'new' | number, code: string, name: string): boolean {
    const errors: Record<string, string> = {};
    if (!code.trim()) errors[`${scope}.code`] = 'Raf kodu zorunlu.';
    else if (code.trim().length > 32) errors[`${scope}.code`] = 'Raf kodu en çok 32 karakter olabilir.';
    if (!name.trim()) errors[`${scope}.name`] = 'Raf adı zorunlu.';
    this.localErrors.set(errors);
    return Object.keys(errors).length === 0;
  }

  protected openCreate(): void {
    this.newCode.set('');
    this.newName.set('');
    this.failure.set(null);
    this.localErrors.set({});
    this.notice.set(null);
    this.dialog.set({ kind: 'create', shelf: null });
  }

  protected closeDialog(): void {
    if (this.dialog()?.kind === 'create') {
      this.newCode.set('');
      this.newName.set('');
    }
    this.editingId.set(null);
    this.failure.set(null);
    this.localErrors.set({});
    this.dialog.set(null);
  }

  protected async create(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    this.notice.set(null);
    if (!this.validate('new', this.newCode(), this.newName())) return;
    this.submitting.set(true);
    try {
      const created = await this.api.createShelf({ code: this.newCode().trim(), name: this.newName().trim() });
      this.items.update((list) => [...list, created.value].sort((a, b) => a.code.localeCompare(b.code, 'tr')));
      this.newCode.set('');
      this.newName.set('');
      this.dialog.set(null);
      this.notice.set('Raf oluşturuldu.');
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
      this.failureFor.set('new');
    } finally {
      this.submitting.set(false);
    }
  }

  protected startEdit(shelf: Shelf): void {
    this.editingId.set(shelf.shelfId);
    this.editCode.set(shelf.code);
    this.editName.set(shelf.name);
    this.failure.set(null);
    this.localErrors.set({});
    this.notice.set(null);
    this.dialog.set({ kind: 'edit', shelf });
  }

  protected async saveEdit(shelf: Shelf, event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    if (!this.validate(shelf.shelfId, this.editCode(), this.editName())) return;
    this.submitting.set(true);
    try {
      const updated = await this.api.updateShelf(shelf.shelfId, { code: this.editCode().trim(), name: this.editName().trim() }, shelf.etag);
      this.replace(updated.value);
      this.editingId.set(null);
      this.dialog.set(null);
      this.notice.set('Raf kaydedildi.');
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
      this.failureFor.set(shelf.shelfId);
    } finally {
      this.submitting.set(false);
    }
  }

  protected askDeactivate(shelf: Shelf): void {
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    this.notice.set(null);
    this.dialog.set({ kind: 'deactivate', shelf });
  }

  protected async deactivate(shelf: Shelf): Promise<void> {
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    this.notice.set(null);
    this.submitting.set(true);
    try {
      this.replace((await this.api.deactivateShelf(shelf.shelfId, shelf.etag)).value);
      this.dialog.set(null);
      this.notice.set('Raf pasife alındı.');
    } catch (error) {
      const failure = describeCatalogFailure(error);
      this.failure.set(failure.conflict === 'inUse' ? { ...failure, message: 'Bu rafa atanmış aktif varyant var. Önce varyantların raf atamasını değiştirin.' } : failure);
      this.failureFor.set(shelf.shelfId);
    } finally {
      this.submitting.set(false);
    }
  }

  private replace(shelf: Shelf): void {
    this.items.update((list) => list.map((s) => (s.shelfId === shelf.shelfId ? shelf : s)));
  }
}
