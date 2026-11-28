import { Component, DestroyRef, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiClient, BrandListItem, CategoryListItem } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { CatalogFailure, describeCatalogFailure, fieldMessage, loadAllOptions } from './catalog-common';

/** Create (`/urunler/aile/yeni`) or edit (`/urunler/aile/:familyId`) a product family. Optional inline brand create. */
@Component({
  selector: 'app-family-form',
  imports: [RouterLink],
  templateUrl: './family-form.html',
})
export class FamilyFormComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  private readonly session = inject(SessionService);

  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly categories = signal<CategoryListItem[]>([]);
  protected readonly brands = signal<BrandListItem[]>([]);
  protected readonly familyId = signal<number | null>(null);
  protected readonly isEdit = computed(() => this.familyId() !== null);

  protected readonly name = signal('');
  protected readonly categoryId = signal('');
  protected readonly brandId = signal('');
  protected readonly newBrand = signal<string | null>(null);

  protected readonly submitting = signal(false);
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly localErrors = signal<Record<string, string>>({});
  protected readonly saved = signal(false);

  private etag = '';
  private param = '';
  private readonly baseline = signal('');

  private readonly snapshot = computed(() => JSON.stringify([this.name().trim(), this.categoryId(), this.brandId(), this.newBrand()?.trim() ?? null]));
  protected readonly dirty = computed(() => this.snapshot() !== this.baseline());

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((map) => {
      this.param = map.get('familyId') ?? 'yeni';
      void this.load();
    });
  }

  hasUnsaved(): boolean {
    return this.dirty() && !this.submitting();
  }

  @HostListener('window:beforeunload', ['$event'])
  protected onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.hasUnsaved()) event.preventDefault();
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.loadFailure.set(null);
    this.failure.set(null);
    const id = this.param === 'yeni' ? null : Number(this.param);
    try {
      if (id !== null && !(Number.isInteger(id) && id > 0)) throw new Error('invalid id');
      const [categories, brands, family] = await Promise.all([
        loadAllOptions((q) => this.api.listCategories(q)),
        loadAllOptions((q) => this.api.listBrands(q)),
        id === null ? Promise.resolve(null) : this.api.getProductFamily(id),
      ]);
      this.categories.set(categories);
      this.brands.set(brands);
      this.familyId.set(id);
      if (family) {
        this.etag = family.etag;
        this.name.set(family.value.name);
        this.categoryId.set(String(family.value.category.categoryId));
        this.brandId.set(family.value.brand ? String(family.value.brand.brandId) : '');
      } else {
        this.name.set('');
        this.categoryId.set('');
        this.brandId.set('');
      }
      this.newBrand.set(null);
      this.baseline.set(this.snapshot());
      this.state.set('ready');
    } catch (error) {
      this.loadFailure.set(describeCatalogFailure(error));
      this.state.set('error');
    }
  }

  protected err(field: string): string | null {
    return this.localErrors()[field] ?? fieldMessage(this.failure()?.fieldErrors ?? {}, field);
  }

  protected toggleNewBrand(): void {
    this.newBrand.set(this.newBrand() === null ? '' : null);
    setTimeout(() => document.getElementById(this.newBrand() === null ? 'fam-brand' : 'fam-newbrand')?.focus());
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || !this.canManage()) return;
    this.saved.set(false);
    this.failure.set(null);
    const errors: Record<string, string> = {};
    if (!this.name().trim()) errors['name'] = 'Ürün adı zorunlu.';
    if (!this.categoryId()) errors['categoryId'] = 'Kategori seçin.';
    if (this.newBrand() !== null && !this.newBrand()!.trim()) errors['newBrand'] = 'Marka adı zorunlu.';
    this.localErrors.set(errors);
    if (Object.keys(errors).length > 0) return;

    this.submitting.set(true);
    try {
      const pendingBrand = this.newBrand()?.trim();
      if (pendingBrand) {
        const brand = await this.api.createBrand({ name: pendingBrand });
        this.brands.update((list) => [...list, brand.value]);
        this.brandId.set(String(brand.value.brandId));
        this.newBrand.set(null);
      }
      const request = { name: this.name().trim(), categoryId: Number(this.categoryId()), brandId: this.brandId() ? Number(this.brandId()) : null };
      const id = this.familyId();
      if (id === null) {
        const created = await this.api.createProductFamily(request);
        this.baseline.set(this.snapshot());
        await this.router.navigate(['/urunler/aile', created.value.productFamilyId, 'varyant', 'yeni']);
      } else {
        const updated = await this.api.updateProductFamily(id, request, this.etag);
        this.etag = updated.etag;
        this.baseline.set(this.snapshot());
        this.saved.set(true);
      }
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }
}
