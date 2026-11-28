import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { SessionService } from './session.service';

/** UX gate only (backend returns 403 regardless): users without ANY of the permissions go home. */
export const permissionGuard =
  (...permissions: string[]): CanActivateFn =>
  () =>
    inject(SessionService).currentUser()?.permissions.some((p) => permissions.includes(p)) ? true : inject(Router).createUrlTree(['/ana']);
