import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { IonContent, NavController } from '@ionic/angular';
import { API_BASE_URL } from '../core/api-config';
import { describeFailure } from '../core/error-messages';
import { SessionService } from '../core/session.service';
import { IconComponent } from '../shared/icon';

@Component({
  selector: 'app-login',
  imports: [FormsModule, IonContent, IconComponent],
  host: { class: 'pg' },
  templateUrl: './login.html',
  styleUrl: './login.scss',
})
export class LoginComponent {
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly nav = inject(NavController);

  protected readonly serverConfigured = inject(API_BASE_URL) !== null;
  protected readonly userName = signal('');
  protected readonly password = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  protected async submit(): Promise<void> {
    if (!this.serverConfigured || this.busy()) {
      return;
    }
    const userName = this.userName().trim();
    if (!userName || !this.password()) {
      this.error.set('Kullanıcı adı ve şifre gerekli.');
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.session.login(userName, this.password());
      this.password.set('');
      this.nav.setDirection('root', false); // fresh page stack for the new user
      await this.router.navigate(['/ana']);
    } catch (e) {
      this.password.set('');
      this.error.set(describeFailure(e).message);
    } finally {
      this.busy.set(false);
    }
  }
}
