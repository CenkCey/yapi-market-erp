import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';

@Component({
  selector: 'app-not-found',
  imports: [RouterLink],
  template: `<section class="page">
    <div class="empty-state">
      <h1 tabindex="-1">Sayfa bulunamadı</h1>
      <p><a routerLink="/talepler">Taleplere dön</a></p>
    </div>
  </section>`,
})
export class NotFoundComponent {}
