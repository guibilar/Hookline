import { DatePipe, Location } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Delivery, Endpoint, STATUS_LABEL, answer, errorText, isInQueue, poll, relative, shortUrl } from './api';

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
          <a routerLink="/deliveries" [queryParams]="{ status: t.value || null, before: null }" queryParamsHandling="merge"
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
        @if (unknownEndpoint(); as id) {
          <option [value]="id" selected>Unknown endpoint</option>
        }
      </select>
    </div>

    @if (error() || loadError(); as text) {
      <p class="error" role="alert">{{ text }}</p>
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

    @if (before() || more()) {
      <div class="pages">
        <button class="quiet" [disabled]="!before()" (click)="newer()">Newer</button>
        <button class="quiet" [disabled]="!more()" (click)="older()">Older</button>
      </div>
    }
  `,
})
export class DeliveriesPage {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private readonly location = inject(Location);
  /** From the URL, so that a filtered list has a link and the Back button works. */
  readonly status = input<string>();
  readonly endpoint = input<string>();
  /** The last delivery of the page before this one. */
  readonly before = input<string>();

  protected readonly label = STATUS_LABEL;
  protected readonly shortUrl = shortUrl;
  protected readonly relative = relative;
  protected readonly answer = answer;
  protected readonly rows = signal<Delivery[]>([]);
  protected readonly more = signal(false);
  protected readonly endpoints = signal<Endpoint[]>([]);
  protected readonly endpointsLoaded = signal(false);
  protected readonly loaded = signal(false);
  /** The problem of the last action. It stays until an action succeeds. */
  protected readonly error = signal('');
  /** The problem of the last load. The next good load removes it. */
  protected readonly loadError = signal('');
  private request = 0;

  protected readonly paused = computed(() => this.endpoints().filter((e) => e.enabled && e.circuit !== 'closed' && e.id !== this.endpoint()));
  /** A link can have an endpoint that does not exist. The list must not look like the list of all endpoints. */
  protected readonly unknownEndpoint = computed(() =>
    this.endpointsLoaded() && this.endpoint() && !this.endpoints().some((e) => e.id === this.endpoint()) ? this.endpoint() : null,
  );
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
    if (!this.loaded()) return this.loadError() ? 'Not loaded.' : 'Loading…';
    if (this.unknownEndpoint()) return 'This endpoint does not exist.';
    if (!this.endpoints().length) return 'No endpoints yet. Add one on the Endpoints page, then send an event.';
    if (this.status() === 'dead') return 'No dead deliveries.';
    if (this.status() === 'pending') return 'Nothing waits. All deliveries are done.';
    return 'No deliveries yet.';
  });

  constructor() {
    effect(() => {
      this.status();
      this.endpoint();
      this.before();
      untracked(() => {
        this.error.set('');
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
    this.router.navigate(['/deliveries'], { queryParams: { endpoint: id || null, before: null }, queryParamsHandling: 'merge' });
  }

  protected older() {
    const pages = this.before() ? [...this.newerPages(), this.before()!] : [];
    this.openPage(this.rows()[this.rows().length - 1].id, pages);
  }

  protected newer() {
    const pages = this.newerPages();
    this.openPage(pages.at(-1) ?? null, pages.slice(0, -1));
  }

  /** The API goes only to older rows, so the history entry keeps the start of each newer page except the first. */
  private newerPages(): string[] {
    return (this.location.getState() as { pages?: string[] } | null)?.pages ?? [];
  }

  private openPage(before: string | null, pages: string[]) {
    this.router.navigate(['/deliveries'], { queryParams: { before }, queryParamsHandling: 'merge', state: { pages } });
  }

  protected replay(d: Delivery) {
    this.http.post(`/v1/deliveries/${d.id}/replay`, null).subscribe({
      next: () => {
        this.error.set('');
        this.load();
      },
      error: (e) => (isInQueue(e) ? this.load() : this.error.set(errorText(e))),
    });
  }

  private load() {
    // One row more than the page shows if there is an older page.
    // An old answer must not replace the answer for a newer filter.
    const request = ++this.request;
    const params: Record<string, string | number> = { limit: PAGE + 1 };
    if (this.status()) params['status'] = this.status()!;
    if (this.endpoint()) params['endpointId'] = this.endpoint()!;
    if (this.before()) params['before'] = this.before()!;
    this.http.get<Endpoint[]>('/v1/endpoints').subscribe({
      next: (e) => {
        if (request !== this.request) return;
        this.endpoints.set(e);
        this.endpointsLoaded.set(true);
      },
      error: () => {},
    });
    this.http.get<Delivery[]>('/v1/deliveries', { params }).subscribe({
      next: (rows) => {
        if (request !== this.request) return;
        this.rows.set(rows.slice(0, PAGE));
        this.more.set(rows.length > PAGE);
        this.loaded.set(true);
        this.loadError.set('');
      },
      error: (e) => {
        if (request !== this.request) return;
        this.loadError.set(errorText(e));
        // The API refused the filter, so the rows are from another one.
        if (e.status !== 400) return;
        this.rows.set([]);
        this.more.set(false);
        this.loaded.set(false);
      },
    });
  }
}
