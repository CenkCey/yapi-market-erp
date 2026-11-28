import { bootstrapApplication } from '@angular/platform-browser';
import { appConfig } from './app/app.config';
import { App } from './app/app';
import { applyTheme, readTheme } from './app/core/theme.service';

// Before the first Angular render: no light/dark flash.
applyTheme(readTheme());

bootstrapApplication(App, appConfig)
  .catch((err) => console.error(err));
