import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, AttributeDefinition, AttributeValueInput, Shelf, ShelfAssignment, StockPolicy, UnitListItem, VariantCatalogDetail } from '@yapi/shared-client';
import { ModalDirective } from '../stock/modal.directive';
import { SessionService } from '../core/session.service';
import { SupplierMappingCardComponent } from '../suppliers/supplier-mapping-card';
import { CatalogFailure, describeCatalogFailure, fieldMessage, loadAllOptions, loadAllShelves, normalizeMoney, normalizeQuantity, trimQuantity } from './catalog-common';

type PolicyKey = keyof StockPolicy;
const POLICY_FIELDS: { key: PolicyKey; label: string; hint: string }[] = [
  { key: 'shelfMinimum', label: 'Raf minimumu', hint: 'Raf stoğu bu değere düşünce otomatik raf ikmal talebi açılır.' },
  { key: 'shelfRequestQuantity', label: 'Raf talep miktarı', hint: 'Otomatik ikmal talebinin varsayılan miktarı (0\'dan büyük).' },
  { key: 'warehouseMinimum', label: 'Depo minimumu', hint: 'Depo stoğu bu değere düşünce tedarik talebi hesaplanır.' },
  { key: 'targetStock', label: 'Depo hedef stoğu', hint: 'Tedarik talebinde depoda hedeflenen miktar.' },
];
const emptyPolicy = (): Record<PolicyKey, string> => ({ shelfMinimum: '', shelfRequestQuantity: '', warehouseMinimum: '', targetStock: '' });

export const DEACTIVATE_MESSAGE = 'Varyant pasife alınsın mı? Pasif varyant satışa ve yeni işlemlere kapanır; stoğu görünür kalır.';

/** Add a variant to a family (`/urunler/aile/:familyId/varyant/yeni`) or edit one (`/urunler/:variantId/duzenle`). */
@Component({
  selector: 'app-variant-form',
  imports: [RouterLink, ModalDirective, SupplierMappingCardComponent],
  templateUrl: './variant-form.html',
})
export class VariantFormComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly session = inject(SessionService);

  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly units = signal<UnitListItem[]>([]);
  protected readonly variantId = signal<number | null>(null);
  protected readonly familyId = signal<number | null>(null);
  protected readonly familyName = signal('');
  protected readonly isActive = signal(true);
  protected readonly isEdit = computed(() => this.variantId() !== null);

  protected readonly definitions = signal<AttributeDefinition[]>([]);
  /** Entered value per definition id as text: option id, "true"/"false", or free text. '' = not set. */
  protected readonly attrs = signal<Record<number, string>>({});
  /** Definition id of each attributeValues[i] in the last request, to place server errors. */
  private sentIds: number[] = [];

  protected readonly shelves = signal<Shelf[]>([]);
  protected readonly shelfSel = signal('');
  protected readonly history = signal<ShelfAssignment[]>([]);
  protected readonly allowsFraction = signal(true);
  protected readonly policyFields = POLICY_FIELDS;
  protected readonly policy = signal<Record<PolicyKey, string>>(emptyPolicy());
  protected readonly shelfFailure = signal<CatalogFailure | null>(null);
  protected readonly shelfSaved = signal<string | null>(null);
  protected readonly policyFailure = signal<CatalogFailure | null>(null);
  protected readonly policyErrors = signal<Record<string, string>>({});
  protected readonly policySaved = signal<string | null>(null);

  protected readonly sku = signal('');
  protected readonly unitId = signal('');
  protected readonly salesPrice = signal('');

  protected readonly submitting = signal(false);
  protected readonly confirmDeactivate = signal(false);
  protected readonly deactivateMessage = DEACTIVATE_MESSAGE;
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly localErrors = signal<Record<string, string>>({});
  protected readonly saved = signal<string | null>(null);

  private readonly suppliersCard = viewChild(SupplierMappingCardComponent);
  private etag = '';
  private params: { familyId: string | null; variantId: string | null } = { familyId: null, variantId: null };
  private readonly baseline = signal('');
  private readonly baseShelf = signal('');
  private readonly basePolicy = signal('');
  private readonly snapshot = computed(() => JSON.stringify([this.sku().trim(), this.unitId(), this.salesPrice().trim(), this.attrs()]));
  protected readonly dirty = computed(() => this.snapshot() !== this.baseline() || this.shelfSel() !== this.baseShelf() || JSON.stringify(this.policy()) !== this.basePolicy());

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      this.params = { familyId: map.get('familyId'), variantId: map.get('variantId') };
      void this.load();
    });
  }

  hasUnsaved(): boolean {
    return (this.dirty() && !this.submitting()) || !!this.suppliersCard()?.hasUnsaved();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.loadFailure.set(null);
    this.failure.set(null);
    this.saved.set(null);
    this.shelfFailure.set(null);
    this.shelfSaved.set(null);
    this.policyFailure.set(null);
    this.policySaved.set(null);
    try {
      const { familyId, variantId } = this.params;
      const id = Number(variantId ?? familyId);
      if (!(Number.isInteger(id) && id > 0)) throw new Error('invalid id');
      const unitsPromise = loadAllOptions((q) => this.api.listUnits(q));
      this.shelves.set(await loadAllShelves(this.api));
      if (variantId !== null) {
        const [units, variant] = await Promise.all([unitsPromise, this.api.getVariantVersioned(id)]);
        this.units.set(units);
        this.variantId.set(id);
        this.familyId.set(variant.value.productFamily.productFamilyId);
        const category = await this.api.getCategory(variant.value.productFamily.category.categoryId);
        this.definitions.set(category.value.attributes);
        this.applyVariant(variant.value, variant.etag);
        this.seedAttrs(variant.value.attributeValues ?? []);
        this.allowsFraction.set(variant.value.unit.allowsFractionalQuantity);
        this.shelfSel.set(variant.value.shelfAssignment ? String(variant.value.shelfAssignment.shelfId) : '');
        this.seedPolicy(variant.value.stockPolicy);
        this.history.set((await this.api.listVariantShelfAssignments(id)).items);
      } else {
        const [units, family] = await Promise.all([unitsPromise, this.api.getProductFamily(id)]);
        this.units.set(units);
        this.variantId.set(null);
        this.familyId.set(id);
        this.familyName.set(family.value.name);
        const category = await this.api.getCategory(family.value.category.categoryId);
        this.definitions.set(category.value.attributes);
        this.attrs.set({});
        this.shelfSel.set('');
        this.history.set([]);
        this.policy.set(emptyPolicy());
        this.sku.set('');
        this.unitId.set('');
        this.salesPrice.set('');
        this.isActive.set(true);
      }
      this.baseline.set(this.snapshot());
      this.baseShelf.set(this.shelfSel());
      this.basePolicy.set(JSON.stringify(this.policy()));
      this.state.set('ready');
    } catch (error) {
      this.loadFailure.set(describeCatalogFailure(error));
      this.state.set('error');
    }
  }

  private applyVariant(v: VariantCatalogDetail, etag: string): void {
    this.etag = etag;
    this.familyName.set(v.productFamily.name);
    this.sku.set(v.sku);
    this.unitId.set(String(v.unit.unitId));
    this.salesPrice.set(v.salesPrice);
    this.isActive.set(v.isActive);
  }

  private seedPolicy(p: StockPolicy | undefined): void {
    const next = emptyPolicy();
    for (const f of POLICY_FIELDS) next[f.key] = p?.[f.key] ? trimQuantity(p[f.key]!) : '';
    this.policy.set(next);
  }

  /** Active shelves, plus the currently assigned one even if it was deactivated since. */
  protected shelfOptions(): Shelf[] {
    return this.shelves().filter((s) => s.isActive || String(s.shelfId) === this.shelfSel());
  }

  protected shelfLabel(s: Shelf): string {
    return `${s.code} - ${s.name}${s.isActive ? '' : ' (pasif)'}`;
  }

  protected setPolicy(key: PolicyKey, value: string): void {
    this.policy.update((p) => ({ ...p, [key]: value }));
  }

  protected policyErr(key: PolicyKey): string | null {
    return this.policyErrors()[key] ?? fieldMessage(this.policyFailure()?.fieldErrors ?? {}, key);
  }

  protected async saveShelf(): Promise<void> {
    const id = this.variantId();
    if (id === null || this.submitting() || !this.canManage()) return;
    this.shelfFailure.set(null);
    this.shelfSaved.set(null);
    this.submitting.set(true);
    try {
      const result = await this.api.replaceVariantShelfAssignment(id, { shelfId: this.shelfSel() ? Number(this.shelfSel()) : null }, this.etag);
      this.etag = result.etag;
      this.baseShelf.set(this.shelfSel());
      this.shelfSaved.set(this.shelfSel() ? 'Raf ataması kaydedildi.' : 'Raf ataması kaldırıldı.');
      this.history.set((await this.api.listVariantShelfAssignments(id)).items);
      void this.suppliersCard()?.afterOtherSave();
    } catch (error) {
      this.shelfFailure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }

  protected async savePolicy(): Promise<void> {
    const id = this.variantId();
    if (id === null || this.submitting() || !this.canManage()) return;
    this.policyFailure.set(null);
    this.policySaved.set(null);
    const errors: Record<string, string> = {};
    const body: StockPolicy = { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null };
    for (const f of POLICY_FIELDS) {
      const raw = this.policy()[f.key].trim();
      if (raw === '') continue; // empty = unset (A5)
      const q = normalizeQuantity(raw, this.allowsFraction());
      if (q === null) errors[f.key] = this.allowsFraction() ? 'Geçerli bir miktar girin (en çok 3 ondalık).' : 'Bu birim için tam sayı girin.';
      else if (f.key === 'shelfRequestQuantity' && !/[1-9]/.test(q)) errors[f.key] = 'Talep miktarı sıfırdan büyük olmalı.';
      else body[f.key] = q;
    }
    this.policyErrors.set(errors);
    if (Object.keys(errors).length > 0) return;
    this.submitting.set(true);
    try {
      const result = await this.api.replaceVariantStockPolicy(id, body, this.etag);
      this.etag = result.etag;
      this.basePolicy.set(JSON.stringify(this.policy()));
      this.policySaved.set('Stok politikası kaydedildi.');
      void this.suppliersCard()?.afterOtherSave();
    } catch (error) {
      this.policyFailure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }

  /** A stored deactivated option is left empty so the user must pick an active one (contract 0.5.4). */
  private seedAttrs(values: VariantCatalogDetail['attributeValues']): void {
    const seeded: Record<number, string> = {};
    for (const v of values) {
      const def = this.definitions().find((d) => d.attributeDefinitionId === v.attributeDefinitionId);
      if (!def) continue;
      if (def.type === 'OPTION') {
        const option = def.options.find((o) => o.optionId === v.optionId);
        if (option?.isActive) seeded[def.attributeDefinitionId] = String(option.optionId);
      } else if (v.value !== null) {
        seeded[def.attributeDefinitionId] = v.value;
      }
    }
    this.attrs.set(seeded);
  }

  protected activeOptions(def: AttributeDefinition) {
    return def.options.filter((o) => o.isActive);
  }

  protected setAttr(id: number, value: string): void {
    this.attrs.update((a) => ({ ...a, [id]: value }));
  }

  /** Non-indexed attributeValues error (e.g. too many values). */
  protected attrGeneral(): string | null {
    return fieldMessage(this.failure()?.fieldErrors ?? {}, 'attributeValues');
  }

  protected attrErr(id: number): string | null {
    const local = this.localErrors()['attr' + id];
    if (local) return local;
    const errors = this.failure()?.fieldErrors ?? {};
    for (const [key, messages] of Object.entries(errors)) {
      const m = /^attributeValues\[(\d+)\]\./i.exec(key);
      if (m && this.sentIds[Number(m[1])] === id) return messages[0] ?? null;
    }
    return null;
  }

  private buildAttributeValues(errors: Record<string, string>): AttributeValueInput[] {
    const out: AttributeValueInput[] = [];
    for (const def of this.definitions()) {
      const id = def.attributeDefinitionId;
      const raw = (this.attrs()[id] ?? '').trim();
      if (raw === '') {
        if (def.isRequired) errors['attr' + id] = 'Bu alan zorunlu.';
        continue;
      }
      if (def.type === 'OPTION') out.push({ attributeDefinitionId: id, optionId: Number(raw), value: null });
      else if (def.type === 'NUMBER') {
        const num = raw.replace(',', '.');
        if (!/^-?\d+(\.\d+)?$/.test(num)) errors['attr' + id] = 'Geçerli bir sayı girin.';
        else out.push({ attributeDefinitionId: id, optionId: null, value: num });
      } else if (def.type === 'TEXT' && raw.length > 200) errors['attr' + id] = 'En çok 200 karakter.';
      else out.push({ attributeDefinitionId: id, optionId: null, value: raw });
    }
    return out;
  }

  protected err(field: string): string | null {
    return this.localErrors()[field] ?? fieldMessage(this.failure()?.fieldErrors ?? {}, field);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || !this.canManage()) return;
    this.saved.set(null);
    this.failure.set(null);
    const errors: Record<string, string> = {};
    const price = normalizeMoney(this.salesPrice());
    if (!this.sku().trim()) errors['sku'] = 'SKU zorunlu.';
    if (!this.unitId()) errors['unitId'] = 'Birim seçin.';
    if (price === null) errors['salesPrice'] = 'Satış fiyatı sıfırdan büyük olmalı; en çok iki ondalık (örn. 125,50).';
    const attributeValues = this.buildAttributeValues(errors);
    this.localErrors.set(errors);
    if (price === null || Object.keys(errors).length > 0) return;
    this.sentIds = attributeValues.map((v) => v.attributeDefinitionId);

    this.submitting.set(true);
    try {
      const request = { sku: this.sku().trim(), unitId: Number(this.unitId()), salesPrice: price, attributeValues };
      const createRequest = this.shelfSel() ? { ...request, shelfId: Number(this.shelfSel()) } : request;
      const id = this.variantId();
      if (id === null) {
        const created = await this.api.createVariant(this.familyId()!, createRequest);
        this.baseline.set(this.snapshot());
        this.baseShelf.set(this.shelfSel());
        await this.router.navigate(['/urunler', created.value.variantId]);
      } else {
        const updated = await this.api.updateVariant(id, request, this.etag);
        this.applyVariant(updated.value, updated.etag);
        if (updated.value.attributeValues) this.seedAttrs(updated.value.attributeValues); // response without them: keep what was entered
        this.baseline.set(this.snapshot());
        this.saved.set('Değişiklikler kaydedildi.');
        void this.suppliersCard()?.afterOtherSave();
      }
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }

  protected async toggleActive(): Promise<void> {
    const id = this.variantId();
    if (id === null || this.submitting() || !this.canManage()) return;
    const activate = !this.isActive();
    this.confirmDeactivate.set(false);
    this.saved.set(null);
    this.failure.set(null);
    this.submitting.set(true);
    try {
      const result = activate ? await this.api.activateVariant(id, this.etag) : await this.api.deactivateVariant(id, this.etag);
      this.etag = result.etag;
      this.isActive.set(result.value.isActive);
      this.saved.set(activate ? 'Varyant aktif edildi.' : 'Varyant pasife alındı.');
      void this.suppliersCard()?.afterOtherSave();
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }
}
