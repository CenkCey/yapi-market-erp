import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ATTRIBUTE_TYPES, ApiClient, AttributeDefinition, AttributeOptionInput, AttributeType, CategoryDetail } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { CatalogFailure, describeCatalogFailure, fieldMessage } from '../catalog/catalog-common';

export const ATTRIBUTE_KEY_PATTERN = /^[a-z][a-z0-9_]{0,49}$/;
export const TYPE_LABELS: Record<AttributeType, string> = { TEXT: 'Metin', NUMBER: 'Sayı', BOOLEAN: 'Evet/Hayır', OPTION: 'Seçenek listesi' };

/** `/kategoriler/:categoryId`: rename, attribute definitions, option list editor. Writes need Catalog.Manage (UI hint). */
@Component({ selector: 'app-category-detail', imports: [RouterLink, ModalDirective], templateUrl: './category-detail.html' })
export class CategoryDetailComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly session = inject(SessionService);

  protected readonly types = ATTRIBUTE_TYPES;
  protected readonly typeLabels = TYPE_LABELS;
  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly category = signal<CategoryDetail | null>(null);

  // Category rename
  protected readonly name = signal('');
  private readonly baseName = signal('');
  protected readonly nameFailure = signal<CatalogFailure | null>(null);
  protected readonly nameError = signal<string | null>(null);
  protected readonly nameSaved = signal(false);
  protected readonly renameOpen = signal(false);
  protected readonly discardOpen = signal(false);

  // Attribute editor: null = closed, 'new' = create, otherwise the definition being edited.
  protected readonly editing = signal<AttributeDefinition | 'new' | null>(null);
  protected readonly aKey = signal('');
  protected readonly aName = signal('');
  protected readonly aType = signal<AttributeType>('TEXT');
  protected readonly aRequired = signal(false);
  protected readonly localErrors = signal<Record<string, string>>({});
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly saved = signal<string | null>(null);

  // Option editor (separate PUT, complete list).
  protected readonly options = signal<AttributeOptionInput[]>([]);
  private readonly baseOptions = signal('[]');
  protected readonly optionFailure = signal<CatalogFailure | null>(null);

  protected readonly busy = signal(false);
  private etag = '';
  private categoryId = 0;

  protected readonly nameDirty = computed(() => this.name().trim() !== this.baseName());
  protected readonly optionsDirty = computed(() => JSON.stringify(this.options()) !== this.baseOptions());
  private readonly attrBase = signal('');
  private readonly attrSnapshot = computed(() => JSON.stringify([this.aKey().trim(), this.aName().trim(), this.aType(), this.aRequired()]));
  protected readonly attrDirty = computed(() => this.editing() !== null && this.attrSnapshot() !== this.attrBase());
  /** The option editor follows the SAVED type, not the unsaved form selection. */
  protected readonly savedType = computed(() => {
    const e = this.editing();
    return e && e !== 'new' ? e.type : null;
  });

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      this.categoryId = Number(map.get('categoryId'));
      void this.load();
    });
  }

  hasUnsaved(): boolean {
    return (this.nameDirty() || this.optionsDirty() || this.attrDirty()) && !this.busy();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  protected openRename(): void {
    this.name.set(this.baseName());
    this.nameError.set(null);
    this.nameFailure.set(null);
    this.nameSaved.set(false);
    this.renameOpen.set(true);
  }

  protected closeRename(): void {
    this.name.set(this.baseName());
    this.renameOpen.set(false);
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.renameOpen.set(false);
    this.nameFailure.set(null);
    this.failure.set(null);
    this.optionFailure.set(null);
    try {
      if (!(Number.isInteger(this.categoryId) && this.categoryId > 0)) throw new Error('invalid id');
      const c = await this.api.getCategory(this.categoryId);
      this.category.set(c.value);
      this.etag = c.etag;
      this.name.set(c.value.name);
      this.baseName.set(c.value.name);
      this.resetEditor(null);
      this.state.set('ready');
    } catch (error) {
      this.loadFailure.set(describeCatalogFailure(error));
      this.state.set('error');
    }
  }

  protected err(field: string): string | null {
    return this.localErrors()[field] ?? fieldMessage(this.failure()?.fieldErrors ?? {}, field);
  }

  protected async rename(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy() || !this.canManage()) return;
    this.nameSaved.set(false);
    this.nameFailure.set(null);
    const name = this.name().trim();
    this.nameError.set(name ? null : 'Kategori adı zorunlu.');
    if (!name) return;
    this.busy.set(true);
    try {
      const updated = await this.api.updateCategory(this.categoryId, { name }, this.etag);
      this.etag = updated.etag;
      this.category.update((c) => c && { ...c, name: updated.value.name });
      this.baseName.set(name);
      this.renameOpen.set(false);
      this.nameSaved.set(true);
    } catch (error) {
      this.nameFailure.set(describeCatalogFailure(error));
    } finally {
      this.busy.set(false);
    }
  }

  // ---- attribute editor ----
  protected openNew(): void {
    if (!this.confirmDiscard()) return;
    this.resetEditor('new');
    this.aKey.set('');
    this.aName.set('');
    this.aType.set('TEXT');
    this.aRequired.set(false);
    this.attrBase.set(this.attrSnapshot());
  }

  protected openEdit(def: AttributeDefinition): void {
    if (!this.confirmDiscard()) return;
    this.resetEditor(def);
    this.aKey.set(def.key);
    this.aName.set(def.name);
    this.aType.set(def.type);
    this.aRequired.set(def.isRequired);
    this.setOptions(def);
    this.attrBase.set(this.attrSnapshot());
  }

  protected closeEditor(): void {
    if (this.optionsDirty() || this.attrDirty()) this.discardOpen.set(true);
    else this.resetEditor(null);
  }

  protected discardEditor(): void {
    this.discardOpen.set(false);
    this.resetEditor(null);
  }

  private confirmDiscard(): boolean {
    return !(this.optionsDirty() || this.attrDirty());
  }

  private resetEditor(value: AttributeDefinition | 'new' | null): void {
    this.editing.set(value);
    this.localErrors.set({});
    this.failure.set(null);
    this.optionFailure.set(null);
    this.saved.set(null);
    this.options.set([]);
    this.baseOptions.set('[]');
  }

  private setOptions(def: AttributeDefinition): void {
    const list = def.options.map((o) => ({ optionId: o.optionId, value: o.value, isActive: o.isActive }));
    this.options.set(list);
    this.baseOptions.set(JSON.stringify(list));
  }

  /** Replaces the saved definition in the list; the editor keeps showing it. */
  private applySaved(def: AttributeDefinition, isNew: boolean, reseedOptions: boolean): void {
    this.category.update((c) => c && { ...c, attributes: isNew ? [...c.attributes, def] : c.attributes.map((a) => (a.attributeDefinitionId === def.attributeDefinitionId ? def : a)) });
    this.editing.set(def); // fresh etag; unsaved option edits survive an attribute-only save
    if (reseedOptions) this.setOptions(def);
    this.attrBase.set(this.attrSnapshot());
  }

  protected async saveAttribute(event: Event): Promise<void> {
    event.preventDefault();
    const current = this.editing();
    if (this.busy() || !this.canManage() || current === null) return;
    this.saved.set(null);
    this.failure.set(null);
    const errors: Record<string, string> = {};
    const key = this.aKey().trim();
    if (current === 'new' && !ATTRIBUTE_KEY_PATTERN.test(key)) errors['key'] = 'Anahtar küçük harfle başlamalı; yalnızca küçük harf, rakam ve alt çizgi, en çok 50 karakter.';
    if (!this.aName().trim()) errors['name'] = 'Özellik adı zorunlu.';
    this.localErrors.set(errors);
    if (Object.keys(errors).length > 0) return;
    this.busy.set(true);
    try {
      const body = { name: this.aName().trim(), type: this.aType(), isRequired: this.aRequired() };
      if (current === 'new') {
        const created = await this.api.createAttributeDefinition(this.categoryId, { key, ...body });
        this.applySaved(created.value, true, true);
      } else {
        const updated = await this.api.updateAttributeDefinition(current.attributeDefinitionId, body, current.etag);
        this.applySaved(updated.value, false, false);
      }
      this.saved.set('Özellik kaydedildi.');
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
    } finally {
      this.busy.set(false);
    }
  }

  /** Server field errors arrive as `options[i].value`. */
  protected optionErr(i: number): string | null {
    const errors = this.optionFailure()?.fieldErrors ?? {};
    const key = Object.keys(errors).find((k) => new RegExp(`^(request\\.)?options\\[${i}\\]`, 'i').test(k));
    return key ? (errors[key][0] ?? null) : null;
  }

  // ---- option list ----
  protected addOption(): void {
    this.options.update((l) => [...l, { optionId: null, value: '', isActive: true }]);
  }
  protected setOptionValue(i: number, value: string): void {
    this.options.update((l) => l.map((o, n) => (n === i ? { ...o, value } : o)));
  }
  protected toggleOption(i: number): void {
    this.options.update((l) => l.map((o, n) => (n === i ? { ...o, isActive: !o.isActive } : o)));
  }
  protected removeNewOption(i: number): void {
    this.options.update((l) => l.filter((_, n) => n !== i));
  }
  protected moveOption(i: number, delta: number): void {
    this.options.update((l) => {
      const j = i + delta;
      if (j < 0 || j >= l.length) return l;
      const copy = [...l];
      [copy[i], copy[j]] = [copy[j], copy[i]];
      return copy;
    });
  }

  protected async saveOptions(): Promise<void> {
    const current = this.editing();
    if (this.busy() || !this.canManage() || current === null || current === 'new') return;
    this.saved.set(null);
    this.optionFailure.set(null);
    const list = this.options().map((o) => ({ ...o, value: o.value.trim() }));
    const lower = list.map((o) => o.value.toLocaleLowerCase('tr'));
    const problem = list.length === 0 ? 'En az bir seçenek gerekli.' : list.some((o) => !o.value) ? 'Boş seçenek olamaz.' : new Set(lower).size !== lower.length ? 'Aynı değer iki kez girilmiş.' : null;
    if (problem) {
      this.optionFailure.set({ kind: 'other', fieldErrors: {}, conflict: null, message: problem } as CatalogFailure);
      return;
    }
    this.busy.set(true);
    try {
      const updated = await this.api.replaceAttributeOptions(current.attributeDefinitionId, { options: list }, current.etag);
      this.applySaved(updated.value, false, true);
      this.saved.set('Seçenekler kaydedildi.');
    } catch (error) {
      this.optionFailure.set(describeCatalogFailure(error));
    } finally {
      this.busy.set(false);
    }
  }
}
