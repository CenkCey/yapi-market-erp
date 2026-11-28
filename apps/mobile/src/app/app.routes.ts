import { inject } from '@angular/core';
import { Router, Routes } from '@angular/router';
import { SessionService } from './core/session.service';
import { authGuard, mustChangeGuard } from './core/auth.guard';
import { ShellComponent } from './shell/shell';
import { LoginComponent } from './login/login';
import { permissionGuard } from './core/permission.guard';

const COUNT_PERMS = ['Stock.Count.Shelf', 'Stock.Count.Warehouse'];

/** Home needs Stock.Read (dashboard); without it go straight to lookup instead of a 403 screen. */
export const homeGuard = () =>
  inject(SessionService).currentUser()?.permissions.includes('Stock.Read') ? true : inject(Router).createUrlTree(['/sorgula']);

export const routes: Routes = [
  { path: 'giris', component: LoginComponent },
  {
    path: '',
    component: ShellComponent,
    canActivate: [authGuard],
    canActivateChild: [mustChangeGuard],
    children: [
      // Must sit here: a componentful '' parent matches the empty URL even with no child, so a top-level redirect never fires (blank shell on cold start).
      { path: '', pathMatch: 'full', redirectTo: 'ana' },
      { path: 'ana', loadComponent: () => import('./home/home').then((m) => m.HomeComponent), canActivate: [homeGuard] },
      { path: 'sifre', loadComponent: () => import('./account/change-password').then((m) => m.ChangePasswordComponent) },
      { path: 'sorgula', loadComponent: () => import('./lookup/lookup').then((m) => m.LookupComponent) },
      { path: 'urun/:id', loadComponent: () => import('./detail/variant-detail').then((m) => m.VariantDetailComponent) },
      { path: 'talepler', loadComponent: () => import('./requests/requests-list').then((m) => m.RequestsListComponent), canActivate: [permissionGuard('Stock.Read')] },
      { path: 'talep/:id', loadComponent: () => import('./requests/request-detail').then((m) => m.RequestDetailComponent), canActivate: [permissionGuard('Stock.Read')] },
      { path: 'teslim-al', loadComponent: () => import('./receive/receive-list').then((m) => m.ReceiveListComponent), canActivate: [permissionGuard('Replenishment.Receive')] },
      { path: 'teslim-al/:id', loadComponent: () => import('./receive/receive').then((m) => m.ReceiveComponent), canActivate: [permissionGuard('Replenishment.Receive')] },
      { path: 'sayim', loadComponent: () => import('./count/count-list').then((m) => m.CountListComponent), canActivate: [permissionGuard('Stock.Read'), permissionGuard(...COUNT_PERMS)] },
      { path: 'destek', loadComponent: () => import('./support/support-list').then((m) => m.SupportListComponent), canActivate: [permissionGuard('Support.Submit')] },
      { path: 'destek/yeni', loadComponent: () => import('./support/support-create').then((m) => m.SupportCreateComponent), canActivate: [permissionGuard('Support.Submit')] },
      { path: 'destek/:id', loadComponent: () => import('./support/support-detail').then((m) => m.SupportDetailComponent), canActivate: [permissionGuard('Support.Submit')] },
      { path: 'sayim/yeni', loadComponent: () => import('./count/count').then((m) => m.CountComponent), canActivate: [permissionGuard(...COUNT_PERMS)] },
    ],
  },
  { path: '**', redirectTo: 'ana' },
];
