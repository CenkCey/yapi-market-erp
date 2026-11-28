import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { SessionService } from './session.service';

/** UX gate only; the backend authorises every request. */
export const authGuard: CanActivateFn = async (_route, state) => {
  const session = inject(SessionService);
  const router = inject(Router);
  await session.restore();
  if (session.isAuthenticated()) {
    // Forced password change: /hesabim/sifre is the only reachable page (the API answers 403 for everything else).
    if (session.currentUser()?.mustChangePassword && !state.url.startsWith('/hesabim/sifre')) {
      return router.createUrlTree(['/hesabim/sifre'], { queryParams: { returnUrl: state.url } });
    }
    return true;
  }
  return router.createUrlTree(['/giris'], { queryParams: { returnUrl: state.url } });
};
