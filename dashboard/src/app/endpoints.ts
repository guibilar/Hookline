import { HttpClient } from '@angular/common/http';
import { Component, ElementRef, Injector, afterNextRender, computed, inject, signal, viewChild } from '@angular/core';
import { RouterLink } from '@angular/router';
import { finalize } from 'rxjs';
import { Endpoint, errorText, poll, relative, shortUrl } from './api';
import { Copy } from './copy';

type Dialog =
  | { kind: 'edit'; endpoint: Endpoint | null }
  | { kind: 'rotate'; endpoint: Endpoint }
  | { kind: 'secret'; url: string; value: string; rotated: boolean };

@Component({
  imports: [RouterLink, Copy],
  template: `
    <div class="title">
      <h1>Endpoints</h1>
      <button (click)="open({ kind: 'edit', endpoint: null })">Add endpoint</button>
    </div>
    @if (error() || loadError(); as text) {
      <p class="error" role="alert">{{ text }}</p>
    }

    <ul class="card endpoints">
      @for (e of rows(); track e.id) {
        <li [class.off]="!e.enabled">
          <div class="what">
            <strong [title]="e.url">{{ shortUrl(e.url) }}</strong>
            <small>
              @if (e.description) {
                {{ e.description }} ·
              }
              {{ e.eventTypes.includes('*') ? 'All events' : e.eventTypes.join(', ') }} · up to {{ e.maxConcurrency }} at a time
            </small>
          </div>
          <div class="health">
            <span class="status {{ health(e).tone }}">{{ health(e).label }}</span>
            @if (health(e).detail; as detail) {
              <small>{{ detail }}</small>
            }
          </div>
          <div class="work">
            @if (e.pendingCount) {
              <a routerLink="/deliveries" [queryParams]="{ endpoint: e.id, status: 'pending' }">{{ e.pendingCount }} waiting</a>
            }
            @if (e.deadCount) {
              <a routerLink="/deliveries" [queryParams]="{ endpoint: e.id, status: 'dead' }">{{ e.deadCount }} dead</a>
            }
            @if (!e.pendingCount && !e.deadCount) {
              <span class="muted">Nothing waiting</span>
            }
          </div>
          <div class="actions">
            <button class="quiet" (click)="open({ kind: 'edit', endpoint: e })">Edit</button>
            <button class="quiet" (click)="open({ kind: 'rotate', endpoint: e })">New secret</button>
            <button class="quiet" (click)="toggle(e)">{{ e.enabled ? 'Disable' : 'Enable' }}</button>
            @if (e.deadCount) {
              <button class="quiet" (click)="replayDead(e)">Replay dead</button>
            }
          </div>
        </li>
      } @empty {
        <li class="empty">{{ loaded() ? 'No endpoints yet. Add one to receive events.' : loadError() ? 'Not loaded.' : 'Loading…' }}</li>
      }
    </ul>

    <dialog #box (close)="dialog.set(null)" (cancel)="keepSecret($event)" [attr.closedby]="secret() ? 'none' : null" aria-labelledby="dialog-title">
      @switch (dialog()?.kind) {
        @case ('edit') {
          <form (submit)="save($event, url.value, types.value, description.value, limit.value)">
            <h2 id="dialog-title">{{ target() ? 'Edit endpoint' : 'Add endpoint' }}</h2>
            <label>URL <input #url type="url" required placeholder="https://example.com/webhooks" [value]="target()?.url ?? ''" /></label>
            <label>Event types
              <input #types placeholder="order.paid, order.refunded" [value]="typesText()" />
              <small>Put a comma between types. Leave this empty for all events.</small>
            </label>
            <label>Description <input #description maxlength="200" [value]="target()?.description ?? ''" /></label>
            <label>Requests at the same time <input #limit type="number" min="1" max="1000" required [value]="target()?.maxConcurrency ?? 20" /></label>
            @if (dialogError()) {
              <p class="error" role="alert">{{ dialogError() }}</p>
            }
            <div class="buttons">
              <button type="button" class="quiet" (click)="box.close()">Cancel</button>
              <button [disabled]="busy()">{{ target() ? 'Save changes' : 'Add endpoint' }}</button>
            </div>
          </form>
        }
        @case ('rotate') {
          <h2 id="dialog-title">Make a new secret?</h2>
          <p>Hookline signs with the new and the present secret for 24 hours. Change the secret in your receiver in that time.</p>
          @if (dialogError()) {
            <p class="error" role="alert">{{ dialogError() }}</p>
          }
          <div class="buttons">
            <button class="quiet" (click)="box.close()">Cancel</button>
            <button [disabled]="busy()" (click)="rotate()">Make new secret</button>
          </div>
        }
        @case ('secret') {
          @if (secret(); as s) {
            <h2 id="dialog-title">{{ s.rotated ? 'New secret' : 'Endpoint added' }}</h2>
            <p>Your receiver needs this secret to verify the signatures. Copy it now, because it is not shown again.</p>
            <div class="secret"><code>{{ s.value }}</code><app-copy [text]="s.value" /></div>
            <div class="buttons"><button (click)="box.close()">Done</button></div>
          }
        }
      }
    </dialog>
  `,
})
export class EndpointsPage {
  private readonly http = inject(HttpClient);
  private readonly injector = inject(Injector);
  private readonly box = viewChild.required<ElementRef<HTMLDialogElement>>('box');
  protected readonly shortUrl = shortUrl;
  protected readonly rows = signal<Endpoint[]>([]);
  protected readonly loaded = signal(false);
  /** The problem of the last action. It stays until an action succeeds. */
  protected readonly error = signal('');
  /** The problem of the last load. The next good load removes it. */
  protected readonly loadError = signal('');
  /** A request of the dialog is open. A second click must not send it again. */
  protected readonly busy = signal(false);
  protected readonly dialogError = signal('');
  protected readonly dialog = signal<Dialog | null>(null);
  protected readonly target = computed(() => {
    const d = this.dialog();
    return d && d.kind !== 'secret' ? d.endpoint : null;
  });
  protected readonly secret = computed(() => {
    const d = this.dialog();
    return d?.kind === 'secret' ? d : null;
  });
  protected readonly typesText = computed(() => {
    const types = this.target()?.eventTypes ?? [];
    return types.includes('*') ? '' : types.join(', ');
  });

  private request = 0;

  constructor() {
    this.load();
    poll(() => this.load());
  }

  protected health(e: Endpoint): { label: string; tone: string; detail: string } {
    if (!e.enabled) return { label: 'Disabled', tone: 'disabled', detail: 'gets no new events' };
    const failures = `${e.consecutiveFailures} ${e.consecutiveFailures === 1 ? 'failure' : 'failures'} in a row`;
    if (e.circuit === 'open') return { label: 'Paused', tone: 'dead', detail: `${failures}, tries again ${relative(e.circuitOpenUntil!)}` };
    if (e.circuit === 'half_open') return { label: 'Paused', tone: 'dead', detail: `${failures}, tries one request now` };
    return e.consecutiveFailures ? { label: 'Unstable', tone: 'pending', detail: failures } : { label: 'Healthy', tone: 'succeeded', detail: '' };
  }

  protected open(dialog: Dialog) {
    this.dialogError.set('');
    this.dialog.set(dialog);
    // The browser puts the focus in the first field when the dialog opens, so the fields must be there before it.
    afterNextRender(() => this.box().nativeElement.open || this.box().nativeElement.showModal(), { injector: this.injector });
  }

  /** The secret is not shown again, so only "Done" closes it. Browsers without "closedby" use this event for Escape. */
  protected keepSecret(event: Event) {
    if (this.secret()) event.preventDefault();
  }

  protected save(event: Event, url: string, types: string, description: string, limit: string) {
    event.preventDefault();
    if (this.busy()) return;
    const list = types.split(',').map((t) => t.trim()).filter(Boolean);
    const body = { url, description, eventTypes: list.length ? list : ['*'], maxConcurrency: Number(limit) };
    const target = this.target();
    this.busy.set(true);
    if (target) {
      // Only the fields that the person changed: another person can have changed the others in the meantime.
      const before: typeof body = { ...target };
      const changes = Object.fromEntries(
        Object.entries(body).filter(([field, value]) => String(value) !== String(before[field as keyof typeof body])),
      );
      this.http.patch(`/v1/endpoints/${target.id}`, changes).pipe(finalize(() => this.busy.set(false))).subscribe({
        next: () => {
          this.box().nativeElement.close();
          this.load();
        },
        error: (e) => this.dialogError.set(errorText(e)),
      });
      return;
    }
    this.http.post<{ secret: string }>('/v1/endpoints', body).pipe(finalize(() => this.busy.set(false))).subscribe({
      next: (r) => {
        this.open({ kind: 'secret', url, value: r.secret, rotated: false });
        this.load();
      },
      error: (e) => this.dialogError.set(errorText(e)),
    });
  }

  protected rotate() {
    if (this.busy()) return;
    this.busy.set(true);
    const target = this.target()!;
    this.http.post<{ secret: string }>(`/v1/endpoints/${target.id}/rotate-secret`, {}).pipe(finalize(() => this.busy.set(false))).subscribe({
      next: (r) => this.open({ kind: 'secret', url: target.url, value: r.secret, rotated: true }),
      error: (e) => this.dialogError.set(errorText(e)),
    });
  }

  protected toggle(e: Endpoint) {
    this.run(this.http.patch(`/v1/endpoints/${e.id}`, { enabled: !e.enabled }));
  }

  protected replayDead(e: Endpoint) {
    this.run(this.http.post(`/v1/endpoints/${e.id}/replay`, { from: '2000-01-01T00:00:00Z' }));
  }

  private run(request: ReturnType<HttpClient['post']>) {
    request.subscribe({
      next: () => {
        this.error.set('');
        this.load();
      },
      error: (e) => this.error.set(errorText(e)),
    });
  }

  private load() {
    // An old answer must not replace a newer one.
    const request = ++this.request;
    this.http.get<Endpoint[]>('/v1/endpoints').subscribe({
      next: (rows) => {
        if (request !== this.request) return;
        this.rows.set(rows);
        this.loaded.set(true);
        this.loadError.set('');
      },
      error: (e) => request === this.request && this.loadError.set(errorText(e)),
    });
  }
}
