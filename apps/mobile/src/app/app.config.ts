import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideIonicAngular } from '@ionic/angular';
import { provideApiClient } from './core/api-client.provider';
import { routes } from './app.routes';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideIonicAngular({ animated: !globalThis.matchMedia?.('(prefers-reduced-motion: reduce)').matches }),
    provideApiClient(),
    provideRouter(routes),
  ],
};
