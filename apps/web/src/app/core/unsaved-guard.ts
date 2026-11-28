import { CanDeactivateFn } from '@angular/router';

export const UNSAVED_MESSAGE = 'Kaydedilmemiş değişiklikler var. Sayfadan çıkılsın mı?';

/** Leaving a page with unsaved edits asks first (also covers the Back button). Single guard for every route. */
export const unsavedGuard: CanDeactivateFn<{ hasUnsaved(): boolean }> = (c) => !c.hasUnsaved() || window.confirm(UNSAVED_MESSAGE);
