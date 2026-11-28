import { inject } from '@angular/core';
import { CanActivateChildFn, CanActivateFn, Router } from '@angular/router';
import { SessionService } from './session.service';

/** UX gate only; the backend authorises every request. */
export const authGuard: CanActivateFn = async () => {
  const session = inject(SessionService);
  const router = inject(Router);
  await session.restore();
  return session.isAuthenticated() ? true : router.createUrlTree(['/giris']);
};

/** While mustChangePassword is true every authenticated route except the change screen redirects there (UX gate; the backend answers 403 PASSWORD_CHANGE_REQUIRED anyway). */
export const mustChangeGuard: CanActivateChildFn = (_route, state) =>
  inject(SessionService).currentUser()?.mustChangePassword && !state.url.startsWith('/sifre') ? inject(Router).createUrlTree(['/sifre']) : true;
