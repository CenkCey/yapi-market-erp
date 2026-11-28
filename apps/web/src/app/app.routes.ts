import { Routes } from '@angular/router';
import { unsavedGuard } from './core/unsaved-guard';
import { authGuard } from './core/auth.guard';
import { LoginComponent } from './login/login';
import { ProductListComponent } from './products/product-list';
import { ProductDetailComponent } from './products/product-detail';

export { unsavedGuard };

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'panel' },
  { path: 'panel', loadComponent: () => import('./dashboard/dashboard').then((m) => m.DashboardComponent), canActivate: [authGuard], title: 'Panel - Yapı Market ERP' },
  { path: 'giris', component: LoginComponent, data: { shell: false }, title: 'Giriş - Yapı Market ERP' },
  { path: 'urunler', component: ProductListComponent, canActivate: [authGuard], title: 'Ürünler - Yapı Market ERP' },
  // Catalog write screens (Catalog.Manage is a UI hint; the API is authoritative).
  { path: 'urunler/aile/:familyId', loadComponent: () => import('./catalog/family-form').then((m) => m.FamilyFormComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Ürün ailesi - Yapı Market ERP' },
  { path: 'urunler/aile/:familyId/varyant/yeni', loadComponent: () => import('./catalog/variant-form').then((m) => m.VariantFormComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Yeni varyant - Yapı Market ERP' },
  { path: 'urunler/:variantId/duzenle', loadComponent: () => import('./catalog/variant-form').then((m) => m.VariantFormComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Varyantı düzenle - Yapı Market ERP' },
  { path: 'urunler/:variantId', component: ProductDetailComponent, canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Ürün Detayı - Yapı Market ERP' },
  { path: 'kategoriler', loadComponent: () => import('./categories/category-list').then((m) => m.CategoryListComponent), canActivate: [authGuard], title: 'Kategoriler - Yapı Market ERP' },
  { path: 'kategoriler/:categoryId', loadComponent: () => import('./categories/category-detail').then((m) => m.CategoryDetailComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Kategori - Yapı Market ERP' },
  { path: 'raflar', loadComponent: () => import('./shelves/shelf-list').then((m) => m.ShelfListComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Raflar - Yapı Market ERP' },
  { path: 'tedarikciler', loadComponent: () => import('./suppliers/supplier-list').then((m) => m.SupplierListComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Tedarikçiler - Yapı Market ERP' },
  {
    path: 'tedarik/talepler', loadComponent: () => import('./procurement/procurement-list').then((m) => m.ProcurementListComponent), canActivate: [authGuard], title: 'Satın alma talepleri - Yapı Market ERP',
    children: [{ path: ':id', loadComponent: () => import('./procurement/procurement-detail').then((m) => m.ProcurementDetailComponent), canDeactivate: [unsavedGuard], title: 'Satın alma talebi - Yapı Market ERP' }],
  },
  { path: 'tedarik/siparisler', loadComponent: () => import('./procurement/po-list').then((m) => m.PoListComponent), canActivate: [authGuard], title: 'Satın alma siparişleri - Yapı Market ERP' },
  { path: 'tedarik/siparisler/:id/mal-kabul', loadComponent: () => import('./procurement/po-receipt').then((m) => m.PoReceiptComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Mal kabul - Yapı Market ERP' },
  { path: 'tedarik/siparisler/:id', loadComponent: () => import('./procurement/po-detail').then((m) => m.PoDetailComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Satın alma siparişi - Yapı Market ERP' },
  { path: 'stok', loadComponent: () => import('./stock/stock-balances').then((m) => m.StockBalancesComponent), canActivate: [authGuard], title: 'Stok durumu - Yapı Market ERP' },
  { path: 'stok/hareketler', loadComponent: () => import('./stock/movements').then((m) => m.StockMovementsComponent), canActivate: [authGuard], title: 'Stok hareketleri - Yapı Market ERP' },
  { path: 'stok/acilis', loadComponent: () => import('./stock/opening-list').then((m) => m.OpeningListComponent), canActivate: [authGuard], title: 'Açılış stoğu - Yapı Market ERP' },
  // "yeni" is a new draft (no server document before the first save); a number is an existing document.
  { path: 'stok/acilis/:openingBalanceId', loadComponent: () => import('./stock/opening-document').then((m) => m.OpeningDocumentComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Açılış belgesi - Yapı Market ERP' },
  { path: 'stok/sayim', loadComponent: () => import('./counts/count-list').then((m) => m.StockCountListComponent), canActivate: [authGuard], title: 'Sayımlar - Yapı Market ERP' },
  { path: 'stok/sayim/yeni', loadComponent: () => import('./counts/count-entry').then((m) => m.StockCountEntryComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Yeni sayım - Yapı Market ERP' },
  { path: 'stok/sayim/:stockCountId', loadComponent: () => import('./counts/count-detail').then((m) => m.StockCountDetailComponent), canActivate: [authGuard], title: 'Sayım - Yapı Market ERP' },
  { path: 'stok/ikmal', loadComponent: () => import('./replenishment/repl-list').then((m) => m.ReplenishmentListComponent), canActivate: [authGuard], title: 'İkmal talepleri - Yapı Market ERP' },
  { path: 'stok/teslimler', loadComponent: () => import('./replenishment/ship-list').then((m) => m.ShipmentListComponent), canActivate: [authGuard], title: 'Teslimler - Yapı Market ERP' },
  { path: 'stok/ikmal/:replenishmentRequestId', loadComponent: () => import('./replenishment/repl-detail').then((m) => m.ReplenishmentDetailComponent), canActivate: [authGuard], title: 'İkmal talebi - Yapı Market ERP' },
  { path: 'satis', loadComponent: () => import('./sales/sales-list').then((m) => m.SalesListComponent), canActivate: [authGuard], title: 'Satışlar - Yapı Market ERP' },
  { path: 'satis/yeni', loadComponent: () => import('./sales/sales-entry').then((m) => m.SalesEntryComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Satış girişi - Yapı Market ERP' },
  { path: 'satis/:saleId', loadComponent: () => import('./sales/sale-detail').then((m) => m.SaleDetailComponent), canActivate: [authGuard], title: 'Satış - Yapı Market ERP' },
  // Account and user management: Users.Manage is a UI hint (in-page forbidden state); the API is authoritative.
  // Reports.View is a UI hint (in-page notice); the API is authoritative.
  { path: 'raporlar', loadComponent: () => import('./reports/reports').then((m) => m.ReportsComponent), canActivate: [authGuard], title: 'Raporlar - Yapı Market ERP' },
  // Support: Support.Submit (all roles) / Support.ViewAll (Manager) are UI hints; the API is authoritative. islemler before :id.
  { path: 'destek', loadComponent: () => import('./support/support-list').then((m) => m.SupportListComponent), canActivate: [authGuard], title: 'Destek - Yapı Market ERP' },
  { path: 'destek/yeni', loadComponent: () => import('./support/support-new').then((m) => m.SupportNewComponent), canActivate: [authGuard], title: 'Yeni destek talebi - Yapı Market ERP' },
  { path: 'destek/islemler', loadComponent: () => import('./support/support-actions').then((m) => m.SupportActionsComponent), canActivate: [authGuard], title: 'Destek işlemleri - Yapı Market ERP' },
  { path: 'destek/:id', loadComponent: () => import('./support/support-detail').then((m) => m.SupportDetailComponent), canActivate: [authGuard], title: 'Destek talebi - Yapı Market ERP' },
  { path: 'hesabim/sifre', loadComponent: () => import('./account/change-password').then((m) => m.ChangePasswordComponent), canActivate: [authGuard], title: 'Şifre değiştir - Yapı Market ERP' },
  { path: 'yonetim/kullanicilar', loadComponent: () => import('./users/user-list').then((m) => m.UserListComponent), canActivate: [authGuard], title: 'Kullanıcılar - Yapı Market ERP' },
  { path: 'yonetim/kullanicilar/:userId', loadComponent: () => import('./users/user-detail').then((m) => m.UserDetailComponent), canActivate: [authGuard], canDeactivate: [unsavedGuard], title: 'Kullanıcı - Yapı Market ERP' },
  { path: 'yonetim/denetim', loadComponent: () => import('./audit/audit-list').then((m) => m.AuditListComponent), canActivate: [authGuard], title: 'Denetim kaydı - Yapı Market ERP' },
  { path: '**', redirectTo: 'panel' },
];
