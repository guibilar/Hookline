import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Delivery, Endpoint, STATUS_LABEL, answer, errorText, poll, relative, shortUrl } from './api';

const PAGE = 50;

@Component({
  imports: [DatePipe, RouterLink],
  template: `
    <div class="title"><h1>Deliveries</h1></div>

    @for (e of paused(); track e.id) {
      <p class="notice">
        <strong>{{ shortUrl(e.url) }}</strong> is paused after {{ e.consecutiveFailures }} failures in a row.
        {{ e.pendingCount }} {{ e.pendingCount === 1 ? 'delivery waits' : 'deliveries wait' }}.
        <a routerLink="/deliveries" [queryParams]="{ endpoint: e.id, status: 'pending' }">Show them</a>
      </p>
    }

    <div class="toolbar">
      <div class="tabs" role="group" aria-label="Status">
        @for (t of tabs(); track t.value) {
          <a routerLink="/deliveries" [queryParams]="{ status: t.value || null }" queryParamsHandling="merge"
            [class.active]="(status() ?? '') === t.value" [attr.aria-current]="(status() ?? '') === t.value || null">
            {{ t.label }}
            @if (t.count) {
              <span class="count">{{ t.count }}</span>
            }
          </a>
        }
      </div>
      <select aria-label="Endpoint" (change)="chooseEndpoint(choice.value)" #choice>
        <option value="">All endpoints</option>
        @for (e of endpoints(); track e.id) {
          <option [value]="e.id" [selected]="e.id === endpoint()">{{ shortUrl(e.url) }}</option>
        }
      </select>
    </div>

    @if (error()) {
      <p class="error" role="alert">{{ error() }}</p>
    }

    <div class="card">
      <table class="deliveries">
        <thead>
          <tr><th>Status</th><th>Event</th><th>Endpoint</th><th>Last answer</th><th>Accepted</th><th><span class="hidden">Action</span></th></tr>
        </thead>
        <tbody>
          @for (d of rows(); track d.id) {
            <tr>
              <td class="c-status"><span class="status {{ d.status }}">{{ label[d.status] }}</span></td>
              <td class="c-event"><a [routerLink]="['/events', d.eventId]">{{ d.eventType }}</a></td>
              <td class="c-url" [title]="d.url">{{ shortUrl(d.url) }}</td>
              <td class="c-answer">
                {{ answer(d.lastStatusCode, d.lastError) || 'Not sent yet' }}
                @if (detail(d); as text) {
                  <small>{{ text }}</small>
                }
              </td>
              <td class="c-time" [title]="d.createdAt | date: 'medium'">{{ relative(d.createdAt) }}</td>
              <td class="c-action">
                @if (d.status === 'dead') {
                  <button class="quiet" (click)="replay(d)">Replay</button>
                }
              </td>
            </tr>
          } @empty {
            <tr><td colspan="6" class="empty">{{ emptyText() }}</td></tr>
          }
        </tbody>
      </table>
    </div>

    @if (cursors().length || rows().length === page) {
      <div class="pages">
        <button class="quiet" [disabled]="!cursors().length" (click)="newer()">Newer</button>
        <button class="quiet" [disabled]="rows().length < page" (click)="older()">Older</button>
      </div>
    }
  `,
})
export class DeliveriesPage {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  /** From the URL, so that a filtered list has a link and the Back button works. */
  readonly status = input<string>();
  readonly endpoint = input<string>();

  protected readonly page = PAGE;
  protected readonly label = STATUS_LABEL;
  protected readonly shortUrl = shortUrl;
  protected readonly relative = relative;
  protected readonly answer = answer;
  /** The last row of each page before this one. */
  protected readonly cursors = signal<string[]>([]);
  protected readonly rows = signal<Delivery[]>([]);
  protected readonly endpoints = signal<Endpoint[]>([]);
  protected readonly loaded = signal(false);
  protected readonly error = signal('');
  private request = 0;

  protected readonly paused = computed(() => this.endpoints().filter((e) => e.enabled && e.circuit !== 'closed' && e.id !== this.endpoint()));
  protected readonly tabs = computed(() => {
    const shown = this.endpoints().filter((e) => !this.endpoint() || e.id === this.endpoint());
    return [
      { value: '', label: 'All', count: 0 },
      { value: 'pending', label: STATUS_LABEL.pending, count: shown.reduce((n, e) => n + e.pendingCount, 0) },
      { value: 'dead', label: STATUS_LABEL.dead, count: shown.reduce((n, e) => n + e.deadCount, 0) },
      { value: 'succeeded', label: STATUS_LABEL.succeeded, count: 0 },
    ];
  });
  protected readonly emptyText = computed(() => {
    if (!this.loaded()) return 'Loading…';
    if (!this.endpoints().length) return 'No endpoints yet. Add one on the Endpoints page, then send an event.';
    if (this.status() === 'dead') return 'No dead deliveries.';
    if (this.status() === 'pending') return 'Nothing waits. All deliveries are done.';
    return 'No deliveries yet.';
  });

  constructor() {
    effect(() => {
      this.status();
      this.endpoint();
      untracked(() => {
        this.cursors.set([]);
        this.load();
      });
    });
    poll(() => this.load());
  }

  /** What happens next, or how much work it was. */
  protected detail(d: Delivery): string {
    const attempts = d.attemptCount > 1 ? `${d.attemptCount} attempts` : '';
    if (d.status !== 'pending') return attempts;
    const target = this.endpoints().find((e) => e.id === d.endpointId);
    if (target && !target.enabled) return 'endpoint is disabled';
    if (target && target.circuit !== 'closed') return 'endpoint is paused';
    if (!d.attemptCount) return '';
    const due = Date.parse(d.nextAttemptAt!) <= Date.now();
    return due ? 'next attempt now' : `next attempt ${relative(d.nextAttemptAt!)}`;
  }

  protected chooseEndpoint(id: string) {
    this.router.navigate(['/deliveries'], { queryParams: { endpoint: id || null }, queryParamsHandling: 'merge' });
  }

  protected older() {
    this.cursors.update((c) => [...c, this.rows()[this.rows().length - 1].id]);
    this.load();
  }

  protected newer() {
    this.cursors.update((c) => c.slice(0, -1));
    this.load();
  }

  protected replay(d: Delivery) {
    this.http.post(`/v1/deliveries/${d.id}/replay`, null).subscribe({
      next: () => this.load(),
      error: (e) => this.error.set(errorText(e)),
    });
  }

  private load() {
    // An old answer must not replace the answer for a newer filter.
    const request = ++this.request;
    const params: Record<string, string | number> = { limit: PAGE };
    if (this.status()) params['status'] = this.status()!;
    if (this.endpoint()) params['endpointId'] = this.endpoint()!;
    const before = this.cursors().at(-1);
    if (before) params['before'] = before;
    this.http.get<Endpoint[]>('/v1/endpoints').subscribe({ next: (e) => this.endpoints.set(e), error: () => {} });
    this.http.get<Delivery[]>('/v1/deliveries', { params }).subscribe({
      next: (rows) => {
        if (request !== this.request) return;
        this.rows.set(rows);
        this.loaded.set(true);
        this.error.set('');
      },
      error: (e) => request === this.request && this.error.set(errorText(e)),
    });
  }
}
