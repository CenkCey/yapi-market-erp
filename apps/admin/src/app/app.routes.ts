import { Routes } from '@angular/router';
import { anonymousGuard, authGuard, signedInGuard } from './core/session';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'talepler' },
  {
    path: 'giris',
    title: 'Destek Yönetimi – Giriş',
    canActivate: [anonymousGuard],
    loadComponent: () => import('./login/login').then((m) => m.LoginComponent),
  },
  {
    path: 'sifre',
    title: 'Destek Yönetimi – Şifre',
    canActivate: [signedInGuard],
    loadComponent: () => import('./password/password').then((m) => m.PasswordComponent),
  },
  {
    path: 'mfa-kurulum',
    title: 'Destek Yönetimi – İki adımlı doğrulama',
    canActivate: [signedInGuard],
    loadComponent: () => import('./mfa/enroll').then((m) => m.MfaEnrollComponent),
  },
  {
    path: 'talepler',
    title: 'Destek Yönetimi – Talepler',
    canActivate: [authGuard],
    loadComponent: () => import('./queue/queue').then((m) => m.QueueComponent),
  },
  {
    path: 'talepler/:id',
    title: 'Destek Yönetimi – Talep',
    canActivate: [authGuard],
    loadComponent: () => import('./detail/detail').then((m) => m.DetailComponent),
  },
  {
    path: '**',
    title: 'Destek Yönetimi – Sayfa bulunamadı',
    loadComponent: () => import('./shell/not-found').then((m) => m.NotFoundComponent),
  },
];
