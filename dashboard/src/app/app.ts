import { Component, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { Session } from './api';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    @if (session.key()) {
      <header class="top">
        <img src="favicon.svg" alt="" width="26" height="26" />
        <strong>Hookline</strong>
        <nav aria-label="Main">
          <a routerLink="/deliveries" routerLinkActive="active">Deliveries</a>
          <a routerLink="/endpoints" routerLinkActive="active">Endpoints</a>
        </nav>
        <button class="quiet" (click)="session.signOut()">Sign out</button>
      </header>
      <main><router-outlet /></main>
    } @else {
      <form class="sign-in" (submit)="signIn($event, key.value)">
        <img src="favicon.svg" alt="" width="40" height="40" />
        <h1>Sign in to Hookline</h1>
        <label for="key">API key</label>
        <input #key id="key" type="password" autocomplete="off" placeholder="hk_…" required />
        @if (session.rejected()) {
          <p class="error" role="alert">The API refused this key.</p>
        }
        <button>Sign in</button>
      </form>
    }
  `,
})
export class App {
  protected readonly session = inject(Session);

  protected signIn(event: Event, key: string) {
    event.preventDefault();
    // A header cannot contain other characters, so no request can show that such a key is wrong.
    if (/^[!-~]+$/.test(key.trim())) this.session.signIn(key.trim());
    else this.session.reject();
  }
}
