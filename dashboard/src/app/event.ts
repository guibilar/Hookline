import { DatePipe, Location } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Router } from '@angular/router';
import { Attempt, EventDetail, STATUS_LABEL, answer, errorText, isInQueue, poll, relative, shortUrl } from './api';
import { Copy } from './copy';
import { formatJson } from './json';

@Component({
  imports: [DatePipe, Copy],
  template: `
    <button class="back" (click)="back()">← Back</button>
    @if (error() || loadError(); as text) {
      <p class="error" role="alert">{{ text }}</p>
    }
    @if (event(); as e) {
      <div class="title">
        <div>
          <h1>{{ e.type }}</h1>
          <p class="muted">Accepted {{ e.createdAt | date: 'MMM d, HH:mm:ss' }}</p>
        </div>
      </div>

      @for (d of e.deliveries; track d.id) {
        <section class="card">
          <header class="delivery">
            <span class="status {{ d.status }}">{{ label[d.status] }}</span>
            <strong>{{ shortUrl(d.url) }}</strong>
            @if (d.status !== 'pending') {
              <button class="quiet" (click)="replay(d.id)">{{ d.status === 'dead' ? 'Replay' : 'Send again' }}</button>
            }
          </header>
          <ol class="attempts">
            @for (a of d.attempts; track a.id) {
              <li>
                <span class="muted">{{ $index + 1 }}</span>
                <span [class.bad]="a.error" [class.good]="!a.error">{{ answer(a.statusCode, a.error) }}</span>
                <span class="muted" [title]="a.startedAt | date: 'medium'">{{ after(e.createdAt, a) }}</span>
                <span class="muted">took {{ a.durationMs }} ms</span>
                @if (a.responseBody) {
                  <code>{{ a.responseBody }}</code>
                }
              </li>
            } @empty {
              <li class="muted">Not sent yet.</li>
            }
            @if (d.nextAttemptAt && d.attempts.length) {
              <li class="muted next">{{ next(d.nextAttemptAt) }}</li>
            }
          </ol>
        </section>
      } @empty {
        <p class="card empty">No endpoint subscribed to this event type when the event came.</p>
      }

      <h2>Request body</h2>
      <pre>{{ body() }}</pre>

      <h2>Identifiers</h2>
      <dl>
        <dt>Event ID <small>webhook-id header</small></dt>
        <dd><code>{{ e.id }}</code> <app-copy [text]="e.id" /></dd>
        @if (e.traceId) {
          <dt>Trace ID</dt>
          <dd><code>{{ e.traceId }}</code> <app-copy [text]="e.traceId" /></dd>
        }
      </dl>
    }
  `,
})
export class EventPage {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private readonly location = inject(Location);
  readonly id = input.required<string>();
  protected readonly label = STATUS_LABEL;
  protected readonly shortUrl = shortUrl;
  protected readonly answer = answer;
  private readonly detail = signal<EventDetail | null>(null);
  /** The problem of the last action. It stays until an action succeeds. */
  protected readonly error = signal('');
  /** The problem of the last load. The next good load removes it. */
  protected readonly loadError = signal('');
  protected readonly event = computed(() => {
    const e = this.detail();
    return e && {
      ...e,
      deliveries: e.deliveries.map((d) => ({ ...d, attempts: e.attempts.filter((a) => a.deliveryId === d.id) })),
    };
  });
  protected readonly body = computed(() => formatJson(this.detail()?.body ?? ''));

  private request = 0;

  constructor() {
    // The router keeps this component when only the id in the URL changes.
    effect(() => {
      this.id();
      untracked(() => {
        this.detail.set(null);
        this.error.set('');
        this.loadError.set('');
        this.load();
      });
    });
    poll(() => this.load());
  }

  /** A direct link has no earlier page of the dashboard, and the history leads out of it. */
  protected back() {
    const state = this.location.getState() as { navigationId?: number } | null;
    if ((state?.navigationId ?? 1) > 1) this.location.back();
    else this.router.navigate(['/deliveries']);
  }

  /** The time from the intake to the attempt shows the delay and the backoff better than a clock time. */
  protected after(createdAt: string, a: Attempt): string {
    const ms = Math.max(0, Date.parse(a.startedAt) - Date.parse(createdAt));
    return ms < 1000 ? `after ${ms} ms` : ms < 120_000 ? `after ${(ms / 1000).toFixed(1)} s` : `after ${Math.round(ms / 60_000)} min`;
  }

  protected next(time: string): string {
    // A time in the past means that the delivery waits for a free place, or for a paused or disabled endpoint.
    return Date.parse(time) > Date.now() ? `Next attempt ${relative(time)}` : 'Next attempt when the endpoint is ready';
  }

  protected replay(id: string) {
    this.http.post(`/v1/deliveries/${id}/replay`, null).subscribe({
      next: () => {
        this.error.set('');
        this.load();
      },
      error: (e) => (isInQueue(e) ? this.load() : this.error.set(errorText(e))),
    });
  }

  private load() {
    // An old answer must not replace a newer one.
    const request = ++this.request;
    this.http.get<EventDetail>(`/v1/events/${this.id()}`).subscribe({
      next: (e) => {
        if (request !== this.request) return;
        this.detail.set(e);
        this.loadError.set('');
      },
      error: (e) => request === this.request && this.loadError.set(e.status === 404 ? 'This event does not exist.' : errorText(e)),
    });
  }
}
