import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { ApiClient, CategoryListItem } from '@yapi/shared-client';
import { SessionService } from '../core/session.service';
import { ModalDirective } from '../stock/modal.directive';
import { CatalogFailure, describeCatalogFailure, fieldMessage, loadAllOptions } from '../catalog/catalog-common';

/** `/kategoriler`: category list; Catalog.Manage (UI hint) may create. */
@Component({ selector: 'app-category-list', imports: [RouterLink, ModalDirective], templateUrl: './category-list.html' })
export class CategoryListComponent implements OnInit {
  private readonly api = inject(ApiClient);
  private readonly router = inject(Router);
  private readonly session = inject(SessionService);

  protected readonly canManage = computed(() => !!this.session.currentUser()?.permissions.includes('Catalog.Manage'));
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadFailure = signal<CatalogFailure | null>(null);
  protected readonly items = signal<CategoryListItem[]>([]);
  protected readonly name = signal('');
  protected readonly localError = signal<string | null>(null);
  protected readonly failure = signal<CatalogFailure | null>(null);
  protected readonly submitting = signal(false);
  protected readonly dialogOpen = signal(false);

  protected openCreate(): void {
    this.name.set('');
    this.localError.set(null);
    this.failure.set(null);
    this.dialogOpen.set(true);
  }

  protected closeDialog(): void {
    this.dialogOpen.set(false);
  }

  ngOnInit(): void {
    void this.load();
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    try {
      this.items.set(await loadAllOptions((q) => this.api.listCategories(q)));
      this.state.set('ready');
    } catch (error) {
      this.loadFailure.set(describeCatalogFailure(error));
      this.state.set('error');
    }
  }

  protected err(): string | null {
    return this.localError() ?? fieldMessage(this.failure()?.fieldErrors ?? {}, 'name');
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.submitting() || !this.canManage()) return;
    this.failure.set(null);
    const name = this.name().trim();
    this.localError.set(name ? null : 'Kategori adı zorunlu.');
    if (!name) return;
    this.submitting.set(true);
    try {
      const created = await this.api.createCategory({ name });
      await this.router.navigate(['/kategoriler', created.value.categoryId]);
    } catch (error) {
      this.failure.set(describeCatalogFailure(error));
    } finally {
      this.submitting.set(false);
    }
  }
}
