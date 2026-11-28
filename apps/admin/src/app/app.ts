import { Component, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { Session } from './core/session';
import { ThemeToggleComponent } from './shell/theme-toggle';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, ThemeToggleComponent],
  templateUrl: './app.html',
})
export class App {
  protected readonly session = inject(Session);
  private readonly router = inject(Router);
  protected readonly noteHidden = signal(false);

  constructor() {
    // Move focus to the page h1 after each navigation (WCAG focus order); the h1 carries tabindex="-1".
    this.router.events
      .pipe(filter((e) => e instanceof NavigationEnd), takeUntilDestroyed(inject(DestroyRef)))
      .subscribe(() => setTimeout(() => document.querySelector<HTMLElement>('main h1')?.focus(), 0));
  }

  protected get showScopeNote(): boolean {
    return /^\/talepler/.test(this.router.url) && !this.noteHidden();
  }

  protected signOut(): void {
    void this.session.logout();
  }
}
